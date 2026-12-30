using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Expert recipes (ruri-solver-3): a fixed plan is only reported Solved when it is proven for
/// every condition sequence of the modeled expert matrix. These tests check the proof against
/// sampled condition sequences and the checker's refusals.
/// </summary>
public sealed class ExpertPlanRobustnessTests
{
    private static SolverOptions NodeBounded(SolverGoal goal) => SolverOptions.ForDryRun() with
    {
        Goal = goal,
        TimeBudget = TimeSpan.FromSeconds(60),
        MaxExpandedNodes = 2_000,
    };

    [Theory]
    [MemberData(nameof(RealRecipeFixtures.ExpertCases), MemberType = typeof(RealRecipeFixtures))]
    public void RobustExpertPlan_HoldsUnderSampledConditionSequences(RealRecipeFixtures.Fixture fixture)
    {
        var context = CraftContext.CreateDefault(fixture.Craft);
        Assert.Equal(ConditionTransitionKind.ModeledMatrix, context.Ruleset.ConditionTransitions.Kind);
        var simulator = new CraftSimulator(context);
        var start = simulator.CreateInitial(fixture.StartQuality);
        var goal = SolverGoal.FromCraft(fixture.Craft);
        var target = goal.Kind == SolverGoalKind.MaximizeHqQuality ? fixture.Craft.CraftQualityMax : goal.RequiredQuality;

        var result = new ExactCraftSearchSolver().Solve(context, start, NodeBounded(goal));

        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.Contains("专家配方", result.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(CraftAction.FinalAppraisal, result.PrimaryPlan);

        // The guarantee: the FIXED plan completes with the target under any modeled sequence.
        var random = new Random(20261013);
        for (var episode = 0; episode < 400; episode++)
        {
            var state = start;
            foreach (var action in result.PrimaryPlan)
            {
                if (simulator.GetResult(state) != CraftResult.InProgress)
                    break; // completed early (extra progress); quality is checked below
                Assert.True(simulator.CanUseAction(state, action), $"episode {episode}: {action} illegal");
                var outcomes = simulator.EnumerateOutcomes(state, action);
                Assert.All(outcomes, outcome => Assert.Equal(TransitionStatus.Applied, outcome.Status));
                var roll = random.NextDouble();
                var cumulative = 0d;
                var chosen = outcomes[^1];
                foreach (var outcome in outcomes)
                {
                    cumulative += outcome.Probability;
                    if (roll <= cumulative)
                    {
                        chosen = outcome;
                        break;
                    }
                }

                state = chosen.State;
            }

            Assert.True(state.Progress >= fixture.Craft.CraftProgress, $"episode {episode}: progress {state.Progress}");
            Assert.True(state.Quality >= target, $"episode {episode}: quality {state.Quality} < {target}");
        }
    }

    [Fact]
    public void Router_ExpertHqOrder_UsesProvenFixedPlanBeforeConditionPolicy()
    {
        var fixture = RealRecipeFixtures.Get("r33753 audit Hq0 expert");
        var context = CraftContext.CreateDefault(fixture.Craft);
        var state = new CraftSimulator(context).CreateInitial();
        var goal = SolverGoal.FromCraft(fixture.Craft);

        // The live loop calls expert recipes with AllowStochastic = true.
        var result = new SolverRouter(useSirenCraft: false).Solve(context, state, SolverOptions.ForLive() with
        {
            Goal = goal,
            AllowStochastic = true,
            TimeBudget = TimeSpan.FromSeconds(20),
            MaxExpandedNodes = 2_000,
        });

        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.Equal(ExactCraftSearchSolver.AlgorithmName, result.Trace.Algorithm);
        Assert.NotEqual(CraftAction.None, result.RecommendedAction);
    }

    [Fact]
    public void LiveLoop_ExpertCollectable_ContinuesProvenPlanUnderSampledConditions()
    {
        // Mirrors the live executor: preflight once, then re-solve every observed state with
        // ForLive (AllowStochastic for experts) and only execute Solved recommendations.
        var fixture = RealRecipeFixtures.Get("r34587 audit CollectHigh expert");
        var craft = fixture.Craft;
        var goal = SolverGoal.FromCraft(craft);
        var router = new SolverRouter(useSirenCraft: false);
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var preflight = router.Solve(context, simulator.CreateInitial(fixture.StartQuality), NodeBounded(goal));
        Assert.Equal(SolverStatus.Solved, preflight.Status);

        var random = new Random(7);
        for (var episode = 0; episode < 6; episode++)
        {
            var state = simulator.CreateInitial(fixture.StartQuality);
            var steps = 0;
            while (simulator.GetResult(state) == CraftResult.InProgress)
            {
                Assert.True(steps++ < 100);
                var solve = router.Solve(CraftContext.CreateDefault(craft), state, SolverOptions.ForLive() with
                {
                    Goal = goal,
                    AllowStochastic = true,
                    TimeBudget = TimeSpan.FromSeconds(20),
                    MaxExpandedNodes = 2_000,
                });
                Assert.Equal(SolverStatus.Solved, solve.Status);
                var outcomes = simulator.EnumerateOutcomes(state, solve.RecommendedAction);
                var roll = random.NextDouble();
                var cumulative = 0d;
                var chosen = outcomes[^1];
                foreach (var outcome in outcomes)
                {
                    cumulative += outcome.Probability;
                    if (roll <= cumulative)
                    {
                        chosen = outcome;
                        break;
                    }
                }

                state = chosen.State;
            }

            Assert.True(state.Progress >= craft.CraftProgress);
            Assert.True(state.Quality >= craft.RequiredQuality, $"episode {episode}: quality {state.Quality}");
        }
    }

    [Fact]
    public void Checker_RefusesConditionThatLowersQuality()
    {
        var fixture = RealRecipeFixtures.Get("r33753 audit Hq0 expert");
        var baseContext = CraftContext.CreateDefault(fixture.Craft);
        var effects = baseContext.Ruleset.ConditionEffects;
        var quality = effects.QualityMultipliers.ToDictionary(entry => entry.Key, entry => entry.Value);
        quality[CraftCondition.Sturdy] = 0.9d; // profile 115 reaches Sturdy
        var context = baseContext with
        {
            Ruleset = baseContext.Ruleset with { ConditionEffects = effects with { QualityMultipliers = quality } },
        };
        var model = CompiledCraftModel.Compile(context);
        var start = new CraftSimulator(context).CreateInitial();
        var plan = new[] { model.IndexOf(CraftAction.BasicSynthesis) };

        var reason = ExpertPlanRobustness.WhyNotRobust(model, start, plan, 0);

        Assert.NotNull(reason);
        Assert.Contains("lowers quality", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Checker_RefusesPlanThatMalleableCouldFinishBeforeQuality()
    {
        // Profile 1491 reaches Malleable (progress x1.5). Build a plan that pushes progress
        // close to the maximum, then touches, then finishes: on the nominal path it reaches its
        // quality, but extra progress could end the craft before the touches.
        var craft = RealRecipeFixtures.Get("r33753 audit Hq0 expert").Craft with { ConditionFlags = 1491 };
        var context = CraftContext.CreateDefault(craft);
        var model = CompiledCraftModel.Compile(context);
        var simulator = new CraftSimulator(context);
        var start = simulator.CreateInitial();
        var plan = new List<int> { model.IndexOf(CraftAction.WasteNot2) };
        var state = simulator.SimulateDeterministic(start, CraftAction.WasteNot2).State;
        const CraftAction synthesis = CraftAction.CarefulSynthesis;
        while (true)
        {
            var next = simulator.SimulateDeterministic(state, synthesis).State;
            if (next.Progress >= craft.CraftProgress)
                break;
            var after = simulator.SimulateDeterministic(next, synthesis).State;
            if (after.Progress >= craft.CraftProgress)
                break;
            plan.Add(model.IndexOf(synthesis));
            state = next;
        }

        for (var touch = 0; touch < 2; touch++)
        {
            plan.Add(model.IndexOf(CraftAction.BasicTouch));
            state = simulator.SimulateDeterministic(state, CraftAction.BasicTouch).State;
        }

        while (state.Progress < craft.CraftProgress)
        {
            plan.Add(model.IndexOf(synthesis));
            state = simulator.SimulateDeterministic(state, synthesis).State;
        }

        Assert.True(state.Quality > 0);

        var reason = ExpertPlanRobustness.WhyNotRobust(model, start, plan, state.Quality);

        Assert.NotNull(reason);
        Assert.Contains("finish the craft", reason, StringComparison.Ordinal);
        // Without a quality requirement the same plan is robust (early completion is success).
        Assert.Null(ExpertPlanRobustness.WhyNotRobust(model, start, plan, 0));
    }
}