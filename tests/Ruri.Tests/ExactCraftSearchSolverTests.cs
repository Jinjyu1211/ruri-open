using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Contract tests for the exact branch-and-bound (ruri-solver-3): replay verification, honest
/// statuses, admissible bounds, node-bounded determinism, budget adherence and cancellation.
/// Budgets are node-bounded with generous wall-clock ceilings so outcomes do not depend on load.
/// </summary>
public sealed class ExactCraftSearchSolverTests
{
    /// <summary>Node-bounded options: the wall clock is only a ceiling, never the binding limit.</summary>
    private static SolverOptions NodeBounded(SolverGoal goal, int nodes = 4_000) => SolverOptions.ForDryRun() with
    {
        Goal = goal,
        TimeBudget = TimeSpan.FromSeconds(60),
        MaxExpandedNodes = nodes, // x NodeBudgetScale compiled expansions
    };

    public static IEnumerable<object[]> SolvableFixtures()
    {
        yield return [RealRecipeFixtures.Get("r36086 audit HqMat")];
        yield return [RealRecipeFixtures.Get("r37825 audit HqMat")];
        yield return [RealRecipeFixtures.Get("r34961 low90 HqMat")];
        yield return [RealRecipeFixtures.Get("r34901 low90 CollectHigh")];
        yield return [RealRecipeFixtures.Get("r1210 low70 Hq0")];
        yield return [RealRecipeFixtures.Get("r33073 low70 Hq0")];
    }

    [Theory]
    [MemberData(nameof(SolvableFixtures))]
    public void RealRecipe_SolvedPlanReplaysToGoalThroughReferenceSimulator(RealRecipeFixtures.Fixture fixture)
    {
        var context = CraftContext.CreateDefault(fixture.Craft);
        var simulator = new CraftSimulator(context);
        var state = simulator.CreateInitial(fixture.StartQuality);
        var goal = SolverGoal.FromCraft(fixture.Craft);

        var result = new ExactCraftSearchSolver().Solve(context, state, NodeBounded(goal));

        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.Equal(ExactCraftSearchSolver.AlgorithmName, result.Trace.Algorithm);
        Assert.Equal(result.PrimaryPlan[0], result.RecommendedAction);
        var final = Replay(simulator, state, result.PrimaryPlan);
        Assert.True(final.Progress >= fixture.Craft.CraftProgress);
        Assert.True(HeuristicScorer.GoalSatisfied(final, Normalize(goal, fixture.Craft)),
            $"{fixture.Name}: quality {final.Quality}");
        Assert.Equal(final.Quality, result.Metrics.MinQuality);
        Assert.InRange(result.PrimaryPlan.Count, 1, ExactCraftSearchSolver.MaxPlanLength);
    }

    [Theory]
    [MemberData(nameof(SolvableFixtures))]
    public void NodeBoundedSearch_IsDeterministicAcrossFreshSolvers(RealRecipeFixtures.Fixture fixture)
    {
        var context = CraftContext.CreateDefault(fixture.Craft);
        var state = new CraftSimulator(context).CreateInitial(fixture.StartQuality);
        var options = NodeBounded(SolverGoal.FromCraft(fixture.Craft), nodes: 1_500);

        // The wall-clock improvement window (a live latency bound) varies with machine load;
        // without it the node budget alone bounds the search, which must be deterministic.
        var first = new ExactCraftSearchSolver { UseImprovementWindow = false }.Solve(context, state, options);
        var second = new ExactCraftSearchSolver { UseImprovementWindow = false }.Solve(context, state, options);

        Assert.Equal(first.Status, second.Status);
        Assert.Equal(first.PrimaryPlan, second.PrimaryPlan);
        Assert.Equal(first.Trace.ExpandedNodes, second.Trace.ExpandedNodes);
    }

