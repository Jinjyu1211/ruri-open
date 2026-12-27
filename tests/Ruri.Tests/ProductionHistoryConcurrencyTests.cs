using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Models;
using Ruri.Infrastructure.History;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Market purchases append on the framework thread while the UI queries the history every few
/// hundred milliseconds. Appends must not block on file IO (deferred mode) and concurrent
/// queries must never observe a list being modified.
/// </summary>
public sealed class ProductionHistoryConcurrencyTests
{
    [Fact]
    public async Task DeferredPersistence_WritesInTheBackgroundAndReloads()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "history.json");
        var store = new ProductionHistoryFileStore(path, warning: null, deferPersistence: true);

        for (var index = 1; index <= 20; index++)
            store.Append(Entry((uint)index));

        await store.WaitForPendingWritesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        store.Flush();
        Assert.False(store.HasPendingWrites);

        var reloaded = new ProductionHistoryFileStore(path);
        Assert.Equal(20, reloaded.Query().Count);
    }

    [Fact]
    public void Flush_PersistsPendingChangesSynchronously()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "history.json");
        var store = new ProductionHistoryFileStore(path, warning: null, deferPersistence: true);
        store.Append(Entry(7));

        store.Flush();

        Assert.Single(new ProductionHistoryFileStore(path).Query());
        Assert.False(store.HasPendingWrites);
    }

    [Fact]
    public void ClearInDeferredMode_PersistsTheEmptyHistoryOnFlush()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "history.json");
        var store = new ProductionHistoryFileStore(path, warning: null, deferPersistence: true);
        store.Append(Entry(1));
        store.Flush();

        store.Clear();
        store.Flush();

        Assert.Empty(new ProductionHistoryFileStore(path).Query());
    }

    [Fact]
    public async Task ConcurrentAppendsAndQueries_NeverThrowOrLoseEntries()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "history.json");
        var store = new ProductionHistoryFileStore(path, warning: null, deferPersistence: true);
        using var stop = new CancellationTokenSource();

        var reader = Task.Run(() =>
        {
            var queries = 0;
            while (!stop.IsCancellationRequested)
            {
                // Previously enumerated the live List while appends mutated it.
                _ = store.Query(new ProductionHistoryQuery(ProductionHistoryEventType.Purchase));
                _ = store.TotalKnownGilCost();
                queries++;
                Thread.Sleep(1); // keep the suite light; solver tests are time-budgeted
            }
            return queries;
        });
        var writers = Enumerable.Range(0, 4)
            .Select(writer => Task.Run(() =>
            {
                for (var index = 0; index < 60; index++)
                {
                    store.Append(Entry((uint)(writer * 1000 + index + 1)));
                    Thread.Sleep(1);
                }
            }))
            .ToArray();

        await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(20));
        stop.Cancel();
        Assert.True(await reader.WaitAsync(TimeSpan.FromSeconds(5)) > 0);

        store.Flush();
        Assert.Equal(240, store.Query().Count);
        Assert.Equal(240, new ProductionHistoryFileStore(path).Query().Count);
    }

    private static ProductionHistoryEntry Entry(uint itemId) => new()
    {
        EventType = ProductionHistoryEventType.Purchase,
        ItemId = itemId,
        ItemName = $"Item {itemId}",
        Quantity = 1,
        GilCost = 10,
    };

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "ruri-history-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
