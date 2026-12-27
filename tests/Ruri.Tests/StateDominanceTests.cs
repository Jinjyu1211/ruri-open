using Ruri.Core.Crafting;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class StateDominanceTests
{
    private static StepState State(
        int progress = 0,
        int quality = 0,
        int durability = 70,
        int cp = 500,
        CraftCondition condition = CraftCondition.Normal,
        CraftAction previous = CraftAction.None,
        int wasteNot = 0,
        int innerQuiet = 0,
        int index = 1) => new()
    {
        Index = index,
        Progress = progress,
        Quality = quality,
        Durability = durability,
        RemainingCP = cp,
        Condition = condition,
        PreviousAction = previous,
        WasteNotSteps = wasteNot,
        InnerQuietStacks = innerQuiet,
    };

    [Fact]
    public void StrictlyBetterStats_Dominate()
    {
        var worse = State(progress: 10, quality: 10, durability: 30, cp: 100);
        var better = State(progress: 20, quality: 20, durability: 40, cp: 200);

        Assert.True(StateDominance.Dominates(better, worse));
        Assert.False(StateDominance.Dominates(worse, better));
    }

    [Fact]
    public void DifferentBuffDurations_NeverMerge()
    {
        var shortBuff = State(wasteNot: 2);
        var longBuff = State(wasteNot: 3);

        Assert.False(StateDominance.Dominates(longBuff, shortBuff));
        Assert.False(StateDominance.Dominates(shortBuff, longBuff));
    }

    [Fact]
    public void DifferentExpedienceState_NeverMerge()
    {
        var withoutExpedience = State();
        var withExpedience = State() with { ExpedienceSteps = 1 };

        Assert.False(StateDominance.Dominates(withExpedience, withoutExpedience));
        Assert.False(StateDominance.Dominates(withoutExpedience, withExpedience));
    }

    [Fact]
    public void DifferentConditions_NeverMerge()
    {
        var normal = State(condition: CraftCondition.Normal);
        var good = State(condition: CraftCondition.Good, progress: 999, quality: 999);

        Assert.False(StateDominance.Dominates(good, normal));
    }

    [Fact]
    public void DifferentPreviousActions_NeverMerge()
    {
        var afterBasic = State(previous: CraftAction.BasicTouch);
        var afterStandard = State(previous: CraftAction.StandardTouch, progress: 999, quality: 999);

        Assert.False(StateDominance.Dominates(afterStandard, afterBasic));
    }

    [Fact]
    public void MoreInnerQuietStacks_Dominate()
    {
        var lowIq = State(innerQuiet: 3);
        var highIq = State(innerQuiet: 8, quality: 100);

        Assert.True(StateDominance.Dominates(highIq, lowIq));
    }

    [Fact]
    public void FewerElapsedSteps_Dominate()
    {
        var late = State(index: 10);
        var early = State(index: 5);

        Assert.True(StateDominance.Dominates(early, late));
    }

    [Fact]
    public void IdenticalStates_DoNotDominatesEachOther()
    {
        var state = State(progress: 5, quality: 5);
        Assert.False(StateDominance.Dominates(state, state with { }));
    }
}
