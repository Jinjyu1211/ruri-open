using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class ExactPlanVerifierTests
{
    private static CraftState Craft(bool expert, bool enhanced, ushort flags) => new()
    {
        StatLevel = 100, StatCraftsmanship = 5845, StatControl = 5442, StatCP = 800,
        CraftLevel = 90, CraftProgress = 100, CraftQualityMax = 8000, CraftDurability = 80,
        CraftProgressDivider = 180, CraftQualityDivider = 180,
        CraftProgressModifier = 100, CraftQualityModifier = 100,
        IsExpert = expert, HasEnhancedGoodCondition = enhanced, ConditionFlags = flags,
        UnlockedManipulation = true, Specialist = true, CanHq = true,
    };

    [Theory]
    [InlineData(false, false, 15, 0)]
    [InlineData(false, true, 15, 2500)]
    [InlineData(true, false, 243, 0)]
    [InlineData(true, true, 1459, 2500)]
    [InlineData(true, false, 1491, 0)]
    public void FactoredProofMatchesFullStateEnumeration(bool expert, bool enhanced, ushort flags, int quality)
    {
        var context = CraftContext.CreateDefault(Craft(expert, enhanced, flags));
        var start = new CraftSimulator(context).CreateInitial(quality);
        CraftAction[] plan = [CraftAction.Observe, CraftAction.Innovation, CraftAction.BasicTouch,
            CraftAction.StandardTouch, CraftAction.AdvancedTouch, CraftAction.MastersMend,
            CraftAction.GreatStrides, CraftAction.BasicTouch, CraftAction.ByregotsBlessing,
            CraftAction.BasicSynthesis];
        var reference = Enumerate(context, start, plan);
        var actual = Verify(context, start, plan, new(SolverGoalKind.CompleteOnly));
        Assert.NotNull(reference.Metrics);
        Assert.NotNull(actual.Metrics);
        Assert.Equal(reference.Metrics.MinQuality, actual.Metrics.MinQuality);
        Assert.Equal(reference.Metrics.MaxQuality, actual.Metrics.MaxQuality);
        Assert.Equal(reference.Metrics.ExpectedQuality, actual.Metrics.ExpectedQuality, 7);
        Assert.Equal(reference.Metrics.HqProbability, actual.Metrics.HqProbability, 9);
        Assert.Equal(reference.Metrics.ExpectedSteps, actual.Metrics.ExpectedSteps, 9);
        Assert.Equal(reference.ExpectedRemainingCp, actual.ExpectedRemainingCp, 7);
        Assert.Equal(reference.ExpectedRemainingDurability, actual.ExpectedRemainingDurability, 7);
        Assert.InRange(Math.Abs(reference.Metrics.ExpectedRemainingCp - actual.Metrics.ExpectedRemainingCp), 0, 1);
        Assert.InRange(Math.Abs(reference.Metrics.ExpectedRemainingDurability - actual.Metrics.ExpectedRemainingDurability), 0, 1);
        Assert.Null(Verify(context, start, plan,
            new(SolverGoalKind.MeetCollectableThreshold, reference.Metrics.MinQuality + 1)).Metrics);
        if (!expert) Assert.True(actual.ExpandedNodes * 3 < reference.ExpandedNodes,
            $"Expected transition sharing: factored={actual.ExpandedNodes}, full={reference.ExpandedNodes}");
    }

    [Theory]
    [InlineData(false, false, 15)]
    [InlineData(false, true, 15)]
    [InlineData(true, false, 243)]
    [InlineData(true, true, 1459)]
    public void QualityFactorizationMatchesSimulatorForEveryLegalAction(bool expert, bool enhanced, ushort flags)
    {
        var context = CraftContext.CreateDefault(Craft(expert, enhanced, flags));
        var simulator = new CraftSimulator(context);
        foreach (var condition in Enum.GetValues<CraftCondition>())
        foreach (var buffed in new[] { false, true })
        {
            var state = simulator.CreateInitial() with
            {
                Condition = condition, PreviousAction = buffed ? CraftAction.Observe : CraftAction.BasicTouch,
                InnerQuietStacks = buffed ? 10 : 3, GreatStridesSteps = buffed ? 3 : 0,
                InnovationSteps = buffed ? 4 : 0, ExpedienceSteps = buffed ? 1 : 0,
                HasHeartAndSoul = buffed, ManipulationSteps = buffed ? 4 : 0,
                WasteNotSteps = buffed ? 2 : 0, HasTrainedPerfection = buffed,
            };
            foreach (var action in simulator.GetLegalActions(state, true))
            foreach (var quality in new[] { 1, 2500, 7999, 8000 })
            {
                var full = simulator.EnumerateOutcomes(state with { Quality = quality }, action);
                var zero = simulator.EnumerateOutcomes(state, action);
                Assert.Equal(zero.Count, full.Count);
                for (var i = 0; i < zero.Count; i++)
                {
                    Assert.Equal(zero[i].Status, full[i].Status);
                    Assert.Equal(zero[i].Probability, full[i].Probability);
                    Assert.Equal(zero[i].State with { Quality = 0 }, full[i].State with { Quality = 0 });
                    Assert.Equal(Math.Min(context.Craft.CraftQualityMax, quality + zero[i].State.Quality), full[i].State.Quality);
                }
            }
        }
    }

    [Fact]
    public void StrictFailureAndBudgetGuardsRemainEnabled()
    {
        var context = CraftContext.CreateDefault(Craft(false, false, 15));
        var state = new CraftSimulator(context).CreateInitial();
        var goal = new SolverGoal(SolverGoalKind.CompleteOnly);
        Assert.Null(Verify(context, state, [CraftAction.RapidSynthesis], goal).Metrics);
        Assert.Null(Verify(context, state, [CraftAction.Observe, CraftAction.PreciseTouch, CraftAction.BasicSynthesis], goal).Metrics);
        Assert.Null(Verify(context, state, [CraftAction.Observe], goal).Metrics);
        Assert.Null(Verify(context, state, [CraftAction.BasicSynthesis], new(SolverGoalKind.MaximizeHqQuality)).Metrics);
        Assert.Null(Verify(context, state, [CraftAction.TrainedEye, CraftAction.BasicSynthesis], goal, 1).Metrics);
        Assert.Null(ExactPlanVerifier.Verify(context, state, [CraftAction.BasicSynthesis], goal,
            1000, Stopwatch.StartNew(), TimeSpan.Zero, default).Metrics);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => ExactPlanVerifier.Verify(context, state,
            [CraftAction.BasicSynthesis], goal, 1000, Stopwatch.StartNew(), TimeSpan.FromSeconds(2), cancel.Token));
    }

    [Fact]
    public void ExcellentToPoorCounterexampleIsStillRejected()
    {
        var context = CraftContext.CreateDefault(Craft(false, true, 15));
        var simulator = new CraftSimulator(context);
        var start = simulator.CreateInitial();
        CraftAction[] plan = [CraftAction.Observe, CraftAction.Observe, CraftAction.BasicTouch, CraftAction.BasicSynthesis];
        var nominal = start;
        foreach (var action in plan) nominal = simulator.SimulateDeterministic(nominal, action).State;
        Assert.Null(Verify(context, start, plan, new(SolverGoalKind.MeetCollectableThreshold, nominal.Quality)).Metrics);
    }

    private static PlanVerification Verify(CraftContext context, StepState start, CraftAction[] plan, SolverGoal goal, int cap = 500_000)
        => ExactPlanVerifier.Verify(context, start, plan, goal, cap, Stopwatch.StartNew(), TimeSpan.FromSeconds(20), default);

    // Deliberately independent, uncompressed reference for differential tests.
    private static PlanVerification Enumerate(CraftContext context, StepState initial, CraftAction[] plan)
    {
        var simulator = new CraftSimulator(context);
        var frontier = new Dictionary<StepState, double> { [initial] = 1d };
        double mass = 0, quality = 0, hq = 0, steps = 0, cp = 0, durability = 0;
        var min = int.MaxValue;
        var max = 0;
        var nodes = 0;
        for (var index = 0; index < plan.Length; index++)
        {
            var next = new Dictionary<StepState, double>();
            foreach (var (state, probability) in frontier)
            {
                nodes++;
                Assert.True(nodes < 2_000_000, "Reference budget exhausted");
                foreach (var outcome in simulator.EnumerateOutcomes(state, plan[index]))
                {
                    if (outcome.Probability <= 0) continue;
                    Assert.Equal(TransitionStatus.Applied, outcome.Status);
                    var child = outcome.State;
                    var weight = probability * outcome.Probability;
                    if (simulator.GetResult(child) == CraftResult.InProgress)
                    {
                        next[child] = next.GetValueOrDefault(child) + weight;
                        continue;
                    }
                    Assert.True(child.Progress >= context.Craft.CraftProgress);
                    mass += weight;
                    quality += weight * child.Quality;
                    hq += weight * (child.Quality >= context.Craft.CraftQualityMax ? 1 : 0);
                    steps += weight * (index + 1);
                    cp += weight * child.RemainingCP;
                    durability += weight * child.Durability;
                    min = Math.Min(min, child.Quality);
                    max = Math.Max(max, child.Quality);
                }
            }
            frontier = next;
        }
        Assert.Empty(frontier);
        Assert.Equal(1, mass, 8);
        return new(new SolverMetrics
        {
            ExpectedQuality = quality / mass, HqProbability = hq / mass, ExpectedSteps = steps / mass,
            MinQuality = min, MaxQuality = max, ExpectedRemainingCp = (int)(cp / mass),
            ExpectedRemainingDurability = (int)(durability / mass),
        }, "reference", nodes)
        {
            ExpectedRemainingCp = cp / mass, ExpectedRemainingDurability = durability / mass,
        };
    }
}
