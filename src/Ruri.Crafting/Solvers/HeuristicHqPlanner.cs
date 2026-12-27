using System;
using System.Collections.Generic;
using System.Threading;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Condition-aware quality-first planner for live quality goals (HQ / collectable threshold).
///
/// Why this exists: full-horizon expectimax recursion over the condition tree is intractable
/// at live per-step budgets for deep crafts (each root action recursively explores every
/// Good/Excellent branch to depth 60; the node budget is exhausted inside the first action,
/// which degenerates the root choice toward "finish now"). The live loop re-solves every step
/// with the OBSERVED condition, so a per-step policy is sufficient and correct: pick the best
/// quality action for the current condition while preserving progress feasibility, and finish
/// progress once the quality goal is met or resources run low.
///
/// The plan is validated by a second independent replay along the conservative deterministic
/// condition path (Normal cycle). When that path reaches the goal the result is Solved;
/// otherwise it is an honest Partial (usable prefix, goal not proven on the conservative
/// path) — per-step re-solving consumes the real observed conditions afterwards.
/// </summary>
public static class HeuristicHqPlanner
{
    public sealed record Plan(IReadOnlyList<CraftAction> Actions, StepState FinalState, bool GoalMet, string? Reason);

    public static Plan? TryPlan(
        CraftContext context,
        StepState state,
        SolverGoal goal,
        int maxActions = 48,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(goal);

        var simulator = new CraftSimulator(context);
        var feasibility = new ProgressFeasibilitySolver(
            simulator,
            TimeSpan.FromMilliseconds(250),
            cancellationToken);
        var craft = context.Craft;
        var plan = new List<CraftAction>();
        var current = state;
        string? reason = null;

        for (var index = 0; index < maxActions; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (simulator.GetResult(current) != CraftResult.InProgress)
                break;

            var qualityMet = QualityGoalMet(current, craft, goal);
            var progressDone = current.Progress >= craft.CraftProgress;

            CraftAction? next;
            if (!qualityMet && !progressDone)
            {
                next = PickQualityAction(simulator, craft, current, goal);
            }
            else
            {
                next = PickProgressAction(simulator, craft, current);
            }

            if (next == null)
            {
                reason ??= "No usable quality or progress action remains from the observed state";
                break;
            }

            // Never spend the provable finish reserve: after this action a DETERMINISTIC
            // finish path must still exist. The optimistic CanPossiblyFinish bound is not a
            // guard — it stays satisfied until durability is already gone.
            var transition = simulator.SimulateDeterministic(current, next.Value);
            if (transition.State == current)
            {
                reason ??= $"Action {next.Value} was not applied by the simulator";
                break; // defensive: the action was not applied (illegal/unsupported)
            }

            // Never plan an action that ends the craft as a failure (durability exhausted with
            // progress incomplete): from that state no action sequence can satisfy the order
            // goal, and sending the doomed action would burn the last durability and surface a
            // misleading FailedDurability. Prefer repairing (MastersMend) to keep the craft
            // alive; when no repair is possible the quality goal is unreachable on this path —
            // stop and report it explicitly.
            if (simulator.GetResult(transition.State) == CraftResult.FailedDurability)
            {
                if (simulator.CanUseAction(current, CraftAction.MastersMend))
                {
                    next = CraftAction.MastersMend;
                    transition = simulator.SimulateDeterministic(current, next.Value);
                }
                else
                {
                    reason ??= "Quality goal is not reachable: every remaining action would end the craft before completing progress";
                    break;
                }
            }

            var finishReserve = feasibility.FindShortestReliableFinish(transition.State);
            if (!finishReserve.Feasible
                && finishReserve.Proven
                && simulator.GetResult(transition.State) == CraftResult.InProgress)
            {
                reason ??= $"Action {next.Value} would consume a proven finish reserve";
                break;
            }

            plan.Add(next.Value);
            current = transition.State;
        }

        // A dead-end verdict is a first-class result: an empty plan with a reason must reach
        // the caller (the router reports it as Infeasible) instead of being swallowed as
        // "no plan". Only a state that was already terminal at entry (no action was ever
        // considered) returns null.
        if (plan.Count == 0)
            return reason != null ? new Plan(plan, current, false, reason) : null;

        // Physical-terminal contract: only a SUCCESSFUL completion (progress full) can satisfy
        // the goal. Durability exhaustion with quality met is a failed craft, never Solved.
        var goalMet = IsPhysicallySuccessful(simulator.GetResult(current))
            && QualityGoalMet(current, craft, goal);
        reason ??= goalMet
            ? null
            : "Quality goal not provable on the conservative condition path; "
                + "per-step re-solving uses the real observed conditions";
        return new Plan(plan, current, goalMet, reason);
    }

