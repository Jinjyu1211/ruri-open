using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Fishing;
using Xunit;

namespace Ruri.Tests;

public sealed class FishingPlannerTests
{
    private static readonly FishingActionSettings Defaults = new();

    [Fact]
    public void PlainFish_HooksOnlyItsTugFromItsBait()
    {
        var target = Fish(1, FishTug.Strong, FishHookset.Powerful, bait: 100);

        var plan = FishingPlanner.Build(target, _ => null, Defaults);

        Assert.Null(plan.Intuition);
        Assert.Equal(100u, plan.Normal.BaitId);
        var rules = Assert.Single(plan.Normal.Lines);
        Assert.Equal(100u, rules.Source);
        Assert.Equal(new HookRule(FishTug.Strong, FishHookset.Powerful, FishLureKind.None, 1), Assert.Single(rules.Rules));
        Assert.Empty(plan.Normal.MoochFish);
        Assert.False(plan.Normal.WantsPatience);
    }

    [Fact]
    public void MoochChain_HooksEachLinkFromThePreviousOneAndMoochesTheChain()
    {
        var small = Fish(2, FishTug.Weak, FishHookset.Precise, bait: 100);
        var middle = Fish(3, FishTug.Strong, FishHookset.Powerful, bait: 100) with { MoochChain = [2] };
        var target = Fish(4, FishTug.Legendary, FishHookset.Powerful, bait: 100) with { MoochChain = [2, 3] };
        var catalog = Catalog(small, middle, target);

        var plan = FishingPlanner.Build(target, catalog, Defaults);

        Assert.Equal(new uint[] { 2, 3 }, plan.Normal.MoochFish);
        Assert.Equal(FishTug.Weak, plan.Normal.RulesFor(100)![0].Tug);
        Assert.Equal(FishTug.Strong, plan.Normal.RulesFor(2)![0].Tug);
        Assert.Equal(FishTug.Legendary, plan.Normal.RulesFor(3)![0].Tug);
        Assert.True(plan.Normal.WantsPatience);
    }

    [Fact]
    public void Predators_AreFishedFirstAndTheTargetUnderIntuition()
    {
        var predator = Fish(5, FishTug.Weak, FishHookset.Precise, bait: 200);
        var target = Fish(6, FishTug.Legendary, FishHookset.Powerful, bait: 100) with { Predators = [(5, 3)] };

        var plan = FishingPlanner.Build(target, Catalog(predator, target), Defaults);

        Assert.NotNull(plan.Intuition);
        Assert.Equal(200u, plan.PhaseFor(hasIntuition: false).BaitId);
        Assert.Equal(100u, plan.PhaseFor(hasIntuition: true).BaitId);
        Assert.Equal(FishTug.Weak, plan.Normal.RulesFor(200)![0].Tug);
        Assert.Equal(FishTug.Legendary, plan.Intuition!.RulesFor(100)![0].Tug);
    }

    [Fact]
    public void SpearfishPredator_FallsBackToFishingTheTargetDirectly()
    {
        var predator = Fish(5, FishTug.Weak, FishHookset.Precise, bait: 0) with { IsSpearfish = true };
        var target = Fish(6, FishTug.Strong, FishHookset.Powerful, bait: 100) with { Predators = [(5, 1)] };

        var plan = FishingPlanner.Build(target, Catalog(predator, target), Defaults);

        Assert.Null(plan.Intuition);
        Assert.Equal(100u, plan.Normal.BaitId);
    }

    [Fact]
    public void CollectableTarget_TurnsCollectOnAndWantsPatience()
    {
        var target = Fish(7, FishTug.Strong, FishHookset.Powerful, bait: 100) with { IsCollectable = true };

        var plan = FishingPlanner.Build(target, _ => null, Defaults);

        Assert.True(plan.Collectable);
        Assert.True(plan.Normal.WantsPatience);
    }

    internal static FishProfile Fish(uint id, FishTug tug, FishHookset hookset, uint bait)
        => new(id, $"鱼{id}") { Tug = tug, Hookset = hookset, InitialBaitId = bait };

    internal static Func<uint, FishProfile?> Catalog(params FishProfile[] fish)
    {
        var map = new Dictionary<uint, FishProfile>();
        foreach (var f in fish)
            map[f.ItemId] = f;
        return id => map.TryGetValue(id, out var p) ? p : null;
    }
}

public sealed class FishingDeciderTests
{
    private static readonly FishingActionSettings Defaults = new();

