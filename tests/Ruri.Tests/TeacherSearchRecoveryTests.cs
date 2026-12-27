using System;
using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class TeacherSearchRecoveryTests
{
    [Fact]
    public void PartialQualityMustNotLoseToShorterFailedGoal()
    {
        var goal = new SolverGoal(SolverGoalKind.MaximizeHqQuality, 1000);
        var better = new StepState { Quality = 900 };
        var shorter = new StepState { Quality = 100 };
        Assert.True(HeuristicScorer.CompareTerminal(better, 20, shorter, 2, goal, true) > 0);
        Assert.True(HeuristicScorer.CompareTerminal(better with { Quality = 1000 }, 2,
            shorter with { Quality = 1000 }, 20, goal, true) > 0);
    }

    [Fact]
    public void BeamRetainsVerifiedRolloutBeforeNextLayer()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe with
        {
            StatCraftsmanship = 1000, CraftProgress = 100, CraftQualityMax = 100,
        };
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var initial = simulator.CreateInitial();
        var goal = new SolverGoal(SolverGoalKind.MeetCollectableThreshold, 20);
        var result = new DeterministicBeamSearchSolver().Solve(context, initial,
            SolverOptions.ForTraining() with { Goal = goal, MaxDepth = 1, TimeBudget = TimeSpan.FromSeconds(5) });
        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.True(result.PrimaryPlan.Count > 1);
        foreach (var action in result.PrimaryPlan)
        {
            Assert.True(simulator.CanUseAction(initial, action));
            initial = simulator.SimulateDeterministic(initial, action).State;
        }
        Assert.True(initial.Progress >= craft.CraftProgress && initial.Quality >= 20);
    }

    [Fact]
    public void FinishSearchCanUseImmaculateMend()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe with
        {
            StatLevel = 100, CraftLevel = 100, CraftDurability = 80, StatCP = 112,
            CraftProgress = 100, StatCraftsmanship = 100, UnlockedManipulation = false,
        };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var initial = simulator.CreateInitial() with { Durability = 5, TrainedPerfectionAvailable = false };
        var finish = new ProgressFeasibilitySolver(simulator, TimeSpan.FromSeconds(5)).FindShortestReliableFinish(initial);
        Assert.True(finish.Feasible, finish.Reason);
        Assert.Contains(CraftAction.ImmaculateMend, finish.Path);
        var final = initial;
        foreach (var action in finish.Path) final = simulator.SimulateDeterministic(final, action).State;
        Assert.Equal(finish.FinalState, final);
        Assert.True(final.Progress >= craft.CraftProgress);
    }
}
