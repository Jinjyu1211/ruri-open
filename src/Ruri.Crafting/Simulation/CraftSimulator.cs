using System;
using System.Collections.Generic;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Solvers;

namespace Ruri.Crafting.Simulation;

/// <summary>
/// Ruleset-driven craft transition engine. Every numeric value comes from the
/// <see cref="CraftRuleset"/>; this class only implements the mechanical order of effects
/// (potency → buff multipliers → condition multipliers → floor → clamp → buff tick →
/// step advance). It is stateless after construction, so instances can be shared across
/// concurrent solver runs. The deterministic path is cross-locked against the legacy
/// <see cref="Simulator"/> by tests.
/// </summary>
public sealed class CraftSimulator
{
    private const int ConditionCount = (int)CraftCondition.Robust + 1;
    private static readonly CraftAction[] AllActions = Enum.GetValues<CraftAction>();

    private readonly CraftContext _context;
    private readonly CraftState _craft;
    private readonly CraftRuleset _ruleset;
    // Ruleset-defined, catalog-supported, sendable actions in enum order.
    private readonly CraftAction[] _allCandidates;
    private readonly CraftAction[] _deterministicCandidates;
    private readonly double[] _qualityMultiplier = new double[ConditionCount];
    private readonly double[] _progressMultiplier = new double[ConditionCount];
    private readonly bool[] _halvesCp = new bool[ConditionCount];
    private readonly bool[] _halvesDurability = new bool[ConditionCount];
    private readonly int[] _buffExtension = new int[ConditionCount];

    public CraftSimulator(CraftContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _craft = context.Craft;
        _ruleset = context.Ruleset;

        var all = new List<CraftAction>();
        var deterministic = new List<CraftAction>();
        foreach (var action in AllActions)
        {
            if (action == CraftAction.None)
                continue;
            if (!_ruleset.TryGet(action, out var definition))
                continue;
            if (!CraftActionCatalog.IsSupported(action)
                || CraftActionCatalog.IsExplicitlyNonSendable(action))
            {
                continue;
            }
            all.Add(action);
            if (!definition.IsStochastic)
                deterministic.Add(action);
        }
        _allCandidates = all.ToArray();
        _deterministicCandidates = deterministic.ToArray();

        var effects = _ruleset.ConditionEffects;
        for (var index = 0; index < ConditionCount; index++)
        {
            var condition = (CraftCondition)index;
            _qualityMultiplier[index] = effects.QualityMultiplier(condition);
            _progressMultiplier[index] = effects.ProgressMultiplier(condition);
            _halvesCp[index] = effects.HalvesCp(condition);
            _halvesDurability[index] = effects.HalvesDurability(condition);
            _buffExtension[index] = effects.BuffExtension(condition);
        }
    }

    public CraftContext Context => _context;

    public StepState CreateInitial(int startingQuality = 0) => new()
    {
        Index = 1,
        Durability = _craft.CraftDurability,
        Progress = 0,
        Quality = Math.Clamp(startingQuality, 0, Math.Max(0, _craft.CraftQualityMax)),
        RemainingCP = _craft.StatCP,
        CarefulObservationLeft = _craft.Specialist ? 3 : 0,
        HeartAndSoulAvailable = _craft.Specialist,
        TrainedPerfectionAvailable = _craft.StatLevel >= 100,
        QuickInnovationAvailable = _craft.Specialist && _craft.StatLevel >= 96,
        Condition = CraftCondition.Normal,
    };

    /// <summary>
    /// Physical game terminal: progress full means the craft window closes, regardless of any
    /// order-level quality goal. Whether an HQ/collectable threshold is met is a solver-goal
    /// question (<see cref="HeuristicScorer.GoalSatisfied"/>), never a game-state question.
    /// </summary>
    public CraftResult GetResult(StepState step)
    {
        if (step.Progress >= _craft.CraftProgress)
        {
            if (step.Quality >= _craft.CraftQualityMax)
                return CraftResult.SucceededMaxQuality;
            return step.Quality > 0
                ? CraftResult.SucceededSomeQuality
                : CraftResult.SucceededNoQualityReq;
        }

        return step.Durability <= 0
            ? CraftResult.FailedDurability
            : CraftResult.InProgress;
    }

    public bool CanUseAction(StepState step, CraftAction action)
        => CheckLegality(step, action) == Illegality.None;

