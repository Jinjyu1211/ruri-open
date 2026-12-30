using System;
using System.Collections.Generic;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;

namespace Ruri.Crafting.Simulation;

/// <summary>
/// Allocation-free value state used by the compiled deterministic model. It carries exactly the
/// fields that influence the legality or payoff of a future deterministic action on a
/// non-expert, non-specialist recipe. The previous action is compressed to its combo class and
/// the step index to a first-step flag; both compressions are exact for those rules.
/// </summary>
internal struct PackedCraftState
{
    public int Progress;
    public int Quality;
    public short Durability;
    public short Cp;
    public byte InnerQuiet;
    public byte WasteNot;
    public byte Manipulation;
    public byte Veneration;
    public byte Innovation;
    public byte GreatStrides;
    public byte MuscleMemory;
    public byte FinalAppraisal;
    public byte Flags;
    public byte Combo;
    public byte Condition;

    public const byte FlagTrainedPerfectionAvailable = 1;
    public const byte FlagTrainedPerfectionActive = 2;
    public const byte FlagFirstStep = 4;

    public const byte ComboNone = 0;
    public const byte ComboBasicTouch = 1;
    public const byte ComboStandardOrObserve = 2;

    public readonly bool FirstStep => (Flags & FlagFirstStep) != 0;
    public readonly bool TrainedPerfectionAvailable => (Flags & FlagTrainedPerfectionAvailable) != 0;
    public readonly bool TrainedPerfectionActive => (Flags & FlagTrainedPerfectionActive) != 0;
}

/// <summary>Compact 128-bit identity of a packed state (used by transposition tables).</summary>
internal readonly record struct PackedStateKey(ulong Low, ulong High)
{
    public int Hash()
    {
        var value = Low * 0x9E3779B97F4A7C15UL ^ (High + 0x632BE59BD9B4E019UL) * 0xC2B2AE3D27D4EB4FUL;
        value ^= value >> 29;
        value *= 0xBF58476D1CE4E5B9UL;
        value ^= value >> 32;
        return (int)value;
    }
}

/// <summary>
/// Per-context compiled form of <see cref="CraftSimulator"/> for the deterministic path of
/// ordinary (non-expert, non-specialist) recipes. Every progress/quality increment is read from
/// tables that were produced by running the reference <see cref="CraftSimulator"/> itself on
/// probe states, so the arithmetic (including floating-point rounding) is the reference
/// arithmetic; buff ticking, durability/CP costs, combos and clamps mirror
/// <c>CraftSimulator.ApplyTransition</c> line by line. Differential tests lock the two together
/// and every plan produced from this model is replayed through the reference simulator before it
/// can be reported as Solved.
/// </summary>
internal sealed class CompiledCraftModel
{
    private const int ConditionCount = 11; // every CraftCondition value
    private const int MaxInnerQuiet = 10;

    private readonly CompiledAction[] _actions;
    private readonly int[] _actionIndexByEnum;
    private readonly int[] _progressGain;   // [action][ven][mm][cond][halved]
    private readonly int[] _qualityGain;    // [action][iq][inn][gs][cond]

    private CompiledCraftModel(CraftContext context, CompiledAction[] actions)
    {
        Context = context;
        var craft = context.Craft;
        MaxProgress = craft.CraftProgress;
        MaxQuality = craft.CraftQualityMax;
        MaxDurability = craft.CraftDurability;
        MaxCp = craft.StatCP;
        _actions = actions;
        _actionIndexByEnum = new int[1024];
        Array.Fill(_actionIndexByEnum, -1);
        for (var index = 0; index < actions.Length; index++)
            _actionIndexByEnum[(int)actions[index].Action] = index;
        _progressGain = new int[actions.Length * 2 * 2 * ConditionCount * 2];
        _qualityGain = new int[actions.Length * (MaxInnerQuiet + 1) * 2 * 2 * ConditionCount];
        Formulas = context.Ruleset.Formulas;
        Effects = context.Ruleset.ConditionEffects;
    }

    public CraftContext Context { get; }
    public int MaxProgress { get; }
    public int MaxQuality { get; }
    public int MaxDurability { get; }
    public int MaxCp { get; }
    public CraftFormulaConfig Formulas { get; }
    public ConditionEffectModel Effects { get; }
    public int ActionCount => _actions.Length;

