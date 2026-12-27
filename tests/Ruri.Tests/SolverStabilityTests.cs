using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class SolverStabilityTests
{
    private static (CraftContext Context, StepState Initial) Prepare(CraftState craft)
    {
        var context = CraftContext.CreateDefault(craft);
        return (context, new CraftSimulator(context).CreateInitial());
    }

    [Fact]
    public void BeamSearch_IsStableAcross100Runs()
    {
        var (context, initial) = Prepare(SolverFixtures.LowLevelNormalRecipe);
        var solver = new DeterministicBeamSearchSolver();
        // A generous time budget makes the search node-bound (deterministic) instead of
        // wall-clock-bound.
        var options = SolverOptions.ForDryRun() with
        {
            TimeBudget = System.TimeSpan.FromMinutes(5),
            BeamWidth = 16,
        };

        var baseline = solver.Solve(context, initial, options);
        for (var index = 0; index < 100; index++)
        {
            var result = solver.Solve(context, initial, options);
            Assert.Equal(baseline.Status, result.Status);
            Assert.Equal(baseline.PrimaryPlan, result.PrimaryPlan);
            Assert.Equal(baseline.Metrics.ExpectedQuality, result.Metrics.ExpectedQuality);
            Assert.Equal(baseline.Trace.ExpandedNodes, result.Trace.ExpandedNodes);
        }
    }

    [Fact]
    public async Task ConcurrentSolves_ProduceIdenticalResults()
    {
        var (context, initial) = Prepare(SolverFixtures.LowLevelNormalRecipe);
        var options = SolverOptions.ForDryRun() with { TimeBudget = System.TimeSpan.FromMinutes(5) };
        var expected = new DeterministicBeamSearchSolver().Solve(context, initial, options);

        var tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() =>
            {
                var result = new DeterministicBeamSearchSolver().Solve(context, initial, options);
                return (result.Status, Plan: string.Join(",", result.PrimaryPlan.Select(action => (int)action)), Quality: result.Metrics.ExpectedQuality);
            }))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        foreach (var taskResult in results)
        {
            Assert.Equal(expected.Status, taskResult.Status);
            Assert.Equal(string.Join(",", expected.PrimaryPlan.Select(action => (int)action)), taskResult.Plan);
            Assert.Equal(expected.Metrics.ExpectedQuality, taskResult.Quality);
        }
    }

    [Fact]
    public async Task Cancellation_MidSolve_ReturnsCancelled()
    {
        var (context, initial) = Prepare(SolverFixtures.HighLevelBuffRecipe);
        var router = new SolverRouter();
        using var cts = new CancellationTokenSource();

        var solve = router.SolveAsync(context, initial, SolverOptions.ForDryRun(), cts.Token);
        cts.Cancel();
        var result = await solve;

        Assert.Equal(SolverStatus.Cancelled, result.Status);
    }

    [Fact]
    public void Expectimax_IsStableAcrossRuns()
    {
        var (context, initial) = Prepare(SolverFixtures.LowLevelNormalRecipe);
        var solver = new StochasticExpectimaxSolver();
        var options = new SolverOptions
        {
            Goal = SolverGoal.FromCraft(context.Craft),
            RiskProfile = RiskProfile.Balanced,
            AllowStochastic = true,
            MaxDepth = 14,
            MaxExpandedNodes = 40_000,
            // Stability must be node-bound; a wall-clock cutoff varies under parallel load.
            TimeBudget = System.TimeSpan.FromMinutes(5),
            Seed = 7,
        };

        var baseline = solver.Solve(context, initial, options);
        for (var index = 0; index < 10; index++)
        {
            var result = solver.Solve(context, initial, options);
            Assert.Equal(baseline.RecommendedAction, result.RecommendedAction);
            Assert.Equal(baseline.Metrics.CompletionProbability, result.Metrics.CompletionProbability);
            Assert.Equal(baseline.Metrics.ExpectedQuality, result.Metrics.ExpectedQuality);
        }
    }
}
