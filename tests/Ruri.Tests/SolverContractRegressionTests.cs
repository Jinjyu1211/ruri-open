using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Solver contract regression tests: status honesty (TimedOut vs Infeasible vs Solved),
/// plan replay verification, cache-key completeness, job independence, formula order,
/// and expert-condition coverage.
/// </summary>
public sealed class SolverContractRegressionTests
{
    [Fact]
    public void Router_SolvedPlan_AlwaysReplaysToGoal()
    {
        // Every deterministic Solved plan from the router must replay (fresh simulator) to a
        // physically complete, goal-satisfying state. This is a property test over the
        // standard fixtures.
        var fixtures = new[]
        {
            SolverFixtures.LowLevelNormalRecipe,
            SolverFixtures.HighLevelBuffRecipe,
            SolverFixtures.LowLevelNormalRecipe with { RequireHq = true },
            SolverFixtures.LowLevelNormalRecipe with { IsCollectable = true, RequiredQuality = 350 },
        };

        foreach (var craft in fixtures)
        {
            var context = CraftContext.CreateDefault(craft);
            var initial = new CraftSimulator(context).CreateInitial();
            var options = SolverOptions.ForDryRun() with { Goal = SolverGoal.FromCraft(craft) };

            var result = new SolverRouter().Solve(context, initial, options);

            if (result.Status == SolverStatus.Solved)
            {
                var simulator = new CraftSimulator(context);
                var current = initial;
                foreach (var action in result.PrimaryPlan)
                {
                    Assert.True(simulator.CanUseAction(current, action),
                        $"{craft.RecipeId}: {action} unusable at step {current.Index}");
                    current = simulator.SimulateDeterministic(current, action).State;
                }

                Assert.True(current.Progress >= craft.CraftProgress,
                    $"{craft.RecipeId}: replay progress {current.Progress} < target {craft.CraftProgress}; " +
                    $"status={result.Status} algo={result.Trace.Algorithm} goal={options.Goal.Kind} " +
                    $"plan=[{string.Join(",", result.PrimaryPlan)}] replay={{dur={current.Durability} cp={current.RemainingCP}}}");
                Assert.True(HeuristicScorer.GoalSatisfied(current, SolverGoal.FromCraft(craft)),
                    $"{craft.RecipeId}: replay quality {current.Quality} misses the goal");
            }
        }
    }

    [Fact]
    public void Timeout_SmallBudget_IsNeverSolved()
    {
        var craft = SolverFixtures.HighLevelBuffRecipe;
        var context = CraftContext.CreateDefault(craft);
        var initial = new CraftSimulator(context).CreateInitial();
        var options = SolverOptions.ForDryRun() with
        {
            TimeBudget = TimeSpan.FromMilliseconds(1),
            MaxExpandedNodes = 50,
        };

        var result = new DeterministicBeamSearchSolver().Solve(context, initial, options);

        Assert.NotEqual(SolverStatus.Solved, result.Status);
        Assert.True(
            result.Status is SolverStatus.TimedOut or SolverStatus.Partial or SolverStatus.Infeasible,
            $"unexpected status {result.Status}");
    }

    [Fact]
    public void UnknownCondition_IsUnsupportedNotFabricated()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var context = CraftContext.CreateDefault(craft);
        var initial = new CraftSimulator(context).CreateInitial() with { Condition = (CraftCondition)99 };

        var result = new SolverRouter().Solve(context, initial, SolverOptions.ForDryRun());

