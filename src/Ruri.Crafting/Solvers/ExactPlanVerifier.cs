using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;

namespace Ruri.Crafting.Solvers;

public sealed record PlanVerification(SolverMetrics? Metrics, string Reason, int ExpandedNodes)
{
    // Preserve fractional resources when this fixed suffix is composed into a
    // conditional policy. Round only once, at the public SolverMetrics boundary.
    public double ExpectedRemainingCp { get; init; }
    public double ExpectedRemainingDurability { get; init; }
}

public static class ExactPlanVerifier
{
    public static PlanVerification Verify(CraftContext context, StepState initial,
        IReadOnlyList<CraftAction> plan, SolverGoal goal, int maxNodes,
        Stopwatch clock, TimeSpan deadline, CancellationToken token)
    {
        var simulator = new CraftSimulator(context);
        // Quality is additive (or set to maximum by Trained Eye); it never changes
        // legality, resources, buffs or transition probabilities in CraftSimulator.
        // Share those transitions, but retain the FULL quality distribution: a mean
        // or a minimum alone cannot reproduce saturation or exact expected metrics.
        var frontier = new Dictionary<StepState, Dictionary<int, double>>
        {
            [initial with { Quality = 0 }] = new() { [initial.Quality] = 1d },
        };
        var nodes = 0;
        PlanVerification Reject(string reason) => new(null, reason, nodes);
        double mass = 0, quality = 0, hq = 0, steps = 0, cp = 0, durability = 0;
        var minQuality = int.MaxValue;
        var maxQuality = 0;
        var required = goal.RequiredQuality == int.MaxValue
            && goal.Kind == SolverGoalKind.MaximizeHqQuality ? context.Craft.CraftQualityMax : goal.RequiredQuality;
        // One reachable counterexample disproves a fixed plan. These two cheap
        // paths only reject; passing them never substitutes for the full proof.
        foreach (var weakest in new[] { false, true })
        {
            var witness = initial;
            foreach (var action in plan)
            {
                token.ThrowIfCancellationRequested();
                if (++nodes > maxNodes) return Reject("node-limit");
                if (clock.Elapsed >= deadline) return Reject("time-limit");
                if (!simulator.CanUseAction(witness, action)) return Reject("illegal-branch-action");
                var outcomes = simulator.EnumerateOutcomes(witness, action);
                if (!ValidOutcomes(outcomes)) return Reject("invalid-outcomes");
                var positive = outcomes.Where(x => x.Probability > 0);
                var chosen = weakest
                    ? positive.OrderBy(x => x.State.Quality).ThenBy(x => x.State.RemainingCP)
                        .ThenBy(x => x.State.Durability).First()
                    : positive.OrderByDescending(x => x.Probability).First();
                if (chosen.Status != TransitionStatus.Applied) return Reject("non-applied-branch");
                witness = chosen.State;
                if (simulator.GetResult(witness) == CraftResult.InProgress) continue;
                if (witness.Progress < context.Craft.CraftProgress || witness.Quality < required)
                    return Reject("terminal-misses-goal");
                break;
            }
            if (simulator.GetResult(witness) == CraftResult.InProgress) return Reject("incomplete-plan");
        }
        for (var index = 0; index < plan.Count && frontier.Count > 0; index++)
        {
            var next = new Dictionary<StepState, Dictionary<int, double>>();
            var entries = 0;
            foreach (var (state, distribution) in frontier)
            {
                token.ThrowIfCancellationRequested();
                if (++nodes > maxNodes) return Reject("node-limit");
                if (clock.Elapsed >= deadline) return Reject("time-limit");
                if (!simulator.CanUseAction(state, plan[index])) return Reject("illegal-branch-action");
                var outcomes = simulator.EnumerateOutcomes(state, plan[index]);
                if (!ValidOutcomes(outcomes))
                    return Reject("invalid-outcomes");
                foreach (var outcome in outcomes)
                {
                    if (outcome.Probability <= 0) continue;
                    if (outcome.Status != TransitionStatus.Applied) return Reject("non-applied-branch");
                    var child = outcome.State;
                    var result = simulator.GetResult(child);
                    Dictionary<int, double>? target = null;
                    if (result == CraftResult.InProgress)
                    {
                        var key = child with { Quality = 0 };
                        if (!next.TryGetValue(key, out target)) next[key] = target = new();
                    }
                    else if (child.Progress < context.Craft.CraftProgress)
                        return Reject("terminal-misses-goal");
                    var checkedEntries = 0;
                    foreach (var (inputQuality, probability) in distribution)
                    {
                        if ((checkedEntries++ & 255) == 0)
                        {
                            token.ThrowIfCancellationRequested();
                            if (clock.Elapsed >= deadline) return Reject("time-limit");
                        }
                        // Trained Eye from zero yields max, so the same capped shift
                        // also handles that reset without a special simulator formula.
                        var outputQuality = (int)Math.Min(context.Craft.CraftQualityMax,
                            (long)inputQuality + child.Quality);
                        var weight = probability * outcome.Probability;
                        if (target is not null)
                        {
                            if (!target.TryGetValue(outputQuality, out var existing))
                            {
                                if (++entries > maxNodes) return Reject("frontier-limit");
                            }
                            target[outputQuality] = existing + weight;
                            continue;
                        }
                        if (outputQuality < required) return Reject("terminal-misses-goal");
                        mass += weight;
                        quality += weight * outputQuality;
                        hq += weight * (outputQuality >= context.Craft.CraftQualityMax ? 1d : 0d);
                        steps += weight * (index + 1);
                        cp += weight * child.RemainingCP;
                        durability += weight * child.Durability;
                        minQuality = Math.Min(minQuality, outputQuality);
                        maxQuality = Math.Max(maxQuality, outputQuality);
                    }
                }
            }
            frontier = next;
        }
        if (frontier.Count != 0) return Reject("incomplete-plan");
        if (Math.Abs(mass - 1d) > 1e-8) return Reject("probability-mass-mismatch");
        return new(new SolverMetrics
        {
            CompletionProbability = 1d, ThresholdProbability = 1d, HqProbability = hq / mass,
            ExpectedQuality = quality / mass, MinQuality = minQuality, MaxQuality = maxQuality,
            ExpectedSteps = steps / mass, ExpectedRemainingCp = (int)(cp / mass),
            ExpectedRemainingDurability = (int)(durability / mass),
        }, "verified", nodes)
        {
            ExpectedRemainingCp = cp / mass, ExpectedRemainingDurability = durability / mass,
        };
    }

    private static bool ValidOutcomes(IReadOnlyList<TransitionOutcome> outcomes)
        => outcomes.Count > 0 && outcomes.All(x => double.IsFinite(x.Probability) && x.Probability >= 0d)
            && Math.Abs(outcomes.Sum(x => x.Probability) - 1d) <= 1e-9;
}
