using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Ruri.Core.Crafting;

namespace Ruri.Crafting.Rules;

/// <summary>
/// Numeric constants of the crafting formulas. These are versioned data; the transition
/// engine reads them instead of hard-coding values.
/// </summary>
public sealed record CraftFormulaConfig
{
    public int StatScaleFactor { get; init; } = 10;
    public int ProgressBaseAddend { get; init; } = 2;
    public int QualityBaseAddend { get; init; } = 35;
    public int PotencyDivisor { get; init; } = 100;

    public double VenerationMultiplier { get; init; } = 0.5d;
    public double MuscleMemoryMultiplier { get; init; } = 1.0d;
    public double InnovationMultiplier { get; init; } = 0.5d;
    public double GreatStridesMultiplier { get; init; } = 1.0d;
    public double InnerQuietMultiplierPerStack { get; init; } = 0.1d;
    public int InnerQuietMaxStacks { get; init; } = 10;

    public int TricksOfTheTradeCpGain { get; init; } = 20;
    public int MastersMendDurabilityGain { get; init; } = 30;
    public int ManipulationDurabilityPerStep { get; init; } = 5;

    /// <summary>Discounted CP cost for Standard/Advanced Touch when their combo condition holds.</summary>
    public int ComboDiscountCpCost { get; init; } = 18;

    /// <summary>Durability divisor applied by Waste Not / Sturdy / Robust (ceiling division).</summary>
    public int DurabilityCostDivisor { get; init; } = 2;

    /// <summary>CP cost divisor applied by Pliant (ceiling division).</summary>
    public int CpCostDivisor { get; init; } = 2;
}

/// <summary>
/// Versioned, data-driven ruleset for offline craft simulation and solving. It owns every
/// numeric action/condition/formula value, a deterministic fingerprint, and explicit
/// validated-vs-pending field bookkeeping so a solver result can never be presented as
/// validated game truth when it is not.
/// </summary>
public sealed record CraftRuleset
{
    public required CraftRuleVersion Version { get; init; }

    public required IReadOnlyDictionary<CraftAction, CraftActionDefinition> Actions { get; init; }

    public required ConditionEffectModel ConditionEffects { get; init; }

    public required ConditionTransitionModel ConditionTransitions { get; init; }

    public required CraftFormulaConfig Formulas { get; init; }

    /// <summary>Field keys whose values are locked by offline evidence (see ValidatedFields below).</summary>
    public required IReadOnlySet<string> ValidatedFields { get; init; }

    /// <summary>
    /// Solver pipeline version. Bumped to 3 on 2026-10-13 when quality goals of ordinary recipes
    /// started routing through the exact branch-and-bound before the reference solvers, so cached
    /// results and remembered continuations from the previous pipeline are never reused. Bumped to
    /// 4 on 2026-10-18: exact-search beam ranking/phase budget changed and complete-only goals gained
    /// the exact-search rescue.
    /// </summary>
    public string AlgorithmVersion { get; init; } = "ruri-solver-4";

    public bool IsExpertConditionModeled => ConditionTransitions.Kind == ConditionTransitionKind.ModeledMatrix;

    public bool TryGet(CraftAction action, out CraftActionDefinition definition)
        => Actions.TryGetValue(action, out definition!);

    /// <summary>All ruleset fields whose values are not yet confirmed against the real client.</summary>
    public IReadOnlyList<string> PendingValidationFields => PendingFieldList;

    private IReadOnlyList<string> PendingFieldList { get; init; } = Array.Empty<string>();

    /// <summary>True when the ruleset cannot model the recipe type (e.g. expert conditions unknown).</summary>
    public bool CanModel(bool isExpert)
        => !isExpert || IsExpertConditionModeled;

    public static CraftRuleset Current { get; } = BuildCurrent();

    /// <summary>
    /// Selects the condition transition data for a concrete craft. Unknown expert condition
    /// flags deliberately produce an unavailable ruleset so callers fail closed.
    /// </summary>
    public static CraftRuleset ForCraft(CraftState craft)
    {
        ArgumentNullException.ThrowIfNull(craft);

        if (!craft.IsExpert && craft.StatLevel >= 63 && !craft.HasEnhancedGoodCondition)
            return Current;

        var transitions = craft.IsExpert
            ? ConditionTransitionModel.ExpertModeled(craft.ConditionFlags)
            : ConditionTransitionModel.NonExpert(craft.StatLevel);
        var effects = Current.ConditionEffects;
        var pending = Current.PendingValidationFields;
        if (craft.HasEnhancedGoodCondition)
        {
            var quality = effects.QualityMultipliers.ToDictionary(entry => entry.Key, entry => entry.Value);
            quality[CraftCondition.Good] = 1.75d;
            effects = effects with { QualityMultipliers = quality };
            pending = pending.Append("equipment.enhancedGoodCondition.liveClient").ToArray();
        }

        return Create(
            Current.Actions,
            Current.Formulas,
            effects,
            transitions,
            Current.ValidatedFields,
            pending);
    }

