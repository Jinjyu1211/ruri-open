using Ruri.Core.Crafting;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

/// <summary>The embedded kernel re-solves the observed state on every live action.</summary>
public sealed class SirenCraftLiveStepTests
{
    [Theory]
    [InlineData(19600)]
    [InlineData(0)]
    public void CosmicLive_Resin37985_NominalCeilingDoesNotVetoLiveAdvice(int target)
    {
        var craft = SolverFixtures.ExpertConditionRecipe with
        {
            RecipeId = 37985, ItemId = 52505, ClassJobId = 8, CanHq = false,
            StatCraftsmanship = 5823, StatControl = 5548, StatCP = 649, Specialist = false,
            HasEnhancedGoodCondition = true, IsExpert = false, ConditionFlags = 15,
            CraftLevel = 100, CraftDurability = 75, CraftProgress = 7800, CraftQualityMax = 19600,
            CraftProgressDivider = 170, CraftQualityDivider = 150, CraftProgressModifier = 90,
            CraftQualityModifier = 75, RequiredQuality = 19600, LiveQualityTarget = target,
        };
        var context = CraftContext.CreateDefault(craft);
        var initial = new CraftSimulator(context).CreateInitial();
        var options = SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft), AllowStochastic = false };
        var result = new SolverRouter().Solve(context, initial, options);
        Assert.True(SirenCraftCraftSolver.IsLiveKernelStep(result), result.Reason);
        Assert.Equal(CraftAction.Reflect, result.RecommendedAction);
        Assert.Equal(19600, result.LiveGoalQuality);
    }

    [Fact]
    public void CosmicLive_HardenedBoard36207_StartsWithMandatoryQuality()
    {
        var craft = SolverFixtures.ExpertConditionRecipe with
        {
            RecipeId = 36207, ItemId = 48263, ClassJobId = 8, CanHq = false,
            StatCraftsmanship = 5843, StatControl = 5568, StatCP = 664, Specialist = false,
            CraftLevel = 100, CraftDurability = 20, CraftProgress = 4700, CraftQualityMax = 14900,
            CraftProgressDivider = 180, CraftQualityDivider = 180, ConditionFlags = 995,
            RequiredQuality = 14900, LiveQualityTarget = 14900,
        };
        var context = CraftContext.CreateDefault(craft);
        var initial = new CraftSimulator(context).CreateInitial();
        var options = SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft), AllowStochastic = true };
        var result = new SolverRouter().Solve(context, initial, options);
        Assert.True(SirenCraftCraftSolver.IsLiveKernelStep(result), result.Reason);
        Assert.Equal(14900, result.LiveGoalQuality);
    }

    [Fact]
    public void LiveRequest_ReturnsOneVerifiedKernelAction_NotAHeuristicPlan()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var initial = simulator.CreateInitial();
        var options = SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) };

        var result = new SolverRouter().Solve(context, initial, options);

        Assert.Equal(SolverStatus.Partial, result.Status);
        Assert.Equal(SirenCraftCraftSolver.AlgorithmName, result.Trace.Algorithm);
        Assert.True(SirenCraftCraftSolver.IsLiveKernelStep(result));
        Assert.Single(result.PrimaryPlan);
        Assert.Equal(result.RecommendedAction, result.PrimaryPlan[0]);
        Assert.True(simulator.CanUseAction(initial, result.RecommendedAction));
        Assert.Equal(1, result.Metrics.ExpectedSteps);
        Assert.True(LiveSolverDecision.CanExecute(result, options.Goal));
        Assert.Contains("实时策略", result.Reason!);
    }

    [Fact]
    public void LiveRequest_ReSolvesFromTheNewObservedState()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var options = SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) };
        var router = new SolverRouter();
        var initial = simulator.CreateInitial();

        var first = router.Solve(context, initial, options);
        Assert.True(SirenCraftCraftSolver.IsLiveKernelStep(first));
        var observed = simulator.SimulateDeterministic(initial, first.RecommendedAction).State;
        var second = router.Solve(context, observed, options);

        Assert.True(SirenCraftCraftSolver.IsLiveKernelStep(second));
        Assert.True(simulator.CanUseAction(observed, second.RecommendedAction));
        Assert.Contains("实时策略", second.Reason!);
    }

    [Fact]
    public void AdaptiveQuality_RecomputesLegalChoicesFromObservedResources()
    {
        var craft = RealRecipeFixtures.Get("r37825 audit Hq0").Craft with
        {
            StatCP = 749, StatControl = 5726, StatCraftsmanship = 5823, RequireHq = false,
        };
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var router = new SolverRouter();
        var options = SolverOptions.ForLive() with { Goal = new SolverGoal(SolverGoalKind.MaximizeExpectedQuality) };
        var state = simulator.CreateInitial(7066);
        foreach (var condition in new[] { CraftCondition.Normal, CraftCondition.Good, CraftCondition.Normal })
        {
            state = state with { Condition = condition };
            var result = router.Solve(context, state, options);
            Assert.True(SirenCraftCraftSolver.IsLiveKernelStep(result), result.Reason);
            Assert.True(result.LiveGoalQuality > 0);
            Assert.InRange(result.LiveChoices.Count, 1, 3);
            Assert.Equal(result.RecommendedAction, result.LiveChoices[0].Action);
            Assert.All(result.LiveChoices, option => Assert.True(simulator.CanUseAction(state, option.Action)));
            Assert.Equal(0, result.Trace.CacheHits);
            state = simulator.SimulateDeterministic(state, result.RecommendedAction).State;
        }
    }

    [Fact]
    public void MissionLivePolicy_PreservesProvenFloorWhenAimingHigher()
    {
        var craft = RealRecipeFixtures.Get("r37825 audit Hq0").Craft with
        {
            RecipeId = 38104, ItemId = 52478, ClassJobId = 12, StatCP = 649, StatControl = 5548,
            StatCraftsmanship = 5823, CraftDurability = 55, CraftQualityMax = 21100, CraftProgress = 7600,
            RequireHq = false, RequiredQuality = 10550, LiveQualityTarget = 17935,
        };
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var options = SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) };
        var state = simulator.CreateInitial(0);
        var router = new SolverRouter();
        var result = router.Solve(context, state, options);
        Assert.True(SirenCraftCraftSolver.IsLiveKernelStep(result), result.Reason);
        Assert.InRange(result.LiveGoalQuality!.Value, craft.RequiredQuality, craft.LiveQualityTarget);
        Assert.True(simulator.CanUseAction(state, result.RecommendedAction));

        var preflight = router.Solve(context, state, CraftPreflightEvaluator.CreateOptions(craft, false));
        Assert.Equal(SolverStatus.Solved, preflight.Status);
        for (var i = 0; i < options.MaxDepth && simulator.GetResult(state) == CraftResult.InProgress; i++)
        {
            var next = router.Solve(context, state, options);
            Assert.True(LiveSolverDecision.CanExecute(next, options.Goal), next.Reason);
            Assert.True(simulator.CanUseAction(state, next.RecommendedAction));
            state = simulator.SimulateDeterministic(state, next.RecommendedAction).State;
        }
        Assert.Equal(craft.CraftProgress, state.Progress);
        Assert.True(state.Quality >= craft.RequiredQuality);
    }

    [Fact]
    public void Notebook36116_MatchesSirenBestAtObservedDecisionPoints()
    {
        var craft = RealRecipeFixtures.Get("r37825 audit Hq0").Craft with
        {
            RecipeId = 36116, ItemId = 46038, ClassJobId = 10, StatCP = 664, StatControl = 5568,
            StatCraftsmanship = 5843, CraftQualityMax = 18700, CraftProgress = 9000,
            RequireHq = false, LiveQualityTarget = 18700, HasEnhancedGoodCondition = true,
        };
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var router = new SolverRouter();
        var options = SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft), AllowStochastic = true };
        var first = simulator.CreateInitial(0);
        var second = simulator.SimulateDeterministic(first, CraftAction.Reflect).State with { Condition = CraftCondition.Good };
        var third = simulator.SimulateDeterministic(second, CraftAction.PreciseTouch).State;
        Assert.Equal(1869, third.Quality);
        Assert.Equal(CraftAction.Reflect, router.Solve(context, first, options).RecommendedAction);
        Assert.Equal(CraftAction.PreciseTouch, router.Solve(context, second, options).RecommendedAction);
        Assert.Equal(CraftAction.Veneration, router.Solve(context, third, options).RecommendedAction);
        var fourth = simulator.SimulateDeterministic(third, CraftAction.Veneration).State;
        Assert.Equal(CraftAction.RapidSynthesis, router.Solve(context, fourth, options).RecommendedAction);
    }

    [Fact]
    public void LiveRequest_ObservedGoodConditionIsFedToTheKernel()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var good = simulator.CreateInitial() with { Condition = CraftCondition.Good };
        var options = SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) };

        var result = new SolverRouter().Solve(context, good, options);

        Assert.True(SirenCraftCraftSolver.IsLiveKernelStep(result));
        Assert.Contains(CraftCondition.Good.ToString(), result.Reason!);
    }
}