    [Fact]
    public void Bite_WrongTugIsReleasedWithRest()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Legendary, FishHookset.Powerful, 100));
        var s = Snapshot(LineState.Bite, FishTug.Weak);

        Assert.Equal(FishingActions.Rest, FishingDecider.OnBite(s, plan, new FakeProbe(), 100));
    }

    [Fact]
    public void Bite_PlannedTugUsesPatienceHooksetWhenPatienceIsUp()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Weak, FishHookset.Precise, 100));
        var s = Snapshot(LineState.Bite, FishTug.Weak, FishingBuffs.Patience);

        Assert.Equal(FishingActions.PrecisionHookset, FishingDecider.OnBite(s, plan, new FakeProbe(), 100));
        Assert.Equal(FishingActions.Hook, FishingDecider.OnBite(Snapshot(LineState.Bite, FishTug.Weak), plan, new FakeProbe(), 100));
    }

    [Fact]
    public void Bite_HookFallsBackWhenPatienceHooksetIsNotReady()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100));
        var s = Snapshot(LineState.Bite, FishTug.Strong, FishingBuffs.Patience);
        var probe = new FakeProbe { NotReady = { FishingActions.PowerfulHookset } };

        Assert.Equal(FishingActions.Hook, FishingDecider.OnBite(s, plan, probe, 100));
    }

    [Fact]
    public void Bite_VersatileLureUsesThePlannedBaitRules()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Legendary, FishHookset.Powerful, 100));

        Assert.Equal(FishingActions.Rest, FishingDecider.OnBite(Snapshot(LineState.Bite, FishTug.Weak), plan, new FakeProbe(), FishingItems.VersatileLure));
        Assert.Equal(FishingActions.Hook, FishingDecider.OnBite(Snapshot(LineState.Bite, FishTug.Legendary), plan, new FakeProbe(), FishingItems.VersatileLure));
    }

    [Fact]
    public void Bite_GenericPlanHooksEverything()
    {
        var plan = FishingPlanner.BuildGeneric(1, "鱼", 100, Defaults);

        Assert.Equal(FishingActions.Hook, FishingDecider.OnBite(Snapshot(LineState.Bite, FishTug.Weak), plan, new FakeProbe(), 100));
    }

    [Fact]
    public void Ready_MoochesAPlannedCatchBeforeCasting()
    {
        var small = FishingPlannerTests.Fish(2, FishTug.Weak, FishHookset.Precise, 100);
        var target = FishingPlannerTests.Fish(3, FishTug.Strong, FishHookset.Powerful, 100) with { MoochChain = [2] };
        var plan = FishingPlanner.Build(target, FishingPlannerTests.Catalog(small, target), Defaults with { UsePatience = false });
        var s = Snapshot(LineState.Ready, bait: 100);

        var command = FishingDecider.OnReady(s, plan, new FakeProbe { Items = { [100] = 10 } }, lastCatch: 2);

        Assert.Equal(FishingCommand.Act(FishingActions.MoochII, "以小钓大II"), command);
    }

    [Fact]
    public void Ready_EquipsThePlannedBaitThenCasts()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100));
        var probe = new FakeProbe { Items = { [100] = 5, [200] = 5 } };

        var change = FishingDecider.OnReady(Snapshot(LineState.Off, bait: 200), plan, probe, 0);
        var cast = FishingDecider.OnReady(Snapshot(LineState.Off, bait: 100), plan, probe, 0);

        Assert.Equal(new FishingCommand(FishingCommandKind.ChangeBait, 100, "换饵"), change);
        Assert.Equal(FishingActions.Cast, cast.Id);
    }

    [Fact]
    public void Ready_FallsBackToVersatileLureThenFaultsWithoutAnyBait()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100));

        var lure = FishingDecider.OnReady(Snapshot(LineState.Off, bait: 200), plan, new FakeProbe { Items = { [FishingItems.VersatileLure] = 1 } }, 0);
        var none = FishingDecider.OnReady(Snapshot(LineState.Off, bait: 200), plan, new FakeProbe(), 0);

        Assert.Equal(FishingItems.VersatileLure, lure.Id);
        Assert.Equal(FishingCommandKind.Fault, none.Kind);
    }

    [Fact]
    public void Ready_UsesPatienceIIForMoochPlansWhenGpAllows()
    {
        var small = FishingPlannerTests.Fish(2, FishTug.Weak, FishHookset.Precise, 100);
        var target = FishingPlannerTests.Fish(3, FishTug.Strong, FishHookset.Powerful, 100) with { MoochChain = [2] };
        var plan = FishingPlanner.Build(target, FishingPlannerTests.Catalog(small, target), Defaults);
        var s = Snapshot(LineState.Ready, bait: 100, gp: 700);

        Assert.Equal(FishingActions.PatienceII, FishingDecider.OnReady(s, plan, new FakeProbe { Items = { [100] = 1 } }, 0).Id);
        Assert.Equal(FishingActions.Patience, FishingDecider.OnReady(s with { Gp = 300 }, plan, new FakeProbe { Items = { [100] = 1 } }, 0).Id);
    }

    [Fact]
    public void Ready_TogglesCollectorsGloveToMatchTheOrder()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100) with { IsCollectable = true }, Defaults with { UsePatience = false });

        Assert.Equal(FishingActions.Collect, FishingDecider.OnReady(Snapshot(LineState.Off, bait: 100), plan, new FakeProbe(), 0).Id);
        Assert.Equal(FishingActions.Cast, FishingDecider.OnReady(Snapshot(LineState.Off, FishTug.Unknown, FishingBuffs.CollectorsGlove, bait: 100), plan, new FakeProbe { Items = { [100] = 1 } }, 0).Id);
    }

    [Fact]
    public void Waiting_ThrowsTheRequiredLureUpToThreeStacks()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100) with { Lure = FishLureKind.Ambitious });

        Assert.Equal(FishingActions.AmbitiousLure, FishingDecider.OnWaiting(Snapshot(LineState.Waiting), plan, new FakeProbe(), 100));
        Assert.Equal(0u, FishingDecider.OnWaiting(Snapshot(LineState.Waiting) with { LureStacks = 3 }, plan, new FakeProbe(), 100));
    }

    [Fact]
    public void Bite_TripleThenDoubleHookOnlyForPlainTargets()
    {
        var plain = FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100);
        var both = Defaults with { UseDoubleHook = true, UseTripleHook = true };
        var bite = Snapshot(LineState.Bite, FishTug.Strong);

        Assert.Equal(FishingActions.TripleHook, FishingDecider.OnBite(bite, Plan(plain, both), new FakeProbe(), 100));
        Assert.Equal(FishingActions.DoubleHook, FishingDecider.OnBite(bite with { Gp = 500 }, Plan(plain, both), new FakeProbe(), 100));
        Assert.Equal(FishingActions.Hook, FishingDecider.OnBite(bite, Plan(plain with { IsCollectable = true }, both), new FakeProbe(), 100));
        Assert.Equal(FishingActions.Rest, FishingDecider.OnBite(Snapshot(LineState.Bite, FishTug.Weak), Plan(plain, both), new FakeProbe(), 100));
    }

    [Fact]
    public void Ready_SurfaceSlapsAnOffPlanCatchButNeverTheTarget()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100), Defaults with { UseSurfaceSlap = true, UsePatience = false });
        var probe = new FakeProbe { Items = { [100] = 5 } };
        var ready = Snapshot(LineState.Ready, bait: 100);

        Assert.Equal(FishingActions.SurfaceSlap, FishingDecider.OnReady(ready, plan, probe, lastCatch: 77).Id);
        Assert.Equal(FishingActions.Cast, FishingDecider.OnReady(ready, plan, probe, lastCatch: 1).Id);
        Assert.Equal(FishingActions.Cast, FishingDecider.OnReady(ready with { Buffs = FishingBuffs.SurfaceSlap }, plan, probe, lastCatch: 77).Id);
    }

    [Fact]
    public void Bite_TimerFilterRestsOutsideTheLearnedWindowOnly()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100), Defaults with { UseBiteTimers = true });
        var bites = new BiteTimeBook();
        var bite = Snapshot(LineState.Bite, FishTug.Strong);

        // Not enough samples yet: no filtering.
        Assert.Equal(FishingActions.Hook, FishingDecider.OnBite(bite, plan, new FakeProbe(), 100, bites, 40));

        for (var i = 0; i < BiteTimeBook.MinSamples; i++)
            bites.Record(100, 1, 10 + i);  // 10..17 s → window 9..18 s

        Assert.Equal(FishingActions.Hook, FishingDecider.OnBite(bite, plan, new FakeProbe(), 100, bites, 12));
        Assert.Equal(FishingActions.Rest, FishingDecider.OnBite(bite, plan, new FakeProbe(), 100, bites, 30));
        Assert.Equal(FishingActions.Hook, FishingDecider.OnBite(bite, Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100)), new FakeProbe(), 100, bites, 30));
    }

    [Fact]
    public void Bite_HookOverrideReplacesHooksButNeverRest()
    {
        const uint stellar = 41278;
        var settings = Defaults with { HookActionOverride = stellar, UseTripleHook = true };
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100), settings);

        Assert.Equal(stellar, FishingDecider.OnBite(Snapshot(LineState.Bite, FishTug.Strong, FishingBuffs.Patience), plan, new FakeProbe(), 100));
        Assert.Equal(FishingActions.Rest, FishingDecider.OnBite(Snapshot(LineState.Bite, FishTug.Weak), plan, new FakeProbe(), 100));
        Assert.Equal(FishingActions.TripleHook, FishingDecider.OnBite(Snapshot(LineState.Bite, FishTug.Strong), plan, new FakeProbe { NotReady = { stellar, FishingActions.StellarHookAlt } }, 100));
        Assert.Equal(stellar, FishingDecider.OnBite(Snapshot(LineState.Bite, FishTug.Weak), FishingPlanner.BuildGeneric(1, "鱼", 100, settings), new FakeProbe(), 100));
    }

    [Fact]
    public void Bite_StellarHookOverrideFallsBackToTheOtherVariant()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100), Defaults with { HookActionOverride = FishingActions.StellarHook });

        Assert.Equal(FishingActions.StellarHookAlt, FishingDecider.OnBite(Snapshot(LineState.Bite, FishTug.Strong), plan, new FakeProbe { NotReady = { FishingActions.StellarHook } }, 100));
    }

    [Fact]
    public void Bite_ExplicitStellarHookAltIsTriedFirst()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100), Defaults with { HookActionOverride = FishingActions.StellarHookAlt });

        Assert.Equal(FishingActions.StellarHookAlt, FishingDecider.OnBite(Snapshot(LineState.Bite, FishTug.Strong), plan, new FakeProbe(), 100));
        Assert.Equal(FishingActions.StellarHook, FishingDecider.OnBite(Snapshot(LineState.Bite, FishTug.Strong), plan, new FakeProbe { NotReady = { FishingActions.StellarHookAlt } }, 100));
    }

    [Fact]
    public void BiteTimeBook_RoundTripsThroughDisk()
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ruri-bites-{Guid.NewGuid():N}.json");
        try
        {
            var book = new BiteTimeBook();
            for (var i = 0; i < BiteTimeBook.MinSamples; i++)
                book.Record(100, 1, 5 + i);
            book.Save(path);

            var loaded = new BiteTimeBook();
            loaded.Load(path);

            Assert.True(loaded.TryGetWindow(100, 1, out var min, out var max));
            Assert.Equal(4, min, 3);
            Assert.Equal(13, max, 3);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void Ready_OnTheBoatCastsWithTheCurrentBaitWhenTheLandBaitIsMissing()
    {
        var plan = Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100), Defaults with { UsePatience = false });
        var s = Snapshot(LineState.Ready, bait: 29715);
        s.InOceanFishing = true;

        var command = FishingDecider.OnReady(s, plan, new FakeProbe { Items = { [29715] = 10 } }, 0);

        Assert.Equal(FishingActions.Cast, command.Id);
    }

    [Fact]
    public void Gig_OnlyTheMatchingShadowInsideTheZone()
    {
        var target = new SpearfishTarget(3, 250);
        var lane = new SpearfishLane { Available = true, Size = 3, Speed = 250, X = 180, Width = 40 }; // head at 196
        const float width = 400; // centre 200

        Assert.True(SpearfishDecider.ShouldGig(lane, target, width, 25));
        Assert.False(SpearfishDecider.ShouldGig(lane with { X = 100 }, target, width, 25));
        Assert.False(SpearfishDecider.ShouldGig(lane with { Speed = 300 }, target, width, 25));
        Assert.True(SpearfishDecider.ShouldGig(lane with { Speed = 300 }, new SpearfishTarget(0, 0), width, 25));
        Assert.False(SpearfishDecider.ShouldGig(lane with { Available = false }, target, width, 25));
    }

    internal static FishingPlan Plan(FishProfile fish, FishingActionSettings? settings = null)
        => FishingPlanner.Build(fish, _ => null, settings ?? Defaults);

    internal static FishingSnapshot Snapshot(
        LineState state,
        FishTug tug = FishTug.Unknown,
        FishingBuffs buffs = FishingBuffs.None,
        uint bait = 100,
        int gp = 1000)
        => new()
        {
            State = state,
            Tug = tug,
            Buffs = buffs,
            CurrentBait = bait,
            Gp = gp,
            MaxGp = 1000,
            Level = 100,
        };
}