    /// <summary>All legal actions in stable (enum) order. Random actions are included only when requested.</summary>
    public IReadOnlyList<CraftAction> GetLegalActions(StepState step, bool includeStochastic)
    {
        var actions = new List<CraftAction>();
        foreach (var action in includeStochastic || step.SteadyHandSteps > 0 ? _allCandidates : _deterministicCandidates)
        {
            if (CheckLegality(step, action) != Illegality.None)
                continue;
            actions.Add(action);
        }

        return actions;
    }

    /// <summary>
    /// Ruleset-defined, current-client sendable actions in enum order; the candidate set
    /// <see cref="GetLegalActions"/> filters by legality.
    /// </summary>
    internal ReadOnlySpan<CraftAction> CandidateActions(bool includeStochastic)
        => includeStochastic ? _allCandidates : _deterministicCandidates;

    /// <summary>
    /// Deterministic transition for actions with no random success roll. Stochastic actions
    /// are rejected with an Unsupported transition; the caller must use
    /// <see cref="EnumerateOutcomes"/> for those.
    /// </summary>
    public CraftTransition SimulateDeterministic(StepState step, CraftAction action)
    {
        if (!CraftActionCatalog.IsSupported(action)
            || CraftActionCatalog.IsExplicitlyNonSendable(action))
        {
            return CraftTransition.Unsupported(
                step,
                $"Action {action} cannot be resolved to a current-client crafting action");
        }
        if (!_ruleset.TryGet(action, out var definition))
            return CraftTransition.Unsupported(step, $"Action {action} is not defined in ruleset {_ruleset.Version.Display}");
        if (definition.IsStochastic && step.SteadyHandSteps <= 0)
            return CraftTransition.Unsupported(step, $"Action {action} is stochastic; use EnumerateOutcomes");

        var legality = CheckLegality(step, action);
        if (legality != Illegality.None)
            return CraftTransition.Unsupported(step, DescribeIllegality(legality, step, action));

        var effects = new List<string>();
        var next = ApplyTransition(step, action, definition, success: true, conditionOverride: null, effects);
        return new CraftTransition(next, effects);
    }

    /// <summary>
    /// Allocation-free equivalent of <see cref="SimulateDeterministic"/> for solver hot paths.
    /// Returns false exactly when <see cref="SimulateDeterministic"/> would report Unsupported;
    /// <paramref name="next"/> always equals that method's resulting state.
    /// </summary>
    internal bool TryApplyDeterministic(StepState step, CraftAction action, out StepState next)
    {
        if (!_ruleset.TryGet(action, out var definition)
            || (definition.IsStochastic && step.SteadyHandSteps <= 0)
            || CheckLegality(step, action) != Illegality.None)
        {
            next = step;
            return false;
        }

        next = ApplyTransition(step, action, definition, success: true, conditionOverride: null, effects: null);
        return true;
    }

    /// <summary>
    /// Enumerates every outcome of using an action: success/failure branches crossed with the
    /// condition transition model. Probabilities sum to 1 within tolerance. When the ruleset
    /// has no model for a required transition, a single UnknownRules outcome is returned and
    /// no fabricated state is produced.
    /// </summary>
    public IReadOnlyList<TransitionOutcome> EnumerateOutcomes(StepState step, CraftAction action)
        => EnumerateOutcomes(step, action, recordEffects: true);

