using Dalamud.Plugin.Services;
using Ruri.Cosmic.Runtime;

namespace Ruri.Cosmic.Game;

public readonly record struct CosmicLogEntry(DateTime At, string Level, string Message, int Count);

/// <summary>Cosmic log: forwards to the Dalamud log and keeps a ring buffer for the log page (repeats collapsed).</summary>
public sealed class CosmicLog : ICosmicLog
{
    private const int Capacity = 500;
    private readonly IPluginLog _log;
    private readonly List<CosmicLogEntry> _entries = [];
    private readonly object _gate = new();
    private int _version;

    public CosmicLog(IPluginLog log) => _log = log;

    /// <summary>Dalamud log only (the log page would drown in it).</summary>
    public void Debug(string message) => _log.Debug("[Cosmic] " + message);

    public void Info(string message)
    {
        _log.Information("[Cosmic] " + message);
        Add("信息", message);
    }

    public void Warn(string message)
    {
        _log.Warning("[Cosmic] " + message);
        Add("警告", message);
    }

    public void Error(string message)
    {
        _log.Error("[Cosmic] " + message);
        Add("错误", message);
    }

    /// <summary>Changes whenever an entry is added, collapsed or cleared.</summary>
    public int Version => Volatile.Read(ref _version);

    public IReadOnlyList<CosmicLogEntry> Snapshot()
    {
        lock (_gate)
            return _entries.ToArray();
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _version++;
        }
    }

    private void Add(string level, string message)
    {
        lock (_gate)
        {
            if (_entries.Count > 0 && _entries[^1].Message == message && _entries[^1].Level == level)
            {
                var last = _entries[^1];
                _entries[^1] = last with { At = DateTime.Now, Count = last.Count + 1 };
                _version++;
                return;
            }

            _entries.Add(new CosmicLogEntry(DateTime.Now, level, message, 1));
            _version++;
            if (_entries.Count > Capacity)
                _entries.RemoveAt(0);
        }
    }
}