public sealed class FishingAutomatonTests
{
    [Fact]
    public void CastsHooksAfterTheDelayAndMoochesTheCatch()
    {
        var small = FishingPlannerTests.Fish(2, FishTug.Weak, FishHookset.Precise, 100);
        var target = FishingPlannerTests.Fish(3, FishTug.Strong, FishHookset.Powerful, 100) with { MoochChain = [2] };
        var plan = FishingPlanner.Build(target, FishingPlannerTests.Catalog(small, target), new FishingActionSettings { UsePatience = false, UseThaliaksFavor = false });
        var game = new FakeGame { Items = { [100] = 10 } };
        var automaton = new FishingAutomaton(game, new Random(1));
        automaton.Start(plan, 0);

        automaton.Tick(0);
        Assert.Equal(FishingActions.Cast, game.LastAction);

        game.State = LineState.Waiting;
        automaton.Tick(1000);
        game.State = LineState.Bite;
        game.Tug = FishTug.Weak;
        automaton.Tick(2000);
        Assert.Equal(FishingActions.Cast, game.LastAction); // delay not elapsed yet
        automaton.Tick(3000);
        Assert.Equal(FishingActions.Hook, game.LastAction);

        game.State = LineState.Busy;
        automaton.Tick(4000);
        automaton.OnCatch(2, 1);
        game.State = LineState.Ready;
        automaton.Tick(5000);
        Assert.Equal(FishingActions.MoochII, game.LastAction);
    }