    public CraftAction ActionAt(int index) => _actions[index].Action;

    public ref readonly CompiledAction Definition(int index) => ref _actions[index];

    public int IndexOf(CraftAction action)
        => (int)action is >= 0 and < 1024 ? _actionIndexByEnum[(int)action] : -1;

    /// <summary>
    /// Why this context cannot be compiled (null when supported). The compiled model only covers
    /// rules it reproduces exactly; everything else stays on the reference solvers.
    /// </summary>
    public static string? WhyUnsupported(CraftContext context)
    {
        var craft = context.Craft;
        if (craft.Specialist)
            return "specialist resources";
        // Ordinary recipes use the deterministic cycle. Expert recipes are compiled for their
        // NOMINAL deterministic path only (exactly what CraftSimulator.SimulateDeterministic
        // does); plans for them must additionally pass ExpertPlanRobustness before use.
        var kind = context.Ruleset.ConditionTransitions.Kind;
        if (craft.IsExpert ? kind != ConditionTransitionKind.ModeledMatrix : kind != ConditionTransitionKind.DeterministicCycle)
            return craft.IsExpert ? "expert condition model unavailable" : "non-deterministic condition model";
        if (StateValidator.ValidateContext(context) is { } error)
            return error;
        if (craft.CraftDurability > short.MaxValue || craft.StatCP > short.MaxValue - 64)
            return "resource range";
        if (craft.CraftProgress > (1 << 24) || craft.CraftQualityMax > (1 << 24))
            return "progress/quality range";
        return null;
    }

    /// <summary>Why a concrete step cannot be represented exactly (null when it can).</summary>
    public string? WhyUnsupported(StepState state)
    {
        if (StateValidator.ValidateStep(Context.Craft, state) is { } error)
            return error;
        if (!Enum.IsDefined(state.Condition) || (int)state.Condition >= ConditionCount)
            return $"condition {state.Condition}";
        if (state.HeartAndSoulAvailable || state.HasHeartAndSoul || state.CarefulObservationLeft > 0
            || state.QuickInnovationAvailable)
            return "specialist resources";
        // Field widths of PackedStateKey; ordinary recipes never exceed them (no Primed condition).
        // Primed (+2) can push a freshly cast buff past its base length; widths still fit.
        if (state.InnerQuietStacks > 10 || state.WasteNotSteps > 13 || state.ManipulationSteps > 13
            || state.VenerationSteps > 6 || state.InnovationSteps > 6 || state.GreatStridesSteps > 5
            || state.MuscleMemorySteps > 7 || state.FinalAppraisalSteps > 7)
            return "buff range";
        return null;
    }

    public static CompiledCraftModel Compile(CraftContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (WhyUnsupported(context) is { } reason)
            throw new NotSupportedException($"Compiled craft model unsupported: {reason}");

        var craft = context.Craft;
        var ruleset = context.Ruleset;
        var actions = new List<CompiledAction>();
        foreach (var action in Enum.GetValues<CraftAction>())
        {
            if (action is CraftAction.None or CraftAction.Groundwork2 or CraftAction.SteadyHand or CraftAction.MaterialMiracle)
                continue; // Groundwork2 is the same client action as Groundwork.
            if (!ruleset.TryGet(action, out var definition))
                continue;
            if (!CraftActionCatalog.IsSupported(action) || CraftActionCatalog.IsExplicitlyNonSendable(action))
                continue;
            if (definition.IsStochastic)
                continue;
            if (craft.StatLevel < definition.MinimumLevel)
                continue;
            if (definition.DisallowExpertRecipe && craft.IsExpert)
                continue;
            if (definition.MinimumRecipeLevelGap > 0
                && craft.StatLevel - craft.CraftLevel < definition.MinimumRecipeLevelGap)
                continue;
            var flags = definition.Flags;
            if ((flags & CraftActionFlags.RequiresSpecialist) != 0 && !craft.Specialist)
                continue;
            if ((flags & CraftActionFlags.RequiresManipulationUnlock) != 0 && !craft.UnlockedManipulation)
                continue;
            if (definition.RequiresQuickInnovationAvailable)
                continue; // specialist-only resource
            if ((flags & (CraftActionFlags.RequiresHeartAndSoulAvailable | CraftActionFlags.ConsumesCarefulObservation
                          | CraftActionFlags.RequiresFinalAppraisal | CraftActionFlags.RequiresObserve)) != 0)
                continue; // specialist / non-sendable families
            if (action is CraftAction.HastyTouch or CraftAction.DaringTouch)
                continue;
            // Expert plans must stay valid when Primed extends buffs: Final Appraisal could keep
            // clamping the finishing action and an extended Waste Not would forbid a planned
            // Prudent action, so those actions are not used for expert recipes.
            if (craft.IsExpert && action is CraftAction.FinalAppraisal or CraftAction.RemoveFinalAppraisal
                    or CraftAction.PrudentTouch or CraftAction.PrudentSynthesis)
                continue;
            actions.Add(new CompiledAction(action, definition));
        }

        var model = new CompiledCraftModel(context, actions.ToArray());
        model.BuildGainTables();
        return model;
    }

