using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class RetainerListingPlanTests
{
    [Fact]
    public void TryBuild_AggregatesEnabledOrdersWithoutMixingQuality()
    {
        var preset = new PresetDocument
        {
            Name = "雇员上架测试",
            Orders =
            [
                new OrderImport { ItemId = 10, Name = "测试物品", Quantity = 2 },
                new OrderImport { ItemId = 10, Name = "测试物品", Quantity = 3 },
                new OrderImport { ItemId = 10, Name = "测试物品", Quantity = 4, Hq = true },
                new OrderImport { ItemId = 11, Name = "禁用物品", Quantity = 99, Enabled = false },
            ],
        };

        var success = RetainerListingPlanBuilder.TryBuild(preset, out var lines, out var error);

        Assert.True(success, error);
        Assert.Equal(2, lines.Count);
        Assert.Contains(lines, line => line is { ItemId: 10, Hq: false, Quantity: 5 });
        Assert.Contains(lines, line => line is { ItemId: 10, Hq: true, Quantity: 4 });
    }

    [Fact]
    public void TryBuild_RejectsCollectablesBeforeOpeningTheBell()
    {
        var preset = new PresetDocument
        {
            Orders = [new OrderImport { ItemId = 12, Name = "收藏品", Quantity = 1, Collectable = true }],
        };

        var success = RetainerListingPlanBuilder.TryBuild(preset, out var lines, out var error);

        Assert.False(success);
        Assert.Empty(lines);
        Assert.Contains("收藏品", error);
    }

    [Fact]
    public void BuildBatch_UsesExactRequestedQuantityAcrossSourceStacks()
    {
        var lines = new[] { new RetainerListingLine(20, "原料", 120, true) };
        var remaining = new Dictionary<(uint ItemId, bool Hq), int> { [(20, true)] = 120 };
        var sources = new[]
        {
            new RetainerListingSourceStack(0, 1, 20, true, false, 99),
            new RetainerListingSourceStack(1, 4, 20, true, false, 50),
        };

        var moves = RetainerListingAllocationPlanner.BuildBatch(lines, remaining, sources, [0, 2]);

        Assert.Collection(
            moves,
            first =>
            {
                Assert.Equal((ushort)0, first.MarketSlot);
                Assert.Equal(99, first.Quantity);
                Assert.Equal(0, first.SourceContainer);
                Assert.Equal((ushort)1, first.SourceSlot);
            },
            second =>
            {
                Assert.Equal((ushort)2, second.MarketSlot);
                Assert.Equal(21, second.Quantity);
                Assert.Equal(1, second.SourceContainer);
                Assert.Equal((ushort)4, second.SourceSlot);
            });
    }

    [Fact]
    public void BuildBatch_SeparatesQualityAndNeverUsesMoreThanTwentyMarketSlots()
    {
        var lines = new[]
        {
            new RetainerListingLine(30, "NQ", 21, false),
            new RetainerListingLine(30, "HQ", 1, true),
        };
        var remaining = new Dictionary<(uint ItemId, bool Hq), int>
        {
            [(30, false)] = 21,
            [(30, true)] = 1,
        };
        var sources = Enumerable.Range(0, 21)
            .Select(index => new RetainerListingSourceStack(index / 10, (ushort)index, 30, false, false, 1))
            .Append(new RetainerListingSourceStack(3, 40, 30, true, false, 1))
            .ToArray();
        var emptySlots = Enumerable.Range(0, 25).Select(static value => (ushort)value).ToArray();

        var moves = RetainerListingAllocationPlanner.BuildBatch(lines, remaining, sources, emptySlots);

        Assert.Equal(RetainerListingAllocationPlanner.MaximumMarketSlots, moves.Count);
        Assert.All(moves, move => Assert.False(move.Hq));
        Assert.Equal(Enumerable.Range(0, 20).Select(static value => (ushort)value), moves.Select(static move => move.MarketSlot));
    }

    [Fact]
    public void BuildBatch_SkipsCopiesTheMarketRefuses()
    {
        var lines = new[] { new RetainerListingLine(41, "金拇指手锯", 1, false) };
        var remaining = new Dictionary<(uint ItemId, bool Hq), int> { [(41, false)] = 1 };
        var sources = new[]
        {
            new RetainerListingSourceStack(0, 0, 41, false, false, 1, InstanceUnsellable: true),
            new RetainerListingSourceStack(0, 5, 41, false, false, 1),
        };

        var move = Assert.Single(RetainerListingAllocationPlanner.BuildBatch(lines, remaining, sources, [0]));

        Assert.Equal((ushort)5, move.SourceSlot);
    }

    [Theory]
    [InlineData((ushort)0, false, false, 0u, true)]
    [InlineData((ushort)1, false, false, 0u, false)]   // any spiritbond
    [InlineData((ushort)0, true, false, 0u, false)]    // collectable
    [InlineData((ushort)0, false, true, 0u, false)]    // free company crest
    [InlineData((ushort)0, false, false, 1234u, false)] // glamoured
    public void MarketInstancePolicy_RefusesUsedCrestedOrGlamouredCopies(
        ushort spiritbond, bool collectable, bool crest, uint glamour, bool expected)
        => Assert.Equal(expected, MarketInstancePolicy.IsSellable(spiritbond, collectable, crest, glamour));

    [Fact]
    public void BuildBatch_IgnoresCollectableSources()
    {
        var lines = new[] { new RetainerListingLine(40, "普通物品", 1, false) };
        var remaining = new Dictionary<(uint ItemId, bool Hq), int> { [(40, false)] = 1 };
        var sources = new[] { new RetainerListingSourceStack(0, 0, 40, false, true, 1) };

        var moves = RetainerListingAllocationPlanner.BuildBatch(lines, remaining, sources, [0]);

        Assert.Empty(moves);
    }
}
