using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Models;

namespace Ruri.Infrastructure.History;

/// <summary>
/// Durable, bounded production history backed by one atomically replaced JSON file.
///
/// Thread model: entries are appended from the framework thread (market board events) and
/// from operation continuations on the thread pool, while the UI queries the list every few
/// hundred milliseconds. All list access is therefore serialized on one lock and queries return
/// copies. A full history file is several megabytes of JSON, so with
/// <c>deferPersistence: true</c> writes are coalesced onto a background thread instead of
/// blocking the caller (which may be the game's main thread); <see cref="Flush"/> persists
/// anything still pending, e.g. during plugin unload.
/// </summary>
public sealed class ProductionHistoryFileStore : IProductionHistoryStore
{
    public const int MaxEntries = 10_000;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly Action<string>? _warning;
    private readonly bool _deferPersistence;
    private readonly List<ProductionHistoryEntry> _entries;
    private readonly object _entriesSync = new();
    private readonly object _writeSync = new();
    private readonly object _operationSync = new();
    private Guid? _activeOperationId;
    private long _version;
    private long _persistedVersion;
    private int _persistScheduled;
    private Task _pendingPersist = Task.CompletedTask;

    public ProductionHistoryFileStore(string path, Action<string>? warning = null)
        : this(path, warning, deferPersistence: false)
    {
    }

    public ProductionHistoryFileStore(string path, Action<string>? warning, bool deferPersistence)
    {
        _path = string.IsNullOrWhiteSpace(path)
            ? throw new ArgumentException("A history file path is required.", nameof(path))
            : path;
        _warning = warning;
        _deferPersistence = deferPersistence;
        _entries = LoadEntries();
    }

    /// <summary>True while the newest in-memory change has not been written to disk yet.</summary>
    public bool HasPendingWrites
        => Interlocked.Read(ref _persistedVersion) != Interlocked.Read(ref _version);

    public IReadOnlyList<ProductionHistoryEntry> Query(ProductionHistoryQuery? query = null)
    {
        ProductionHistoryEntry[] snapshot;
        lock (_entriesSync)
            snapshot = _entries.ToArray();

        IEnumerable<ProductionHistoryEntry> result = snapshot;
        if (query?.EventType is { } type)
            result = result.Where(entry => entry.EventType == type);

        result = result.OrderByDescending(entry => entry.OccurredAtUtc);
        if (query?.Limit is > 0)
            result = result.Take(query.Limit.Value);
        return result.ToArray();
    }

    public long TotalKnownGilCost(ProductionHistoryQuery? query = null)
        => Query(query).Where(entry => entry.EventType == ProductionHistoryEventType.Purchase && entry.GilCost is not null)
            .Sum(entry => entry.GilCost!.Value);

    public IDisposable BeginOperation(Guid? operationId = null)
    {
        var resolvedId = operationId ?? Guid.NewGuid();
        if (resolvedId == Guid.Empty)
            throw new ArgumentException("History operation id cannot be empty.", nameof(operationId));

        lock (_operationSync)
        {
            if (_activeOperationId.HasValue)
                throw new InvalidOperationException("已经有一条生产记录在进行中。");
            _activeOperationId = resolvedId;
        }
        return new OperationScope(this, resolvedId);
    }

    public void Append(ProductionHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Quantity <= 0)
            throw new ArgumentOutOfRangeException(nameof(entry), "History quantity must be positive.");

        Guid? activeOperationId;
        lock (_operationSync)
            activeOperationId = _activeOperationId;

        var normalized = entry with
        {
            OperationId = entry.OperationId ?? activeOperationId,
            ItemName = entry.ItemName?.Trim() ?? string.Empty,
            OccurredAtUtc = entry.OccurredAtUtc == default ? DateTimeOffset.UtcNow : entry.OccurredAtUtc,
        };

        lock (_entriesSync)
        {
            _entries.Add(normalized);
            if (_entries.Count > MaxEntries)
            {
                var retained = _entries.OrderByDescending(item => item.OccurredAtUtc)
                    .Take(MaxEntries).ToList();
                _entries.Clear();
                _entries.AddRange(retained);
            }
            _version++;
        }