    [Fact]
    public void RefusedCast_IsReportedAsWaitingAndFailsAfterTwentySeconds()
    {
        var plan = FishingDeciderTests.Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100));
        var game = new FakeGame { Items = { [100] = 10 }, NotReady = { FishingActions.Cast } };
        var automaton = new FishingAutomaton(game);
        automaton.Start(plan, 0);

        automaton.Tick(0);
        Assert.True(automaton.IsWaitingForCast);

        game.NotReady.Clear();
        automaton.Tick(1000);
        Assert.False(automaton.IsWaitingForCast);
        Assert.Equal(FishingActions.Cast, game.LastAction);
    }

    [Theory]
    [InlineData(57, true)]     // SystemMessage
    [InlineData(2105, true)]   // system line with source bits
    [InlineData(67, true)]     // GatheringSystemMessage
    [InlineData(10, false)]    // Say
    [InlineData(13, false)]    // TellIncoming
    public void SystemLineFilter_LetsSpotAlertChannelsThrough(int kind, bool expected)
        => Assert.Equal(expected, FishingAutomaton.IsSystemLine(kind));

    [Fact]
    public void SpotAlertMessage_EndsTheRunWithTheGameText()
    {
        var plan = FishingDeciderTests.Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100));
        var game = new FakeGame { Items = { [100] = 10 }, NotReady = { FishingActions.Cast } };
        var automaton = new FishingAutomaton(game);
        automaton.Start(plan, 0);

        automaton.OnSystemMessage("附近的鱼已经有所警惕了。最好换个位置试试。", 0);
        automaton.Tick(0);
        game.State = LineState.Off;
        automaton.Tick(100);

        Assert.False(automaton.IsRunning);
        Assert.Contains("警惕", automaton.Fault);
    }

    [Fact]
    public void OceanFishing_WaitsBetweenZonesAndEndsWhenTheVoyageEnds()
    {
        var plan = FishingDeciderTests.Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100));
        var game = new FakeGame { Items = { [100] = 10 }, InOcean = true, NotReady = { FishingActions.Cast } };
        var automaton = new FishingAutomaton(game);
        automaton.Start(plan, 0);

        for (var t = 0; t <= 120_000; t += 500)
            automaton.Tick(t);
        Assert.True(automaton.IsRunning);
        Assert.Null(automaton.Fault);

        game.InOcean = false;
        automaton.Tick(121_000);
        automaton.Tick(130_000);

        Assert.False(automaton.IsRunning);
        Assert.Equal("海钓已结束。", automaton.Fault);
    }

    [Fact]
    public void LearnsTheWaitFromCastToBite()
    {
        var plan = FishingDeciderTests.Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100), new FishingActionSettings { UseThaliaksFavor = false });
        var game = new FakeGame { Items = { [100] = 10 } };
        var bites = new BiteTimeBook();
        var automaton = new FishingAutomaton(game, new Random(1), bites);
        automaton.Start(plan, 0);

        automaton.Tick(0);                 // cast at 0 s
        Assert.Equal(FishingActions.Cast, game.LastAction);
        game.State = LineState.Waiting;
        automaton.Tick(1000);
        game.State = LineState.Bite;
        game.Tug = FishTug.Strong;
        automaton.Tick(12_000);            // bite after 12 s
        automaton.Tick(13_000);
        game.State = LineState.Busy;
        automaton.Tick(14_000);
        automaton.OnCatch(1, 1);

        Assert.Equal(1, bites.SampleCount(100, 1));
    }

    [Fact]
    public void FishEscapeLineIsNotASpotAlert()
    {
        Assert.False(FishingAutomaton.IsBlockingMessage("产生了警惕逃走了。"));
        Assert.True(FishingAutomaton.IsBlockingMessage("这里的鱼现在警惕性很高，看来还是换个地点比较好。"));
    }

    [Fact]
    public void StopReelsInAndQuits()
    {
        var plan = FishingDeciderTests.Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100));
        var game = new FakeGame { Items = { [100] = 10 }, State = LineState.Waiting };
        var automaton = new FishingAutomaton(game);
        automaton.Start(plan, 0);

        automaton.RequestStop(0);
        automaton.Tick(0);
        Assert.Equal(FishingActions.Rest, game.LastAction);
        game.State = LineState.Ready;
        automaton.Tick(1000);
        Assert.Equal(FishingActions.Quit, game.LastAction);
        game.State = LineState.Off;
        automaton.Tick(2000);

        Assert.False(automaton.IsRunning);
        Assert.Null(automaton.Fault);
    }

    [Fact]
    public void RefusedBaitChangeFailsInsteadOfLooping()
    {
        var plan = FishingDeciderTests.Plan(FishingPlannerTests.Fish(1, FishTug.Strong, FishHookset.Powerful, 100));
        var game = new FakeGame { Items = { [100] = 10 }, Bait = 200, RefuseBaitChange = true };
        var automaton = new FishingAutomaton(game);
        automaton.Start(plan, 0);

        for (var t = 0; t < 60_000 && automaton.Fault == null; t += 100)
            automaton.Tick(t);

        Assert.Contains("换饵", automaton.Fault);
    }
}