    private void BuildGainTables()
    {
        // Probe the reference simulator with unclamped maxima: the increments only depend on
        // stats, recipe divisors/modifiers, potency and multipliers, never on the maxima.
        var craft = Context.Craft with
        {
            CraftProgress = 1 << 28,
            CraftQualityMax = 1 << 28,
            CraftDurability = Math.Max(Context.Craft.CraftDurability, 100),
            StatCP = 20_000,
        };
        var simulator = new CraftSimulator(new CraftContext(craft, Context.Ruleset));
        for (var index = 0; index < _actions.Length; index++)
        {
            ref readonly var action = ref _actions[index];
            for (var condition = 0; condition < ConditionCount; condition++)
            {
                var conditionValue = ConditionOf(condition);
                if (action.RequiresGoodOrExcellent && conditionValue is not (CraftCondition.Good or CraftCondition.Excellent))
                    continue;
                if (action.IsProgress)
                {
                    for (var ven = 0; ven < 2; ven++)
                    for (var mm = 0; mm < 2; mm++)
                    for (var halved = 0; halved < 2; halved++)
                    {
                        if (halved == 1 && !action.HalvesPotencyBelowDurabilityCost)
                            continue;
                        if (mm == 1 && action.Action == CraftAction.MuscleMemory)
                            continue;
                        // Durability 1 is below every (possibly condition-halved) cost, so the
                        // reference applies its halving; 100 is above every cost.
                        var probe = ProbeState(action, conditionValue, iq: 0, inn: false, gs: false,
                            ven: ven == 1, mm: mm == 1, durability: halved == 1 ? 1 : 100);
                        var next = simulator.SimulateDeterministic(probe, action.Action);
                        if (next.State == probe)
                            throw new InvalidOperationException($"Probe for {action.Action} was rejected: {string.Join(";", next.AppliedEffects)}");
                        _progressGain[ProgressIndex(index, ven, mm, condition, halved)] = next.State.Progress - probe.Progress;
                    }
                }

                if (action.IsQuality && action.Effect != BuffEffectKind.TrainedEye)
                {
                    for (var iq = 0; iq <= MaxInnerQuiet; iq++)
                    for (var inn = 0; inn < 2; inn++)
                    for (var gs = 0; gs < 2; gs++)
                    {
                        if (action.RequiresInnerQuiet && iq == 0)
                            continue;
                        if (action.RequiresInnerQuiet10 && iq < 10)
                            continue;
                        var probe = ProbeState(action, conditionValue, iq, inn == 1, gs == 1, ven: false, mm: false, durability: 100);
                        var next = simulator.SimulateDeterministic(probe, action.Action);
                        if (next.State == probe)
                            throw new InvalidOperationException($"Probe for {action.Action} was rejected: {string.Join(";", next.AppliedEffects)}");
                        _qualityGain[QualityIndex(index, iq, inn, gs, condition)] = next.State.Quality - probe.Quality;
                    }
                }
            }
        }
    }

