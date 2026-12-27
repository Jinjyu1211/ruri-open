using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Progression;
using Ruri.Core.Quests;
using Xunit;

namespace Ruri.Tests;

public sealed class FishScripTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    private static readonly Dictionary<uint, FishTally> Nothing = [];

    private static CollectableEntry Entry(uint id, int low, int mid, int high, int level = 100) => new()
    {
        ItemId = id,
        Name = $"鱼{id}",
        TabIndex = 10,
        LevelMin = level,
        LowCollectability = 100,
        MidCollectability = 200,
        HighCollectability = 300,
        RewardItemId = ScripIds.OrangeGatherer,
        LowReward = low,
        MidReward = mid,
        HighReward = high,
    };

    [Fact]
    public void PlainFish_BeatsOneThatTakesAMoochForTheSameScrips()
    {
        var move = FishScripRules.Next([new FishOffer(Entry(1, 40, 50, 80)) { MoochSteps = 2 }, new FishOffer(Entry(2, 40, 50, 80))], Nothing, Now);

        Assert.Equal(2u, move!.Offer.Entry.ItemId);
        Assert.Equal(FishScripRules.Slice, move.Slice);
    }

    [Fact]
    public void RareFish_IsNotTakenForFastMoney()
    {
        // 1000 scrips for a fish of two hours a day: assumed to take its time.
        Assert.True(FishScripRules.MinutesPerCatch(new FishOffer(Entry(1, 227, 386, 1000))) > 10);
        Assert.Equal(1.2, FishScripRules.MinutesPerCatch(new FishOffer(Entry(2, 39, 49, 79))), 3);
        Assert.True(FishScripRules.MinutesPerCatch(new FishOffer(Entry(3, 39, 49, 79)) { Legendary = true })
            > FishScripRules.MinutesPerCatch(new FishOffer(Entry(3, 39, 49, 79)) { NeedsLure = true }));
    }

    [Fact]
    public void MeasuredRate_ReplacesTheEstimateAndHopelessFishAreDropped()
    {
        FishOffer[] offers = [new(Entry(1, 60, 70, 100)), new(Entry(2, 40, 50, 80))];
        var slow = new Dictionary<uint, FishTally> { [1] = new(10, 1, 60) };
        Assert.Equal(2u, FishScripRules.Next(offers, slow, Now)!.Offer.Entry.ItemId);

        // Too little time to say anything.
        var early = new Dictionary<uint, FishTally> { [1] = new(3, 0, 0) };
        Assert.Equal(1u, FishScripRules.Next(offers, early, Now)!.Offer.Entry.ItemId);

        var hopeless = new Dictionary<uint, FishTally> { [1] = new(13, 0, 0), [2] = new(13, 0, 0) };
        Assert.Null(FishScripRules.Next(offers, hopeless, Now));
    }

    [Fact]
    public void ClosedWindow_IsPassedOverForWhatBitesNow()
    {
        FishOffer[] offers =
        [
            new(Entry(1, 80, 100, 160)) { Wait = TimeSpan.FromMinutes(60), WindowEnd = Now.AddMinutes(90) },
            new(Entry(2, 40, 50, 80)),
        ];
        Assert.Equal(2u, FishScripRules.Next(offers, Nothing, Now)!.Offer.Entry.ItemId);
        Assert.Equal(1u, FishScripRules.Next(offers[..1], Nothing, Now)!.Offer.Entry.ItemId);
    }

    [Fact]
    public void BetterWindowAhead_EndsTheSliceInTime()
    {
        FishOffer[] offers =
        [
            new(Entry(1, 80, 100, 160)) { Wait = TimeSpan.FromMinutes(15), WindowEnd = Now.AddMinutes(45) },
            new(Entry(2, 40, 50, 80)) { InCurrentZone = true },
        ];
        var move = FishScripRules.Next(offers, Nothing, Now);

        Assert.Equal(2u, move!.Offer.Entry.ItemId);
        Assert.Equal(TimeSpan.FromMinutes(12), move.Slice);
        Assert.Equal(1u, move.WaitingFor!.Entry.ItemId);

        offers[0] = offers[0] with { Wait = TimeSpan.FromMinutes(5) };
        Assert.Equal(1u, FishScripRules.Next(offers, Nothing, Now)!.Offer.Entry.ItemId);
    }

    [Fact]
    public void ClosingWindow_IsNotWorthTheTrip()
    {
        FishOffer[] offers = [new(Entry(1, 80, 100, 160)) { WindowEnd = Now.AddMinutes(6) }, new(Entry(2, 10, 12, 20))];
        Assert.Equal(2u, FishScripRules.Next(offers, Nothing, Now)!.Offer.Entry.ItemId);
        offers[0] = offers[0] with { InCurrentZone = true };
        Assert.Equal(1u, FishScripRules.Next(offers, Nothing, Now)!.Offer.Entry.ItemId);
    }

    [Fact]
    public void Quantity_NeverPassesCapOrBag()
    {
        var entry = Entry(1, 40, 50, 80);
        Assert.Equal(19, FishScripRules.Quantity(entry, 0, 1000, ScripIds.Cap, 60));
        Assert.Equal(10, FishScripRules.Quantity(entry, 0, 4000, ScripIds.Cap, 10));
        Assert.Equal(1, FishScripRules.Quantity(entry, 3900, 4000, ScripIds.Cap, 60));
        Assert.Equal(0, FishScripRules.Quantity(entry, 3950, 4000, ScripIds.Cap, 60));
        Assert.Equal(0, FishScripRules.Quantity(entry, 1000, 1000, ScripIds.Cap, 60));
        Assert.Equal(0, FishScripRules.Quantity(entry, 0, 1000, ScripIds.Cap, 0));
    }

    [Fact]
    public void FisherRoute_IsPlannedWithoutNamingAFish()
    {
        var catalog = new CollectableCatalog([Entry(1, 40, 50, 80), Entry(2, 227, 386, 1000), Entry(3, 30, 37, 60, level: 90)]);

        var (plan, _) = CollectableRoutePlanner.Plan(catalog, JobNames.Fisher, 100, ScripIds.OrangeGatherer, 0, 1000);
        Assert.True(plan!.Entry.IsFish);
        Assert.Contains("捕鱼人", plan.Summary);
        Assert.Equal([3u], CollectableRoutePlanner.FishCandidates(catalog, 95, ScripIds.OrangeGatherer).Select(static e => e.ItemId).ToArray());

        Assert.Null(CollectableRoutePlanner.Plan(catalog, JobNames.Fisher, 80, ScripIds.OrangeGatherer, 0, 1000).Plan);
        Assert.Contains("已达到", CollectableRoutePlanner.Plan(catalog, JobNames.Fisher, 100, ScripIds.OrangeGatherer, 1000, 1000).Reason);
        Assert.Contains("上限", CollectableRoutePlanner.Plan(catalog, JobNames.Fisher, 100, ScripIds.OrangeGatherer, 3990, 4000).Reason);
    }
}