    private static bool IsPhysicallySuccessful(CraftResult result) => result is
        CraftResult.SucceededMaxQuality
        or CraftResult.SucceededSomeQuality
        or CraftResult.SucceededNoQualityReq
        or CraftResult.SucceededMetQualityReq;

    private static bool QualityGoalMet(StepState state, CraftState craft, SolverGoal goal)
        => HeuristicScorer.GoalSatisfied(state, goal);

    private static CraftAction? PickQualityAction(
        CraftSimulator simulator,
        CraftState craft,
        StepState state,
        SolverGoal goal)
    {
        bool Can(CraftAction action) => simulator.CanUseAction(state, action);

        // Exploit the current condition first: big potency when Good/Excellent.
        if (state.Condition is CraftCondition.Good or CraftCondition.Excellent)
        {
            if (Can(CraftAction.PreciseTouch))
                return CraftAction.PreciseTouch;
            if (Can(CraftAction.IntensiveSynthesis))
                return CraftAction.IntensiveSynthesis;
            if (Can(CraftAction.TricksOfTheTrade))
                return CraftAction.TricksOfTheTrade;
        }

        // Byregots Blessing is the big quality dump: only with a meaningful Inner Quiet stack
        // and a buff window active (or enough CP to open one this step).
        if (state.InnerQuietStacks >= 6 && Can(CraftAction.ByregotsBlessing))
        {
            if (state.HasGreatStrides || state.HasInnovation
                || (state.RemainingCP >= 56 && Can(CraftAction.GreatStrides)
                    && Can(CraftAction.Innovation)))
            {
                if (!state.HasGreatStrides && Can(CraftAction.GreatStrides))
                    return CraftAction.GreatStrides;
                if (!state.HasInnovation && Can(CraftAction.Innovation))
                    return CraftAction.Innovation;
                return CraftAction.ByregotsBlessing;
            }
        }

        if (state.InnerQuietStacks < 10)
        {
            // Open the buff windows before the quality ramp pays off, but keep ramping IQ.
            if (state.InnerQuietStacks >= 3)
            {
                if (!state.HasInnovation && Can(CraftAction.Innovation))
                    return CraftAction.Innovation;
                if (!state.HasGreatStrides && Can(CraftAction.GreatStrides))
                    return CraftAction.GreatStrides;
            }

            // Ramp Inner Quiet: Prudent Touch preserves durability (5), Basic Touch is the
            // cheaper CP option (18). Prefer Prudent Touch when durability is tight.
            if (state.Durability < 20 && Can(CraftAction.PrudentTouch))
                return CraftAction.PrudentTouch;
            if (Can(CraftAction.BasicTouch))
                return CraftAction.BasicTouch;
            if (Can(CraftAction.PrudentTouch))
                return CraftAction.PrudentTouch;
        }
        else if (state.InnerQuietStacks >= 10)
        {
            if (!state.HasInnovation && Can(CraftAction.Innovation))
                return CraftAction.Innovation;
            if (!state.HasGreatStrides && Can(CraftAction.GreatStrides))
                return CraftAction.GreatStrides;
            if (Can(CraftAction.ByregotsBlessing))
                return CraftAction.ByregotsBlessing;
            if (Can(CraftAction.BasicTouch))
                return CraftAction.BasicTouch;
            if (Can(CraftAction.PrudentTouch))
                return CraftAction.PrudentTouch;
        }

        return null;
    }

    private static CraftAction? PickProgressAction(
        CraftSimulator simulator,
        CraftState craft,
        StepState state)
    {
        bool Can(CraftAction action) => simulator.CanUseAction(state, action);

        // Veneration boosts every progress action and is cheap; open it before progress chains
        // when enough durability remains for several actions.
        if (state.RemainingCP >= 18
            && state.Durability >= 25
            && !state.HasVeneration
            && Can(CraftAction.Veneration))
        {
            return CraftAction.Veneration;
        }

        // Repair before the last durability is spent on progress.
        if (state.Durability < 10 && Can(CraftAction.MastersMend))
            return CraftAction.MastersMend;

        if (Can(CraftAction.PrudentSynthesis))
            return CraftAction.PrudentSynthesis;
        if (Can(CraftAction.CarefulSynthesis))
            return CraftAction.CarefulSynthesis;
        if (Can(CraftAction.BasicSynthesis))
            return CraftAction.BasicSynthesis;
        if (Can(CraftAction.Groundwork))
            return CraftAction.Groundwork;
        if (Can(CraftAction.Groundwork2))
            return CraftAction.Groundwork2;
        if (Can(CraftAction.IntensiveSynthesis))
            return CraftAction.IntensiveSynthesis;
        if (Can(CraftAction.MuscleMemory))
            return CraftAction.MuscleMemory;
        return null;
    }
}
