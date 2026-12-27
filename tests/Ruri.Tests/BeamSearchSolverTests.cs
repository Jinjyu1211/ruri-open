using System;
using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class BeamSearchSolverTests
{
    private static SolverResult Solve(CraftState craft, SolverOptions? options = null)
    {
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        return new DeterministicBeamSearchSolver().Solve(
            context,
            simulator.CreateInitial(),
            options ?? SolverOptions.ForDryRun());
    }

    [Fact]
    public void LowLevelRecipe_IsSolvedWithCompletePlan()
    {
        var result = Solve(SolverFixtures.LowLevelNormalRecipe);

        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.NotEmpty(result.PrimaryPlan);
        Assert.Equal(1d, result.Metrics.CompletionProbability);
        Assert.True(result.Metrics.ExpectedSteps > 0);

        // The plan must be executable and complete the craft.
        var context = CraftContext.CreateDefault(SolverFixtures.LowLevelNormalRecipe);
        var simulator = new CraftSimulator(context);
        var step = simulator.CreateInitial();
        foreach (var action in result.PrimaryPlan)
        {
            Assert.True(simulator.CanUseAction(step, action));
            step = simulator.SimulateDeterministic(step, action).State;
        }

        Assert.True(step.Progress >= SolverFixtures.LowLevelNormalRecipe.CraftProgress);
        // Completing progress is a success even when durability reaches exactly zero.
        Assert.True(
            simulator.GetResult(step) is CraftResult.SucceededMaxQuality
                or CraftResult.SucceededSomeQuality
                or CraftResult.SucceededNoQualityReq
                or CraftResult.SucceededMetQualityReq,
            $"Plan ended in {simulator.GetResult(step)}");
    }

    [Fact]
    public void HighLevelRecipe_BeamExceedsStandardBaselineQuality()
    {
        var options = SolverOptions.ForDryRun() with
        {
            // This test validates plan quality, not optimized-build throughput.
            TimeBudget = TimeSpan.FromMinutes(5),
        };
        var result = Solve(SolverFixtures.HighLevelBuffRecipe, options);

        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.True(result.Trace.ExceededSeed, "Beam search must beat the greedy StandardSolver baseline");
        Assert.True(result.Metrics.ExpectedQuality > 0);
    }

    [Fact]
    public void HighLevelRecipe_BeamUsesBuffCombos()
    {
        var options = SolverOptions.ForDryRun() with
        {
            // This test validates plan composition, not optimized-build throughput.
            TimeBudget = TimeSpan.FromMinutes(5),
        };
        var result = Solve(SolverFixtures.HighLevelBuffRecipe, options);

        var actions = result.PrimaryPlan;
        Assert.Contains(actions, action => action is CraftAction.InnerQuiet or CraftAction.Innovation or CraftAction.GreatStrides);
    }

    [Fact]
    public void TinyNodeBudget_DoesNotClaimUnmetQualityGoal()
    {
        var options = SolverOptions.ForDryRun() with
        {
            MaxExpandedNodes = 5,
            TimeBudget = TimeSpan.FromSeconds(5),
            Goal = new SolverGoal(SolverGoalKind.MaximizeHqQuality, SolverFixtures.HighLevelBuffRecipe.CraftQualityMax),
        };
        var result = Solve(SolverFixtures.HighLevelBuffRecipe, options);

        // A complete progress-only rollout can legitimately solve CompleteOnly even
        // at tiny budgets. Test the actual hard quality gate, not machine-dependent
        // 1 ms timing or an assumption that every capped search must be unsolved.
        Assert.True(
            result.Status is SolverStatus.Partial or SolverStatus.TimedOut,
            $"Expected Partial/TimedOut, got {result.Status}");
        Assert.Contains("budget", result.Reason, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TeacherSeedRetention_PreservesCompleteUnmetCandidateWithoutAcceptingIt()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var options = SolverOptions.ForDryRun() with
        {
            Goal = new SolverGoal(SolverGoalKind.MaximizeHqQuality, craft.CraftQualityMax + 1),
            TimeBudget = TimeSpan.FromSeconds(5),
        };
        var result = new DeterministicBeamSearchSolver(retainPartialCandidates: true)
            .Solve(context, simulator.CreateInitial(), options);
        Assert.Equal(SolverStatus.Partial, result.Status);
        Assert.NotEmpty(result.PrimaryPlan);
        Assert.Equal(0, result.Metrics.ThresholdProbability);
        var current = simulator.CreateInitial();
        foreach (var action in result.PrimaryPlan)
        {
            Assert.True(simulator.CanUseAction(current, action));
            current = simulator.SimulateDeterministic(current, action).State;
        }
        Assert.Equal(craft.CraftProgress, current.Progress);
        Assert.True(current.Quality < options.Goal.RequiredQuality);
        Assert.True(result.Trace.ExpandedNodes > 0);
    }

    [Fact]
    public void CollectableThresholdGoal_IsRespected()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe with { IsCollectable = true, RequiredQuality = 350 };
        var options = SolverOptions.ForDryRun() with
        {
            Goal = new SolverGoal(SolverGoalKind.MeetCollectableThreshold, 350),
        };
        var result = Solve(craft, options);

        if (result.Status == SolverStatus.Solved)
        {
            Assert.Equal(1d, result.Metrics.ThresholdProbability);
            Assert.True(result.Metrics.ExpectedQuality >= 350);
        }
        else
        {
            // Either the threshold is reachable and solved, or the bounded search found no
            // goal-satisfying plan. A budget-limited heuristic search never proves
            // infeasibility, so the honest non-solved statuses are TimedOut (limits hit) or
            // Infeasible (hard bound proven).
            Assert.True(
                result.Status is SolverStatus.TimedOut or SolverStatus.Infeasible,
                $"unexpected status {result.Status}: {result.Reason}");
        }
    }

    [Fact]
    public void HqGoal_RejectsNonMaxQualityCompletion()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe with { RequireHq = true };
        var options = SolverOptions.ForDryRun() with
        {
            Goal = new SolverGoal(SolverGoalKind.MaximizeHqQuality, craft.CraftQualityMax),
        };
        var result = Solve(craft, options);

        // HQ (full quality) must never be accepted through a quality-zero completion: the
        // solver either proves it infeasible (hard bound) or honestly reports that the
        // bounded search found no HQ plan (TimedOut). RecommendedAction must stay None.
        Assert.True(
            result.Status is SolverStatus.TimedOut or SolverStatus.Infeasible,
            $"unexpected status {result.Status}: {result.Reason}; action={result.RecommendedAction} "
            + $"quality={result.Metrics.ExpectedQuality}");
        Assert.Equal(CraftAction.None, result.RecommendedAction);
        Assert.True(
            (result.Reason ?? string.Empty).Contains("quality", StringComparison.OrdinalIgnoreCase),
            $"reason must explain the quality goal: {result.Reason}");
    }

    [Fact]
    public void ResultIsStableAcrossRuns()
    {
        // Stability must be node-bound; the default wall-clock cutoff varies when the full
        // solver suite runs in parallel.
        var options = SolverOptions.ForDryRun() with
        {
            TimeBudget = TimeSpan.FromMinutes(5),
        };
        var first = Solve(SolverFixtures.HighLevelBuffRecipe, options);
        for (var index = 0; index < 5; index++)
        {
            var again = Solve(SolverFixtures.HighLevelBuffRecipe, options);
            Assert.Equal(first.Status, again.Status);
            Assert.Equal(first.PrimaryPlan, again.PrimaryPlan);
            Assert.Equal(first.Metrics.ExpectedQuality, again.Metrics.ExpectedQuality);
        }
    }

    [Fact]
    public void InvalidCraft_FailsClosed()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe with { StatLevel = 0 };
        var result = Solve(craft);
        Assert.Equal(SolverStatus.Unsupported, result.Status);
        Assert.NotNull(result.Reason);
    }
}
