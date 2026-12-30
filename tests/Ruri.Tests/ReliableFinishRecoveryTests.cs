using System;
using System.Collections.Generic;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class ReliableFinishRecoveryTests
{
    public static IEnumerable<object[]> JobsAndGoals()
    {
        for (uint job = 8; job <= 15; job++)
        foreach (var goal in new[] { SolverGoalKind.CompleteOnly, SolverGoalKind.MaximizeHqQuality,
            SolverGoalKind.MeetCollectableThreshold })
            yield return [job, goal];
    }

    [Theory]
    [MemberData(nameof(JobsAndGoals))]
    public void NoModel_AllJobsAndHardGoals_CanFinishObservedLowCpState(uint job, SolverGoalKind kind)
    {
        var craft = SolverFixtures.LowLevelNormalRecipe with
        {
            ClassJobId = job, CraftProgress = 80, CraftQualityMax = 100,
        };
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var state = simulator.CreateInitial(100) with { Index = 9, RemainingCP = 0 };
        var goal = new SolverGoal(kind, kind == SolverGoalKind.CompleteOnly ? null : 100);
        var result = new SolverRouter(useSirenCraft: false).Solve(context, state, SolverOptions.ForLive() with { Goal = goal });
        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.Equal("ReliableFinish+ExactOutcomeVerification", result.Trace.Algorithm);
        Assert.Equal(1, result.Metrics.CompletionProbability);
        foreach (var action in result.PrimaryPlan)
        {
            Assert.True(simulator.CanUseAction(state, action));
            state = simulator.SimulateDeterministic(state, action).State;
        }
        Assert.True(state.Progress >= craft.CraftProgress);
        Assert.True(state.Quality >= goal.RequiredQuality);
    }

    [Fact]
    public void QualityBelowThreshold_DoesNotReceiveProgressOnlyRecovery()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe with { CraftQualityMax = 100, CraftProgress = 80 };
        var context = CraftContext.CreateDefault(craft);
        var state = new CraftSimulator(context).CreateInitial() with { RemainingCP = 0, Index = 9 };
        var result = new SolverRouter(useSirenCraft: false).Solve(context, state, SolverOptions.ForLive() with
        { Goal = new(SolverGoalKind.MaximizeHqQuality, 100) });
        Assert.NotEqual("ReliableFinish+ExactOutcomeVerification", result.Trace.Algorithm);
        Assert.NotEqual(SolverStatus.Solved, result.Status);
    }
}