        Persist();
        try
        {
            Appended?.Invoke(normalized);
        }
        catch
        {
            // Observers (timing upload) must never break history recording.
        }
    }

    /// <summary>Raised after an entry was stored.</summary>
    public event Action<ProductionHistoryEntry>? Appended;

    public void Clear()
    {
        lock (_entriesSync)
        {
            _entries.Clear();
            _version++;
        }

        Persist();
    }

    /// <summary>
    /// Writes any pending change synchronously and waits for an in-flight background write.
    /// Bounded by the file system only; call it from unload, not from a UI frame.
    /// </summary>
    public void Flush()
    {
        lock (_writeSync)
            WriteLatestLocked();
    }

    /// <summary>Waits for the background writer (tests and diagnostics).</summary>
    public Task WaitForPendingWritesAsync() => Volatile.Read(ref _pendingPersist);

    private void Persist()
    {
        if (!_deferPersistence)
        {
            Flush();
            return;
        }

        // One background writer at a time; a writer that starts after more appends simply
        // serializes the newest snapshot, so bursts of appends cost one file write.
        if (Interlocked.Exchange(ref _persistScheduled, 1) != 0)
            return;

        // Never take _writeSync here: the caller may be the game's main thread and a running
        // background write holds that lock for the whole file write.
        Volatile.Write(ref _pendingPersist, Task.Run(PersistScheduled));
    }

    private void PersistScheduled()
    {
        lock (_writeSync)
        {
            // Clear the flag before taking the snapshot: an append racing past this point
            // schedules another (cheap, possibly no-op) write instead of being lost.
            Interlocked.Exchange(ref _persistScheduled, 0);
            WriteLatestLocked();
        }
    }

    private void WriteLatestLocked()
    {
        ProductionHistoryEntry[] snapshot;
        long version;
        lock (_entriesSync)
        {
            version = _version;
            if (version == Interlocked.Read(ref _persistedVersion))
                return;
            snapshot = _entries.ToArray();
        }

        if (Save(snapshot))
            Interlocked.Exchange(ref _persistedVersion, version);
    }

    private List<ProductionHistoryEntry> LoadEntries()
    {
        if (!File.Exists(_path))
            return [];

        try
        {
            using var stream = File.OpenRead(_path);
            var values = JsonSerializer.Deserialize<List<ProductionHistoryEntry>>(stream, JsonOptions) ?? [];
            return values.Where(IsValid).OrderByDescending(entry => entry.OccurredAtUtc)
                .Take(MaxEntries).ToList();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            try
            {
                var corruptPath = _path + ".corrupt-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    + "-" + Guid.NewGuid().ToString("N");
                File.Move(_path, corruptPath, overwrite: false);
                _warning?.Invoke($"生产记录文件损坏，已隔离到 {corruptPath}：{ex.Message}");
            }
            catch (Exception moveEx) when (moveEx is IOException or UnauthorizedAccessException)
            {
                _warning?.Invoke($"生产记录文件损坏且无法隔离：{ex.Message}; {moveEx.Message}");
            }
            return [];
        }
    }

    private static bool IsValid(ProductionHistoryEntry entry)
        => entry.Id != Guid.Empty && entry.ItemId != 0 && entry.Quantity > 0;

    private bool Save(IReadOnlyList<ProductionHistoryEntry> snapshot)
    {
        var tempPath = _path + ".tmp";
        try
        {
            var parent = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            File.WriteAllText(tempPath, json);
            if (File.Exists(_path))
                File.Replace(tempPath, _path, null);
            else
                File.Move(tempPath, _path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The confirmed event remains in memory and execution is not converted into a
            // failure merely because the config directory is temporarily unavailable.
            _warning?.Invoke($"生产记录保存失败（本次记录仍保留在内存）：{ex.Message}");
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void EndOperation(Guid operationId)
    {
        lock (_operationSync)
        {
            if (_activeOperationId == operationId)
                _activeOperationId = null;
        }
    }

    private sealed class OperationScope(
        ProductionHistoryFileStore owner,
        Guid operationId) : IDisposable
    {
        private ProductionHistoryFileStore? _owner = owner;

        public void Dispose()
            => Interlocked.Exchange(ref _owner, null)?.EndOperation(operationId);
    }
}