    [Theory]
    [MemberData(nameof(RealRecipeFixtures.Cases), MemberType = typeof(RealRecipeFixtures))]
    public void Bounds_AreAdmissibleAlongEveryVerifiedPlan(RealRecipeFixtures.Fixture fixture)
    {
        var context = CraftContext.CreateDefault(fixture.Craft);
        var simulator = new CraftSimulator(context);
        var state = simulator.CreateInitial(fixture.StartQuality);
        var goal = SolverGoal.FromCraft(fixture.Craft);
        var solver = new ExactCraftSearchSolver();
        var plans = new List<IReadOnlyList<CraftAction>>();
        var exact = solver.Solve(context, state, NodeBounded(goal, nodes: 600));
        if (exact.Status == SolverStatus.Solved)
            plans.Add(exact.PrimaryPlan);
        // Plans from an independent solver too (the bound must hold for every valid plan).
        var reference = new GlobalCraftSearchSolver().Solve(context, state, SolverOptions.ForDryRun() with
        {
            Goal = goal,
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxExpandedNodes = 3_000,
        });
        if (reference.Status == SolverStatus.Solved)
            plans.Add(reference.PrimaryPlan);
        var target = goal.Kind == SolverGoalKind.MaximizeHqQuality ? fixture.Craft.CraftQualityMax : goal.RequiredQuality;
        foreach (var plan in plans)
        {
            var final = Replay(simulator, state, plan);
            var samples = solver.BoundProfile(context, state, plan, Math.Min(target, final.Quality));
            Assert.NotEmpty(samples);
            foreach (var sample in samples.Where(sample => sample.Applicable))
            {
                Assert.True(sample.QualityUpperBound >= sample.FinalQuality,
                    $"{fixture.Name} step {sample.Step}: UB {sample.QualityUpperBound} < achieved {sample.FinalQuality}");
                Assert.True(sample.ActionLowerBound <= sample.ActionsRemaining,
                    $"{fixture.Name} step {sample.Step}: LB {sample.ActionLowerBound} > remaining {sample.ActionsRemaining}");
            }
        }
    }

