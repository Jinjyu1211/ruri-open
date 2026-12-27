using System;
using System.Collections.Generic;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Proves that a fixed deterministic plan for an EXPERT recipe completes with the target quality
/// under EVERY condition sequence the modeled expert transition matrix allows, not only on the
/// nominal path the plan was searched on. The proof is a monotonicity argument checked
/// explicitly against the ruleset data:
/// <list type="number">
/// <item>Every condition reachable after the observed one multiplies quality and progress by at
/// least 1 and can only halve (never raise) CP/durability costs; otherwise no proof.</item>
/// <item>Hence along any branch, CP, durability, Inner Quiet and quality are at least the nominal
/// values at every step, so every planned action stays affordable and the craft never fails on
/// durability before the plan ends.</item>
/// <item>The only branch effects that can break a fixed plan are buff extensions (Primed) and
/// extra progress (Malleable, extended Veneration/Muscle Memory, unhalved Groundwork): the plan
/// must contain no Final Appraisal, no Waste Not-blocked action inside a worst-case Waste Not
/// window, no Good/Excellent-only action after the first step, and wherever an upper envelope of
/// progress could complete the craft early, the nominal (= minimum) quality must already meet the
/// target at that step.</item>
/// </list>
/// A plan that passes is guaranteed under the modeled matrix (itself pending real-client
/// validation); a plan that fails is simply not used — the caller keeps the expert policy route.
/// </summary>
internal static class ExpertPlanRobustness
{
    public static string? WhyNotRobust(CompiledCraftModel model, StepState start, IReadOnlyList<int> plan, int target)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Count == 0)
            return "empty plan";

        var ruleset = model.Context.Ruleset;
        var effects = ruleset.ConditionEffects;
        var reachable = ReachableAfter(ruleset.ConditionTransitions, start.Condition, out var unknown);
        if (unknown is not null)
            return unknown;
        var maxExtension = 0;
        var malleableFactorCondition = 0; // condition index with the largest progress multiplier
        var bestProgress = 1d;
        foreach (var condition in reachable)
        {
            if (effects.QualityMultiplier(condition) < 1d)
                return $"condition {condition} lowers quality";
            if (effects.ProgressMultiplier(condition) < 1d)
                return $"condition {condition} lowers progress";
            maxExtension = Math.Max(maxExtension, effects.BuffExtension(condition));
            if (effects.ProgressMultiplier(condition) > bestProgress)
            {
                bestProgress = effects.ProgressMultiplier(condition);
                malleableFactorCondition = CompiledCraftModel.ConditionIndex(condition);
            }
        }

        // Nominal trajectory (the minimum of quality/CP/durability on every branch).
        var nominal = new PackedCraftState[plan.Count + 1];
        nominal[0] = model.Pack(start);
        for (var index = 0; index < plan.Count; index++)
        {
            if (!model.TryApply(nominal[index], plan[index], out nominal[index + 1]))
                return $"step {index + 1} illegal on the nominal path";
        }

        var final = nominal[plan.Count];
        if (final.Progress < model.MaxProgress || final.Quality < target)
            return "nominal path does not reach the goal";

        // Worst-case (longest) remaining buff windows and an upper envelope of progress.
        int wasteNot = start.WasteNotSteps, veneration = start.VenerationSteps, muscle = start.MuscleMemorySteps;
        long progressUpper = start.Progress;
        for (var index = 0; index < plan.Count; index++)
        {
            ref readonly var action = ref model.Definition(plan[index]);
            var conditionHere = index == 0 ? CompiledCraftModel.ConditionIndex(start.Condition) : -1;
            if (action.Action is CraftAction.FinalAppraisal or CraftAction.RemoveFinalAppraisal)
                return "plan uses Final Appraisal";
            if (index > 0 && action.RequiresGoodOrExcellent)
                return $"{action.Action} needs a favourable condition after the first step";
            if (action.RequiresNotWasteNot && wasteNot > 0)
                return $"{action.Action} may fall inside an extended Waste Not window";

            if (action.IsProgress)
            {
                var best = 0;
                foreach (var condition in conditionHere >= 0 ? new[] { conditionHere } : new[] { 0, malleableFactorCondition })
                {
                    var gain = model.ProgressGain(plan[index], veneration > 0, muscle > 0, condition, halved: false);
                    if (gain > best)
                        best = gain;
                }

                progressUpper += best;
                var completesEarly = progressUpper >= model.MaxProgress && index < plan.Count - 1;
                if (completesEarly && nominal[index + 1].Quality < target)
                    return $"extra progress could finish the craft at step {index + 1} before quality {target}";
            }

            // Tick (step-consuming actions) and worst-case extended casts. Muscle Memory is
            // kept (not consumed) in the envelope: over-estimating progress is safe.
            if (action.ConsumesStep)
            {
                if (wasteNot > 0) wasteNot--;
                if (veneration > 0) veneration--;
                if (muscle > 0) muscle--;
            }

            switch (action.Effect)
            {
                case BuffEffectKind.WasteNot4: wasteNot = 4 + maxExtension; break;
                case BuffEffectKind.WasteNot8: wasteNot = 8 + maxExtension; break;
                case BuffEffectKind.Veneration4: veneration = 4 + maxExtension; break;
                case BuffEffectKind.MuscleMemory5: muscle = 5 + maxExtension; break;
            }
        }

        return null;
    }

    /// <summary>Conditions that can occur on later steps, following every positive-probability edge.</summary>
    private static HashSet<CraftCondition> ReachableAfter(ConditionTransitionModel transitions, CraftCondition start,
        out string? unknown)
    {
        unknown = null;
        var seen = new HashSet<CraftCondition>();
        var queue = new Queue<CraftCondition>();
        queue.Enqueue(start);
        var expanded = new HashSet<CraftCondition>();
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!expanded.Add(current))
                continue;
            var row = transitions.EnumerateNextConditions(current);
            if (row is null)
            {
                unknown = $"no transition model for {current}";
                return seen;
            }

            foreach (var (next, probability) in row)
            {
                if (probability <= 0d)
                    continue;
                seen.Add(next);
                queue.Enqueue(next);
            }
        }

        return seen;
    }
}