    private static StepState ProbeState(in CompiledAction action, CraftCondition condition, int iq, bool inn, bool gs,
        bool ven, bool mm, int durability) => new()
        {
            Index = action.RequiresFirstStep ? 1 : 2,
            Durability = durability,
            Progress = 0,
            Quality = 0,
            RemainingCP = 10_000,
            Condition = condition,
            PreviousAction = action.RequiredPreviousAction,
            InnerQuietStacks = iq,
            InnovationSteps = inn ? 2 : 0,
            GreatStridesSteps = gs ? 2 : 0,
            VenerationSteps = ven ? 2 : 0,
            MuscleMemorySteps = mm ? 2 : 0,
            TrainedPerfectionAvailable = true,
        };

    private int ProgressIndex(int action, int ven, int mm, int condition, int halved)
        => (((action * 2 + ven) * 2 + mm) * ConditionCount + condition) * 2 + halved;

    private int QualityIndex(int action, int iq, int inn, int gs, int condition)
        => (((action * (MaxInnerQuiet + 1) + iq) * 2 + inn) * 2 + gs) * ConditionCount + condition;

    /// <summary>Exact progress increment of a progress action under the given multipliers.</summary>
    public int ProgressGain(int action, bool veneration, bool muscleMemory, int condition, bool halved)
        => _progressGain[ProgressIndex(action, veneration ? 1 : 0,
            muscleMemory && _actions[action].Action != CraftAction.MuscleMemory ? 1 : 0, condition, halved ? 1 : 0)];

    /// <summary>Exact quality increment of a quality action under the given multipliers.</summary>
    public int QualityGain(int action, int innerQuiet, bool innovation, bool greatStrides, int condition)
        => _qualityGain[QualityIndex(action, innerQuiet, innovation ? 1 : 0, greatStrides ? 1 : 0, condition)];

    /// <summary>Condition index = enum value (Normal 0, Good 1, Excellent 2, Poor 3, then the
    /// special conditions). Special conditions only appear as an observed root condition of an
    /// ordinary recipe; the deterministic path afterwards follows NextDeterministic.</summary>
    public static int ConditionIndex(CraftCondition condition)
        => (int)condition is >= 0 and < ConditionCount
            ? (int)condition
            : throw new ArgumentOutOfRangeException(nameof(condition), condition, "Unsupported condition");

    public static CraftCondition ConditionOf(int index) => (CraftCondition)index;

    public PackedCraftState Pack(StepState state)
    {
        var flags = (byte)0;
        if (state.TrainedPerfectionAvailable)
            flags |= PackedCraftState.FlagTrainedPerfectionAvailable;
        if (state.HasTrainedPerfection)
            flags |= PackedCraftState.FlagTrainedPerfectionActive;
        if (state.Index == 1)
            flags |= PackedCraftState.FlagFirstStep;
        return new PackedCraftState
        {
            Progress = state.Progress,
            Quality = state.Quality,
            Durability = (short)state.Durability,
            Cp = (short)state.RemainingCP,
            InnerQuiet = (byte)state.InnerQuietStacks,
            WasteNot = (byte)state.WasteNotSteps,
            Manipulation = (byte)state.ManipulationSteps,
            Veneration = (byte)state.VenerationSteps,
            Innovation = (byte)state.InnovationSteps,
            GreatStrides = (byte)state.GreatStridesSteps,
            MuscleMemory = (byte)state.MuscleMemorySteps,
            FinalAppraisal = (byte)state.FinalAppraisalSteps,
            Flags = flags,
            Combo = ComboClass(state.PreviousAction),
            Condition = (byte)ConditionIndex(state.Condition),
        };
    }

    public static byte ComboClass(CraftAction previous) => previous switch
    {
        CraftAction.BasicTouch => PackedCraftState.ComboBasicTouch,
        CraftAction.StandardTouch or CraftAction.Observe => PackedCraftState.ComboStandardOrObserve,
        _ => PackedCraftState.ComboNone,
    };

    public bool IsInProgress(in PackedCraftState state)
        => state.Progress < MaxProgress && state.Durability > 0;

