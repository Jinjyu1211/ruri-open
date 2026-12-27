using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class SolverCacheTests
{
    private static (CraftContext Context, StepState Initial, SolverOptions Options) Request(
        CraftState craft,
        SolverOptions? options = null)
    {
        var context = CraftContext.CreateDefault(craft);
        return (context, new CraftSimulator(context).CreateInitial(), options ?? SolverOptions.ForDryRun());
    }

    [Fact]
    public void SameRequest_HitsCache()
    {
        var cache = new SolverCache(capacity: 8);
        var router = new SolverRouter(cache);
        var (context, initial, options) = Request(SolverFixtures.LowLevelNormalRecipe);

        var first = router.Solve(context, initial, options);
        var second = router.Solve(context, initial, options);

        Assert.Equal(1, second.Trace.CacheHits);
        Assert.Equal(first.PrimaryPlan, second.PrimaryPlan);
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void DifferentRecipe_Misses()
    {
        var cache = new SolverCache(capacity: 8);
        var router = new SolverRouter(cache);
        var (contextA, initialA, options) = Request(SolverFixtures.LowLevelNormalRecipe);
        var (contextB, initialB, _) = Request(SolverFixtures.HighLevelBuffRecipe);

        router.Solve(contextA, initialA, options);
        var second = router.Solve(contextB, initialB, options);

        Assert.Equal(0, second.Trace.CacheHits);
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void DifferentState_Misses()
    {
        var cache = new SolverCache(capacity: 8);
        var router = new SolverRouter(cache);
        var (context, initial, options) = Request(SolverFixtures.LowLevelNormalRecipe);

        router.Solve(context, initial, options);
        var changed = router.Solve(context, initial with { Quality = 100 }, options);

        Assert.Equal(0, changed.Trace.CacheHits);
    }

    [Fact]
    public void DifferentRuleset_Misses()
    {
        var cache = new SolverCache(capacity: 8);
        var router = new SolverRouter(cache);
        var (context, initial, options) = Request(SolverFixtures.LowLevelNormalRecipe);
        var baseline = CraftRuleset.Current;
        var otherRuleset = CraftRuleset.Create(
            baseline.Actions,
            baseline.Formulas with { VenerationMultiplier = 0.25d },
            baseline.ConditionEffects,
            baseline.ConditionTransitions,
            baseline.ValidatedFields,
            baseline.PendingValidationFields);
        var otherContext = new CraftContext(context.Craft, otherRuleset);

        router.Solve(context, initial, options);
        var second = router.Solve(otherContext, initial, options);

        Assert.Equal(0, second.Trace.CacheHits);
    }

    [Fact]
    public void DifferentGoalAndRisk_Miss()
    {
        var cache = new SolverCache(capacity: 8);
        var router = new SolverRouter(cache);
        var (context, initial, options) = Request(SolverFixtures.LowLevelNormalRecipe);

        router.Solve(context, initial, options);
        var differentGoal = router.Solve(
            context,
            initial,
            options with
            {
                Goal = new SolverGoal(SolverGoalKind.MeetCollectableThreshold, 100),
                RiskProfile = RiskProfile.Aggressive,
            });

        Assert.Equal(0, differentGoal.Trace.CacheHits);
    }

    [Fact]
    public void LruEvictsOldestWhenFull()
    {
        var cache = new SolverCache(capacity: 2);
        var router = new SolverRouter(cache);
        var options = SolverOptions.ForDryRun();

        var requestA = Request(SolverFixtures.LowLevelNormalRecipe, options);
        var requestB = Request(SolverFixtures.HighLevelBuffRecipe, options);
        router.Solve(requestA.Context, requestA.Initial, options);
        router.Solve(requestB.Context, requestB.Initial, options);

        // Touch A again so B becomes the LRU entry, then insert C.
        var hit1 = router.Solve(requestA.Context, requestA.Initial, options).Trace.CacheHits;
        Assert.Equal(1, hit1);
        // Partial search results are deliberately not cached. Use another solved recipe
        // so this tests eviction independently of the expert solver's truncation budget.
        var requestC = Request(SolverFixtures.LowLevelNormalRecipe with { RecipeId = 2003 }, options);
        Assert.Equal(SolverStatus.Solved, router.Solve(requestC.Context, requestC.Initial, options).Status);

        Assert.Equal(2, cache.Count);
        // B was evicted; checking the cache directly avoids re-solving (and re-caching) it.
        var keyB = SolverCache.BuildKey(requestB.Context, requestB.Initial, options, "DeterministicBeamSearch");
        Assert.False(cache.TryGet(keyB, out _));
        Assert.Equal(1, router.Solve(requestA.Context, requestA.Initial, options).Trace.CacheHits);
    }

    [Fact]
    public void BuildKey_IsStableAndDistinct()
    {
        var (context, initial, options) = Request(SolverFixtures.LowLevelNormalRecipe);
        var key1 = SolverCache.BuildKey(context, initial, options, "DeterministicBeamSearch");
        var key2 = SolverCache.BuildKey(context, initial, options, "DeterministicBeamSearch");
        Assert.Equal(key1, key2);

        var keyOtherState = SolverCache.BuildKey(context, initial with { Condition = CraftCondition.Good }, options, "DeterministicBeamSearch");
        Assert.NotEqual(key1, keyOtherState);

        var keyOtherOptions = SolverCache.BuildKey(context, initial, options with { BeamWidth = 99 }, "DeterministicBeamSearch");
        Assert.NotEqual(key1, keyOtherOptions);
    }
}