    [Fact]
    public void UnreachableHqTarget_IsProvenInfeasibleWithReason()
    {
        // 800 quality with 200 CP at level 50 cannot be afforded even by the relaxation.
        var craft = SolverFixtures.LowLevelNormalRecipe with { RequireHq = true };
        var context = CraftContext.CreateDefault(craft);
        var result = new ExactCraftSearchSolver().Solve(context, new CraftSimulator(context).CreateInitial(),
            NodeBounded(SolverGoal.FromCraft(craft)));

        Assert.Equal(SolverStatus.Infeasible, result.Status);
        Assert.Equal(CraftAction.None, result.RecommendedAction);
        Assert.Empty(result.PrimaryPlan);
        Assert.Contains("not reachable", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void DeadEndState_IsProvenInfeasibleNotGuessed()
    {
        var fixture = RealRecipeFixtures.Get("r37825 audit HqMat");
        var context = CraftContext.CreateDefault(fixture.Craft);
        var state = new CraftSimulator(context).CreateInitial(18000) with
        {
            Index = 12,
            Durability = 5,
            RemainingCP = 30,
            Progress = 0,
        };
        var result = new ExactCraftSearchSolver().Solve(context, state, NodeBounded(SolverGoal.FromCraft(fixture.Craft)));

        Assert.Equal(SolverStatus.Infeasible, result.Status);
        Assert.Contains("Progress is not reachable", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpertSpecialistAndSoftGoals_AreLeftToReferenceSolvers()
    {
        var solver = new ExactCraftSearchSolver();
        var expert = CraftContext.CreateDefault(SolverFixtures.ExpertConditionRecipe);
        Assert.Null(solver.TrySolve(expert, new CraftSimulator(expert).CreateInitial(),
            SolverOptions.ForLive() with { Goal = new SolverGoal(SolverGoalKind.MaximizeHqQuality) }, CancellationToken.None));

        var specialist = CraftContext.CreateDefault(SolverFixtures.HighLevelBuffRecipe with { Specialist = true });
        Assert.Null(solver.TrySolve(specialist, new CraftSimulator(specialist).CreateInitial(),
            SolverOptions.ForLive() with { Goal = new SolverGoal(SolverGoalKind.MaximizeHqQuality) }, CancellationToken.None));

        var normal = CraftContext.CreateDefault(SolverFixtures.HighLevelBuffRecipe);
        Assert.Null(solver.TrySolve(normal, new CraftSimulator(normal).CreateInitial(),
            SolverOptions.ForLive() with { Goal = new SolverGoal(SolverGoalKind.MaximizeExpectedQuality) }, CancellationToken.None));
        Assert.Null(solver.TrySolve(normal, new CraftSimulator(normal).CreateInitial(),
            SolverOptions.ForLive() with { Goal = new SolverGoal(SolverGoalKind.MaximizeHqQuality), AllowStochastic = true },
            CancellationToken.None));
        Assert.Equal(SolverStatus.Unsupported, solver.Solve(expert, new CraftSimulator(expert).CreateInitial(),
            SolverOptions.ForLive()).Status);
    }

    [Fact]
    public void TimeBudget_IsAHardCeiling()
    {
        // A target the search cannot settle quickly: HQ from zero on a level-100 recipe.
        var fixture = RealRecipeFixtures.Get("r36086 audit Hq0");
        var context = CraftContext.CreateDefault(fixture.Craft);
        var state = new CraftSimulator(context).CreateInitial();
        var solver = new ExactCraftSearchSolver();
        // Warm the per-context tables so the measurement covers the search itself.
        solver.Solve(context, state, SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(fixture.Craft), TimeBudget = TimeSpan.FromMilliseconds(5) });

        var clock = Stopwatch.StartNew();
        var result = solver.Solve(context, state, SolverOptions.ForLive() with
        {
            Goal = SolverGoal.FromCraft(fixture.Craft),
            TimeBudget = TimeSpan.FromMilliseconds(60),
            MaxExpandedNodes = int.MaxValue / ExactCraftSearchSolver.NodeBudgetScale,
        });
        clock.Stop();

        Assert.True(clock.ElapsedMilliseconds < 1_000, $"took {clock.ElapsedMilliseconds} ms");
        Assert.NotEqual(SolverStatus.Partial, result.Status);
        if (result.Status == SolverStatus.Solved)
            Replay(new CraftSimulator(context), state, result.PrimaryPlan);
    }

    [Fact]
    public void ZeroNodeBudget_NeverReportsSolvedWithoutAPlan()
    {
        var fixture = RealRecipeFixtures.Get("r36086 audit HqMat");
        var context = CraftContext.CreateDefault(fixture.Craft);
        var state = new CraftSimulator(context).CreateInitial(fixture.StartQuality);
        var result = new ExactCraftSearchSolver().Solve(context, state,
            SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(fixture.Craft), MaxExpandedNodes = 0 });

        Assert.Equal(SolverStatus.TimedOut, result.Status);
        Assert.Empty(result.PrimaryPlan);
        Assert.Equal(CraftAction.None, result.RecommendedAction);
    }

    [Fact]
    public async Task Cancellation_StopsPromptly()
    {
        var fixture = RealRecipeFixtures.Get("r36086 audit Hq0");
        var context = CraftContext.CreateDefault(fixture.Craft);
        var state = new CraftSimulator(context).CreateInitial();
        var solver = new ExactCraftSearchSolver();
        using var cancellation = new CancellationTokenSource();
        var options = SolverOptions.ForDryRun() with
        {
            Goal = SolverGoal.FromCraft(fixture.Craft),
            TimeBudget = TimeSpan.FromSeconds(30),
            MaxExpandedNodes = int.MaxValue / ExactCraftSearchSolver.NodeBudgetScale,
        };
        var clock = Stopwatch.StartNew();
        var task = Task.Run(() => solver.Solve(context, state, options, cancellation.Token));
        await Task.Delay(100);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.True(clock.ElapsedMilliseconds < 5_000, $"cancellation took {clock.ElapsedMilliseconds} ms");

        Assert.Throws<OperationCanceledException>(() =>
            solver.Solve(context, state, options, new CancellationToken(canceled: true)));
    }

    [Theory]
    [InlineData(CraftCondition.Good)]
    [InlineData(CraftCondition.Excellent)]
    [InlineData(CraftCondition.Poor)]
    [InlineData(CraftCondition.Sturdy)]
    [InlineData(CraftCondition.Malleable)]
    [InlineData(CraftCondition.Primed)]
    [InlineData(CraftCondition.Pliant)]
    [InlineData(CraftCondition.GoodOmen)]
    public void ObservedCondition_IsHonouredAndPlanVerified(CraftCondition condition)
    {
        var fixture = RealRecipeFixtures.Get("r34961 low90 HqMat");
        var context = CraftContext.CreateDefault(fixture.Craft);
        var simulator = new CraftSimulator(context);
        var state = simulator.CreateInitial(fixture.StartQuality) with { Index = 2, Condition = condition };
        var result = new ExactCraftSearchSolver().Solve(context, state, NodeBounded(SolverGoal.FromCraft(fixture.Craft)));

        Assert.Equal(SolverStatus.Solved, result.Status);
        var final = Replay(simulator, state, result.PrimaryPlan);
        Assert.True(final.Quality >= fixture.Craft.CraftQualityMax);
    }

    [Fact]
    public void Router_UsesExactSearchForHqAndRemembersItForContinuation()
    {
        var fixture = RealRecipeFixtures.Get("r36086 audit HqMat");
        var context = CraftContext.CreateDefault(fixture.Craft);
        var simulator = new CraftSimulator(context);
        var state = simulator.CreateInitial(fixture.StartQuality);
        var router = new SolverRouter(useSirenCraft: false);
        var goal = SolverGoal.FromCraft(fixture.Craft);

        var preflight = router.Solve(context, state, NodeBounded(goal));
        Assert.Equal(SolverStatus.Solved, preflight.Status);
        Assert.Equal(ExactCraftSearchSolver.AlgorithmName, preflight.Trace.Algorithm);

        // The live loop replays the verified route from the observed successor state.
        var next = simulator.SimulateDeterministic(state, preflight.RecommendedAction).State;
        var live = router.Solve(context, next, SolverOptions.ForLive() with { Goal = goal, MaxExpandedNodes = 0 });
        Assert.Equal(SolverStatus.Solved, live.Status);
        Assert.Contains("VerifiedContinuation", live.Trace.Algorithm, StringComparison.Ordinal);
        Assert.Equal(preflight.PrimaryPlan.Skip(1), live.PrimaryPlan);
    }

    [Fact]
    public void ExactPlans_AreNoLongerThanTheReferenceQualityFirstPlans()
    {
        foreach (var name in new[] { "r36086 audit HqMat", "r34961 low90 HqMat", "r33073 low70 Hq0" })
        {
            var fixture = RealRecipeFixtures.Get(name);
            var context = CraftContext.CreateDefault(fixture.Craft);
            var state = new CraftSimulator(context).CreateInitial(fixture.StartQuality);
            var goal = SolverGoal.FromCraft(fixture.Craft);
            var exact = new ExactCraftSearchSolver().Solve(context, state, NodeBounded(goal, nodes: 2_500));
            var reference = new GlobalCraftSearchSolver().Solve(context, state, SolverOptions.ForDryRun() with
            {
                Goal = goal,
                TimeBudget = TimeSpan.FromSeconds(30),
                MaxExpandedNodes = 6_000,
            });
            Assert.Equal(SolverStatus.Solved, exact.Status);
            if (reference.Status == SolverStatus.Solved)
                Assert.True(exact.PrimaryPlan.Count <= reference.PrimaryPlan.Count,
                    $"{name}: exact {exact.PrimaryPlan.Count} > reference {reference.PrimaryPlan.Count}");
        }
    }

    private static SolverGoal Normalize(SolverGoal goal, CraftState craft)
        => goal.Kind == SolverGoalKind.MaximizeHqQuality && goal.RequiredQuality == int.MaxValue
            ? goal with { QualityThreshold = craft.CraftQualityMax }
            : goal;

    private static StepState Replay(CraftSimulator simulator, StepState state, IReadOnlyList<CraftAction> plan)
    {
        Assert.NotEmpty(plan);
        foreach (var action in plan)
        {
            Assert.True(simulator.CanUseAction(state, action), $"{action} illegal at step {state.Index}");
            state = simulator.SimulateDeterministic(state, action).State;
        }

        return state;
    }
}