    public int CpCost(in PackedCraftState state, int action)
    {
        ref readonly var definition = ref _actions[action];
        var cost = definition.BaseCpCost;
        if (definition.Combo == ComboPrevious.BasicTouch && state.Combo == PackedCraftState.ComboBasicTouch)
            cost = Formulas.ComboDiscountCpCost;
        else if (definition.Combo == ComboPrevious.StandardTouchOrObserve && state.Combo == PackedCraftState.ComboStandardOrObserve)
            cost = Formulas.ComboDiscountCpCost;
        if (cost > 0 && Effects.HalvesCp(ConditionOf(state.Condition)))
            cost = (cost + Formulas.CpCostDivisor - 1) / Formulas.CpCostDivisor;
        return cost;
    }

    public int DurabilityCost(in PackedCraftState state, int action)
    {
        var cost = _actions[action].BaseDurabilityCost;
        if (cost <= 0)
            return 0;
        if (state.TrainedPerfectionActive)
            return 0;
        if (state.WasteNot > 0)
            cost = (cost + Formulas.DurabilityCostDivisor - 1) / Formulas.DurabilityCostDivisor;
        if (Effects.HalvesDurability(ConditionOf(state.Condition)))
            cost = (cost + Formulas.DurabilityCostDivisor - 1) / Formulas.DurabilityCostDivisor;
        return cost;
    }

    /// <summary>Mirror of <c>CraftSimulator.CanUseActionCore</c> for the compiled action set.</summary>
    public bool CanUse(in PackedCraftState state, int action)
    {
        if (!IsInProgress(state))
            return false;
        ref readonly var definition = ref _actions[action];
        if (state.Cp < CpCost(state, action))
            return false;
        if (definition.RequiresGoodOrExcellent && state.Condition is not (1 or 2))
            return false;
        if (definition.RequiresFirstStep && !state.FirstStep)
            return false;
        if (definition.RequiredPreviousAction == CraftAction.BasicTouch && state.Combo != PackedCraftState.ComboBasicTouch)
            return false;
        if (definition.RequiredPreviousAction is not (CraftAction.None or CraftAction.BasicTouch))
            return false;
        if (definition.RequiresInnerQuiet && state.InnerQuiet <= 0)
            return false;
        if (definition.RequiresInnerQuiet10 && state.InnerQuiet < 10)
            return false;
        if (definition.RequiresNotWasteNot && state.WasteNot > 0)
            return false;
        if (definition.RequiresTrainedPerfectionAvailable
            && (!state.TrainedPerfectionAvailable || state.TrainedPerfectionActive))
            return false;
        if (definition.RequiresFinalAppraisalInactive && state.FinalAppraisal > 0)
            return false;
        return true;
    }

