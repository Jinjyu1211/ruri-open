using System;
using System.Linq;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Gathering.Runtime;
using Xunit;

namespace Ruri.Tests;

public sealed class TimedGatherPlannerTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    private static TimeSpan Min(double minutes) => TimeSpan.FromMinutes(minutes);

    private static TimedGatherCandidate Untimed(uint id, bool here = false, bool job = false)
        => new(id, 10, TimeSpan.Zero, null) { InCurrentZone = here, CurrentJob = job };

    private static TimedGatherCandidate Opens(uint id, double inMinutes)
        => new(id, 10, Min(inMinutes), Now + Min(inMinutes + 8));

    private static TimedGatherCandidate Open(uint id, double closesInMinutes, bool here = false)
        => new(id, 10, TimeSpan.Zero, Now + Min(closesInMinutes)) { InCurrentZone = here };

    private static TimedGatherCandidate Whole(uint id, double estimateMinutes)
        => new(id, 10, TimeSpan.Zero, null) { CanInterrupt = false, Estimate = Min(estimateMinutes) };

    [Fact]
    public void NoTimedNode_LeavesTheOrderAlone()
    {
        Assert.Null(TimedGatherPlanner.Choose([], Now));
        Assert.Null(TimedGatherPlanner.Choose([Untimed(1), Untimed(2, here: true), Whole(3, 5)], Now));
    }

    [Fact]
    public void OpenNodeThatClosesSoonestComesFirst()
    {
        var choice = TimedGatherPlanner.Choose([Untimed(1, here: true), Open(2, 6), Open(3, 3), Opens(4, 1)], Now)!;

        Assert.Equal((2, TimedGatherChoiceKind.Open), (choice.Index, choice.Kind));
        Assert.Null(choice.YieldAt);
    }

    [Fact]
    public void UntimedWorkFillsTheWaitAndEndsBeforeTheWindow()
    {
        var choice = TimedGatherPlanner.Choose([Opens(1, 20), Untimed(2)], Now)!;

        Assert.Equal((1, TimedGatherChoiceKind.Fill, 0), (choice.Index, choice.Kind, choice.WaitingIndex));
        Assert.Equal(Now + Min(20) - TimeSpan.FromSeconds(90), choice.YieldAt);
        Assert.Equal(Now + Min(20), choice.WaitingOpensAt);
    }

    [Fact]
    public void TheSoonestWindowSetsTheLimit()
    {
        var choice = TimedGatherPlanner.Choose([Opens(1, 30), Untimed(2), Opens(3, 10)], Now)!;

        Assert.Equal((1, 2), (choice.Index, choice.WaitingIndex));
        Assert.Equal(Now + Min(8.5), choice.YieldAt);
    }

    [Fact]
    public void FillPrefersTheCurrentZoneThenTheCurrentJobThenPlanOrder()
    {
        Assert.Equal(2, TimedGatherPlanner.Choose([Opens(1, 20), Untimed(2, job: true), Untimed(3, here: true)], Now)!.Index);
        Assert.Equal(2, TimedGatherPlanner.Choose([Opens(1, 20), Untimed(2), Untimed(3, job: true)], Now)!.Index);
        Assert.Equal(1, TimedGatherPlanner.Choose([Opens(1, 20), Untimed(2), Untimed(3)], Now)!.Index);
    }

    [Theory]
    [InlineData(2.4, true, TimedGatherChoiceKind.Wait)]
    [InlineData(2.6, true, TimedGatherChoiceKind.Fill)]
    [InlineData(3.4, false, TimedGatherChoiceKind.Wait)]
    [InlineData(3.6, false, TimedGatherChoiceKind.Fill)]
    public void ShortGapsAreWaitedOut(double gapMinutes, bool sameZone, TimedGatherChoiceKind expected)
        => Assert.Equal(expected, TimedGatherPlanner.Choose([Opens(1, gapMinutes), Untimed(2, here: sameZone)], Now)!.Kind);

    [Fact]
    public void WaitsForTheSoonestWindowWhenNothingElseCanBeGathered()
    {
        var choice = TimedGatherPlanner.Choose([Opens(1, 30), Opens(2, 12)], Now)!;

        Assert.Equal((1, TimedGatherChoiceKind.Wait), (choice.Index, choice.Kind));
        Assert.Null(choice.YieldAt);
    }

    [Fact]
    public void WorkThatCannotBeInterruptedMustFitWhole()
    {
        // 10 minutes of fishing + 60 s travel + 90 s margin = 12.5 minutes.
        Assert.Equal(0, TimedGatherPlanner.Choose([Opens(1, 12), Whole(2, 10)], Now)!.Index);
        var choice = TimedGatherPlanner.Choose([Opens(1, 13), Whole(2, 10)], Now)!;
        Assert.Equal((1, TimedGatherChoiceKind.Fill), (choice.Index, choice.Kind));
        Assert.Null(choice.YieldAt);
        // Work that can stop on time goes first.
        Assert.Equal(2, TimedGatherPlanner.Choose([Opens(1, 13), Whole(2, 1), Untimed(3)], Now)!.Index);
    }

    [Fact]
    public void AWindowThatIsAlmostOverIsNotChased()
    {
        var other = TimedGatherPlanner.Choose([Open(1, 0.8), Untimed(2)], Now)!;
        Assert.Equal((1, TimedGatherChoiceKind.Fill), (other.Index, other.Kind));
        // Its next opening is not known yet: look again after it closed.
        Assert.NotNull(other.YieldAt);
        Assert.True(other.YieldAt > Now + Min(0.8));

        Assert.Equal(TimedGatherChoiceKind.Open, TimedGatherPlanner.Choose([Open(1, 0.8, here: true), Untimed(2)], Now)!.Kind);
        var wait = TimedGatherPlanner.Choose([Open(1, 0.8), Opens(2, 30)], Now)!;
        Assert.Equal((1, TimedGatherChoiceKind.Wait), (wait.Index, wait.Kind));
        Assert.True(wait.YieldAt > Now + Min(0.8));
        Assert.Null(TimedGatherPlanner.Choose([Open(1, 0.8)], Now)!.YieldAt);
        Assert.Equal(0, TimedGatherPlanner.Choose([Open(1, 0.8)], Now)!.Index);
    }

    [Fact]
    public void OtherReadyAt_CountsOnlyWorkThatCanBePickedUp()
    {
        Assert.Null(TimedGatherPlanner.OtherReadyAt([Opens(1, 5)], 0, Now));
        Assert.Equal(Now, TimedGatherPlanner.OtherReadyAt([Opens(1, 5), Untimed(2)], 0, Now));
        Assert.Equal(Now + Min(9), TimedGatherPlanner.OtherReadyAt([Opens(1, 5), Opens(2, 9), Whole(3, 5)], 0, Now));
        Assert.Equal(Min(7.5), TimedGatherPlanner.ShortestWholeFill([Opens(1, 5), Whole(2, 9), Whole(3, 5)], 0));
        Assert.Null(TimedGatherPlanner.ShortestWholeFill([Opens(1, 5), Untimed(2)], 0));
    }

    /// <summary>The planner and the running step's own rule must agree, or the step is handed back and forth.</summary>
    [Fact]
    public void AStepThePlannerWaitsForIsNeverHandedBackAtOnce()
    {
        for (var seconds = 5; seconds < 3600; seconds += 5)
        {
            foreach (var others in new TimedGatherCandidate[][]
                     {
                         [Untimed(2)], [Untimed(2, here: true)], [Whole(2, 3)], [Opens(2, 10)], [Opens(2, 10), Whole(3, 1)], [Open(2, 0.5)],
                     })
            {
                var candidates = others.Prepend(Opens(1, seconds / 60.0)).ToArray();
                var choice = TimedGatherPlanner.Choose(candidates, Now)!;
                if (choice.Kind != TimedGatherChoiceKind.Wait)
                    continue;
                var chosen = candidates[choice.Index];
                var whole = TimedGatherPlanner.ShortestWholeFill(candidates, choice.Index);
                var other = TimedGatherPlanner.OtherReadyAt(candidates, choice.Index, Now);
                var request = new GatherExecutionRequest(chosen.ItemId, 1)
                {
                    OtherGatherReadyAt = other,
                    MayDefer = other is not null || whole is not null,
                    Schedule = new GatherSchedule
                    {
                        DeferThreshold = TimedGatherOptions.Default.DeferThreshold,
                        DeferIfWaitAtLeast = whole + TimeSpan.FromSeconds(60),
                    },
                };
                Assert.False(GatherHandBackPolicy.ShouldDefer(request, chosen.Wait, Now),
                    $"{seconds}s, {string.Join(",", others.Select(o => o.ItemId))}");
            }
        }
    }

    [Fact]
    public void ShouldDefer_DefaultsToTheSmallWaitWithoutASchedule()
    {
        var request = new GatherExecutionRequest(1, 1) { MayDefer = true };
        Assert.False(GatherHandBackPolicy.ShouldDefer(request, TimeSpan.FromSeconds(90), Now));
        Assert.True(GatherHandBackPolicy.ShouldDefer(request, TimeSpan.FromSeconds(181), Now));
        Assert.False(GatherHandBackPolicy.ShouldDefer(request with { MayDefer = false }, Min(30), Now));
        Assert.False(GatherHandBackPolicy.ShouldDefer(request with { OtherGatherReadyAt = Now + Min(30) }, Min(31), Now));
    }

    [Fact]
    public void ShouldDefer_OnlyForACraftThatFits()
    {
        var request = new GatherExecutionRequest(1, 1)
        {
            MayDefer = true,
            Schedule = new GatherSchedule { DeferIfWaitAtLeast = Min(10) },
        };
        Assert.False(GatherHandBackPolicy.ShouldDefer(request, Min(9), Now));
        Assert.True(GatherHandBackPolicy.ShouldDefer(request, Min(10), Now));
    }

    [Fact]
    public void ShouldYield_FinishesAnOpenNodeFirstAndNeverBreaksARoutine()
    {
        var request = new GatherExecutionRequest(1, 1) { Schedule = new GatherSchedule { YieldAt = Now } };
        Assert.False(GatherHandBackPolicy.ShouldYield(request, GatherInterruptState.Free, Now - TimeSpan.FromSeconds(1)));
        Assert.True(GatherHandBackPolicy.ShouldYield(request, GatherInterruptState.Free, Now));
        Assert.False(GatherHandBackPolicy.ShouldYield(request, GatherInterruptState.AtNode, Now + TimeSpan.FromSeconds(44)));
        Assert.True(GatherHandBackPolicy.ShouldYield(request, GatherInterruptState.AtNode, Now + TimeSpan.FromSeconds(45)));
        Assert.False(GatherHandBackPolicy.ShouldYield(request, GatherInterruptState.Busy, Now + Min(10)));
        Assert.False(GatherHandBackPolicy.ShouldYield(new GatherExecutionRequest(1, 1), GatherInterruptState.Free, Now));
    }

    [Fact]
    public void DescribeFill_NamesBothItemsAndTheMinutesLeft()
    {
        var schedule = new GatherSchedule { WaitingForItemId = 10, WaitingForOpensAt = Now + Min(6.2) };
        Assert.Equal("等待限时采集点 物品 10（还有 7 分钟），先采 物品 11", schedule.DescribeFill(11, Now));
        Assert.Equal("等待限时采集点 物品 10，先采 物品 11", schedule.DescribeFill(11, Now + Min(8)));
        Assert.Null(new GatherSchedule().DescribeFill(11, Now));
    }

    [Fact]
    public void NodeMemory_RemembersASpentNodeUntilItsWindowEnds()
    {
        var memory = new TimedNodeMemory();
        memory.SetCharacter(1);
        memory.Record(itemId: 10, baseId: 500, Now + Min(5), closedByEngine: false, itemMissing: true);
        memory.Record(itemId: 10, baseId: 501, Now + Min(5), closedByEngine: true, itemMissing: true);
        memory.Record(itemId: 10, baseId: 502, Now + Min(5), closedByEngine: true, itemMissing: false);

        // Emptied: gone for every item. Left without the item: gone for that item only. Left when done: still usable.
        Assert.Equal([500u, 501u], memory.ExhaustedFor(10, Now).Order());
        Assert.Equal([500u], memory.ExhaustedFor(11, Now));
        Assert.Empty(memory.ExhaustedFor(10, Now + Min(5)));

        memory.SetCharacter(0);
        Assert.NotEmpty(memory.ExhaustedFor(10, Now));
        memory.SetCharacter(2);
        Assert.Empty(memory.ExhaustedFor(10, Now));
    }
}
