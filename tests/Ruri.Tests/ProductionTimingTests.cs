using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Models;
using Ruri.Planning.Market;
using Xunit;

namespace Ruri.Tests;

public sealed class ProductionTimingTests
{
    [Fact]
    public void CraftEntriesCarryTimePerSynthesisByRecipe()
    {
        var craft = new ProductionHistoryEntry
        {
            EventType = ProductionHistoryEventType.Craft, ItemId = 10, Quantity = 3, RecipeId = 35001,
            Operations = 1, DurationSeconds = 42.5,
        };
        var sample = ProductionTimingKeys.FromEntry(craft, static _ => false)!.Value;
        Assert.Equal("craft:35001", sample.Key);
        Assert.Equal(1, sample.Units);
        Assert.Equal(42.5, sample.Seconds);

        var quick = craft with { QuickSynth = true, Operations = 12, DurationSeconds = 120 };
        Assert.Equal(("quick:35001", 12), (ProductionTimingKeys.FromEntry(quick, static _ => false)!.Value.Key, ProductionTimingKeys.FromEntry(quick, static _ => false)!.Value.Units));
    }

    [Fact]
    public void GatherEntriesCarryPerItemTimeAndTellFishApart()
    {
        var gather = new ProductionHistoryEntry
        {
            EventType = ProductionHistoryEventType.Gather, ItemId = 5111, Quantity = 4, Operations = 10, DurationSeconds = 300,
        };
        var land = ProductionTimingKeys.FromEntry(gather, static _ => false)!.Value;
        Assert.Equal("gather:5111", land.Key);
        Assert.Equal(10, land.Units);
        Assert.Equal("fish:5111", ProductionTimingKeys.FromEntry(gather, static id => id == 5111)!.Value.Key);
        // Without a units count the entry's own quantity is used.
        Assert.Equal(4, ProductionTimingKeys.FromEntry(gather with { Operations = 0 }, static _ => false)!.Value.Units);
    }

    [Fact]
    public void UntimedOrUnrelatedEntriesGiveNoSample()
    {
        Assert.Null(ProductionTimingKeys.FromEntry(new ProductionHistoryEntry { EventType = ProductionHistoryEventType.Craft, ItemId = 1, RecipeId = 2 }, static _ => false));
        Assert.Null(ProductionTimingKeys.FromEntry(new ProductionHistoryEntry { EventType = ProductionHistoryEventType.Craft, ItemId = 1, DurationSeconds = 30 }, static _ => false));
        Assert.Null(ProductionTimingKeys.FromEntry(new ProductionHistoryEntry { EventType = ProductionHistoryEventType.Purchase, ItemId = 1, DurationSeconds = 30 }, static _ => false));
    }

    [Fact]
    public void LocalHistoryGivesTheMedianTimePerUnit()
    {
        var start = DateTimeOffset.UnixEpoch;
        ProductionHistoryEntry Craft(uint recipe, double seconds, int operations, int minute) => new()
        {
            EventType = ProductionHistoryEventType.Craft, ItemId = 10, RecipeId = recipe,
            Operations = operations, DurationSeconds = seconds, OccurredAtUtc = start.AddMinutes(minute),
        };

        var result = ProductionTimings.Summarize(
            [Craft(1, 30, 1, 0), Craft(1, 80, 2, 1), Craft(1, 100, 1, 2), Craft(2, 9, 1, 3), Craft(3, 20, 1, 4), Craft(3, 40, 1, 5)],
            new HashSet<string> { "craft:1", "craft:3", "craft:4" },
            static _ => false);

        Assert.Equal(new ProductionTimingSummary(40, 3), result["craft:1"]);
        Assert.Equal(new ProductionTimingSummary(30, 2), result["craft:3"]);
        Assert.Equal(2, result.Count);

        var many = Enumerable.Range(0, 80).Select(i => Craft(1, i < 30 ? 500 : 10, 1, i));
        Assert.Equal(new ProductionTimingSummary(10, ProductionTimings.MaxSamplesPerKey), ProductionTimings.Summarize(many, new HashSet<string> { "craft:1" }, static _ => false)["craft:1"]);
    }

    [Fact]
    public void MergedHistoryRowsSumTheirDurations()
    {
        var operation = Guid.NewGuid();
        var rows = ProductionHistoryDisplay.Aggregate(
        [
            new ProductionHistoryEntry { OperationId = operation, EventType = ProductionHistoryEventType.Craft, ItemId = 1, Quantity = 1, DurationSeconds = 40 },
            new ProductionHistoryEntry { OperationId = operation, EventType = ProductionHistoryEventType.Craft, ItemId = 1, Quantity = 1, DurationSeconds = 45 },
            new ProductionHistoryEntry { OperationId = operation, EventType = ProductionHistoryEventType.Craft, ItemId = 1, Quantity = 1 },
            new ProductionHistoryEntry { EventType = ProductionHistoryEventType.Purchase, ItemId = 2, Quantity = 5 },
        ]);

        Assert.Equal(85, Assert.Single(rows, r => r.ItemId == 1).DurationSeconds);
        Assert.Null(Assert.Single(rows, r => r.ItemId == 2).DurationSeconds);
    }

    [Fact]
    public void MeasuredTimesReplaceTheStepEstimate()
    {
        var timing = StrategyTimingProfile.Default;
        PlanStep[] steps =
        [
            new() { Type = StepType.Craft, ItemId = 10, RecipeId = 35001, Quantity = 4 },
            new() { Type = StepType.Gather, ItemId = 5111, Quantity = 10 },
            new() { Type = StepType.Purchase, ItemId = 7, Quantity = 3 },
            new() { Type = StepType.Craft, ItemId = 11, RecipeId = 35002, Quantity = 2 },
        ];
        var estimated = TimeSpan.FromMinutes(20);
        var measured = new Dictionary<string, ProductionTimingSummary>
        {
            ["craft:35001"] = new(30, 12),
            ["gather:5111"] = new(15, 3),
        };

        var adjusted = ProfitCalculator.AdjustDuration(estimated, steps, measured, timing, out var measuredSteps, out var timedSteps);

        var expected = estimated
            + (TimeSpan.FromSeconds(30 * 4) - timing.CraftRound * 4)
            + (TimeSpan.FromSeconds(15 * 10) - (timing.GatherSetup + timing.GatherPerItem * 10));
        Assert.Equal(expected, adjusted);
        Assert.Equal(2, measuredSteps);
        Assert.Equal(3, timedSteps);

        Assert.Equal(estimated, ProfitCalculator.AdjustDuration(estimated, steps, null, timing, out var none, out _));
        Assert.Equal(0, none);
        Assert.Equal("fish:9", ProfitCalculator.TimingKey(new PlanStep { Type = StepType.Fisher, ItemId = 9 }));
        Assert.Equal("quick:3", ProfitCalculator.TimingKey(new PlanStep { Type = StepType.QuickSynth, RecipeId = 3, ItemId = 1 }));
        Assert.Null(ProfitCalculator.TimingKey(new PlanStep { Type = StepType.Purchase, ItemId = 1 }));
    }
}
