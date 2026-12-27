using System;
using System.Collections.Generic;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Admissible relaxation tables for the exact search (clean-room, inspired by the public
/// description of Raphael's finish / quality-upper-bound / step-lower-bound solvers).
///
/// Relaxation (every simplification can only make the bound more optimistic):
/// <list type="bullet">
/// <item>Durability is priced in CP: every durability point an action consumes costs at least the
/// cheapest way the rules can supply it (Manipulation, Master's Mend, Immaculate Mend, or Waste Not
/// savings for that action's cost class). Durability that is already available (current
/// durability, remaining Manipulation/Waste Not steps, Trained Perfection, one final overdraw) is
/// credited at the most expensive class rate.</item>
/// <item>Progress and quality are planned separately and share only that CP-equivalent budget (or
/// the action budget for the step bound). Buff timers only tick on their own side.</item>
/// <item>Delicate Synthesis is split into a Basic-Touch-equivalent quality step plus a
/// zero-durability progress step costing the CP difference; the step bound pairs that progress
/// with quality steps.</item>
/// </list>
/// The tables are exact dynamic programs over the relaxed problem and are built once per craft
/// context (recipe + stats + ruleset), then shared by every search node and every live step.
/// </summary>
internal sealed class CraftBoundTables
{
    public const int QualityStates = 11 * 5 * 4 * 3;
    public const int ProgressStates = 5 * 6;
    private const int Unreachable = int.MaxValue / 4;

    private readonly int[] _qualityByCp;      // [c * QualityStates + qs]
    private readonly int[] _qualityBySteps;   // [r * QualityStates + qs]
    private readonly int[] _progressCp;       // [p * ProgressStates + ps]  min CP-eq for >= p progress
    private readonly short[] _progressSteps;  // [p * ProgressStates + ps]  min steps for >= p progress (no Delicate)

    private CraftBoundTables(CompiledCraftModel model, int maxSteps)
    {
        Model = model;
        MaxSteps = maxSteps;
        var craft = model.Context.Craft;
        var ruleset = model.Context.Ruleset;

        // ---- durability prices (CP per durability point) ----
        var restore = 5.0d; // cap: with no restoration the cap keeps durability a hard budget
        if (Has(model, CraftAction.Manipulation, out var manipulation))
            restore = Math.Min(restore, manipulation.BaseCpCost / (8d * ruleset.Formulas.ManipulationDurabilityPerStep));
        if (Has(model, CraftAction.MastersMend, out var mend))
            restore = Math.Min(restore, mend.BaseCpCost / (double)ruleset.Formulas.MastersMendDurabilityGain);
        if (Has(model, CraftAction.ImmaculateMend, out var immaculate) && craft.CraftDurability > 1)
            restore = Math.Min(restore, immaculate.BaseCpCost / (double)(craft.CraftDurability - 1));
        var wasteNotStep = double.PositiveInfinity; // CP per covered step
        if (Has(model, CraftAction.WasteNot2, out var wasteNot2))
            wasteNotStep = Math.Min(wasteNotStep, wasteNot2.BaseCpCost / 8d);
        if (Has(model, CraftAction.WasteNot, out var wasteNot))
            wasteNotStep = Math.Min(wasteNotStep, wasteNot.BaseCpCost / 4d);
        // Waste Not saves half of a 10- or 20-durability action (5 or 10 points per step).
        Rate5 = restore;
        Rate10 = Math.Min(restore, wasteNotStep / 5d);
        Rate20 = Math.Min(restore, wasteNotStep / 10d);
        RateMax = Math.Max(Rate5, Math.Max(Rate10, Rate20));
        WasteNotStepCredit = double.IsInfinity(wasteNotStep) ? 0d : Math.Max(5d * Rate10, 10d * Rate20);

        // Largest credit any node can hold (current CP is bounded by max CP).
        CpEffMax = craft.StatCP + (int)Math.Ceiling(RateMax * (craft.CraftDurability + 20 + 5 * 15 + 20)
            + 15 * WasteNotStepCredit) + 1;

        // ---- quality side ----
        var qualityActions = new List<int>();
        var progressActions = new List<int>();
        for (var index = 0; index < model.ActionCount; index++)
        {
            ref readonly var action = ref model.Definition(index);
            if (action.RequiresFirstStep || action.RequiresGoodOrExcellent)
                continue; // root-only actions: the search expands the root explicitly
            if (action.IsQuality && !action.IsProgress)
                qualityActions.Add(index);
            else if (action.Effect is BuffEffectKind.Innovation4 or BuffEffectKind.GreatStrides3
                     || action.Action == CraftAction.Observe)
                qualityActions.Add(index);
            else if (action.IsProgress && !action.IsQuality)
                progressActions.Add(index);
            else if (action.Effect == BuffEffectKind.Veneration4)
                progressActions.Add(index);
        }

        var basicTouch = model.IndexOf(CraftAction.BasicTouch);
        var delicate = model.IndexOf(CraftAction.DelicateSynthesis);
        if (delicate >= 0 && basicTouch < 0)
            throw new InvalidOperationException("Delicate Synthesis relaxation requires Basic Touch");
        HasDelicate = delicate >= 0;

        _qualityByCp = new int[(CpEffMax + 1) * QualityStates];
        _qualityBySteps = new int[(maxSteps + 1) * QualityStates];
        BuildQualityTables(model, qualityActions);

        // ---- progress side ----
        var maxProgress = craft.CraftProgress;
        _progressCp = new int[(maxProgress + 1) * ProgressStates];
        _progressSteps = new short[(maxProgress + 1) * ProgressStates];
        BuildProgressTables(model, progressActions, delicate, maxProgress);
    }

    public CompiledCraftModel Model { get; }
    public int MaxSteps { get; }
    public int CpEffMax { get; }
    public double Rate5 { get; }
    public double Rate10 { get; }
    public double Rate20 { get; }
    public double RateMax { get; }
    public double WasteNotStepCredit { get; }
    public bool HasDelicate { get; }

    /// <summary>Largest progress one Delicate Synthesis can add (any buff state).</summary>
    public int DelicateProgress { get; private set; }

    public static CraftBoundTables Build(CompiledCraftModel model, int maxSteps)
        => new(model, Math.Clamp(maxSteps, 1, 200));

    private static bool Has(CompiledCraftModel model, CraftAction action, out CompiledAction definition)
    {
        var index = model.IndexOf(action);
        if (index < 0)
        {
            definition = default;
            return false;
        }

        definition = model.Definition(index);
        return true;
    }

    public static int QualityStateIndex(int innerQuiet, int innovation, int greatStrides, int combo)
        => ((Math.Min(innerQuiet, 10) * 5 + Math.Min(innovation, 4)) * 4 + Math.Min(greatStrides, 3)) * 3 + combo;

    public static int ProgressStateIndex(int veneration, int muscleMemory)
        => Math.Min(veneration, 4) * 6 + Math.Min(muscleMemory, 5);

    /// <summary>CP-equivalent price of an action's durability in the relaxation (floored).</summary>
    private int DurabilityPrice(int durability)
        => durability switch
        {
            <= 0 => 0,
            <= 5 => (int)Math.Floor(durability * Rate5),
            <= 10 => (int)Math.Floor(durability * Rate10),
            _ => (int)Math.Floor(durability * Rate20),
        };

    private void BuildQualityTables(CompiledCraftModel model, List<int> actions)
    {
        // Transition table over the 660 relaxed quality states.
        var count = actions.Count;
        var cost = new int[QualityStates * count];
        var gain = new int[QualityStates * count];
        var next = new int[QualityStates * count];
        var formulas = model.Formulas;
        for (var iq = 0; iq <= 10; iq++)
        for (var inn = 0; inn <= 4; inn++)
        for (var gs = 0; gs <= 3; gs++)
        for (var combo = 0; combo <= 2; combo++)
        {
            var state = QualityStateIndex(iq, inn, gs, combo);
            for (var slot = 0; slot < count; slot++)
            {
                var index = actions[slot];
                ref readonly var action = ref model.Definition(index);
                var entry = state * count + slot;
                cost[entry] = -1;
                if (action.RequiresInnerQuiet && iq <= 0)
                    continue;
                if (action.RequiresInnerQuiet10 && iq < 10)
                    continue;
                if (action.RequiredPreviousAction == CraftAction.BasicTouch && combo != PackedCraftState.ComboBasicTouch)
                    continue;
                var packed = new PackedCraftState { Combo = (byte)combo, Condition = 0 };
                cost[entry] = model.CpCost(packed, index) + DurabilityPrice(action.BaseDurabilityCost);
                gain[entry] = action.IsQuality ? model.QualityGain(index, iq, inn > 0, gs > 0, 0) : 0;
                var nextIq = iq;
                if (action.ConsumesInnerQuiet)
                    nextIq = 0;
                else if (action.AddsInnerQuiet2)
                    nextIq = Math.Min(formulas.InnerQuietMaxStacks, iq + 2);
                else if (action.AddsInnerQuiet)
                    nextIq = Math.Min(formulas.InnerQuietMaxStacks, iq + 1);
                var nextInn = Math.Max(0, inn - 1);
                var nextGs = Math.Max(0, gs - 1);
                if (action.IsQuality && gs > 0)
                    nextGs = 0;
                if (action.Effect == BuffEffectKind.Innovation4)
                    nextInn = 4;
                if (action.Effect == BuffEffectKind.GreatStrides3)
                    nextGs = 3;
                next[entry] = QualityStateIndex(nextIq, nextInn, nextGs, action.ComboClassAfter);
            }
        }

        for (var c = 0; c <= CpEffMax; c++)
        {
            var row = c * QualityStates;
            for (var state = 0; state < QualityStates; state++)
            {
                var best = 0;
                var baseEntry = state * count;
                for (var slot = 0; slot < count; slot++)
                {
                    var price = cost[baseEntry + slot];
                    if (price < 0 || price > c)
                        continue;
                    var value = gain[baseEntry + slot] + _qualityByCp[(c - price) * QualityStates + next[baseEntry + slot]];
                    if (value > best)
                        best = value;
                }

                _qualityByCp[row + state] = best;
            }
        }

        for (var r = 1; r <= MaxSteps; r++)
        {
            var row = r * QualityStates;
            var previous = (r - 1) * QualityStates;
            for (var state = 0; state < QualityStates; state++)
            {
                var best = 0;
                var baseEntry = state * count;
                for (var slot = 0; slot < count; slot++)
                {
                    if (cost[baseEntry + slot] < 0)
                        continue;
                    var value = gain[baseEntry + slot] + _qualityBySteps[previous + next[baseEntry + slot]];
                    if (value > best)
                        best = value;
                }

                _qualityBySteps[row + state] = best;
            }
        }
    }

    private void BuildProgressTables(CompiledCraftModel model, List<int> actions, int delicate, int maxProgress)
    {
        // Per progress state: action cost (CP-eq), gain, next state. Veneration is handled as a
        // same-progress transition.
        var count = actions.Count;
        var cost = new int[ProgressStates * count];
        var gain = new int[ProgressStates * count];
        var next = new int[ProgressStates * count];
        var isVeneration = new bool[count];
        for (var ven = 0; ven <= 4; ven++)
        for (var mm = 0; mm <= 5; mm++)
        {
            var state = ProgressStateIndex(ven, mm);
            for (var slot = 0; slot < count; slot++)
            {
                var index = actions[slot];
                ref readonly var action = ref model.Definition(index);
                var entry = state * count + slot;
                var packed = new PackedCraftState { Condition = 0 };
                cost[entry] = model.CpCost(packed, index) + DurabilityPrice(action.BaseDurabilityCost);
                if (action.Effect == BuffEffectKind.Veneration4)
                {
                    isVeneration[slot] = true;
                    gain[entry] = 0;
                    next[entry] = ProgressStateIndex(4, Math.Max(0, mm - 1));
                    continue;
                }

                gain[entry] = model.ProgressGain(index, ven > 0, mm > 0, 0, halved: false);
                next[entry] = ProgressStateIndex(Math.Max(0, ven - 1), 0);
            }
        }

        // Delicate Synthesis progress part: costs only the CP difference over Basic Touch (whose
        // durability and quality are accounted on the quality side) and is paired with quality
        // steps in the step bound.
        var delicateCost = new int[ProgressStates];
        var delicateGain = new int[ProgressStates];
        var basicTouch = model.IndexOf(CraftAction.BasicTouch);
        if (delicate >= 0)
        {
            var packed = new PackedCraftState { Condition = 0 };
            var difference = Math.Max(0, model.CpCost(packed, delicate) - model.CpCost(packed, basicTouch));
            for (var ven = 0; ven <= 4; ven++)
            for (var mm = 0; mm <= 5; mm++)
            {
                var state = ProgressStateIndex(ven, mm);
                delicateCost[state] = difference;
                delicateGain[state] = model.ProgressGain(delicate, ven > 0, mm > 0, 0, halved: false);
                DelicateProgress = Math.Max(DelicateProgress, delicateGain[state]);
            }
        }

        for (var state = 0; state < ProgressStates; state++)
        {
            _progressCp[state] = 0;
            _progressSteps[state] = 0;
        }

        Span<int> order = stackalloc int[ProgressStates];
        // Process Veneration-4 states first (Veneration never helps from them), then the rest.
        var position = 0;
        for (var mm = 0; mm <= 5; mm++)
            order[position++] = ProgressStateIndex(4, mm);
        for (var ven = 0; ven <= 3; ven++)
        for (var mm = 0; mm <= 5; mm++)
            order[position++] = ProgressStateIndex(ven, mm);

        for (var p = 1; p <= maxProgress; p++)
        {
            var row = p * ProgressStates;
            foreach (var state in order)
            {
                var bestCp = Unreachable;
                var bestSteps = (int)short.MaxValue;
                var baseEntry = state * count;
                for (var slot = 0; slot < count; slot++)
                {
                    var entry = baseEntry + slot;
                    int remainingCp;
                    int remainingSteps;
                    if (isVeneration[slot])
                    {
                        if (state / 6 == 4)
                            continue;
                        remainingCp = _progressCp[row + next[entry]];
                        remainingSteps = _progressSteps[row + next[entry]];
                    }
                    else
                    {
                        var rest = Math.Max(0, p - gain[entry]);
                        remainingCp = _progressCp[rest * ProgressStates + next[entry]];
                        remainingSteps = _progressSteps[rest * ProgressStates + next[entry]];
                    }

                    var valueCp = cost[entry] + remainingCp;
                    if (valueCp < bestCp)
                        bestCp = valueCp;
                    var valueSteps = 1 + remainingSteps;
                    if (valueSteps < bestSteps)
                        bestSteps = valueSteps;
                }

                if (delicate >= 0)
                {
                    var rest = Math.Max(0, p - delicateGain[state]);
                    var nextState = ProgressStateIndex(Math.Max(0, state / 6 - 1), 0);
                    var valueCp = delicateCost[state] + _progressCp[rest * ProgressStates + nextState];
                    if (valueCp < bestCp)
                        bestCp = valueCp;
                }

                _progressCp[row + state] = Math.Min(bestCp, Unreachable);
                _progressSteps[row + state] = (short)Math.Min(bestSteps, short.MaxValue);
            }
        }
    }

    /// <summary>CP-equivalent budget available at a node (durability and buffs credited).</summary>
    public int EffectiveCp(in PackedCraftState state)
    {
        var free = state.Durability + 20 + Model.Formulas.ManipulationDurabilityPerStep * state.Manipulation
            + (state.TrainedPerfectionAvailable || state.TrainedPerfectionActive ? 20 : 0);
        var credit = RateMax * free + WasteNotStepCredit * state.WasteNot;
        return Math.Min(CpEffMax, state.Cp + (int)Math.Ceiling(credit));
    }

    /// <summary>
    /// Upper bound of the quality that can still be ADDED from this node by any deterministic
    /// plan that also completes progress; -1 when completing progress is unaffordable.
    /// Valid only for nodes in the Normal/Poor condition that are past the first step.
    /// </summary>
    public int QualityGainUpperBound(in PackedCraftState state)
    {
        var budget = EffectiveCp(state);
        var need = Model.MaxProgress - state.Progress;
        var progressCost = need <= 0
            ? 0
            : _progressCp[need * ProgressStates + ProgressStateIndex(state.Veneration, state.MuscleMemory)];
        var remaining = budget - progressCost;
        if (remaining < 0)
            return -1;
        return _qualityByCp[remaining * QualityStates + QualityStateIndex(state.InnerQuiet, state.Innovation, state.GreatStrides, state.Combo)];
    }

    /// <summary>
    /// Lower bound of the number of actions needed from this node to complete progress and add
    /// at least <paramref name="qualityNeed"/> quality; int.MaxValue / 4 when impossible within
    /// <see cref="MaxSteps"/> quality steps.
    /// </summary>
    public int ActionLowerBound(in PackedCraftState state, int qualityNeed)
    {
        var need = Model.MaxProgress - state.Progress;
        var progressState = ProgressStateIndex(state.Veneration, state.MuscleMemory);
        var qualityState = QualityStateIndex(state.InnerQuiet, state.Innovation, state.GreatStrides, state.Combo);
        var minimumQualitySteps = 0;
        if (qualityNeed > 0)
        {
            // QualityBySteps is monotone in the step count: binary search the first count that
            // reaches the requirement.
            if (_qualityBySteps[MaxSteps * QualityStates + qualityState] < qualityNeed)
                return Unreachable;
            int low = 1, high = MaxSteps;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (_qualityBySteps[middle * QualityStates + qualityState] >= qualityNeed)
                    high = middle;
                else
                    low = middle + 1;
            }

            minimumQualitySteps = low;
        }

        if (need <= 0)
            return minimumQualitySteps;
        var best = minimumQualitySteps + _progressSteps[need * ProgressStates + progressState];
        if (HasDelicate && DelicateProgress > 0)
        {
            // Each quality step may be a Delicate Synthesis that also supplies progress.
            for (var extra = 0; extra <= 12; extra++)
            {
                var qualitySteps = minimumQualitySteps + extra;
                var rest = need - qualitySteps * DelicateProgress;
                var total = qualitySteps + (rest <= 0 ? 0 : _progressSteps[rest * ProgressStates + progressState]);
                if (total < best)
                    best = total;
                if (rest <= 0)
                    break;
            }
        }

        return best;
    }

    /// <summary>Upper bound of the quality that can be added within <paramref name="actions"/> actions.</summary>
    public int QualityGainUpperBoundWithin(in PackedCraftState state, int actions)
    {
        if (actions <= 0)
            return state.Progress >= Model.MaxProgress ? 0 : -1;
        var need = Model.MaxProgress - state.Progress;
        var progressState = ProgressStateIndex(state.Veneration, state.MuscleMemory);
        var qualityState = QualityStateIndex(state.InnerQuiet, state.Innovation, state.GreatStrides, state.Combo);
        var best = -1;
        for (var qualitySteps = Math.Min(actions, MaxSteps); qualitySteps >= 0; qualitySteps--)
        {
            var rest = need - (HasDelicate ? qualitySteps * DelicateProgress : 0);
            var progressSteps = rest <= 0 ? 0 : _progressSteps[rest * ProgressStates + progressState];
            if (qualitySteps + progressSteps <= actions)
            {
                best = _qualityBySteps[qualitySteps * QualityStates + qualityState];
                break; // monotone in qualitySteps
            }
        }

        return best;
    }

    public bool IsUnreachable(int value) => value >= Unreachable;
}