        Assert.Equal(SolverStatus.Unsupported, result.Status);
        Assert.NotNull(result.Reason);
    }

    [Fact]
    public void DominanceKey_PreservesBuffAndLimitedResourceState()
    {
        // Every field that can influence legality or payoff must be part of the state key:
        // two states differing in ANY single field must produce different keys.
        var baseState = new CraftSimulator(CraftContext.CreateDefault(SolverFixtures.HighLevelBuffRecipe))
            .CreateInitial() with
        {
            InnerQuietStacks = 3,
            WasteNotSteps = 4,
            ManipulationSteps = 5,
            VenerationSteps = 3,
            InnovationSteps = 3,
            GreatStridesSteps = 2,
            FinalAppraisalSteps = 4,
            MuscleMemorySteps = 4,
            CarefulObservationLeft = 2,
            HeartAndSoulAvailable = true,
            HasHeartAndSoul = true,
            TrainedPerfectionAvailable = true,
            HasTrainedPerfection = true,
            QuickInnovationAvailable = true,
            ExpedienceSteps = 1,
            PreviousAction = CraftAction.BasicTouch,
        };

        var mutations = new (string Name, Func<StepState, StepState> Apply)[]
        {
            ("Index", s => s with { Index = s.Index + 1 }),
            ("Durability", s => s with { Durability = s.Durability + 1 }),
            ("Progress", s => s with { Progress = s.Progress + 1 }),
            ("Quality", s => s with { Quality = s.Quality + 1 }),
            ("RemainingCP", s => s with { RemainingCP = s.RemainingCP + 1 }),
            ("Condition", s => s with { Condition = CraftCondition.Good }),
            ("CarefulObservationLeft", s => s with { CarefulObservationLeft = s.CarefulObservationLeft - 1 }),
            ("HeartAndSoulAvailable", s => s with { HeartAndSoulAvailable = false }),
            ("HasHeartAndSoul", s => s with { HasHeartAndSoul = false }),
            ("TrainedPerfectionAvailable", s => s with { TrainedPerfectionAvailable = false }),
            ("HasTrainedPerfection", s => s with { HasTrainedPerfection = false }),
            ("QuickInnovationAvailable", s => s with { QuickInnovationAvailable = false }),
            ("ExpedienceSteps", s => s with { ExpedienceSteps = 0 }),
            ("PreviousAction", s => s with { PreviousAction = CraftAction.InnerQuiet }),
            ("WasteNotSteps", s => s with { WasteNotSteps = s.WasteNotSteps - 1 }),
            ("ManipulationSteps", s => s with { ManipulationSteps = s.ManipulationSteps - 1 }),
            ("InnerQuietStacks", s => s with { InnerQuietStacks = s.InnerQuietStacks - 1 }),
            ("VenerationSteps", s => s with { VenerationSteps = s.VenerationSteps - 1 }),
            ("InnovationSteps", s => s with { InnovationSteps = s.InnovationSteps - 1 }),
            ("GreatStridesSteps", s => s with { GreatStridesSteps = s.GreatStridesSteps - 1 }),
            ("FinalAppraisalSteps", s => s with { FinalAppraisalSteps = s.FinalAppraisalSteps - 1 }),
            ("MuscleMemorySteps", s => s with { MuscleMemorySteps = s.MuscleMemorySteps - 1 }),
        };

        var baseKey = CraftStateKey.From(baseState);
        foreach (var (name, apply) in mutations)
        {
            var mutated = apply(baseState);
            Assert.NotEqual(baseKey, CraftStateKey.From(mutated));
        }
    }

    [Fact]
    public void AllCraftingJobs_UseSameRulesWithoutJobSpecificHardcode()
    {
        // The ruleset must not branch on the class-job id: the legal action set for the same
        // state is identical for every crafting job 8..15.
        var baseCraft = SolverFixtures.LowLevelNormalRecipe;
        IReadOnlyList<CraftAction>? reference = null;
        var initial = new CraftSimulator(CraftContext.CreateDefault(baseCraft)).CreateInitial();

        for (uint job = 8; job <= 15; job++)
        {
            var context = CraftContext.CreateDefault(baseCraft with { ClassJobId = job });
            var actions = new CraftSimulator(context).GetLegalActions(initial, includeStochastic: false);
            if (reference == null)
            {
                reference = actions;
            }
            else
            {
                Assert.Equal(reference, actions);
            }
        }
    }

    [Fact]
    public void ExpertPolicy_CoversEveryModeledConditionBranch()
    {
        var context = new CraftContext(
            SolverFixtures.ExpertConditionRecipe,
            CraftRuleset.Current with { ConditionTransitions = ConditionTransitionModel.ExpertModeled() });
        var simulator = new CraftSimulator(context);
        var options = new SolverOptions
        {
            Goal = SolverGoal.FromCraft(context.Craft),
            RiskProfile = RiskProfile.Conservative,
            BeamWidth = 10,
            MaxExpandedNodes = 12_000,
            TimeBudget = TimeSpan.FromSeconds(4),
            ExpertTreeMaxDepth = 2,
            ExpertTreeMaxNodes = 24,
        };
        var result = new ExpertPolicySolver().Solve(context, simulator.CreateInitial(), options);

        Assert.True(result.Status is SolverStatus.Solved or SolverStatus.Partial, result.Reason);
        Assert.NotNull(result.PolicyTree);

        // Every tree node's condition must be one the modeled matrix actually defines.
        var modeled = ConditionTransitionModel.ExpertRows.Keys.ToHashSet();
        var conditions = new HashSet<CraftCondition>();
        void Walk(PolicyNode node)
        {
            conditions.Add(node.State.Condition);
            foreach (var child in node.Children)
                Walk(child);
        }

        foreach (var child in result.PolicyTree!.Children)
            Walk(child);

        Assert.NotEmpty(conditions);
        Assert.All(conditions, condition => Assert.Contains(condition, modeled));
    }

    [Fact]
    public void Prediction_ProgressMultipliersFollowFormulaOrder()
    {
        // Formula-order check with the Recipe 37825 stats (craftsmanship 5865, divider 100):
        // base progress = floor(5865×10/100 + 2) = 588; each gain = floor(base × potency ×
        // buff multipliers / 100), floored exactly once at the end.
        var craft = Recipe37825Fixture();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var initial = simulator.CreateInitial();

        var basicGain = simulator.SimulateDeterministic(initial, CraftAction.BasicSynthesis).State.Progress;
        Assert.Equal(705, basicGain); // floor(588 × 1.2)
        Assert.Equal(1764, simulator.SimulateDeterministic(initial, CraftAction.MuscleMemory).State.Progress); // ×3.0
        Assert.Equal(2116, simulator.SimulateDeterministic(initial, CraftAction.Groundwork).State.Progress); // ×3.6

        // Veneration multiplies the next progress action by 1.5.
        var venerated = simulator.SimulateDeterministic(initial, CraftAction.Veneration).State;
        Assert.Equal(1058, simulator.SimulateDeterministic(venerated, CraftAction.BasicSynthesis).State.Progress); // ×1.5

        // Muscle Memory buff doubles progress actions while it lasts. The buffed state already
        // carries the Muscle Memory gain, so assert the delta of the next action; the engine
        // floors exactly once at the end: floor(588 × 1.2 × 2.0) = 1411.
        var buffed = simulator.SimulateDeterministic(initial, CraftAction.MuscleMemory).State;
        var buffedAfter = simulator.SimulateDeterministic(buffed, CraftAction.BasicSynthesis).State;
        Assert.Equal(1411, buffedAfter.Progress - buffed.Progress); // ×2.0
    }

    [Fact]
    public void Prediction_QualityMultipliersFollowFormulaOrder()
    {
        // base quality = floor(5462×10/100 + 35) = 581; each gain = floor(base × potency ×
        // IQ × condition × buff multipliers / 100).
        var craft = Recipe37825Fixture();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var initial = simulator.CreateInitial();

        var touchGain = simulator.SimulateDeterministic(initial, CraftAction.BasicTouch).State.Quality;
        Assert.Equal(581, touchGain); // potency 1.0

        // A successful touch grants one Inner Quiet stack: the following touch uses ×1.1.
        var withIq = simulator.SimulateDeterministic(initial, CraftAction.BasicTouch).State;
        Assert.Equal(1, withIq.InnerQuietStacks);
        var secondTouch = simulator.SimulateDeterministic(withIq, CraftAction.BasicTouch).State;
        Assert.Equal(639, secondTouch.Quality - withIq.Quality); // ×1.1

        // Innovation: ×1.5.
        var innovated = simulator.SimulateDeterministic(initial, CraftAction.Innovation).State;
        Assert.Equal(871, simulator.SimulateDeterministic(innovated, CraftAction.BasicTouch).State.Quality); // ×1.5

        // Excellent condition: ×4.
        var excellent = initial with { Condition = CraftCondition.Excellent };
        Assert.Equal(2324, simulator.SimulateDeterministic(excellent, CraftAction.BasicTouch).State.Quality); // ×4
    }

    [Fact]
    public void CacheKey_DistinguishesBudgetMarginAndCanHq()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var context = CraftContext.CreateDefault(craft);
        var initial = new CraftSimulator(context).CreateInitial();
        var options = SolverOptions.ForDryRun();

        var baseKey = SolverCache.BuildKey(context, initial, options, "A");
        Assert.NotEqual(baseKey, SolverCache.BuildKey(context, initial, options with { TimeBudget = TimeSpan.FromSeconds(1) }, "A"));
        Assert.NotEqual(baseKey, SolverCache.BuildKey(context, initial, options with { PreferCompletionMargin = true }, "A"));
        Assert.NotEqual(baseKey, SolverCache.BuildKey(context, initial, options with { MonteCarloRounds = 100 }, "A"));
        // Determinism sanity: identical inputs must produce the identical key.
        Assert.Equal(baseKey, SolverCache.BuildKey(context, initial, options, "A"));
        Assert.NotEqual(
            baseKey,
            SolverCache.BuildKey(CraftContext.CreateDefault(craft with { CanHq = !craft.CanHq }), initial, options, "A"));
    }

    [Fact]
    public async Task DryRun_HqOrder_PlansQualityNotProgress()
    {
        // 2026-10-13 (exact search, ruri-solver-3): this fixture's HQ target (800 quality with
        // 200 CP at level 50) is now PROVEN unreachable by the admissible relaxation. Before, the
        // bounded search only ran out of budget and the dry run executed a doomed quality prefix.
        // The dry run must now fail without executing anything, citing the proof; the only cached
        // entry is that final proof (never a partial preview).
        var craft = SolverFixtures.LowLevelNormalRecipe with { RequireHq = true };
        var cache = new SolverCache();
        var executor = new Crafting.Execution.CraftingExecutor(
            new SolverRouter(cache),
            new SolverContractNullLogger());
        var result = await executor.ExecuteDryRunAsync(craft, 0);

        Assert.False(result.Success);
        Assert.Empty(result.ActionLog);
        Assert.Contains("Infeasible", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("not reachable", result.ErrorMessage, StringComparison.Ordinal);
        Assert.True(cache.Count <= 1);

        // A reachable HQ target on the same recipe must plan quality and finish at max quality.
        var feasible = craft with { CraftQualityMax = 200 };
        var feasibleResult = await new Crafting.Execution.CraftingExecutor(
            new SolverRouter(),
            new SolverContractNullLogger()).ExecuteDryRunAsync(feasible, 0);
        Assert.True(feasibleResult.Success, feasibleResult.ErrorMessage);
        Assert.Equal(CraftResult.SucceededMaxQuality, feasibleResult.Result);
        Assert.Contains(feasibleResult.ActionLog, entry => entry.Action is
            CraftAction.BasicTouch or CraftAction.StandardTouch or CraftAction.ByregotsBlessing
            or CraftAction.PrudentTouch or CraftAction.AdvancedTouch or CraftAction.PreparatoryTouch);
    }

    private static CraftState Recipe37825Fixture() => new()
    {
        ItemId = 49240,
        RecipeId = 37825,
        ClassJobId = 8,
        StatCraftsmanship = 5865,
        StatControl = 5462,
        StatCP = 664,
        StatLevel = 100,
        UnlockedManipulation = true,
        Specialist = false,
        CraftLevel = 100,
        CraftDurability = 70,
        CraftProgress = 10040,
        CraftQualityMax = 21200,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
        CanHq = true,
        RequireHq = true,
        IsExpert = false,
        IsCollectable = false,
        RequiredQuality = 0,
    };
}

internal sealed class SolverContractNullLogger : ILogger
{
    public void Debug(string message) { }
    public void Information(string message) { }
    public void Warning(string message) { }
    public void Error(string message) { }
    public void Error(Exception ex, string message) { }
}