public sealed class AlliedFishingQuestTests
{
    private static RepeatableQuest Quest(QuestWorkKind kind)
    {
        var npc = new QuestNpcLocation(1, "甲", 817, new System.Numerics.Vector3(1, 2, 3));
        return new RepeatableQuest(69342, "任务", kind, npc, npc, [16, 17, 18], [], [1, 2, 3], []);
    }

    [Fact]
    public void FishingQuests_RunOnlyWhenTheEngineFishes()
    {
        var fish = Quest(QuestWorkKind.Fish);
        Assert.False(AlliedSocietyRules.CanRun(fish));
        Assert.True(AlliedSocietyRules.CanRun(fish, engineFishes: true));
        Assert.Equal(new uint[] { 18 }, AlliedSocietyRules.JobsFor(fish, engineFishes: true));
        Assert.Empty(AlliedSocietyRules.JobsFor(fish with { AllowedJobs = [16, 17] }, engineFishes: true));
        Assert.Empty(AlliedSocietyRules.JobsFor(Quest(QuestWorkKind.Unsupported), engineFishes: true));
    }

    [Fact]
    public void FisherComesLast()
    {
        var quest = Quest(QuestWorkKind.Gather) with
        {
            GatherItemByJob = new Dictionary<uint, uint> { [16] = 1, [18] = 3 },
            GatherPointsByJob = new Dictionary<uint, IReadOnlyList<uint>> { [16] = [33000] },
        };
        Assert.Equal(new uint[] { 16, 18 }, AlliedSocietyRules.JobsFor(quest, engineFishes: true));
        Assert.Equal(new uint[] { 16 }, AlliedSocietyRules.JobsFor(quest));
    }
}