    /// <summary>
    /// Same outcomes as the public overload; with <paramref name="recordEffects"/> false every
    /// outcome carries an empty effect list (solver hot paths never read it).
    /// </summary>
    internal IReadOnlyList<TransitionOutcome> EnumerateOutcomes(StepState step, CraftAction action, bool recordEffects)
    {
        if (!CraftActionCatalog.IsSupported(action)
            || CraftActionCatalog.IsExplicitlyNonSendable(action))
        {
            return
            [
                TransitionOutcome.Unsupported(
                    step,
                    $"Action {action} cannot be resolved to a current-client crafting action"),
            ];
        }
        if (!_ruleset.TryGet(action, out var definition))
            return [TransitionOutcome.UnknownRules(step, $"Action {action} is not defined in ruleset {_ruleset.Version.Display}")];

        var legality = CheckLegality(step, action);
        if (legality != Illegality.None)
            return [TransitionOutcome.Unsupported(step, DescribeIllegality(legality, step, action))];

        var keepsCondition = (definition.Flags & CraftActionFlags.KeepsCurrentCondition) != 0;
        IReadOnlyList<(CraftCondition Condition, double Probability)>? conditionRow;
        if (keepsCondition)
        {
            conditionRow = [(step.Condition, 1d)];
        }
        else if (action == CraftAction.MaterialMiracle || step.MaterialMiracleMs > AnimationDurationMs(action))
        {
            conditionRow = [(CraftCondition.Good, 1d/6), (CraftCondition.Centered, 1d/6),
                (CraftCondition.Sturdy, 1d/6), (CraftCondition.Pliant, 1d/6),
                (CraftCondition.Malleable, 1d/6), (CraftCondition.Primed, 1d/6)];
        }
        else
        {
            conditionRow = _ruleset.ConditionTransitions.EnumerateNextConditions(step.Condition);
            if (conditionRow == null)
            {
                return
                [
                    TransitionOutcome.UnknownRules(
                        step,
                        $"Ruleset {_ruleset.Version.Display} has no condition transition model for {step.Condition}"),
                ];
            }
        }

        var outcomes = new List<TransitionOutcome>();
        var successRate = definition.SuccessRateAtLevel(_craft.StatLevel)
            + _ruleset.ConditionEffects.SuccessRateBonus(step.Condition);
        var successProbability = step.SteadyHandSteps > 0 ? 1d : Math.Clamp(successRate, 0d, 1d);
        var failureProbability = 1d - successProbability;
        var failureNote = failureProbability > 0d ? $"Success rate {successProbability:0.###}" : null;

        foreach (var (condition, conditionProbability) in conditionRow)
        {
            if (conditionProbability <= 0d)
                continue;

            if (successProbability > 0d)
            {
                var effects = recordEffects ? new List<string>() : null;
                var state = ApplyTransition(step, action, definition, success: true, condition, effects);
                outcomes.Add(new TransitionOutcome(
                    successProbability * conditionProbability,
                    state,
                    TransitionStatus.Applied,
                    (IReadOnlyList<string>?)effects ?? Array.Empty<string>(),
                    null));
            }

            if (failureProbability > 0d)
            {
                var effects = recordEffects ? new List<string>() : null;
                var state = ApplyTransition(step, action, definition, success: false, condition, effects);
                outcomes.Add(new TransitionOutcome(
                    failureProbability * conditionProbability,
                    state,
                    TransitionStatus.Failed,
                    (IReadOnlyList<string>?)effects ?? Array.Empty<string>(),
                    failureNote));
            }
        }

        var total = 0d;
        foreach (var outcome in outcomes)
            total += outcome.Probability;
        if (Math.Abs(total - 1d) > 1e-9)
        {
            return
            [
                TransitionOutcome.UnknownRules(
                    step,
                    $"Ruleset {_ruleset.Version.Display} produced outcome probabilities summing to {total:0.#####}; refusing to fabricate"),
            ];
        }

        return outcomes;
    }

    private enum Illegality : byte
    {
        None,
        NotInProgress,
        NotDefined,
        NotSendable,
        LevelTooLow,
        ExpertRecipe,
        RecipeLevelGap,
        RequiresSpecialist,
        RequiresManipulationUnlock,
        InsufficientCp,
        InsufficientDurability,
        RequiresGoodOrExcellent,
        RequiresFirstStep,
        RequiresPreviousAction,
        RequiresObserve,
        RequiresInnerQuiet,
        RequiresInnerQuiet10,
        WasteNotActive,
        RequiresHeartAndSoulAvailable,
        NoRemainingUses,
        RequiresTrainedPerfectionAvailable,
        RequiresFinalAppraisal,
        FinalAppraisalActive,
        InnovationActive,
        RequiresExpedience,
        ReplacedByDaringTouch,
    }