public sealed class BuiltInFishingServiceTests
{
    [Fact]
    public async Task RunEndsCompletedWhenStoppedAndIndeterminateOnFault()
    {
        var fisher = new FakeFisher();
        using var service = new BuiltInFishingService(new FakeFramework(), new NullLogger(), fisher, null, () => new FishingActionSettings());

        var run = service.ExecuteFishingAsync(1, 3, new FishingExecutionOptions(InitialBaitId: 100, HookActionOverride: 41278));
        await fisher.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(41278u, fisher.LastPlan!.Settings.HookActionOverride);
        Assert.True(fisher.LastPlan!.Normal.HookAnything);
        Assert.Equal(100u, fisher.LastPlan.Normal.BaitId);
        var stop = await service.StopAsync();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ExternalRunDisposition.Cancelled, stop.Disposition);
        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);

        fisher.FaultOnStart = "无法抛竿：附近的鱼已经有所警惕了。最好换个位置试试。";
        var faulted = await service.ExecuteFishingAsync(1, 3, new FishingExecutionOptions()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ExternalRunDisposition.Indeterminate, faulted.Disposition);
        Assert.Contains("警惕", faulted.Detail);
    }

    [Fact]
    public async Task PrepareToFish_DismountsFacesTheWaterAndChecksCast()
    {
        var fisher = new FakeFisher { IsMounted = true };
        using var service = new BuiltInFishingService(new FakeFramework(), new NullLogger(), fisher, null, () => new FishingActionSettings())
        {
            FaceDelay = TimeSpan.Zero,
        };

        var ready = await service.PrepareToFishAsync(1, 2.5f);

        Assert.Null(ready);
        Assert.Equal(1, fisher.DismountCalls);
        Assert.Equal(2.5f, fisher.FacedRotation);
    }

    [Fact]
    public async Task PrepareToFish_ReportsWhenCastStaysUnavailable()
    {
        var fisher = new FakeFisher { CanCast = false };
        using var service = new BuiltInFishingService(new FakeFramework(), new NullLogger(), fisher, null, () => new FishingActionSettings())
        {
            FaceDelay = TimeSpan.Zero,
        };

        var ready = await service.PrepareToFishAsync(1, null);

        Assert.Contains("抛不了竿", ready);
    }

    [Fact]
    public async Task PrepareToFish_SpearfishNeedsNoCast()
    {
        var fisher = new FakeFisher { CanCast = false };
        var profiles = new FakeProfiles(new FishProfile(9, "刺鱼") { IsSpearfish = true });
        using var service = new BuiltInFishingService(new FakeFramework(), new NullLogger(), fisher, profiles, () => new FishingActionSettings());

        Assert.Null(await service.PrepareToFishAsync(9, null));
    }

    [Fact]
    public async Task RememberStandPoint_PassesPositionAndFacing()
    {
        var fisher = new FakeFisher { PlayerPosition = new System.Numerics.Vector3(2.6f, 49f, 541.9f), PlayerRotation = 2.5f };
        (uint Spot, System.Numerics.Vector3 Position, float Rotation)? learned = null;
        using var service = new BuiltInFishingService(new FakeFramework(), new NullLogger(), fisher, null, () => new FishingActionSettings(),
            learnStandPoint: (spot, position, rotation) => learned = (spot, position, rotation));

        await service.RememberStandPointAsync(325);

        Assert.Equal((325u, new System.Numerics.Vector3(2.6f, 49f, 541.9f), 2.5f), learned);
    }

    [Fact]
    public async Task MoveTo_LongTripMountsAndFliesWhereFlightIsUnlocked()
    {
        var fisher = new FakeFisher { PlayerPosition = new System.Numerics.Vector3(-229, 31, 127), CanFlyHere = true };
        var navigator = new CountingNavigator();
        using var service = new BuiltInFishingService(new FakeFramework(), new NullLogger(), fisher, null, () => new FishingActionSettings(), navigator,
            movement: () => new Ruri.Core.Models.GatheringSettings { MountId = 71 });

        Assert.True(await service.MoveToAsync(new System.Numerics.Vector3(2.6f, 49, 541.9f)));

        Assert.Equal(1, fisher.MountCalls);
        Assert.True(navigator.LastFly);
    }

    [Fact]
    public async Task MoveTo_RidesOnTheGroundWithoutFlightAndWalksShortHops()
    {
        var fisher = new FakeFisher { PlayerPosition = new System.Numerics.Vector3(-229, 31, 127), CanFlyHere = false };
        var navigator = new CountingNavigator();
        using var service = new BuiltInFishingService(new FakeFramework(), new NullLogger(), fisher, null, () => new FishingActionSettings(), navigator);

        Assert.True(await service.MoveToAsync(new System.Numerics.Vector3(2.6f, 49, 541.9f)));
        Assert.Equal(1, fisher.MountCalls);
        Assert.False(navigator.LastFly);

        fisher.IsMounted = false;
        fisher.PlayerPosition = new System.Numerics.Vector3(0, 49, 540);
        Assert.True(await service.MoveToAsync(new System.Numerics.Vector3(2.6f, 49, 541.9f)));
        Assert.Equal(1, fisher.MountCalls); // a few yalms: no mount
        Assert.False(navigator.LastFly);
    }

    [Fact]
    public async Task SpearfishWithoutNavigationIsRejected()
    {
        var fisher = new FakeFisher();
        var profiles = new FakeProfiles(new FishProfile(9, "刺鱼") { IsSpearfish = true });
        using var service = new BuiltInFishingService(new FakeFramework(), new NullLogger(), fisher, profiles, () => new FishingActionSettings());

        var result = await service.ExecuteFishingAsync(9, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Null(fisher.LastPlan);
    }

    [Fact]
    public async Task Spearfish_VisitsEachNodeWithTheShadowTargetThenReportsNoMoreNodes()
    {
        var fisher = new FakeFisher { Nodes = 2, PlayerPosition = default(System.Numerics.Vector3), IsDiving = true };
        var profiles = new FakeProfiles(new FishProfile(9, "刺鱼") { IsSpearfish = true, SpearfishSize = 3, SpearfishSpeed = 250 });
        var navigator = new CountingNavigator();
        navigator.OnTravel = p =>
        {
            fisher.PlayerPosition = p;
            return true;
        };
        using var service = new BuiltInFishingService(new FakeFramework(), new NullLogger(), fisher, profiles, () => new FishingActionSettings(), navigator)
        {
            SpearSettleDelay = TimeSpan.Zero,
        };

        var run = service.ExecuteFishingAsync(9, 1, new FishingExecutionOptions());
        await WaitUntilAsync(() => fisher.Gigs == 2);
        var stop = await service.StopAsync();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new SpearfishTarget(3, 250), fisher.LastTarget);
        // Both points are at one place: one trip (3D, because the player is under water), ending
        // short of the point.
        Assert.Equal(1, navigator.Trips);
        Assert.Equal(2f, System.Numerics.Vector3.Distance(fisher.PlayerPosition!.Value, fisher.NodePosition), 2);
        Assert.True(navigator.LastFly);
        Assert.Equal(ExternalRunDisposition.Cancelled, stop.Disposition);
        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
    }

    [Fact]
    public async Task Spearfish_PointBelowThePlayerThatIsNeverReached_IsRetriedAndNamed()
    {
        // 2026-11-23 梭鲈: a point was up 58 y below, the trip "arrived" (horizontal check), and the
        // run ended with "no shadows within 80 y".
        var fisher = new FakeFisher
        {
            Nodes = 1,
            NodePosition = new(547, -76, -594),
            PlayerPosition = new(560, -18, -599),
            CanFlyHere = true,
        };
        var profiles = new FakeProfiles(new FishProfile(9, "刺鱼") { IsSpearfish = true });
        var navigator = new CountingNavigator();
        using var service = new BuiltInFishingService(new FakeFramework(), new NullLogger(), fisher, profiles, () => new FishingActionSettings(), navigator);

        var result = await service.ExecuteFishingAsync(9, 1, new FishingExecutionOptions()).WaitAsync(TimeSpan.FromSeconds(40));

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Contains("高度差 58 米", result.Detail);
        Assert.Equal(SpearStopOutcome.NotOpened, SpearfishReport.Classify(result.Detail));
        Assert.Equal(SpearNodeBook.MaxTries, navigator.Trips);
        Assert.True(navigator.LastFly);
        Assert.True(fisher.MountCalls >= 1);
        Assert.Equal(0, fisher.Interacts);
    }

    private static (BuiltInFishingService Service, FakeFisher Fisher) SpearAtPoint(Action<FakeFisher> setup)
    {
        var fisher = new FakeFisher { Nodes = 1, PlayerPosition = new(10, 0, 2), IsDiving = true };
        setup(fisher);
        var navigator = new CountingNavigator
        {
            OnTravel = p =>
            {
                fisher.PlayerPosition = p;
                return true;
            },
        };
        var profiles = new FakeProfiles(new FishProfile(9, "刺鱼") { IsSpearfish = true });
        return (new BuiltInFishingService(new FakeFramework(), new NullLogger(), fisher, profiles, () => new FishingActionSettings(), navigator)
        {
            SpearSettleDelay = TimeSpan.Zero,
            NoNodeTimeout = TimeSpan.FromMilliseconds(100),
            NextNodeTimeout = TimeSpan.FromMilliseconds(100),
            WindowOpenTimeout = TimeSpan.FromMilliseconds(300),
            GearSettleTimeout = TimeSpan.Zero,
        }, fisher);
    }

    [Fact]
    public async Task Spearfish_SilentPoint_GoesThroughEveryWayOnceThenNamesTheState()
    {
        // 2026-11-23 19:58: at the point, targetable, InteractWithObject sent six times, no window.
        var (service, fisher) = SpearAtPoint(f => f.OpensWith = null);
        using var owned = service;

        var result = await service.ExecuteFishingAsync(9, 1, new FishingExecutionOptions()).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(SpearOpening.Tries.Select(t => t.How), fisher.Interactions);
        Assert.Equal(SpearStopOutcome.Refused, SpearfishReport.Classify(result.Detail));
        Assert.Contains("副手 17726", result.Detail);
        Assert.Contains("游戏提示 无", result.Detail);
        Assert.False(fisher.Watching);
    }

    [Fact]
    public async Task Spearfish_SecondWayOpensThePoint_IsSpeared()
    {
        var (service, fisher) = SpearAtPoint(f => f.OpensWith = SpearInteraction.InteractWithoutLineOfSight);
        using var owned = service;

        var run = service.ExecuteFishingAsync(9, 1, new FishingExecutionOptions());
        await WaitUntilAsync(() => fisher.Gigs == 1);
        await service.StopAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, fisher.Interacts);
    }

    [Fact]
    public async Task Spearfish_FollowsTheSpotsPointsAcrossTheLoadedArea_AndLeavesOthersAlone()
    {
        // 2026-11-23 20:08: the next point was up and loaded 137 y away while the run waited 27 s.
        var (service, fisher) = SpearAtPoint(f => f.NodeList =
        [
            new SpearNode(1, 34955, new(449.3f, -81.5f, -501.3f), true),
            new SpearNode(2, 34953, new(546.9f, -76.3f, -594.2f), true),
            new SpearNode(3, 99999, new(455f, -81f, -501f), true), // another spot's point, nearer
        ]);
        using var owned = service;
        fisher.PlayerPosition = new(449.3f, -81.5f, -501.3f);
        service.SetSpearPositions([new(449.3f, -81.5f, -501.3f), new(546.9f, -76.3f, -594.2f)]);

        var result = await service.ExecuteFishingAsync(9, 1, new FishingExecutionOptions()).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(2, fisher.Gigs);
        Assert.Equal(SpearStopOutcome.Spent, SpearfishReport.Classify(result.Detail));
        Assert.Equal(
            new System.Numerics.Vector3[] { new(449.3f, -81.5f, -501.3f), new(546.9f, -76.3f, -594.2f) },
            service.TakeSpearedPositions());
        Assert.Empty(service.TakeSpearedPositions());
    }

    [Fact]
    public async Task Spearfish_GameNamesTheReason_StopsAtOnce()
    {
        var (service, fisher) = SpearAtPoint(f =>
        {
            f.OpensWith = null;
            f.MessagesOnInteract.Add(new SpearMessage(3574, "没有捕鱼用副工具，无法捕鱼。"));
        });
        using var owned = service;

        var result = await service.ExecuteFishingAsync(9, 1, new FishingExecutionOptions()).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(1, fisher.Interacts);
        Assert.Contains("没有装备捕鱼用副工具", result.Detail);
        Assert.Null(SpearfishReport.Classify(result.Detail)); // no search of other positions
    }

    [Theory]
    [InlineData(0u, true, "副手是空的")]
    [InlineData(17726u, false, "刺鱼的方法")]
    [InlineData(17726u, true, null)]
    [InlineData(null, null, null)] // unreadable is not a reason to refuse
    public async Task Spearfish_BlockerIsFoundBeforeTravel(uint? offHand, bool? unlocked, string? expected)
    {
        var (service, _) = SpearAtPoint(f =>
        {
            f.OffHand = offHand;
            f.Unlocked = unlocked;
        });
        using var owned = service;

        var blocker = await service.FindBlockerAsync(9);

        if (expected is null)
            Assert.Null(blocker);
        else
            Assert.Contains(expected, blocker);
        Assert.Null(await service.FindBlockerAsync(12345)); // not a spearfish
    }

    [Fact]
    public async Task Spearfish_NoPointUp_SaysSo()
    {
        var fisher = new FakeFisher { PlayerPosition = default(System.Numerics.Vector3) };
        var profiles = new FakeProfiles(new FishProfile(9, "刺鱼") { IsSpearfish = true });
        using var service = new BuiltInFishingService(new FakeFramework(), new NullLogger(), fisher, profiles, () => new FishingActionSettings(), new CountingNavigator())
        {
            NoNodeTimeout = TimeSpan.FromMilliseconds(100),
        };

        var result = await service.ExecuteFishingAsync(9, 1, new FishingExecutionOptions()).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SpearStopOutcome.NoneFound, SpearfishReport.Classify(result.Detail));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached");
            await Task.Delay(20);
        }
    }

    private sealed class CountingNavigator : INavigator
    {
        public int Trips { get; private set; }
        public bool? LastFly { get; private set; }
        public Func<System.Numerics.Vector3, bool>? OnTravel { get; set; }
        public bool IsNavigating => false;

        public Task<bool> TravelTo(System.Numerics.Vector3 position, bool skipLanding = false, System.Threading.CancellationToken cancellationToken = default)
        {
            Trips++;
            LastFly = skipLanding;
            return Task.FromResult(OnTravel?.Invoke(position) ?? true);
        }

        public Task<bool> TravelToArea(string areaName, System.Numerics.Vector3 position, bool skipLanding = false, System.Threading.CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public void Stop()
        {
        }
    }

    [Fact]
    public async Task UnsupportedClientIsUnavailable()
    {
        using var service = new BuiltInFishingService(
            new FakeFramework(), new NullLogger(), new FakeFisher { UnavailableReason = "签名不匹配" }, null, () => new FishingActionSettings());

        var status = await service.ProbeAsync();

        Assert.False(status.IsAvailable);
        Assert.Equal("签名不匹配", status.Detail);
    }

    private sealed class FakeFisher : IBuiltInFisher
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public FishingPlan? LastPlan { get; private set; }
        public string? FaultOnStart { get; set; }
        public string? UnavailableReason { get; set; }
        public bool IsRunning { get; private set; }
        public string Status => IsRunning ? "钓鱼" : "空闲";
        public string? Fault { get; private set; }
        public int TargetCatches => 0;

        public bool TryStart(FishingPlan plan, out string detail)
        {
            LastPlan = plan;
            Fault = FaultOnStart;
            IsRunning = FaultOnStart == null;
            detail = "ok";
            Started.TrySetResult();
            return true;
        }

        public void RequestStop()
        {
            IsRunning = false;
            IsGigging = false;
        }

        public bool IsSpearfishingWindowOpen => IsGigging || _windowOpen;
        public bool IsGigging { get; set; }
        public int Nodes { get; set; }
        public int Gigs { get; private set; }
        public SpearfishTarget? LastTarget { get; private set; }

        public List<SpearNode>? NodeList { get; set; }

        public IReadOnlyList<SpearNode> ReadSpearfishNodes()
            => NodeList?.ToArray() ?? Enumerable.Range(1, Nodes)
                .Select(i => new SpearNode((ulong)i, 34950u + (uint)i, NodePosition, true))
                .ToArray();

        public System.Numerics.Vector3 NodePosition { get; set; } = new(10, 0, 0);
        public int Interacts { get; private set; }

        public List<SpearInteraction> Interactions { get; } = [];
        public SpearInteraction? OpensWith { get; set; } = SpearInteraction.TargetAndOpen;
        public List<SpearMessage> MessagesOnInteract { get; } = [];
        private readonly List<SpearMessage> _messages = [];
        private bool _windowOpen;
        public bool Watching { get; private set; }

        public string? InteractWithNode(ulong objectId, float maxDistance, SpearInteraction how)
        {
            Interacts++;
            Interactions.Add(how);
            var at = NodeList?.Find(n => n.Id == objectId).Position ?? NodePosition;
            if (PlayerPosition is not { } p || System.Numerics.Vector3.Distance(p, at) > maxDistance)
                return "离鱼影点太远";
            _windowOpen = how == OpensWith;
            _messages.AddRange(MessagesOnInteract);
            return null;
        }

        public uint? OffHand { get; set; } = FishingItems.SpearGig;
        public bool? Unlocked { get; set; } = true;

        public SpearState ReadSpearState() => new()
        {
            Position = PlayerPosition,
            ClassJobId = 18,
            Level = 100,
            OffHandItemId = OffHand,
            SpearfishingUnlocked = Unlocked,
            Diving = IsDiving,
            Conditions = "Diving",
            VisibleAddons = _windowOpen ? ["_ActionBar", "SpearFishing"] : ["_ActionBar"],
        };

        public void WatchSpearMessages(bool on) => Watching = on;

        public IReadOnlyList<SpearMessage> TakeSpearMessages()
        {
            var taken = _messages.ToArray();
            _messages.Clear();
            return taken;
        }

        public bool IsDiving { get; set; }

        public bool IsInOceanFishing { get; set; }
        public System.Numerics.Vector3? PlayerPosition { get; set; }
        public System.Numerics.Vector3? MeshPoint { get; set; }

        public System.Numerics.Vector3? NearestMeshPoint(System.Numerics.Vector3 position, float horizontal, float vertical) => MeshPoint;

        public float? PlayerRotation { get; set; }
        public bool IsMounted { get; set; }
        public int DismountCalls { get; private set; }
        public float? FacedRotation { get; private set; }
        public bool CanCast { get; set; } = true;

        public void Dismount()
        {
            DismountCalls++;
            IsMounted = false;
        }

        public void Face(float rotation) => FacedRotation = rotation;

        public bool IsMountAnimating => false;
        public bool CanFlyHere { get; set; }
        public int MountCalls { get; private set; }
        public bool MountRefused { get; set; }

        public bool Mount(uint mountId)
        {
            MountCalls++;
            if (MountRefused)
                return false;
            IsMounted = true;
            return true;
        }

        public void StartGig(SpearfishTarget target, FishingActionSettings settings)
        {
            LastTarget = target;
            Gigs++;
            // The node is spent immediately in the fake.
            IsGigging = false;
            _windowOpen = false;
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeProfiles(params FishProfile[] fish) : IFishProfileSource
    {
        public bool TryGet(uint itemId, out FishProfile? profile, out string detail)
        {
            profile = Array.Find(fish, f => f.ItemId == itemId);
            detail = profile?.Name ?? "无";
            return profile != null;
        }
    }

    private sealed class NullLogger : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception ex, string message) { }
    }
}

