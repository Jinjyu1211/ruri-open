using System;
using System.Collections.Generic;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Optimistic quality bound used by the global search. The bound deliberately assumes the best
/// condition and buff window for every remaining quality action, so a state is pruned only when
/// even that overestimate cannot reach the requested threshold.
/// </summary>
public sealed class QualityUpperBoundSolver
{
    private readonly CraftSimulator _simulator;
    private readonly CraftState _craft;
    private readonly CraftRuleset _ruleset;
    // Deterministic quality actions in enum order with their max-Inner-Quiet potency.
    private readonly CraftAction[] _qualityActions;
    private readonly int[] _qualityPotencies;
    private readonly double _baseQuality;

    public QualityUpperBoundSolver(CraftSimulator simulator)
    {
        _simulator = simulator ?? throw new ArgumentNullException(nameof(simulator));
        _craft = simulator.Context.Craft;
        _ruleset = simulator.Context.Ruleset;

        var actions = new List<CraftAction>();
        var potencies = new List<int>();
        foreach (var action in simulator.CandidateActions(includeStochastic: false))
        {
            if (!_ruleset.TryGet(action, out var definition) || !definition.IsQuality)
                continue;
            actions.Add(action);
            potencies.Add(definition.QualityPotency
                + definition.QualityPotencyPerInnerQuietStack * _ruleset.Formulas.InnerQuietMaxStacks);
        }
        _qualityActions = actions.ToArray();
        _qualityPotencies = potencies.ToArray();

        var divider = Math.Max(1, _craft.CraftQualityDivider);
        var modifier = _craft.CraftQualityModifier > 0 ? _craft.CraftQualityModifier : 100;
        var baseQuality = _craft.StatControl * _ruleset.Formulas.StatScaleFactor / (double)divider
            + _ruleset.Formulas.QualityBaseAddend;
        if (_craft.StatLevel <= _craft.CraftLevel)
            baseQuality *= modifier / 100d;
        _baseQuality = Math.Floor(baseQuality);
    }

    public int Estimate(StepState state, SolverGoal goal)
    {
        var target = goal.Kind is SolverGoalKind.MaximizeHqQuality or SolverGoalKind.MeetCollectableThreshold
            ? Math.Min(_craft.CraftQualityMax, Math.Max(0, goal.RequiredQuality))
            : _craft.CraftQualityMax;

        if (state.Quality >= target)
            return state.Quality;

        var anyLegal = false;
        var bestPotency = int.MinValue;
        for (var index = 0; index < _qualityActions.Length; index++)
        {
            if (!_simulator.CanUseAction(state, _qualityActions[index]))
                continue;
            anyLegal = true;
            bestPotency = Math.Max(bestPotency, _qualityPotencies[index]);
        }
        if (!anyLegal)
        {
            // No quality skill usable NOW is not a proof that none can be used
            // later: Tricks of the Trade, condition changes and resource recovery
            // can enable them. An upper bound must not prune those continuations.
            return target;
        }

        var baseQuality = _baseQuality;

        // Excellent (4x), Innovation + Great Strides (2.5x), and max IQ (2x) are all assumed
        // simultaneously. The resulting value is intentionally an upper bound, not a forecast.
        var bestSingleGain = Math.Max(1L, (long)Math.Floor(
            baseQuality * bestPotency * 4d * 2.5d * 2d / _ruleset.Formulas.PotencyDivisor));

        // Prudent Touch's five durability cost and the cheapest quality CP cost provide an
        // optimistic action count. CP recovery is overestimated so this cannot reject a viable
        // state. The final +1 covers a legal action with durability below its nominal cost.
        var durabilitySlots = Math.Max(0, (state.Durability + 4) / 5);
        var cpSlots = Math.Max(0, state.RemainingCP / 18);
        var optimisticSlots = Math.Max(1, durabilitySlots + cpSlots + state.InnerQuietStacks / 2 + 1);
        var upper = state.Quality + bestSingleGain * optimisticSlots;
        return (int)Math.Clamp(Math.Min((long)target, upper), 0L, int.MaxValue);
    }
}