    private Illegality CheckLegality(StepState step, CraftAction action)
    {
        if (GetResult(step) != CraftResult.InProgress)
            return Illegality.NotInProgress;
        if (!_ruleset.TryGet(action, out var definition))
            return Illegality.NotDefined;
        if (!CraftActionCatalog.IsSupported(action)
            || CraftActionCatalog.IsExplicitlyNonSendable(action))
        {
            return Illegality.NotSendable;
        }
        if (action == CraftAction.SteadyHand && (step.SteadyHandLeft <= 0 || step.SteadyHandSteps > 0)
            || action == CraftAction.MaterialMiracle && (step.MaterialMiracleLeft <= 0 || step.MaterialMiracleMs > 0))
            return Illegality.NoRemainingUses;
        if (_craft.StatLevel < definition.MinimumLevel)
            return Illegality.LevelTooLow;
        if (definition.DisallowExpertRecipe && _craft.IsExpert)
            return Illegality.ExpertRecipe;
        if (definition.MinimumRecipeLevelGap > 0
            && _craft.StatLevel - _craft.CraftLevel < definition.MinimumRecipeLevelGap)
        {
            return Illegality.RecipeLevelGap;
        }

        var flags = definition.Flags;
        if ((flags & CraftActionFlags.RequiresSpecialist) != 0 && !_craft.Specialist)
            return Illegality.RequiresSpecialist;
        if ((flags & CraftActionFlags.RequiresManipulationUnlock) != 0 && !_craft.UnlockedManipulation)
            return Illegality.RequiresManipulationUnlock;

        if (step.RemainingCP < GetCpCost(step, definition))
            return Illegality.InsufficientCp;

        var durabilityCost = GetDurabilityCost(step, definition);
        if (durabilityCost > 0 && step.Durability <= 0)
            return Illegality.InsufficientDurability;

        var favorable = step.Condition is CraftCondition.Good or CraftCondition.Excellent;
        if ((flags & CraftActionFlags.RequiresGoodOrExcellent) != 0
            && !favorable
            && !step.HasHeartAndSoul)
        {
            return Illegality.RequiresGoodOrExcellent;
        }

        if ((flags & CraftActionFlags.RequiresFirstStep) != 0 && step.Index != 1)
            return Illegality.RequiresFirstStep;
        if (definition.RequiredPreviousAction != CraftAction.None
            && step.PreviousAction != definition.RequiredPreviousAction)
        {
            return Illegality.RequiresPreviousAction;
        }
        if ((flags & CraftActionFlags.RequiresObserve) != 0 && step.PreviousAction != CraftAction.Observe)
            return Illegality.RequiresObserve;
        if ((flags & CraftActionFlags.RequiresInnerQuiet) != 0 && step.InnerQuietStacks <= 0)
            return Illegality.RequiresInnerQuiet;
        if ((flags & CraftActionFlags.RequiresInnerQuiet10) != 0 && step.InnerQuietStacks < 10)
            return Illegality.RequiresInnerQuiet10;
        if ((flags & CraftActionFlags.RequiresNotWasteNot) != 0 && step.HasWasteNot)
            return Illegality.WasteNotActive;
        if ((flags & CraftActionFlags.RequiresHeartAndSoulAvailable) != 0
            && (!step.HeartAndSoulAvailable || step.HasHeartAndSoul))
        {
            return Illegality.RequiresHeartAndSoulAvailable;
        }
        if ((flags & CraftActionFlags.ConsumesCarefulObservation) != 0 && step.CarefulObservationLeft <= 0)
            return Illegality.NoRemainingUses;
        if ((flags & CraftActionFlags.RequiresTrainedPerfectionAvailable) != 0
            && (!step.TrainedPerfectionAvailable || step.HasTrainedPerfection))
        {
            return Illegality.RequiresTrainedPerfectionAvailable;
        }
        if ((flags & CraftActionFlags.RequiresFinalAppraisal) != 0 && !step.HasFinalAppraisal)
            return Illegality.RequiresFinalAppraisal;
        if ((flags & CraftActionFlags.RequiresFinalAppraisalInactive) != 0 && step.HasFinalAppraisal)
            return Illegality.FinalAppraisalActive;
        if (definition.RequiresQuickInnovationAvailable && !step.QuickInnovationAvailable)
            return Illegality.NoRemainingUses;
        if (definition.RequiresInnovationInactive && step.HasInnovation)
            return Illegality.InnovationActive;
        if (action == CraftAction.DaringTouch && !step.HasExpedience)
            return Illegality.RequiresExpedience;
        if (action == CraftAction.HastyTouch && _craft.StatLevel >= 96 && step.HasExpedience)
            return Illegality.ReplacedByDaringTouch;

        return Illegality.None;
    }