    /// <summary>
    /// Deterministic transition; returns false when the action is illegal. Mirrors
    /// <c>CraftSimulator.ApplyTransition(success: true, conditionOverride: null)</c>.
    /// </summary>
    public bool TryApply(in PackedCraftState state, int action, out PackedCraftState next)
    {
        if (!CanUse(state, action))
        {
            next = state;
            return false;
        }

        ref readonly var definition = ref _actions[action];
        next = state;
        var progress = state.Progress;
        var quality = state.Quality;
        var cp = state.Cp - CpCost(state, action);
        var consumesStep = definition.ConsumesStep;
        if (consumesStep)
        {
            if (next.WasteNot > 0) next.WasteNot--;
            if (next.Manipulation > 0) next.Manipulation--;
            if (next.Veneration > 0) next.Veneration--;
            if (next.Innovation > 0) next.Innovation--;
            if (next.GreatStrides > 0) next.GreatStrides--;
            if (next.FinalAppraisal > 0) next.FinalAppraisal--;
            if (next.MuscleMemory > 0) next.MuscleMemory--;
        }

        var durabilityCost = DurabilityCost(state, action);
        var flags = state.Flags;
        if (state.TrainedPerfectionActive && definition.BaseDurabilityCost > 0)
            flags = (byte)(flags & ~PackedCraftState.FlagTrainedPerfectionActive);
        var durability = state.Durability - durabilityCost;

        if (definition.IsProgress)
        {
            var halved = definition.HalvesPotencyBelowDurabilityCost && state.Durability < durabilityCost;
            var muscle = state.MuscleMemory > 0 && definition.Action != CraftAction.MuscleMemory;
            progress += ProgressGain(action, state.Veneration > 0, muscle, state.Condition, halved);
            if (muscle)
                next.MuscleMemory = 0;
        }

        var innerQuiet = (int)state.InnerQuiet;
        if (definition.IsQuality && definition.Effect != BuffEffectKind.TrainedEye)
        {
            quality += QualityGain(action, innerQuiet, state.Innovation > 0, state.GreatStrides > 0, state.Condition);
            if (state.GreatStrides > 0)
                next.GreatStrides = 0;
        }
        else if (definition.IsQuality && state.GreatStrides > 0)
        {
            // Trained Eye is a quality action with zero potency in the reference rules; it still
            // consumes Great Strides there.
            next.GreatStrides = 0;
        }

        if (definition.ConsumesInnerQuiet)
            innerQuiet = 0;
        else if (definition.AddsInnerQuiet2)
            innerQuiet = Math.Min(Formulas.InnerQuietMaxStacks, innerQuiet + 2);
        else if (definition.AddsInnerQuiet)
            innerQuiet = Math.Min(Formulas.InnerQuietMaxStacks, innerQuiet + 1);

        var extension = Effects.BuffExtension(ConditionOf(state.Condition));
        switch (definition.Effect)
        {
            case BuffEffectKind.TricksOfTheTrade: cp += Formulas.TricksOfTheTradeCpGain; break;
            case BuffEffectKind.MastersMend: durability += Formulas.MastersMendDurabilityGain; break;
            case BuffEffectKind.WasteNot4: next.WasteNot = (byte)(4 + extension); break;
            case BuffEffectKind.WasteNot8: next.WasteNot = (byte)(8 + extension); break;
            case BuffEffectKind.Manipulation8: next.Manipulation = (byte)(8 + extension); break;
            case BuffEffectKind.Veneration4: next.Veneration = (byte)(4 + extension); break;
            case BuffEffectKind.Innovation4: next.Innovation = (byte)(4 + extension); break;
            case BuffEffectKind.GreatStrides3: next.GreatStrides = (byte)(3 + extension); break;
            case BuffEffectKind.MuscleMemory5: next.MuscleMemory = (byte)(5 + extension); break;
            case BuffEffectKind.FinalAppraisal5: next.FinalAppraisal = (byte)(5 + extension); break;
            case BuffEffectKind.TrainedPerfection:
                flags = (byte)((flags & ~PackedCraftState.FlagTrainedPerfectionAvailable) | PackedCraftState.FlagTrainedPerfectionActive);
                break;
            case BuffEffectKind.ImmaculateMend: durability = MaxDurability; break;
            case BuffEffectKind.TrainedEye: quality = MaxQuality; break;
        }

        if (definition.IsProgress && state.FinalAppraisal > 0 && progress >= MaxProgress)
        {
            progress = Math.Max(0, MaxProgress - 1);
            next.FinalAppraisal = 0;
        }

        if (state.Manipulation > 0 && definition.Action != CraftAction.Manipulation && consumesStep
            && progress < MaxProgress && durability > 0)
        {
            durability += Formulas.ManipulationDurabilityPerStep;
        }

        var condition = definition.KeepsCurrentCondition
            ? state.Condition
            : (byte)ConditionIndex(ConditionEffectModel.NextDeterministic(ConditionOf(state.Condition), false));

        next.Progress = Math.Clamp(progress, 0, MaxProgress);
        next.Quality = Math.Clamp(quality, 0, MaxQuality);
        next.Durability = (short)Math.Clamp(durability, 0, MaxDurability);
        next.Cp = (short)Math.Clamp(cp, 0, MaxCp);
        next.InnerQuiet = (byte)innerQuiet;
        next.Condition = condition;
        next.Combo = definition.ComboClassAfter;
        if (consumesStep)
            flags = (byte)(flags & ~PackedCraftState.FlagFirstStep);
        next.Flags = flags;
        return true;
    }

