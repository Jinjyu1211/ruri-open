using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class LiveFallbackRecoveryTests
{
    // CN Lumina Recipe 36086 / RecipeLevelTable 740, observed 2026-09-15 23:52.
    private static CraftState ObservedRecipe => new()
    {
        RecipeId = 36086, ItemId = 46008, ClassJobId = 15,
        StatCraftsmanship = 5865, StatControl = 5577, StatCP = 791, StatLevel = 100,
        CraftLevel = 100, CraftDurability = 70, CraftProgress = 9000, CraftQualityMax = 18700,
        CraftProgressDivider = 170, CraftProgressModifier = 90,
        CraftQualityDivider = 150, CraftQualityModifier = 75,
        CanHq = true, RequireHq = true, UnlockedManipulation = true, ConditionFlags = 15,
    };

    [Theory]
    [InlineData(19, 5052, 50, 154, 5, 2, CraftCondition.Normal, 3)]
    [InlineData(20, 6736, 40, 136, 4, 1, CraftCondition.Good, 2)]
    public void ObservedQualityJustReached_FinishesWithoutUnnecessaryBuffs(
        int index, int progress, int durability, int cp, int wasteNot, int veneration,
        CraftCondition condition, int maxActions)
    {
        var craft = ObservedRecipe;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var state = simulator.CreateInitial(18700) with
        {
            Index = index, Progress = progress, Durability = durability, RemainingCP = cp,
            WasteNotSteps = wasteNot, VenerationSteps = veneration,
            InnerQuietStacks = 10, Condition = condition,
        };
        var result = new SolverRouter(useSirenCraft: false).Solve(context, state,
            SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) });
        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.Equal("ReliableFinish+ExactOutcomeVerification", result.Trace.Algorithm);
        Assert.InRange(result.PrimaryPlan.Count, 1, maxActions);
        Assert.DoesNotContain(CraftAction.FinalAppraisal, result.PrimaryPlan);
        Assert.DoesNotContain(CraftAction.Manipulation, result.PrimaryPlan);
        ReplayMeetsGoal(simulator, state, result.PrimaryPlan, 18700);
    }

    [Theory]
    [InlineData(136, 0, 4)]
    [InlineData(4, 0, 5)]
    [InlineData(3, 5, 6)]
    public void ObservedFullQuality_UsesVerifiedFinishInsteadOfBuffLoop(int cp, int finalAppraisal, int maxActions)
    {
        var craft = ObservedRecipe;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var router = new SolverRouter(useSirenCraft: false);
        var state = simulator.CreateInitial(18700) with
        {
            Index = 23, Progress = 6736, Durability = 50, RemainingCP = cp,
            InnerQuietStacks = 10, VenerationSteps = 4, WasteNotSteps = 1,
            ManipulationSteps = 6, FinalAppraisalSteps = finalAppraisal,
        };
        var options = SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) };
        var actions = 0;
        while (simulator.GetResult(state) == CraftResult.InProgress && actions < maxActions)
        {
            var result = router.Solve(context, state, options);
            Assert.Equal(SolverStatus.Solved, result.Status);
            Assert.Equal("ReliableFinish+ExactOutcomeVerification", result.Trace.Algorithm);
            Assert.Equal(1d, result.Metrics.CompletionProbability);
            Assert.Equal(1d, result.Metrics.ThresholdProbability);
            Assert.DoesNotContain(CraftAction.FinalAppraisal, result.PrimaryPlan);
            Assert.DoesNotContain(CraftAction.Manipulation, result.PrimaryPlan);
            Assert.DoesNotContain(CraftAction.Veneration, result.PrimaryPlan);
            ReplayMeetsGoal(simulator, state, result.PrimaryPlan, craft.CraftQualityMax);
            state = simulator.SimulateDeterministic(state, result.RecommendedAction).State;
            actions++;
        }
        Assert.Equal(CraftResult.SucceededMaxQuality, simulator.GetResult(state));
    }

    [Fact]
    public async Task ObservedPreflightRoute_IsReusedAtEveryLiveStep()
    {
        var craft = ObservedRecipe;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var router = new SolverRouter(useSirenCraft: false);
        var preflight = await new CraftPreflightEvaluator(router).EvaluateAsync(craft, 9350);
        Assert.True(preflight.Success, preflight.Detail);
        var state = simulator.CreateInitial(9350);
        var options = SolverOptions.ForLive() with
        {
            Goal = SolverGoal.FromCraft(craft),
            MaxExpandedNodes = 0, // Proves recovery does not depend on a second search completing.
        };
        var actions = 0;
        while (simulator.GetResult(state) == CraftResult.InProgress && actions < 64)
        {
            var result = await router.SolveAsync(context, state, options, CancellationToken.None);
            Assert.Equal(SolverStatus.Solved, result.Status);
            Assert.Contains("VerifiedContinuation", result.Trace.Algorithm);
            Assert.True(simulator.CanUseAction(state, result.RecommendedAction));
            ReplayMeetsGoal(simulator, state, result.PrimaryPlan, craft.CraftQualityMax);
            state = simulator.SimulateDeterministic(state, result.RecommendedAction).State;
            actions++;
        }
        Assert.Equal(CraftResult.SucceededMaxQuality, simulator.GetResult(state));
        Assert.InRange(actions, 1, 64);
    }

    [Fact]
    public void WithoutPreflight_ShortSearch_RecoversWithConventionalQualityFirstSearch()
    {
        var craft = ObservedRecipe;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var state = simulator.CreateInitial(9350);
        var options = SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft), MaxExpandedNodes = 0 };
        var router = new SolverRouter(useSirenCraft: false);
        var result = router.Solve(context, state, options);
        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.Contains("传统算法恢复搜索", result.Reason);
        // ruri-solver-3: the recovery search tries the exact branch-and-bound before the
        // reference quality-first search; either non-model algorithm is a valid recovery.
        Assert.Contains(result.Trace.Algorithm, new[] { ExactCraftSearchSolver.AlgorithmName, "GlobalParetoSearch" });
        ReplayMeetsGoal(simulator, state, result.PrimaryPlan, craft.CraftQualityMax);
    }

    [Theory]
    [InlineData("cp")]
    [InlineData("durability")]
    [InlineData("quality")]
    [InlineData("limited_skill")]
    [InlineData("stats")]
    [InlineData("recipe")]
    [InlineData("rules")]
    [InlineData("goal")]
    public async Task ChangedInput_IsNeverGivenTheOldUnverifiedContinuation(string change)
    {
        var craft = ObservedRecipe;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var router = new SolverRouter(useSirenCraft: false);
        Assert.True((await new CraftPreflightEvaluator(router).EvaluateAsync(craft, 9350)).Success);
        var state = simulator.CreateInitial(9350);
        var options = SolverOptions.ForLive() with
        {
            Goal = SolverGoal.FromCraft(craft), MaxExpandedNodes = 0,
            PreferCompletionMargin = false, // No secondary search in this negative replay test.
        };
        switch (change)
        {
            case "cp": state = state with { RemainingCP = 0 }; break;
            case "durability": state = state with { Durability = 1 }; break;
            case "quality": state = state with { Quality = 0 }; break;
            case "limited_skill":
                state = state with { TrainedPerfectionAvailable = false };
                break;
            case "stats": context = context with { Craft = craft with { StatControl = 1 } }; break;
            case "recipe": context = context with { Craft = craft with { RecipeId = 99999 } }; break;
            case "rules": context = context with { Ruleset = context.Ruleset with { AlgorithmVersion = "changed" } }; break;
            case "goal": options = options with { Goal = new(SolverGoalKind.MeetCollectableThreshold, 18700) }; break;
        }
        var result = router.Solve(context, state, options);
        Assert.DoesNotContain("VerifiedContinuation", result.Trace.Algorithm);
        if (result.Status == SolverStatus.Solved)
            ReplayMeetsGoal(new CraftSimulator(context), state, result.PrimaryPlan, options.Goal.RequiredQuality);
    }

    [Fact]
    public async Task FavorableObservedQuality_ReplaysSuffixAndRecomputesMetrics()
    {
        var craft = ObservedRecipe;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var router = new SolverRouter(useSirenCraft: false);
        Assert.True((await new CraftPreflightEvaluator(router).EvaluateAsync(craft, 9350)).Success);
        var state = simulator.CreateInitial(10000) with { Condition = CraftCondition.Good };
        var result = router.Solve(context, state, SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) });
        Assert.Contains("VerifiedContinuation", result.Trace.Algorithm);
        var final = ReplayMeetsGoal(simulator, state, result.PrimaryPlan, craft.CraftQualityMax);
        Assert.Equal(final.Quality, result.Metrics.MinQuality);
        Assert.Equal(final.RemainingCP, result.Metrics.ExpectedRemainingCp);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IndependentlyCreatedRulesets_ReuseByFingerprintNotDictionaryIdentity(bool enhancedTool)
    {
        var craft = enhancedTool ? ObservedRecipe with { HasEnhancedGoodCondition = true }
            : SolverFixtures.LowLevelNormalRecipe with { RequireHq = true, CraftQualityMax = 100 };
        var router = new SolverRouter(useSirenCraft: false);
        var quality = enhancedTool ? 9350 : 100;
        var preflight = await new CraftPreflightEvaluator(router).EvaluateAsync(craft, quality);
        Assert.True(preflight.Success, preflight.Detail);
        var context = CraftContext.CreateDefault(craft);
        var state = new CraftSimulator(context).CreateInitial(quality);
        var result = router.Solve(context, state, SolverOptions.ForLive() with
        { Goal = SolverGoal.FromCraft(craft), MaxExpandedNodes = 0 });
        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.Contains("VerifiedContinuation", result.Trace.Algorithm);
        ReplayMeetsGoal(new CraftSimulator(context), state, result.PrimaryPlan, craft.CraftQualityMax);
    }

    [Fact]
    public async Task CancelledLiveSolve_DoesNotExecuteRememberedPlan()
    {
        var craft = ObservedRecipe;
        var context = CraftContext.CreateDefault(craft);
        var router = new SolverRouter(useSirenCraft: false);
        Assert.True((await new CraftPreflightEvaluator(router).EvaluateAsync(craft, 9350)).Success);
        var result = await router.SolveAsync(context, new CraftSimulator(context).CreateInitial(9350),
            SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) }, new CancellationToken(true));
        Assert.Equal(SolverStatus.Cancelled, result.Status);
        Assert.Equal(CraftAction.None, result.RecommendedAction);
    }

    [Fact]
    public void TruncatedQualityFailure_IsNotCachedAsAFinalAnswer()
    {
        var context = CraftContext.CreateDefault(ObservedRecipe);
        var initial = new CraftSimulator(context).CreateInitial(9350);
        var options = SolverOptions.ForLive() with
        { Goal = SolverGoal.FromCraft(context.Craft), EnableLiveRecovery = false, MaxExpandedNodes = 0 };
        var router = new SolverRouter(useSirenCraft: false);
        var result = router.Solve(context, initial, options);
        Assert.True(result.Status is SolverStatus.Partial or SolverStatus.TimedOut, result.Status.ToString());
        Assert.Equal(0, router.Cache.Count);
        Assert.Equal(0, router.Solve(context, initial, options).Trace.CacheHits);
    }

    [Fact]
    public void LiveRecoveryFlag_HasSeparateCacheIdentity()
    {
        var context = CraftContext.CreateDefault(ObservedRecipe);
        var state = new CraftSimulator(context).CreateInitial(9350);
        var options = SolverOptions.ForLive();
        Assert.NotEqual(SolverCache.BuildKey(context, state, options, "test"),
            SolverCache.BuildKey(context, state, options with { EnableLiveRecovery = false }, "test"));
    }

    private static StepState ReplayMeetsGoal(CraftSimulator simulator, StepState state,
        IReadOnlyList<CraftAction> plan, int quality)
    {
        Assert.NotEmpty(plan);
        foreach (var action in plan)
        {
            Assert.True(simulator.CanUseAction(state, action), action.ToString());
            state = simulator.SimulateDeterministic(state, action).State;
        }
        Assert.True(state.Progress >= simulator.Context.Craft.CraftProgress);
        Assert.True(state.Quality >= quality, $"{state.Quality}/{quality}");
        return state;
    }
}