    /// <summary>Diagnostic text for a legality failure; built only on public diagnostic paths.</summary>
    private string DescribeIllegality(Illegality reason, StepState step, CraftAction action)
    {
        if (reason == Illegality.NotInProgress)
            return $"Craft is not in progress ({GetResult(step)})";
        if (reason == Illegality.NotDefined || !_ruleset.TryGet(action, out var definition))
            return $"Action {action} is not defined in ruleset {_ruleset.Version.Display}";

        return reason switch
        {
            Illegality.NotSendable => $"Action {action} cannot be resolved to a current-client crafting action",
            Illegality.LevelTooLow => $"Level {_craft.StatLevel} is below the {definition.MinimumLevel} requirement of {action}",
            Illegality.ExpertRecipe => $"{action} cannot be used on expert recipes",
            Illegality.RecipeLevelGap => $"{action} requires a {_craft.StatLevel - _craft.CraftLevel + definition.MinimumRecipeLevelGap}-level recipe gap",
            Illegality.RequiresSpecialist => $"{action} requires the crafting specialist trait",
            Illegality.RequiresManipulationUnlock => $"{action} requires the Manipulation unlock",
            Illegality.InsufficientCp => $"Insufficient CP ({step.RemainingCP} < {GetCpCost(step, definition)})",
            Illegality.InsufficientDurability => "Insufficient durability",
            Illegality.RequiresGoodOrExcellent => $"{action} requires Good/Excellent (or Heart and Soul)",
            Illegality.RequiresFirstStep => $"{action} requires the first step",
            Illegality.RequiresPreviousAction => $"{action} requires {definition.RequiredPreviousAction} as the previous action",
            Illegality.RequiresObserve => $"{action} requires Observe as the previous action",
            Illegality.RequiresInnerQuiet => $"{action} requires Inner Quiet",
            Illegality.RequiresInnerQuiet10 => $"{action} requires 10 Inner Quiet stacks",
            Illegality.WasteNotActive => $"{action} cannot be used while Waste Not is active",
            Illegality.RequiresHeartAndSoulAvailable => $"{action} requires Heart and Soul to be available",
            Illegality.NoRemainingUses => $"{action} has no remaining uses",
            Illegality.RequiresTrainedPerfectionAvailable => $"{action} requires Trained Perfection to be available",
            Illegality.RequiresFinalAppraisal => $"{action} requires Final Appraisal to be active",
            Illegality.FinalAppraisalActive => $"{action} cannot be used while Final Appraisal is active",
            Illegality.InnovationActive => $"{action} cannot be used while Innovation is active",
            Illegality.RequiresExpedience => $"{action} requires Expedience",
            Illegality.ReplacedByDaringTouch => $"{action} is replaced by Daring Touch while Expedience is active",
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null),
        };
    }

    private StepState ApplyTransition(
        StepState step,
        CraftAction action,
        CraftActionDefinition definition,
        bool success,
        CraftCondition? conditionOverride,
        List<string>? effects)
    {
        var flags = definition.Flags;
        var progress = step.Progress;
        var quality = step.Quality;
        var durability = step.Durability;
        var cp = step.RemainingCP - GetCpCost(step, definition);
        var carefulObservation = step.CarefulObservationLeft;
        var heartAndSoulAvailable = step.HeartAndSoulAvailable;
        var hasHeartAndSoul = step.HasHeartAndSoul;
        var trainedPerfectionAvailable = step.TrainedPerfectionAvailable;
        var hasTrainedPerfection = step.HasTrainedPerfection;
        var quickInnovationAvailable = step.QuickInnovationAvailable;
        var wasteNot = step.WasteNotSteps;
        var manipulation = step.ManipulationSteps;
        var veneration = step.VenerationSteps;
        var innovation = step.InnovationSteps;
        var innerQuiet = step.InnerQuietStacks;
        var greatStrides = step.GreatStridesSteps;
        var finalAppraisal = step.FinalAppraisalSteps;
        var muscleMemory = step.MuscleMemorySteps;
        var expedience = step.ExpedienceSteps;

        var consumesStep = (flags & CraftActionFlags.ConsumesStep) != 0;
        if (consumesStep)
        {
            if (wasteNot > 0) wasteNot--;
            if (manipulation > 0) manipulation--;
            if (veneration > 0) veneration--;
            if (innovation > 0) innovation--;
            if (greatStrides > 0) greatStrides--;
            if (finalAppraisal > 0) finalAppraisal--;
            if (muscleMemory > 0) muscleMemory--;
            if (expedience > 0) expedience--;
        }

        var durabilityCost = GetDurabilityCost(step, definition);
        if (hasTrainedPerfection && definition.DurabilityCost > 0)
        {
            hasTrainedPerfection = false;
            effects?.Add("TrainedPerfection consumed");
        }

        durability -= durabilityCost;
        if (durabilityCost > 0)
            effects?.Add($"durability-{durabilityCost}");

        if (success)
        {
            if ((flags & CraftActionFlags.Progress) != 0)
            {
                var potency = definition.ProgressPotencyAtLevel(_craft.StatLevel);
                if (definition.HalvesPotencyBelowDurabilityCost
                    && step.Durability < GetDurabilityCost(step, definition))
                {
                    potency /= 2;
                }

                var multiplier = 1d
                    + (step.HasVeneration ? _ruleset.Formulas.VenerationMultiplier : 0d)
                    + (step.HasMuscleMemory && action != CraftAction.MuscleMemory
                        ? _ruleset.Formulas.MuscleMemoryMultiplier
                        : 0d);
                if (step.HasMuscleMemory && action != CraftAction.MuscleMemory)
                {
                    muscleMemory = 0;
                    effects?.Add("MuscleMemory consumed");
                }

                multiplier *= ProgressMultiplier(step.Condition);
                var gained = CalcProgress(potency * multiplier);
                progress += gained;
                effects?.Add($"progress+{gained}");
            }

            if ((flags & CraftActionFlags.Quality) != 0)
            {
                var potency = definition.QualityPotency
                    + checked(definition.QualityPotencyPerInnerQuietStack * innerQuiet);
                var hadGreatStrides = step.HasGreatStrides;
                var buffMultiplier = 1d
                    + (step.HasInnovation ? _ruleset.Formulas.InnovationMultiplier : 0d)
                    + (hadGreatStrides ? _ruleset.Formulas.GreatStridesMultiplier : 0d);
                var multiplier = QualityMultiplier(step.Condition)
                    * (1d + _ruleset.Formulas.InnerQuietMultiplierPerStack * innerQuiet)
                    * buffMultiplier;
                if (hadGreatStrides)
                {
                    greatStrides = 0;
                    effects?.Add("GreatStrides consumed");
                }

                var gained = CalcQuality(potency * multiplier);
                quality += gained;
                effects?.Add($"quality+{gained}");
            }

            // Inner Quiet stack updates are NOT nested under the quality flag: the Inner Quiet
            // action itself (quality potency 0) must still add a stack.
            if ((flags & CraftActionFlags.ConsumesInnerQuiet) != 0)
            {
                innerQuiet = 0;
                effects?.Add("InnerQuiet consumed");
            }
            else if ((flags & CraftActionFlags.AddsInnerQuiet2) != 0)
            {
                innerQuiet = Math.Min(_ruleset.Formulas.InnerQuietMaxStacks, innerQuiet + 2);
                effects?.Add("InnerQuiet+2");
            }
            else if ((flags & CraftActionFlags.AddsInnerQuiet) != 0)
            {
                innerQuiet = Math.Min(_ruleset.Formulas.InnerQuietMaxStacks, innerQuiet + 1);
                effects?.Add("InnerQuiet+1");
            }

            if (action == CraftAction.HastyTouch && _craft.StatLevel >= 96)
            {
                expedience = 1;
                effects?.Add("Expedience(1)");
            }
        }
        else if (definition.InnerQuietStacksLostOnFailure > 0 && innerQuiet > 0)
        {
            innerQuiet = Math.Max(0, innerQuiet - definition.InnerQuietStacksLostOnFailure);
            effects?.Add($"InnerQuiet-{definition.InnerQuietStacksLostOnFailure} (failure)");
        }

        switch (definition.Effect)
        {
            case BuffEffectKind.TricksOfTheTrade:
                cp += _ruleset.Formulas.TricksOfTheTradeCpGain;
                effects?.Add($"cp+{_ruleset.Formulas.TricksOfTheTradeCpGain}");
                break;
            case BuffEffectKind.MastersMend:
                durability += _ruleset.Formulas.MastersMendDurabilityGain;
                effects?.Add($"durability+{_ruleset.Formulas.MastersMendDurabilityGain}");
                break;
            case BuffEffectKind.WasteNot4:
                wasteNot = NewDuration(step, 4);
                effects?.Add("WasteNot(4)");
                break;
            case BuffEffectKind.WasteNot8:
                wasteNot = NewDuration(step, 8);
                effects?.Add("WasteNot(8)");
                break;
            case BuffEffectKind.Manipulation8:
                manipulation = NewDuration(step, 8);
                effects?.Add("Manipulation(8)");
                break;
            case BuffEffectKind.Veneration4:
                veneration = NewDuration(step, 4);
                effects?.Add("Veneration(4)");
                break;
            case BuffEffectKind.Innovation4:
                innovation = NewDuration(step, 4);
                effects?.Add("Innovation(4)");
                break;
            case BuffEffectKind.GreatStrides3:
                greatStrides = NewDuration(step, 3);
                effects?.Add("GreatStrides(3)");
                break;
            case BuffEffectKind.MuscleMemory5:
                muscleMemory = NewDuration(step, 5);
                effects?.Add("MuscleMemory(5)");
                break;
            case BuffEffectKind.FinalAppraisal5:
                finalAppraisal = NewDuration(step, 5);
                effects?.Add("FinalAppraisal(5)");
                break;
            case BuffEffectKind.RemoveFinalAppraisal:
                finalAppraisal = 0;
                effects?.Add("FinalAppraisal removed");
                break;
            case BuffEffectKind.HeartAndSoul:
                heartAndSoulAvailable = false;
                hasHeartAndSoul = true;
                effects?.Add("HeartAndSoul activated");
                break;
            case BuffEffectKind.CarefulObservation:
                carefulObservation--;
                effects?.Add("CarefulObservation-1");
                break;
            case BuffEffectKind.TrainedPerfection:
                trainedPerfectionAvailable = false;
                hasTrainedPerfection = true;
                effects?.Add("TrainedPerfection activated");
                break;
            case BuffEffectKind.QuickInnovation1:
                quickInnovationAvailable = false;
                innovation = NewDuration(step, 1);
                effects?.Add("QuickInnovation consumed");
                effects?.Add("Innovation(1)");
                break;
            case BuffEffectKind.ImmaculateMend:
                durability = _craft.CraftDurability;
                effects?.Add("durability=max");
                break;
            case BuffEffectKind.TrainedEye:
                quality = _craft.CraftQualityMax;
                effects?.Add("quality=max");
                break;
        }

        if ((flags & CraftActionFlags.Progress) != 0
            && step.HasFinalAppraisal
            && progress >= _craft.CraftProgress)
        {
            progress = Math.Max(0, _craft.CraftProgress - 1);
            finalAppraisal = 0;
            effects?.Add("FinalAppraisal clamped progress");
        }

        if (step.HasManipulation
            && action != CraftAction.Manipulation
            && consumesStep
            && progress < _craft.CraftProgress
            && durability > 0)
        {
            durability += _ruleset.Formulas.ManipulationDurabilityPerStep;
            effects?.Add($"Manipulation+{_ruleset.Formulas.ManipulationDurabilityPerStep}");
        }

        if ((flags & CraftActionFlags.ConsumesHeartAndSoul) != 0
            && step.HasHeartAndSoul
            && step.Condition is not (CraftCondition.Good or CraftCondition.Excellent))
        {
            hasHeartAndSoul = false;
            effects?.Add("HeartAndSoul consumed");
        }

        var nextCondition = conditionOverride ?? ConditionEffectModel.NextDeterministic(
            step.Condition,
            (flags & CraftActionFlags.KeepsCurrentCondition) != 0);
        if (nextCondition != step.Condition)
            effects?.Add($"condition:{nextCondition}");

        return new StepState
        {
            Index = consumesStep ? step.Index + 1 : step.Index,
            Progress = Math.Clamp(progress, 0, _craft.CraftProgress),
            Quality = Math.Clamp(quality, 0, _craft.CraftQualityMax),
            Durability = Math.Clamp(durability, 0, _craft.CraftDurability),
            RemainingCP = Math.Clamp(cp, 0, _craft.StatCP),
            Condition = nextCondition,
            PreviousAction = action,
            CarefulObservationLeft = carefulObservation,
            HeartAndSoulAvailable = heartAndSoulAvailable,
            HasHeartAndSoul = hasHeartAndSoul,
            TrainedPerfectionAvailable = trainedPerfectionAvailable,
            HasTrainedPerfection = hasTrainedPerfection,
            QuickInnovationAvailable = quickInnovationAvailable,
            WasteNotSteps = wasteNot,
            ManipulationSteps = manipulation,
            InnerQuietStacks = innerQuiet,
            VenerationSteps = veneration,
            InnovationSteps = innovation,
            GreatStridesSteps = greatStrides,
            FinalAppraisalSteps = finalAppraisal,
            MuscleMemorySteps = muscleMemory,
            SteadyHandSteps = action == CraftAction.SteadyHand ? NewDuration(step, 3)
                : Math.Max(0, step.SteadyHandSteps - (consumesStep ? 1 : 0)),
            SteadyHandLeft = step.SteadyHandLeft - (action == CraftAction.SteadyHand ? 1 : 0),
            MaterialMiracleLeft = step.MaterialMiracleLeft - (action == CraftAction.MaterialMiracle ? 1 : 0),
            MaterialMiracleMs = action == CraftAction.MaterialMiracle ? 45000 : Math.Max(0, step.MaterialMiracleMs - AnimationDurationMs(action)),
            ExpedienceSteps = expedience,
        };
    }

    public int GetCpCost(StepState step, CraftAction action)
        => _context.Ruleset.TryGet(action, out var definition)
            ? GetCpCost(step, definition)
            : throw new ArgumentOutOfRangeException(nameof(action), action, "Action is not modeled");

    private int GetCpCost(StepState step, CraftActionDefinition definition)
    {
        var cost = definition.CpCost;
        if (HasComboDiscount(definition, step.PreviousAction))
            cost = _ruleset.Formulas.ComboDiscountCpCost;
        if (cost > 0 && HalvesCp(step.Condition))
            cost = (cost + _ruleset.Formulas.CpCostDivisor - 1) / _ruleset.Formulas.CpCostDivisor;
        return cost;
    }

    private int GetDurabilityCost(StepState step, CraftActionDefinition definition)
    {
        var cost = definition.DurabilityCost;
        if (cost <= 0)
            return 0;
        if (step.HasTrainedPerfection)
            return 0;
        if (step.HasWasteNot)
            cost = (cost + _ruleset.Formulas.DurabilityCostDivisor - 1) / _ruleset.Formulas.DurabilityCostDivisor;
        if (HalvesDurability(step.Condition))
            cost = (cost + _ruleset.Formulas.DurabilityCostDivisor - 1) / _ruleset.Formulas.DurabilityCostDivisor;
        return cost;
    }

    private static bool HasComboDiscount(CraftActionDefinition definition, CraftAction previous)
        => definition.Combo switch
        {
            ComboPrevious.BasicTouch => previous == CraftAction.BasicTouch,
            ComboPrevious.StandardTouchOrObserve => previous is CraftAction.StandardTouch or CraftAction.Observe,
            _ => false,
        };

    private static int AnimationDurationMs(CraftAction action)
        => CraftActionPacing.IsLengthyAnimation(action) ? 2500 : 1250;

    private int NewDuration(StepState step, int baseDuration)
        => baseDuration + BuffExtension(step.Condition);

    private static bool IsTabulated(CraftCondition condition) => (uint)condition < ConditionCount;

    private double QualityMultiplier(CraftCondition condition)
        => IsTabulated(condition) ? _qualityMultiplier[(int)condition] : _ruleset.ConditionEffects.QualityMultiplier(condition);

    private double ProgressMultiplier(CraftCondition condition)
        => IsTabulated(condition) ? _progressMultiplier[(int)condition] : _ruleset.ConditionEffects.ProgressMultiplier(condition);

    private bool HalvesCp(CraftCondition condition)
        => IsTabulated(condition) ? _halvesCp[(int)condition] : _ruleset.ConditionEffects.HalvesCp(condition);

    private bool HalvesDurability(CraftCondition condition)
        => IsTabulated(condition) ? _halvesDurability[(int)condition] : _ruleset.ConditionEffects.HalvesDurability(condition);

    private int BuffExtension(CraftCondition condition)
        => IsTabulated(condition) ? _buffExtension[(int)condition] : _ruleset.ConditionEffects.BuffExtension(condition);

    private int CalcProgress(double potency)
    {
        var config = _ruleset.Formulas;
        var divider = Math.Max(1, _craft.CraftProgressDivider);
        var modifier = _craft.CraftProgressModifier > 0 ? _craft.CraftProgressModifier : 100;
        var baseValue = _craft.StatCraftsmanship * config.StatScaleFactor / (double)divider + config.ProgressBaseAddend;
        if (_craft.StatLevel <= _craft.CraftLevel)
            baseValue *= modifier / 100d;
        baseValue = Math.Floor(baseValue);
        return Math.Max(1, (int)Math.Floor(baseValue * potency / config.PotencyDivisor));
    }

    private int CalcQuality(double potency)
    {
        var config = _ruleset.Formulas;
        var divider = Math.Max(1, _craft.CraftQualityDivider);
        var modifier = _craft.CraftQualityModifier > 0 ? _craft.CraftQualityModifier : 100;
        var baseValue = _craft.StatControl * config.StatScaleFactor / (double)divider + config.QualityBaseAddend;
        if (_craft.StatLevel <= _craft.CraftLevel)
            baseValue *= modifier / 100d;
        baseValue = Math.Floor(baseValue);
        return Math.Max(1, (int)Math.Floor(baseValue * potency / config.PotencyDivisor));
    }
}