    /// <summary>
    /// Builds a ruleset from explicit components, recomputing the version fingerprint from the
    /// content. Used by tests to prove that a numeric change invalidates the fingerprint.
    /// </summary>
    public static CraftRuleset Create(
        IReadOnlyDictionary<CraftAction, CraftActionDefinition> actions,
        CraftFormulaConfig formulas,
        ConditionEffectModel conditionEffects,
        ConditionTransitionModel transitions,
        IReadOnlySet<string> validated,
        IReadOnlyList<string> pending)
    {
        var fingerprint = ComputeFingerprint(actions, formulas, conditionEffects, transitions, validated, pending);
        return new CraftRuleset
        {
            Version = new CraftRuleVersion("ruri", 1, 1, fingerprint),
            Actions = actions,
            ConditionEffects = conditionEffects,
            ConditionTransitions = transitions,
            Formulas = formulas,
            ValidatedFields = validated,
            PendingFieldList = pending,
        };
    }

    private static CraftRuleset BuildCurrent()
    {
        var actions = BuildActions();
        var formulas = new CraftFormulaConfig();
        var conditionEffects = new ConditionEffectModel();
        var transitions = ConditionTransitionModel.NonExpert(statLevel: 100);

        var validated = new HashSet<string>(StringComparer.Ordinal)
        {
            "formula.progress.base",
            "formula.quality.base",
            "formula.potency.divisor",
            "formula.buff.veneration",
            "formula.buff.muscleMemory",
            "formula.buff.innovation",
            "formula.buff.greatStrides",
            "formula.buff.innerQuiet",
            "formula.tricksOfTheTrade.cpGain",
            "formula.mastersMend.durabilityGain",
            "formula.manipulation.heal",
            "condition.qualityMultiplier.normalGoodExcellentPoor",
            "condition.progressMultiplier.malleable",
            "condition.durabilityHalving.sturdyRobust",
            "condition.cpHalving.pliant",
            "condition.buffExtension.primed",
            "condition.successRate.centered",
            "condition.goodOmen.nextGood",
            "condition.transition.nonExpertCycle",
            "action.costs",
            "action.potencies",
            "action.minimumLevels",
            "action.buffDurations",
            "action.durabilityModifiers.wasteNot",
            "action.groundwork.halving",
            "action.finalAppraisal.clamp",
            "action.manipulation.gate",
        };

        var pending = new List<string>
        {
            "condition.transition.expertMatrix",
            "condition.transition.expertOccurrence.empirical",
            "action.patientTouch.costAndIqLoss",
            "action.innerQuiet.firstStack",
        };

        return Create(actions, formulas, conditionEffects, transitions, validated, pending);
    }

