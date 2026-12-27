using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class RetainerListingSelectionPolicyTests
{
    private static (string, uint) Describe(uint itemId) => itemId switch
    {
        10 => ("钛铜锭", 1u),
        11 => ("雪松木材", 2u),
        12 => ("高级研磨剂", 3u),
        _ => (string.Empty, 0u),
    };

    private static ListingInventoryView View(bool retainersKnown = true) => new(
        true,
        null,
        [
            new ListableItemStack(10, true, 30, true),
            new ListableItemStack(10, true, 6, true),
            new ListableItemStack(10, false, 12, true),
            new ListableItemStack(12, false, 40, false),
        ],
        retainersKnown,
        [
            new RetainerSummary(101, "阿尔菲诺", 18, true),
            new RetainerSummary(102, "莉瑟", 20, true),
        ],
        [
            new RetainerInventoryCache(101, "阿尔菲诺", DateTimeOffset.UtcNow, [new ListableItemStack(11, false, 99, true)]),
            new RetainerInventoryCache(999, "已解雇的雇员", DateTimeOffset.UtcNow, [new ListableItemStack(11, true, 5, true)]),
        ]);

    [Fact]
    public void CandidatesAggregateStacksPerItemQualityAndSource()
    {
        var candidates = RetainerListingSelectionPolicy.BuildCandidates(View(), Describe);

        var hqIngot = Assert.Single(candidates, c => c is { ItemId: 10, Hq: true });
        Assert.Equal(36, hqIngot.Available);
        Assert.Equal(RetainerListingSelectionPolicy.PlayerSourceName, hqIngot.SourceName);
        Assert.Single(candidates, c => c is { ItemId: 10, Hq: false, Available: 12 });

        var held = Assert.Single(candidates, c => c.ItemId == 11);
        Assert.Equal(101UL, held.RetainerId);
        Assert.Equal("阿尔菲诺", held.SourceName);

        // A cached retainer that no longer belongs to the character is not offered.
        Assert.DoesNotContain(candidates, c => c.RetainerId == 999);
        // Unsellable items are listed last.
        Assert.False(candidates[^1].Marketable);
    }

    [Fact]
    public void BoundCopiesDoNotCountAsSellable()
    {
        // A used (spiritbonded) saw next to an unused one, and an item whose only copy is bound.
        var view = new ListingInventoryView(
            true,
            null,
            [
                new ListableItemStack(20, false, 1, false),
                new ListableItemStack(20, false, 1, true),
                new ListableItemStack(21, true, 1, false),
            ],
            true,
            [],
            []);

        var candidates = RetainerListingSelectionPolicy.BuildCandidates(view, Describe);

        var mixed = Assert.Single(candidates, c => c.ItemId == 20);
        Assert.True(mixed.Marketable);
        Assert.Equal(1, mixed.Available);
        Assert.False(Assert.Single(candidates, c => c.ItemId == 21).Marketable);
    }

    [Fact]
    public void CachedRetainersAreOfferedWhileTheRetainerListIsUnknown()
    {
        var candidates = RetainerListingSelectionPolicy.BuildCandidates(View(retainersKnown: false), Describe);
        Assert.Contains(candidates, c => c.RetainerId == 999 && c.SourceName == "已解雇的雇员");
    }

    [Fact]
    public void FilterBySourceTextAndMarketability()
    {
        var candidates = RetainerListingSelectionPolicy.BuildCandidates(View(), Describe);

        Assert.All(RetainerListingSelectionPolicy.Filter(candidates, null, ListingSourceFilter.PlayerBags, false),
            c => Assert.Equal(RetainerListingSource.PlayerBags, c.RetainerId));
        Assert.All(RetainerListingSelectionPolicy.Filter(candidates, null, ListingSourceFilter.Retainers, false),
            c => Assert.NotEqual(RetainerListingSource.PlayerBags, c.RetainerId));
        Assert.DoesNotContain(RetainerListingSelectionPolicy.Filter(candidates, null, ListingSourceFilter.All, true), c => !c.Marketable);
        Assert.Single(RetainerListingSelectionPolicy.Filter(candidates, "木材", ListingSourceFilter.All, true));
        Assert.Single(RetainerListingSelectionPolicy.Filter(candidates, "阿尔菲诺", ListingSourceFilter.All, true));
        Assert.Equal(2, RetainerListingSelectionPolicy.Filter(candidates, "10", ListingSourceFilter.All, true).Count);
    }

    [Fact]
    public void SelectionBecomesLinesWithClampedQuantitiesAndSkipsUnsellable()
    {
        var candidates = RetainerListingSelectionPolicy.BuildCandidates(View(), Describe);
        var selection = new Dictionary<string, int>
        {
            [RetainerListingSelectionPolicy.KeyOf(10, true, 0)] = 500,
            [RetainerListingSelectionPolicy.KeyOf(11, false, 101)] = 20,
            [RetainerListingSelectionPolicy.KeyOf(12, false, 0)] = 5,
            [RetainerListingSelectionPolicy.KeyOf(77, false, 0)] = 1,
            [RetainerListingSelectionPolicy.KeyOf(10, false, 0)] = 0,
        };

        var lines = RetainerListingSelectionPolicy.BuildLines(candidates, selection, out var skipped);

        Assert.Equal(2, lines.Count);
        Assert.Contains(lines, l => l is { ItemId: 10, Hq: true, Quantity: 36, RetainerId: 0 });
        Assert.Contains(lines, l => l is { ItemId: 11, Hq: false, Quantity: 20, RetainerId: 101, FromRetainer: true });
        Assert.Equal(2, skipped.Count);
        Assert.Contains(skipped, s => s.Contains("高级研磨剂"));
    }

    [Fact]
    public void CapacityWarningsCountTheHoldersSlotsSeparately()
    {
        var view = View();
        RetainerListingLine[] heldByFullRetainer = [new(11, "雪松木材", 5, false, 102)];
        Assert.Contains(RetainerListingSelectionPolicy.CapacityWarnings(heldByFullRetainer, view), w => w.Contains("莉瑟"));

        RetainerListingLine[] bagLines =
        [
            new(10, "钛铜锭", 1, true),
            new(10, "钛铜锭", 1, false),
            new(13, "a", 1, false),
        ];
        // Only 2 free slots in total (阿尔菲诺 18/20, 莉瑟 full).
        Assert.Contains(RetainerListingSelectionPolicy.CapacityWarnings(bagLines, view), w => w.Contains("合计只剩 2"));
        Assert.Empty(RetainerListingSelectionPolicy.CapacityWarnings(bagLines.Take(2).ToArray(), view));
    }

    [Fact]
    public void PlayerBagIsTheDefaultLineSource()
    {
        var line = new RetainerListingLine(1, "x", 1, false);
        Assert.Equal(RetainerListingSource.PlayerBags, line.RetainerId);
        Assert.False(line.FromRetainer);
        Assert.Equal(0, new RetainerSummary(1, "x", 25, true).FreeMarketSlots);
        Assert.Equal(0, new RetainerSummary(1, "x", 0, false).FreeMarketSlots);
    }
}
