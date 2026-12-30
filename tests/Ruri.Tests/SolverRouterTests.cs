using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class SolverRouterTests
{
    private static (CraftContext Context, StepState Initial) Prepare(CraftState craft)
    {
        var context = CraftContext.CreateDefault(craft);
        return (context, new CraftSimulator(context).CreateInitial());
    }

    [Fact]
    public void NormalConservative_RoutesToBeamSearch()
    {
        var (context, initial) = Prepare(SolverFixtures.LowLevelNormalRecipe);
        var result = new SolverRouter(useSirenCraft: false).Solve(context, initial, SolverOptions.ForDryRun());

        Assert.Equal("DeterministicBeamSearch", result.Trace.Algorithm);
    }

    [Fact]
    public void StochasticRequest_RoutesToExpectimax()
    {
        var (context, initial) = Prepare(SolverFixtures.LowLevelNormalRecipe);
        var options = SolverOptions.ForDryRun() with { AllowStochastic = true };
        var result = new SolverRouter(useSirenCraft: false).Solve(context, initial, options);

        Assert.True(result.Trace.Algorithm is "StochasticExpectimax" or "StochasticExpectimax+ExactFinish",
            result.Trace.Algorithm);
    }

    [Fact]
    public void ExpertRecipe_RoutesToExpertPolicy()
    {
        var ruleset = CraftRuleset.Current with { ConditionTransitions = ConditionTransitionModel.ExpertModeled() };
        var context = new CraftContext(SolverFixtures.ExpertConditionRecipe, ruleset);
        var initial = new CraftSimulator(context).CreateInitial();
        var result = new SolverRouter(useSirenCraft: false).Solve(context, initial, SolverOptions.ForDryRun());

        Assert.Equal("ExpertPolicy", result.Trace.Algorithm);
        Assert.True(result.Status is SolverStatus.Solved or SolverStatus.Partial);
    }

    [Fact]
    public void ExpertStochasticRequest_RoutesToExpectimax()
    {
        var context = CraftContext.CreateDefault(SolverFixtures.ExpertConditionRecipe);
        var options = SolverOptions.ForLive() with { AllowStochastic = true };

        Assert.Equal("StochasticExpectimax", new SolverRouter(useSirenCraft: false).SelectAlgorithm(context, options));
        Assert.True(new StochasticExpectimaxSolver().CanSolve(context));
    }

    [Fact]
    public void UnmodeledExpertRuleset_ReturnsUnsupportedNotBeam()
    {
        var context = new CraftContext(SolverFixtures.ExpertConditionRecipe, CraftRuleset.Current);
        var initial = new CraftSimulator(context).CreateInitial();
        var result = new SolverRouter(useSirenCraft: false).Solve(context, initial, SolverOptions.ForDryRun());

        Assert.Equal(SolverStatus.Unsupported, result.Status);
        Assert.Contains("expert", result.Reason, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InvalidState_FailsClosed()
    {
        var (context, initial) = Prepare(SolverFixtures.LowLevelNormalRecipe);
        var invalid = initial with { RemainingCP = -5 };
        var result = new SolverRouter(useSirenCraft: false).Solve(context, invalid, SolverOptions.ForDryRun());

        Assert.Equal(SolverStatus.Unsupported, result.Status);
    }

    [Fact]
    public void SnapshotNotInTree_TriggersResolveWithDifferentKey()
    {
        // The router always re-solves from the given snapshot; a changed state must be a cache
        // miss and produce a fresh result instead of reusing the old tree.
        var ruleset = CraftRuleset.Current with { ConditionTransitions = ConditionTransitionModel.ExpertModeled() };
        var context = new CraftContext(SolverFixtures.ExpertConditionRecipe, ruleset);
        var simulator = new CraftSimulator(context);
        var router = new SolverRouter(useSirenCraft: false);

        var initial = simulator.CreateInitial();
        var first = router.Solve(context, initial, SolverOptions.ForDryRun());

        var different = initial with { Condition = CraftCondition.Centered, Progress = 100, Durability = 55 };
        var second = router.Solve(context, different, SolverOptions.ForDryRun());

        Assert.Equal(0, second.Trace.CacheHits);
        Assert.True(second.Trace.CacheMisses > 0 || second.Status is SolverStatus.Solved or SolverStatus.Partial);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task SolveAsync_RunsOffThreadAndReturnsResult()
    {
        var (context, initial) = Prepare(SolverFixtures.LowLevelNormalRecipe);
        var result = await new SolverRouter(useSirenCraft: false).SolveAsync(
            context,
            initial,
            SolverOptions.ForDryRun(),
            CancellationToken.None);

        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.Equal("DeterministicBeamSearch", result.Trace.Algorithm);
    }

    [Fact]
    public async Task SolveAsync_PreCancelledToken_ReturnsCancelled()
    {
        var (context, initial) = Prepare(SolverFixtures.HighLevelBuffRecipe);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = await new SolverRouter(useSirenCraft: false).SolveAsync(
            context,
            initial,
            SolverOptions.ForDryRun(),
            cts.Token);

        Assert.Equal(SolverStatus.Cancelled, result.Status);
    }
}