    private static Dictionary<CraftAction, CraftActionDefinition> BuildActions()
    {
        var definitions = new[]
        {
            Def(CraftAction.BasicSynthesis, "Basic Synthesis", 1, 0, 10, progress: 100, progressUpgrade: 120, progressUpgradeLevel: 31,
                flags: F(CraftActionFlags.Progress, CraftActionFlags.ConsumesStep)),
            Def(CraftAction.CarefulSynthesis, "Careful Synthesis", 62, 7, 10, progress: 150, progressUpgrade: 180, progressUpgradeLevel: 82,
                flags: F(CraftActionFlags.Progress, CraftActionFlags.ConsumesStep)),
            Def(CraftAction.RapidSynthesis, "Rapid Synthesis", 9, 0, 10, progress: 250, progressUpgrade: 500, progressUpgradeLevel: 63,
                successRate: 0.5d,
                flags: F(CraftActionFlags.Progress, CraftActionFlags.ConsumesStep, CraftActionFlags.Stochastic)),
            Def(CraftAction.MuscleMemory, "Muscle Memory", 54, 6, 10, progress: 300,
                flags: F(CraftActionFlags.Progress, CraftActionFlags.ConsumesStep, CraftActionFlags.RequiresFirstStep),
                effect: BuffEffectKind.MuscleMemory5),
            Def(CraftAction.Groundwork, "Groundwork", 72, 18, 20, progress: 300, progressUpgrade: 360, progressUpgradeLevel: 86,
                flags: F(CraftActionFlags.Progress, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.HalvesPotencyBelowDurabilityCost)),
            Def(CraftAction.Groundwork2, "Groundwork II", 72, 18, 20, progress: 300, progressUpgrade: 360, progressUpgradeLevel: 86,
                flags: F(CraftActionFlags.Progress, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.HalvesPotencyBelowDurabilityCost)),
            Def(CraftAction.IntensiveSynthesis, "Intensive Synthesis", 78, 6, 10, progress: 400,
                flags: F(CraftActionFlags.Progress, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.RequiresGoodOrExcellent, CraftActionFlags.ConsumesHeartAndSoul)),
            Def(CraftAction.PrudentSynthesis, "Prudent Synthesis", 88, 18, 5, progress: 180,
                flags: F(CraftActionFlags.Progress, CraftActionFlags.ConsumesStep, CraftActionFlags.RequiresNotWasteNot)),
            Def(CraftAction.FocusedSynthesis, "Focused Synthesis", 67, 5, 10, progress: 200,
                flags: F(CraftActionFlags.Progress, CraftActionFlags.ConsumesStep, CraftActionFlags.RequiresObserve)),
            Def(CraftAction.DelicateSynthesis, "Delicate Synthesis", 76, 32, 10,
                progress: 100, progressUpgrade: 150, progressUpgradeLevel: 94, quality: 100,
                flags: F(CraftActionFlags.Progress, CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.AddsInnerQuiet, CraftActionFlags.ConsumesGreatStrides)),

            Def(CraftAction.BasicTouch, "Basic Touch", 5, 18, 10, quality: 100,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.AddsInnerQuiet, CraftActionFlags.ConsumesGreatStrides)),
            Def(CraftAction.StandardTouch, "Standard Touch", 18, 32, 10, quality: 125,
                combo: ComboPrevious.BasicTouch,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.AddsInnerQuiet, CraftActionFlags.ConsumesGreatStrides)),
            Def(CraftAction.AdvancedTouch, "Advanced Touch", 68, 46, 10, quality: 150,
                combo: ComboPrevious.StandardTouchOrObserve,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.AddsInnerQuiet, CraftActionFlags.ConsumesGreatStrides)),
            Def(CraftAction.HastyTouch, "Hasty Touch", 9, 0, 10, quality: 100,
                successRate: 0.6d,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep, CraftActionFlags.Stochastic,
                    CraftActionFlags.AddsInnerQuiet, CraftActionFlags.ConsumesGreatStrides)),
            Def(CraftAction.ByregotsBlessing, "Byregot's Blessing", 50, 24, 10, quality: 100, qualityPerIqStack: 20,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.RequiresInnerQuiet, CraftActionFlags.ConsumesInnerQuiet,
                    CraftActionFlags.ConsumesGreatStrides)),
            Def(CraftAction.PreciseTouch, "Precise Touch", 53, 18, 10, quality: 150,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.RequiresGoodOrExcellent, CraftActionFlags.ConsumesHeartAndSoul,
                    CraftActionFlags.AddsInnerQuiet2, CraftActionFlags.ConsumesGreatStrides)),
            Def(CraftAction.PatientTouch, "Patient Touch", 43, 18, 10, quality: 100,
                successRate: 0.5d, innerQuietLostOnFailure: 1,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.Stochastic, CraftActionFlags.AddsInnerQuiet,
                    CraftActionFlags.ConsumesGreatStrides)),
            Def(CraftAction.PrudentTouch, "Prudent Touch", 66, 25, 5, quality: 100,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.RequiresNotWasteNot, CraftActionFlags.AddsInnerQuiet,
                    CraftActionFlags.ConsumesGreatStrides)),
            Def(CraftAction.FocusedTouch, "Focused Touch", 67, 18, 10, quality: 150,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.RequiresObserve, CraftActionFlags.AddsInnerQuiet,
                    CraftActionFlags.ConsumesGreatStrides)),
            Def(CraftAction.TrainedFinesse, "Trained Finesse", 90, 32, 0, quality: 100,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.RequiresInnerQuiet10, CraftActionFlags.AddsInnerQuiet,
                    CraftActionFlags.ConsumesGreatStrides)),
            Def(CraftAction.Reflect, "Reflect", 69, 6, 10, quality: 300,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.RequiresFirstStep, CraftActionFlags.AddsInnerQuiet2,
                    CraftActionFlags.ConsumesGreatStrides)),
            Def(CraftAction.PreparatoryTouch, "Preparatory Touch", 71, 40, 20, quality: 200,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.AddsInnerQuiet2, CraftActionFlags.ConsumesGreatStrides)),
            Def(CraftAction.TrainedEye, "Trained Eye", 80, 250, 10,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.RequiresFirstStep, CraftActionFlags.AddsInnerQuiet,
                    CraftActionFlags.ConsumesGreatStrides),
                effect: BuffEffectKind.TrainedEye,
                minimumRecipeLevelGap: 10,
                disallowExpertRecipe: true),
            Def(CraftAction.RefinedTouch, "Refined Touch", 92, 24, 10, quality: 100,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.AddsInnerQuiet2, CraftActionFlags.ConsumesGreatStrides),
                requiredPreviousAction: CraftAction.BasicTouch),
            Def(CraftAction.DaringTouch, "Daring Touch", 96, 0, 10, quality: 150,
                successRate: 0.6d,
                flags: F(CraftActionFlags.Quality, CraftActionFlags.ConsumesStep,
                    CraftActionFlags.Stochastic, CraftActionFlags.AddsInnerQuiet,
                    CraftActionFlags.ConsumesGreatStrides)),

            Def(CraftAction.TricksOfTheTrade, "Tricks of the Trade", 13, 0, 0,
                flags: F(CraftActionFlags.ConsumesStep, CraftActionFlags.RequiresGoodOrExcellent,
                    CraftActionFlags.ConsumesHeartAndSoul),
                effect: BuffEffectKind.TricksOfTheTrade),
            Def(CraftAction.MastersMend, "Master's Mend", 7, 88, 0,
                flags: F(CraftActionFlags.ConsumesStep), effect: BuffEffectKind.MastersMend),
            Def(CraftAction.WasteNot, "Waste Not", 15, 56, 0,
                flags: F(CraftActionFlags.ConsumesStep), effect: BuffEffectKind.WasteNot4),
            Def(CraftAction.WasteNot2, "Waste Not II", 47, 98, 0,
                flags: F(CraftActionFlags.ConsumesStep), effect: BuffEffectKind.WasteNot8),
            Def(CraftAction.Manipulation, "Manipulation", 65, 96, 0,
                flags: F(CraftActionFlags.ConsumesStep, CraftActionFlags.RequiresManipulationUnlock),
                effect: BuffEffectKind.Manipulation8),
            Def(CraftAction.ImmaculateMend, "Immaculate Mend", 98, 112, 0,
                flags: F(CraftActionFlags.ConsumesStep), effect: BuffEffectKind.ImmaculateMend),
            Def(CraftAction.InnerQuiet, "Inner Quiet", 11, 18, 0,
                flags: F(CraftActionFlags.ConsumesStep, CraftActionFlags.AddsInnerQuiet)),
            Def(CraftAction.Veneration, "Veneration", 15, 18, 0,
                flags: F(CraftActionFlags.ConsumesStep), effect: BuffEffectKind.Veneration4),
            Def(CraftAction.Innovation, "Innovation", 26, 18, 0,
                flags: F(CraftActionFlags.ConsumesStep), effect: BuffEffectKind.Innovation4),
            Def(CraftAction.GreatStrides, "Great Strides", 21, 32, 0,
                flags: F(CraftActionFlags.ConsumesStep), effect: BuffEffectKind.GreatStrides3),
            Def(CraftAction.SteadyHand, "宇宙稳手", 1, 0, 0, flags: CraftActionFlags.ConsumesStep),
            Def(CraftAction.MaterialMiracle, "奇迹之材", 1, 0, 0),
            Def(CraftAction.QuickInnovation, "Quick Innovation", 96, 0, 0,
                flags: F(CraftActionFlags.RequiresSpecialist, CraftActionFlags.KeepsCurrentCondition),
                effect: BuffEffectKind.QuickInnovation1,
                requiresQuickInnovationAvailable: true,
                requiresInnovationInactive: true),
            Def(CraftAction.Observe, "Observe", 13, 7, 0,
                flags: F(CraftActionFlags.ConsumesStep)),
            Def(CraftAction.FocusedObserve, "Focused Observe", 67, 12, 0,
                flags: F(CraftActionFlags.ConsumesStep)),

            Def(CraftAction.HeartAndSoul, "Heart and Soul", 86, 0, 0,
                flags: F(CraftActionFlags.RequiresHeartAndSoulAvailable, CraftActionFlags.SetsHeartAndSoul,
                    CraftActionFlags.RequiresSpecialist, CraftActionFlags.KeepsCurrentCondition),
                effect: BuffEffectKind.HeartAndSoul),
            Def(CraftAction.CarefulObservation, "Careful Observation", 55, 0, 0,
                flags: F(CraftActionFlags.ConsumesCarefulObservation, CraftActionFlags.RequiresSpecialist),
                effect: BuffEffectKind.CarefulObservation),
            Def(CraftAction.TrainedPerfection, "Trained Perfection", 100, 0, 0,
                flags: F(CraftActionFlags.ConsumesStep, CraftActionFlags.RequiresTrainedPerfectionAvailable,
                    CraftActionFlags.SetsTrainedPerfection),
                effect: BuffEffectKind.TrainedPerfection),

            Def(CraftAction.FinalAppraisal, "Final Appraisal", 42, 1, 0,
                flags: F(CraftActionFlags.KeepsCurrentCondition, CraftActionFlags.RequiresFinalAppraisalInactive),
                effect: BuffEffectKind.FinalAppraisal5),
            Def(CraftAction.RemoveFinalAppraisal, "Remove Final Appraisal", 42, 0, 0,
                flags: F(CraftActionFlags.RequiresFinalAppraisal, CraftActionFlags.KeepsCurrentCondition),
                effect: BuffEffectKind.RemoveFinalAppraisal),
        };

        return definitions.ToDictionary(
            definition => definition.Action,
            definition => definition);
    }

    private static CraftActionFlags F(params CraftActionFlags[] flags)
    {
        var combined = CraftActionFlags.None;
        foreach (var flag in flags)
            combined |= flag;
        return combined;
    }

    private static CraftActionDefinition Def(
        CraftAction action,
        string name,
        int level,
        int cpCost,
        int durabilityCost,
        int progress = 0,
        int quality = 0,
        int progressUpgrade = 0,
        int progressUpgradeLevel = 0,
        int qualityPerIqStack = 0,
        double successRate = 1d,
        double successRateUpgrade = 0d,
        int successRateUpgradeLevel = 0,
        int innerQuietLostOnFailure = 0,
        CraftActionFlags flags = CraftActionFlags.None,
        BuffEffectKind effect = BuffEffectKind.None,
        ComboPrevious combo = ComboPrevious.None,
        CraftAction requiredPreviousAction = CraftAction.None,
        int minimumRecipeLevelGap = 0,
        bool disallowExpertRecipe = false,
        bool requiresQuickInnovationAvailable = false,
        bool requiresInnovationInactive = false) => new()
        {
            Action = action,
            Name = name,
            MinimumLevel = level,
            CpCost = cpCost,
            DurabilityCost = durabilityCost,
            ProgressPotency = progress,
            ProgressPotencyUpgraded = progressUpgrade,
            ProgressPotencyUpgradeLevel = progressUpgradeLevel,
            QualityPotency = quality,
            QualityPotencyPerInnerQuietStack = qualityPerIqStack,
            SuccessRate = successRate,
            SuccessRateUpgraded = successRateUpgrade,
            SuccessRateUpgradeLevel = successRateUpgradeLevel,
            InnerQuietStacksLostOnFailure = innerQuietLostOnFailure,
            Flags = flags,
            Effect = effect,
            Combo = combo,
            RequiredPreviousAction = requiredPreviousAction,
            MinimumRecipeLevelGap = minimumRecipeLevelGap,
            DisallowExpertRecipe = disallowExpertRecipe,
            RequiresQuickInnovationAvailable = requiresQuickInnovationAvailable,
            RequiresInnovationInactive = requiresInnovationInactive,
        };

    private static string ComputeFingerprint(
        IReadOnlyDictionary<CraftAction, CraftActionDefinition> actions,
        CraftFormulaConfig formulas,
        ConditionEffectModel effects,
        ConditionTransitionModel transitions,
        IReadOnlySet<string> validated,
        IReadOnlyList<string> pending)
    {
        var builder = new StringBuilder();
        foreach (var action in actions.Keys.OrderBy(action => (int)action))
        {
            var definition = actions[action];
            builder.Append((int)action).Append('|');
            builder.Append(definition.Name).Append('|');
            builder.Append(definition.MinimumLevel).Append('|');
            builder.Append(definition.CpCost).Append('|');
            builder.Append(definition.DurabilityCost).Append('|');
            builder.Append(definition.ProgressPotency).Append('|');
            builder.Append(definition.ProgressPotencyUpgraded).Append('|');
            builder.Append(definition.ProgressPotencyUpgradeLevel).Append('|');
            builder.Append(definition.QualityPotency).Append('|');
            builder.Append(definition.QualityPotencyPerInnerQuietStack).Append('|');
            builder.Append(definition.SuccessRate.ToString("R", CultureInfo.InvariantCulture)).Append('|');
            builder.Append(definition.SuccessRateUpgraded.ToString("R", CultureInfo.InvariantCulture)).Append('|');
            builder.Append(definition.SuccessRateUpgradeLevel).Append('|');
            builder.Append(definition.InnerQuietStacksLostOnFailure).Append('|');
            builder.Append((int)definition.Flags).Append('|');
            builder.Append((int)definition.Effect).Append('|');
            builder.Append((int)definition.Combo).Append('|');
            builder.Append((int)definition.RequiredPreviousAction).Append('|');
            builder.Append(definition.MinimumRecipeLevelGap).Append('|');
            builder.Append(definition.DisallowExpertRecipe ? 1 : 0).Append('|');
            builder.Append(definition.RequiresQuickInnovationAvailable ? 1 : 0).Append('|');
            builder.Append(definition.RequiresInnovationInactive ? 1 : 0).Append('\n');
        }

        builder.Append("f|").Append(formulas.StatScaleFactor).Append('|')
            .Append(formulas.ProgressBaseAddend).Append('|')
            .Append(formulas.QualityBaseAddend).Append('|')
            .Append(formulas.PotencyDivisor).Append('|')
            .Append(formulas.VenerationMultiplier.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(formulas.MuscleMemoryMultiplier.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(formulas.InnovationMultiplier.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(formulas.GreatStridesMultiplier.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(formulas.InnerQuietMultiplierPerStack.ToString("R", CultureInfo.InvariantCulture)).Append('|')
            .Append(formulas.InnerQuietMaxStacks).Append('|')
            .Append(formulas.TricksOfTheTradeCpGain).Append('|')
            .Append(formulas.MastersMendDurabilityGain).Append('|')
            .Append(formulas.ManipulationDurabilityPerStep).Append('|')
            .Append(formulas.ComboDiscountCpCost).Append('|')
            .Append(formulas.DurabilityCostDivisor).Append('|')
            .Append(formulas.CpCostDivisor).Append('\n');

        foreach (var condition in Enum.GetValues<CraftCondition>().OrderBy(condition => (int)condition))
        {
            builder.Append("c|").Append((int)condition).Append('|')
                .Append(effects.QualityMultiplier(condition).ToString("R", CultureInfo.InvariantCulture)).Append('|')
                .Append(effects.ProgressMultiplier(condition).ToString("R", CultureInfo.InvariantCulture)).Append('|')
                .Append(effects.HalvesDurability(condition) ? 1 : 0).Append('|')
                .Append(effects.HalvesCp(condition) ? 1 : 0).Append('|')
                .Append(effects.BuffExtension(condition)).Append('|')
                .Append(effects.SuccessRateBonus(condition).ToString("R", CultureInfo.InvariantCulture)).Append('\n');
        }

        builder.Append("t|").Append((int)transitions.Kind).Append('|').Append(transitions.IsExpert ? 1 : 0).Append('\n');
        foreach (var from in Enum.GetValues<CraftCondition>().OrderBy(condition => (int)condition))
        {
            var row = transitions.EnumerateNextConditions(from);
            if (row == null)
                continue;
            foreach (var (to, probability) in row)
            {
                builder.Append("tr|").Append((int)from).Append('|').Append((int)to).Append('|')
                    .Append(probability.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
            }
        }

        foreach (var field in validated.OrderBy(field => field, StringComparer.Ordinal))
            builder.Append("v|").Append(field).Append('\n');
        foreach (var field in pending.OrderBy(field => field, StringComparer.Ordinal))
            builder.Append("p|").Append(field).Append('\n');

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(bytes);
    }
}

/// <summary>Flags requiring the crafting specialist trait or the Manipulation unlock.</summary>
public static class CraftActionSpecialFlags
{
    public const CraftActionFlags RequiresSpecialist = CraftActionFlags.RequiresSpecialist;
    public const CraftActionFlags RequiresManipulationUnlock = CraftActionFlags.RequiresManipulationUnlock;
    public const CraftActionFlags RequiresFinalAppraisalInactive = CraftActionFlags.RequiresFinalAppraisalInactive;
}
