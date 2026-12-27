using System;
using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class CraftRulesetTests
{
    [Theory]
    [InlineData(CraftAction.Reflect, 69, 6, 10, 0, 0, 0, 300)]
    [InlineData(CraftAction.PreparatoryTouch, 71, 40, 20, 0, 0, 0, 200)]
    [InlineData(CraftAction.DelicateSynthesis, 76, 32, 10, 100, 150, 94, 100)]
    [InlineData(CraftAction.TrainedEye, 80, 250, 10, 0, 0, 0, 0)]
    [InlineData(CraftAction.RefinedTouch, 92, 24, 10, 0, 0, 0, 100)]
    [InlineData(CraftAction.QuickInnovation, 96, 0, 0, 0, 0, 0, 0)]
    [InlineData(CraftAction.ImmaculateMend, 98, 112, 0, 0, 0, 0, 0)]
    public void CurrentClientGeneralActions_HaveVerifiedRuleData(
        CraftAction action,
        int level,
        int cp,
        int durability,
        int progress,
        int upgradedProgress,
        int progressUpgradeLevel,
        int quality)
    {
        var definition = Assert.Contains(action, CraftRuleset.Current.Actions);
        Assert.Equal(level, definition.MinimumLevel);
        Assert.Equal(cp, definition.CpCost);
        Assert.Equal(durability, definition.DurabilityCost);
        Assert.Equal(progress, definition.ProgressPotency);
        Assert.Equal(upgradedProgress, definition.ProgressPotencyUpgraded);
        Assert.Equal(progressUpgradeLevel, definition.ProgressPotencyUpgradeLevel);
        Assert.Equal(quality, definition.QualityPotency);
    }

    [Fact]
    public void CurrentRuleset_HasStableNonEmptyFingerprint()
    {
        var ruleset = CraftRuleset.Current;
        Assert.False(string.IsNullOrWhiteSpace(ruleset.Version.Fingerprint));
        Assert.Equal(64, ruleset.Version.Fingerprint.Length);
        Assert.Equal("ruri", ruleset.Version.Id);
    }

    [Fact]
    public void Fingerprint_ChangesWhenActionNumbersChange()
    {
        var baseline = CraftRuleset.Current;
        var modified = CraftRuleset.Create(
            baseline.Actions.ToDictionary(
                pair => pair.Key,
                pair => pair.Key == CraftAction.CarefulSynthesis
                    ? pair.Value with { ProgressPotency = 999 }
                    : pair.Value),
            baseline.Formulas,
            baseline.ConditionEffects,
            baseline.ConditionTransitions,
            baseline.ValidatedFields,
            baseline.PendingValidationFields);
        Assert.NotEqual(baseline.Version.Fingerprint, modified.Version.Fingerprint);
    }

    [Fact]
    public void Fingerprint_ChangesWhenFormulaConfigChanges()
    {
        var baseline = CraftRuleset.Current;
        var modified = CraftRuleset.Create(
            baseline.Actions,
            baseline.Formulas with { VenerationMultiplier = 0.25d },
            baseline.ConditionEffects,
            baseline.ConditionTransitions,
            baseline.ValidatedFields,
            baseline.PendingValidationFields);
        Assert.NotEqual(baseline.Version.Fingerprint, modified.Version.Fingerprint);
    }

    [Fact]
    public void AllSupportedActions_AreDefinedWithSaneValues()
    {
        var ruleset = CraftRuleset.Current;
        var supported = new[]
        {
            CraftAction.BasicSynthesis,
            CraftAction.CarefulSynthesis,
            CraftAction.RapidSynthesis,
            CraftAction.MuscleMemory,
            CraftAction.Groundwork,
            CraftAction.Groundwork2,
            CraftAction.IntensiveSynthesis,
            CraftAction.PrudentSynthesis,
            CraftAction.FocusedSynthesis,
            CraftAction.BasicTouch,
            CraftAction.StandardTouch,
            CraftAction.AdvancedTouch,
            CraftAction.HastyTouch,
            CraftAction.DaringTouch,
            CraftAction.ByregotsBlessing,
            CraftAction.PreciseTouch,
            CraftAction.PatientTouch,
            CraftAction.PrudentTouch,
            CraftAction.FocusedTouch,
            CraftAction.TrainedFinesse,
            CraftAction.TricksOfTheTrade,
            CraftAction.MastersMend,
            CraftAction.WasteNot,
            CraftAction.WasteNot2,
            CraftAction.Manipulation,
            CraftAction.InnerQuiet,
            CraftAction.Veneration,
            CraftAction.Innovation,
            CraftAction.GreatStrides,
            CraftAction.Observe,
            CraftAction.FocusedObserve,
            CraftAction.HeartAndSoul,
            CraftAction.CarefulObservation,
            CraftAction.TrainedPerfection,
            CraftAction.FinalAppraisal,
            CraftAction.RemoveFinalAppraisal,
        };

        foreach (var action in supported)
        {
            Assert.True(ruleset.TryGet(action, out var definition), $"{action} is missing");
            Assert.True(definition.MinimumLevel >= 1, $"{action} level");
            Assert.True(definition.CpCost >= 0, $"{action} cp");
            Assert.True(definition.DurabilityCost >= 0, $"{action} durability");
            Assert.True(definition.SuccessRate is > 0d and <= 1d, $"{action} success");
        }
    }

    [Fact]
    public void StochasticActions_AreMarkedStochastic()
    {
        var ruleset = CraftRuleset.Current;
        Assert.True(ruleset.Actions[CraftAction.RapidSynthesis].IsStochastic);
        Assert.True(ruleset.Actions[CraftAction.HastyTouch].IsStochastic);
        Assert.True(ruleset.Actions[CraftAction.DaringTouch].IsStochastic);
        Assert.True(ruleset.Actions[CraftAction.PatientTouch].IsStochastic);
        Assert.False(ruleset.Actions[CraftAction.BasicTouch].IsStochastic);
        Assert.False(ruleset.Actions[CraftAction.CarefulSynthesis].IsStochastic);
    }

    [Fact]
    public void CurrentClient_RapidHastyAndDaringValues_AreLocked()
    {
        var ruleset = CraftRuleset.Current;

        var rapid = ruleset.Actions[CraftAction.RapidSynthesis];
        Assert.Equal(250, rapid.ProgressPotencyAtLevel(62));
        Assert.Equal(500, rapid.ProgressPotencyAtLevel(63));
        Assert.Equal(0.5d, rapid.SuccessRateAtLevel(100), 9);

        var hasty = ruleset.Actions[CraftAction.HastyTouch];
        Assert.Equal(100, hasty.QualityPotency);
        Assert.Equal(0.6d, hasty.SuccessRateAtLevel(9), 9);
        Assert.Equal(0.6d, hasty.SuccessRateAtLevel(100), 9);

        var daring = ruleset.Actions[CraftAction.DaringTouch];
        Assert.Equal(96, daring.MinimumLevel);
        Assert.Equal(0, daring.CpCost);
        Assert.Equal(10, daring.DurabilityCost);
        Assert.Equal(150, daring.QualityPotency);
        Assert.Equal(0.6d, daring.SuccessRateAtLevel(100), 9);
    }

    [Fact]
    public void ConditionModel_NonExpertCycleIsDeterministic()
    {
        var transitions = ConditionTransitionModel.NonExpert();
        Assert.Equal(ConditionTransitionKind.DeterministicCycle, transitions.Kind);

        Assert.Equal(CraftCondition.Normal, ConditionEffectModel.NextDeterministic(CraftCondition.Good, false));
        Assert.Equal(CraftCondition.Poor, ConditionEffectModel.NextDeterministic(CraftCondition.Excellent, false));
        Assert.Equal(CraftCondition.Normal, ConditionEffectModel.NextDeterministic(CraftCondition.Poor, false));
        Assert.Equal(CraftCondition.Good, ConditionEffectModel.NextDeterministic(CraftCondition.GoodOmen, false));
        Assert.Equal(CraftCondition.Sturdy, ConditionEffectModel.NextDeterministic(CraftCondition.Robust, false));
        Assert.Equal(CraftCondition.Normal, ConditionEffectModel.NextDeterministic(CraftCondition.Normal, false));
        // No-step actions keep the current condition.
        Assert.Equal(CraftCondition.Excellent, ConditionEffectModel.NextDeterministic(CraftCondition.Excellent, true));
    }

    [Fact]
    public void ExpertTransitionRows_EachSumToOne()
    {
        foreach (var condition in Enum.GetValues<CraftCondition>())
        {
            var row = ConditionTransitionModel.ExpertRows[condition];
            var total = row.Sum(entry => entry.Probability);
            Assert.Equal(1d, total, 9);
        }
    }

    [Fact]
    public void NonExpertConditionOdds_UseTheLevel63Boundary()
    {
        var low = ConditionTransitionModel.NonExpert(62)
            .EnumerateNextConditions(CraftCondition.Normal);
        var high = ConditionTransitionModel.NonExpert(63)
            .EnumerateNextConditions(CraftCondition.Normal);

        Assert.NotNull(low);
        Assert.NotNull(high);
        Assert.Equal(0.76d, ProbabilityOf(low!, CraftCondition.Normal), 9);
        Assert.Equal(0.20d, ProbabilityOf(low!, CraftCondition.Good), 9);
        Assert.Equal(0.04d, ProbabilityOf(low!, CraftCondition.Excellent), 9);
        Assert.Equal(0.71d, ProbabilityOf(high!, CraftCondition.Normal), 9);
        Assert.Equal(0.25d, ProbabilityOf(high!, CraftCondition.Good), 9);
        Assert.Equal(0.04d, ProbabilityOf(high!, CraftCondition.Excellent), 9);
    }

    [Fact]
    public void ExpertConditionsFlag1491_UsesTheMeasuredProfileAndForcedEdges()
    {
        var transitions = ConditionTransitionModel.ExpertModeled(1491);
        var row = transitions.EnumerateNextConditions(CraftCondition.Normal);

        Assert.Equal(ConditionTransitionKind.ModeledMatrix, transitions.Kind);
        Assert.Equal((ushort?)1491, transitions.ConditionsFlag);
        Assert.NotNull(row);
        Assert.Equal(0.25d, ProbabilityOf(row!, CraftCondition.Normal), 9);
        Assert.Equal(0.17d, ProbabilityOf(row!, CraftCondition.Good), 9);
        Assert.Equal(0.12d, ProbabilityOf(row!, CraftCondition.Centered), 9);
        Assert.Equal(0.11d, ProbabilityOf(row!, CraftCondition.Pliant), 9);
        Assert.Equal(0.15d, ProbabilityOf(row!, CraftCondition.Malleable), 9);
        Assert.Equal(0.10d, ProbabilityOf(row!, CraftCondition.Primed), 9);
        Assert.Equal(0.10d, ProbabilityOf(row!, CraftCondition.Robust), 9);
        Assert.Equal(0d, ProbabilityOf(row!, CraftCondition.Sturdy), 9);

        var goodOmen = transitions.EnumerateNextConditions(CraftCondition.GoodOmen);
        var robust = transitions.EnumerateNextConditions(CraftCondition.Robust);
        Assert.NotNull(goodOmen);
        Assert.NotNull(robust);
        var goodOmenEdge = Assert.Single(goodOmen!);
        Assert.Equal(CraftCondition.Good, goodOmenEdge.Condition);
        Assert.Equal(1d, goodOmenEdge.Probability, 9);
        var robustEdge = Assert.Single(robust!);
        Assert.Equal(CraftCondition.Sturdy, robustEdge.Condition);
        Assert.Equal(1d, robustEdge.Probability, 9);
    }

    [Fact]
    public void UnknownExpertConditionsFlag_FailsClosed()
    {
        Assert.False(ConditionTransitionModel.TryExpertModeled(ushort.MaxValue, out var unavailable));
        Assert.Equal(ConditionTransitionKind.Unknown, unavailable.Kind);
        Assert.True(unavailable.IsExpert);
        Assert.Null(unavailable.EnumerateNextConditions(CraftCondition.Normal));

        var craftRuleset = CraftRuleset.ForCraft(new CraftState
        {
            IsExpert = true,
            ConditionFlags = ushort.MaxValue,
        });
        Assert.False(craftRuleset.CanModel(isExpert: true));
        Assert.Equal(ConditionTransitionKind.Unknown, craftRuleset.ConditionTransitions.Kind);
    }

    [Fact]
    public void GoodOmen_HasNormalQualityAndGuaranteesGoodNext()
    {
        var effects = CraftRuleset.Current.ConditionEffects;
        Assert.Equal(1d, effects.QualityMultiplier(CraftCondition.GoodOmen), 9);

        var next = ConditionTransitionModel.ExpertModeled(1491)
            .EnumerateNextConditions(CraftCondition.GoodOmen);
        Assert.NotNull(next);
        var edge = Assert.Single(next!);
        Assert.Equal(CraftCondition.Good, edge.Condition);
        Assert.Equal(1d, edge.Probability, 9);
    }

    [Fact]
    public void TrainingOptions_AreOnlyAHighBudgetActionCountFirstSolverProfile()
    {
        var options = SolverOptions.ForTraining();

        Assert.Equal(TimeSpan.FromSeconds(30), options.TimeBudget);
        Assert.Equal(128, options.BeamWidth);
        Assert.Equal(80, options.MaxDepth);
        Assert.Equal(2_000_000, options.MaxExpandedNodes);
        Assert.Equal(RiskProfile.Conservative, options.RiskProfile);
        Assert.True(options.AllowStochastic);
        Assert.True(options.PreferProbabilityAnalysis);
        Assert.True(options.PreferCompletionMargin);
        Assert.Equal(0d, options.ProbabilityCutoff);
        Assert.Equal(0, options.MonteCarloRounds);
        Assert.Equal(24, options.ExpertTreeMaxDepth);
        Assert.Equal(10_000, options.ExpertTreeMaxNodes);
    }

    [Fact]
    public void PendingValidationFields_AreExplicit()
    {
        var pending = CraftRuleset.Current.PendingValidationFields;
        Assert.Contains("condition.transition.expertMatrix", pending);
        Assert.Contains("condition.transition.expertOccurrence.empirical", pending);
        Assert.DoesNotContain("condition.qualityMultiplier.goodOmen", pending);
    }

    [Fact]
    public void NonExpertRuleset_ModelsNonExpert_NotExpert()
    {
        Assert.True(CraftRuleset.Current.CanModel(isExpert: false));
        Assert.False(CraftRuleset.Current.CanModel(isExpert: true));
    }

    private static double ProbabilityOf(
        System.Collections.Generic.IReadOnlyList<(CraftCondition Condition, double Probability)> row,
        CraftCondition condition)
        => row.Where(entry => entry.Condition == condition).Sum(entry => entry.Probability);
}