    /// <summary>Exact key of a packed state.</summary>
    public static PackedStateKey Key(in PackedCraftState state)
    {
        // Progress and quality are below 2^24 by contract, so bits 24..31 of the low word hold
        // the condition. Field widths match the range checks in WhyUnsupported(StepState).
        var low = (ulong)(uint)state.Progress
            | (ulong)(state.Condition & 0xF) << 24
            | (ulong)(uint)state.Quality << 32;
        var high = (ulong)(ushort)state.Durability
            | (ulong)(ushort)state.Cp << 16
            | (ulong)(state.InnerQuiet & 0xF) << 32
            | (ulong)(state.WasteNot & 0xF) << 36
            | (ulong)(state.Manipulation & 0xF) << 40
            | (ulong)(state.Veneration & 0x7) << 44
            | (ulong)(state.Innovation & 0x7) << 47
            | (ulong)(state.GreatStrides & 0x7) << 50
            | (ulong)(state.MuscleMemory & 0x7) << 53
            | (ulong)(state.FinalAppraisal & 0x7) << 56
            | (ulong)(state.Flags & 0x7) << 59
            | (ulong)(state.Combo & 0x3) << 62;
        return new PackedStateKey(low, high);
    }
}

/// <summary>Immutable compiled view of one rules action.</summary>
internal readonly struct CompiledAction
{
    public CompiledAction(CraftAction action, CraftActionDefinition definition)
    {
        Action = action;
        var flags = definition.Flags;
        BaseCpCost = definition.CpCost;
        BaseDurabilityCost = definition.DurabilityCost;
        Combo = definition.Combo;
        RequiredPreviousAction = definition.RequiredPreviousAction;
        Effect = definition.Effect;
        IsProgress = (flags & CraftActionFlags.Progress) != 0;
        IsQuality = (flags & CraftActionFlags.Quality) != 0;
        ConsumesStep = (flags & CraftActionFlags.ConsumesStep) != 0;
        RequiresGoodOrExcellent = (flags & CraftActionFlags.RequiresGoodOrExcellent) != 0;
        RequiresFirstStep = (flags & CraftActionFlags.RequiresFirstStep) != 0;
        RequiresInnerQuiet = (flags & CraftActionFlags.RequiresInnerQuiet) != 0;
        RequiresInnerQuiet10 = (flags & CraftActionFlags.RequiresInnerQuiet10) != 0;
        RequiresNotWasteNot = (flags & CraftActionFlags.RequiresNotWasteNot) != 0;
        ConsumesInnerQuiet = (flags & CraftActionFlags.ConsumesInnerQuiet) != 0;
        AddsInnerQuiet = (flags & CraftActionFlags.AddsInnerQuiet) != 0;
        AddsInnerQuiet2 = (flags & CraftActionFlags.AddsInnerQuiet2) != 0;
        RequiresTrainedPerfectionAvailable = (flags & CraftActionFlags.RequiresTrainedPerfectionAvailable) != 0;
        RequiresFinalAppraisalInactive = (flags & CraftActionFlags.RequiresFinalAppraisalInactive) != 0;
        KeepsCurrentCondition = (flags & CraftActionFlags.KeepsCurrentCondition) != 0;
        HalvesPotencyBelowDurabilityCost = definition.HalvesPotencyBelowDurabilityCost;
        ComboClassAfter = CompiledCraftModel.ComboClass(action);
    }

    public CraftAction Action { get; }
    public int BaseCpCost { get; }
    public int BaseDurabilityCost { get; }
    public ComboPrevious Combo { get; }
    public CraftAction RequiredPreviousAction { get; }
    public BuffEffectKind Effect { get; }
    public bool IsProgress { get; }
    public bool IsQuality { get; }
    public bool ConsumesStep { get; }
    public bool RequiresGoodOrExcellent { get; }
    public bool RequiresFirstStep { get; }
    public bool RequiresInnerQuiet { get; }
    public bool RequiresInnerQuiet10 { get; }
    public bool RequiresNotWasteNot { get; }
    public bool ConsumesInnerQuiet { get; }
    public bool AddsInnerQuiet { get; }
    public bool AddsInnerQuiet2 { get; }
    public bool RequiresTrainedPerfectionAvailable { get; }
    public bool RequiresFinalAppraisalInactive { get; }
    public bool KeepsCurrentCondition { get; }
    public bool HalvesPotencyBelowDurabilityCost { get; }
    public byte ComboClassAfter { get; }
}
