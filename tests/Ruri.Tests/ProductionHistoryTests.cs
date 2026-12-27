using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Ruri.Core.Models;
using Ruri.Infrastructure.History;
using Xunit;

namespace Ruri.Tests;

public sealed class ProductionHistoryTests
{
    [Fact]
    public void RetainerListing_IsRecordedAsListingWithoutCountingAsSpending()
    {
        using var temp = new TempDirectory();
        var store = new ProductionHistoryFileStore(Path.Combine(temp.Path, "production-history.json"));
        var move = new RetainerListingMove(0, 3, 0, 44051, "恒辉队军票", true, 7);

        store.Append(RetainerListingHistory.Listed(move, "阿尔菲诺", 1_200, DateTimeOffset.UtcNow));

        var entry = Assert.Single(store.Query(new ProductionHistoryQuery(ProductionHistoryEventType.Sale)));
        Assert.Equal(7, entry.Quantity);
        Assert.Equal(ProductionHistoryQuality.Hq, entry.Quality);
        Assert.Equal(8_400, entry.GilCost);
        Assert.Contains("阿尔菲诺", entry.TradePartner);
        Assert.Contains("1,200", entry.TradePartner);
        Assert.Equal(0, store.TotalKnownGilCost());
    }

    [Fact]
    public void Append_ReloadsAndFiltersConfirmedEntries()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "production-history.json");
        var store = new ProductionHistoryFileStore(path);
        store.Append(new ProductionHistoryEntry
        {
            EventType = ProductionHistoryEventType.Purchase,
            ItemId = 10,
            ItemName = "  Potion ",
            Quantity = 2,
            Quality = ProductionHistoryQuality.Hq,
            GilCost = 125,
            OccurredAtUtc = DateTimeOffset.UtcNow,
        });

        var reloaded = new ProductionHistoryFileStore(path);
        var entry = Assert.Single(reloaded.Query(new ProductionHistoryQuery(ProductionHistoryEventType.Purchase)));
        Assert.Equal("Potion", entry.ItemName);
        Assert.Equal(125, reloaded.TotalKnownGilCost());
        Assert.Empty(reloaded.Query(new ProductionHistoryQuery(ProductionHistoryEventType.Craft)));
    }

    [Fact]
    public void Append_RejectsNonPositiveQuantity()
    {
        using var temp = new TempDirectory();
        var store = new ProductionHistoryFileStore(Path.Combine(temp.Path, "history.json"));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.Append(new ProductionHistoryEntry
        {
            ItemId = 1,
            Quantity = 0,
        }));
    }

    [Fact]
    public void Append_RetainsNewestTenThousand()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "history.json");
        var start = DateTimeOffset.UtcNow.AddMinutes(-ProductionHistoryFileStore.MaxEntries - 1);
        var seed = Enumerable.Range(0, ProductionHistoryFileStore.MaxEntries + 3)
            .Select(i => new ProductionHistoryEntry
            {
                Id = Guid.NewGuid(), ItemId = (uint)(i + 1), Quantity = 1,
                OccurredAtUtc = start.AddMinutes(i),
            }).ToArray();
        File.WriteAllText(path, JsonSerializer.Serialize(seed));
        var store = new ProductionHistoryFileStore(path);

        var values = store.Query();
        Assert.Equal(ProductionHistoryFileStore.MaxEntries, values.Count);
        Assert.Equal(ProductionHistoryFileStore.MaxEntries + 3u, values[0].ItemId);
        Assert.DoesNotContain(values, entry => entry.ItemId == 1);
    }

    [Fact]
    public void CorruptFile_IsIsolatedAndStartsEmpty()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "history.json");
        File.WriteAllText(path, "{ definitely not json");
        string? warning = null;
        var store = new ProductionHistoryFileStore(path, message => warning = message);

        Assert.Empty(store.Query());
        Assert.False(File.Exists(path));
        Assert.NotNull(warning);
        Assert.Single(Directory.EnumerateFiles(temp.Path, "history.json.corrupt-*"));
    }

    [Fact]
    public void Clear_PersistsEmptyLedger()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "history.json");
        var store = new ProductionHistoryFileStore(path);
        store.Append(new ProductionHistoryEntry { ItemId = 1, Quantity = 1 });
        store.Clear();

        Assert.Empty(new ProductionHistoryFileStore(path).Query());
    }

    [Fact]
    public void OperationScope_StampsEntriesAndPersistsIdentity()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "history.json");
        var operationId = Guid.NewGuid();
        var store = new ProductionHistoryFileStore(path);

        using (store.BeginOperation(operationId))
        {
            store.Append(new ProductionHistoryEntry
            {
                EventType = ProductionHistoryEventType.Craft,
                ItemId = 100,
                ItemName = "Potion",
                Quantity = 3,
            });
        }
        store.Append(new ProductionHistoryEntry
        {
            EventType = ProductionHistoryEventType.Craft,
            ItemId = 100,
            ItemName = "Potion",
            Quantity = 1,
        });

        var entries = new ProductionHistoryFileStore(path).Query();
        Assert.Equal(operationId, entries.Single(entry => entry.Quantity == 3).OperationId);
        Assert.Null(entries.Single(entry => entry.Quantity == 1).OperationId);
    }

    [Fact]
    public void Aggregate_MergesOnlyMatchingEntriesFromSameOperation()
    {
        var firstOperation = Guid.NewGuid();
        var secondOperation = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        var entries = new[]
        {
            Entry(Guid.NewGuid(), firstOperation, 3, ProductionHistoryQuality.Hq, 100, start),
            Entry(Guid.NewGuid(), firstOperation, 7, ProductionHistoryQuality.Hq, 250, start.AddMinutes(1)),
            Entry(Guid.NewGuid(), firstOperation, 2, ProductionHistoryQuality.Nq, null, start.AddMinutes(2)),
            Entry(Guid.NewGuid(), secondOperation, 4, ProductionHistoryQuality.Hq, 80, start.AddMinutes(3)),
            Entry(Guid.NewGuid(), null, 1, ProductionHistoryQuality.Hq, null, start.AddMinutes(4)),
            Entry(Guid.NewGuid(), null, 1, ProductionHistoryQuality.Hq, null, start.AddMinutes(5)),
        };

        var rows = ProductionHistoryDisplay.Aggregate(entries);

        Assert.Equal(5, rows.Count);
        var merged = Assert.Single(rows, entry => entry.OperationId == firstOperation
            && entry.Quality == ProductionHistoryQuality.Hq);
        Assert.Equal(10, merged.Quantity);
        Assert.Equal(350, merged.GilCost);
        Assert.Equal(start.AddMinutes(1), merged.OccurredAtUtc);
        Assert.Equal(2, rows.Count(entry => entry.OperationId is null));
        Assert.Single(rows, entry => entry.OperationId == firstOperation
            && entry.Quality == ProductionHistoryQuality.Nq);
        Assert.Single(rows, entry => entry.OperationId == secondOperation);
    }

    private static ProductionHistoryEntry Entry(
        Guid id,
        Guid? operationId,
        int quantity,
        ProductionHistoryQuality quality,
        long? gilCost,
        DateTimeOffset occurredAtUtc)
        => new()
        {
            Id = id,
            OperationId = operationId,
            EventType = ProductionHistoryEventType.Craft,
            ItemId = 100,
            ItemName = "Potion",
            Quantity = quantity,
            Quality = quality,
            GilCost = gilCost,
            WorldName = "红玉海",
            OccurredAtUtc = occurredAtUtc,
        };

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ruri-history-" + Guid.NewGuid());
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