internal class FakeProbe : IFishingActionProbe
{
    public HashSet<uint> NotReady { get; } = [];
    public Dictionary<uint, int> Items { get; } = [];

    public bool IsActionReady(uint actionId) => !NotReady.Contains(actionId);

    public bool IsItemReady(uint itemId) => true;

    public int ItemCount(uint itemId) => Items.TryGetValue(itemId, out var count) ? count : 0;
}

internal sealed class FakeGame : FakeProbe, IFishingGame
{
    public LineState State { get; set; } = LineState.Off;
    public FishTug Tug { get; set; }
    public uint Bait { get; set; } = 100;
    public bool RefuseBaitChange { get; set; }
    public bool InOcean { get; set; }
    public uint LastAction { get; private set; }
    public System.Collections.Generic.List<uint> Actions { get; } = [];
    public FishingBuffs Buffs { get; set; }
    public System.Collections.Generic.HashSet<uint> RefuseActions { get; } = [];
    public int Gp { get; set; } = 1000;
    public uint Weather { get; set; }

    public bool TryRead(out FishingSnapshot snapshot)
    {
        snapshot = new FishingSnapshot
        {
            State = State,
            Tug = Tug,
            Gp = Gp,
            MaxGp = 1000,
            Level = 100,
            CurrentBait = Bait,
            InOceanFishing = InOcean,
            Buffs = Buffs,
            Weather = Weather,
        };
        return true;
    }

    public bool UseAction(uint actionId)
    {
        if (RefuseActions.Contains(actionId))
            return false;
        LastAction = actionId;
        Actions.Add(actionId);
        return true;
    }

    public bool UseItem(uint itemId) => true;

    public bool ChangeBait(uint baitId)
    {
        if (RefuseBaitChange)
            return true; // accepted by the client but the bait never changes
        Bait = baitId;
        return true;
    }
}
