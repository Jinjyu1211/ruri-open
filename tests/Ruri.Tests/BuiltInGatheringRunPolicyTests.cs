using System;
using Ruri.Adapters.Dalamud;
using Xunit;

namespace Ruri.Tests;

public sealed class BuiltInGatheringRunPolicyTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan NoProgress = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan Waiting = TimeSpan.FromMinutes(75);

    private static BuiltInGatheringRunPolicy Policy(int target = 15, int start = 5)
        => new(target, start, Start, NoProgress, Waiting);

    private static BuiltInGatherObservation Seen(int total, bool enabled = true, bool waiting = false, bool inventory = true)
        => new(inventory, total, enabled, waiting);

    [Fact]
    public void ContinuesWhileGatheringBelowTarget()
    {
        var policy = Policy();
        Assert.Equal(BuiltInGatherVerdict.Continue, policy.Observe(Seen(8), Start.AddSeconds(30)));
        Assert.True(policy.ProgressedOnLastObservation);
        Assert.Equal(8, policy.LastObservedTotal);
    }

    [Fact]
    public void ReachedTargetWinsEvenWhenEngineAlreadyStopped()
    {
        // The engine switches itself off in the same tick the last item lands.
        var verdict = Policy().Observe(Seen(15, enabled: false), Start.AddMinutes(1));
        Assert.Equal(BuiltInGatherVerdict.ReachedTarget, verdict);
    }

    [Fact]
    public void EngineStoppingBelowTargetIsReported()
    {
        var verdict = Policy().Observe(Seen(9, enabled: false), Start.AddMinutes(1));
        Assert.Equal(BuiltInGatherVerdict.EngineStopped, verdict);
    }

    [Fact]
    public void UnreadableInventoryFailsClosedBeforeAnythingElse()
    {
        var verdict = Policy().Observe(Seen(15, inventory: false), Start.AddMinutes(1));
        Assert.Equal(BuiltInGatherVerdict.InventoryUnavailable, verdict);
    }

    [Fact]
    public void NoProgressLimitCountsFromLastIncrease()
    {
        var policy = Policy();
        Assert.Equal(BuiltInGatherVerdict.Continue, policy.Observe(Seen(6), Start.AddMinutes(15)));
        // 19 minutes after the last increase: still allowed.
        Assert.Equal(BuiltInGatherVerdict.Continue, policy.Observe(Seen(6), Start.AddMinutes(34)));
        Assert.Equal(BuiltInGatherVerdict.NoProgress, policy.Observe(Seen(6), Start.AddMinutes(35)));
        Assert.Equal(NoProgress, policy.ActiveLimit);
    }

    [Fact]
    public void WaitingForTimedNodeGetsTheLongerLimit()
    {
        var policy = Policy();
        Assert.Equal(BuiltInGatherVerdict.Continue, policy.Observe(Seen(5, waiting: true), Start.AddMinutes(60)));
        Assert.Equal(Waiting, policy.ActiveLimit);
        Assert.Equal(BuiltInGatherVerdict.NoProgress, policy.Observe(Seen(5, waiting: true), Start.AddMinutes(75)));
    }

    [Fact]
    public void AfterALongWaitTheEngineStillGetsTheShortLimitToReachTheNode()
    {
        var policy = Policy();
        Assert.Equal(BuiltInGatherVerdict.Continue, policy.Observe(Seen(5, waiting: true), Start.AddMinutes(40)));
        Assert.Equal(BuiltInGatherVerdict.Continue, policy.Observe(Seen(5), Start.AddMinutes(41)));
        Assert.Equal(BuiltInGatherVerdict.NoProgress, policy.Observe(Seen(5), Start.AddMinutes(60)));
    }

    [Fact]
    public void WaitingLimitIsNeverShorterThanTheNormalLimit()
    {
        var policy = new BuiltInGatheringRunPolicy(10, 0, Start, NoProgress, TimeSpan.FromMinutes(1));
        Assert.Equal(BuiltInGatherVerdict.Continue, policy.Observe(Seen(0, waiting: true), Start.AddMinutes(10)));
        Assert.Equal(NoProgress, policy.ActiveLimit);
    }

    [Fact]
    public void InventoryDropDoesNotCountAsProgress()
    {
        var policy = Policy();
        policy.Observe(Seen(8), Start.AddMinutes(1));
        Assert.Equal(BuiltInGatherVerdict.Continue, policy.Observe(Seen(7), Start.AddMinutes(2)));
        Assert.False(policy.ProgressedOnLastObservation);
        Assert.Equal(8, policy.LastObservedTotal);
    }

    [Fact]
    public void RejectsNonPositiveLimit()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new BuiltInGatheringRunPolicy(1, 0, Start, TimeSpan.Zero, Waiting));
}
