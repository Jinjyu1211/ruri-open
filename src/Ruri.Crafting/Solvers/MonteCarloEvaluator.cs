using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Fixed-seed Monte Carlo verification of a policy. This is a validation tool, never the
/// decision engine: it plays out the policy against <see cref="CraftSimulator.EnumerateOutcomes"/>
/// and compares the aggregates with the solver's prediction, flagging large drift.
/// </summary>
public sealed class MonteCarloEvaluator
{
    private readonly CraftContext _context;
    private readonly int _seed;

    public MonteCarloEvaluator(CraftContext context, int seed)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _seed = seed;
    }

    public MonteCarloReport Evaluate(
        StepState start,
        int maxDepth,
        Func<StepState, CraftAction?> policy,
        int rounds,
        SolverGoal goal,
        SolverMetrics? expected = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return EvaluateCore(start, maxDepth, (state, _) => policy(state), rounds, goal, expected);
    }

    internal MonteCarloReport EvaluateMacro(StepState start, IReadOnlyList<CraftAction> plan,
        int rounds, SolverGoal goal, SolverMetrics expected)
        // Observe completion on the iteration following the final command.
        => EvaluateCore(start, plan.Count + 1, (_, i) => i < plan.Count ? plan[i] : null,
            rounds, goal, expected);

    private MonteCarloReport EvaluateCore(StepState start, int maxDepth,
        Func<StepState, int, CraftAction?> policy, int rounds, SolverGoal goal, SolverMetrics? expected)
    {
        var simulator = new CraftSimulator(_context);
        var craft = _context.Craft;
        var qualities = new List<int>(rounds);
        var stepsList = new List<double>(rounds);
        var completions = 0;
        var thresholds = 0;
        var hq = 0;
        var failures = new Dictionary<string, int>();
        var threshold = goal.RequiredQuality == int.MaxValue
            ? craft.CraftQualityMax
            : goal.RequiredQuality;

        for (var round = 0; round < rounds; round++)
        {
            var random = new Random(unchecked(_seed + round * 7919));
            var state = start;
            var steps = 0;
            for (var step = 0; step < maxDepth; step++)
            {
                var result = simulator.GetResult(state);
                if (result != CraftResult.InProgress)
                {
                    if (IsSuccessful(result))
                    {
                        completions++;
                        if (state.Quality >= craft.CraftQualityMax)
                            hq++;
                        if (threshold <= 0 || state.Quality >= threshold)
                            thresholds++;
                    }
                    else
                    {
                        failures[result.ToString()] = failures.GetValueOrDefault(result.ToString()) + 1;
                    }

                    qualities.Add(state.Quality);
                    stepsList.Add(steps);
                    break;
                }

                var action = policy(state, steps);
                if (action == null || action == CraftAction.None)
                {
                    failures["NoPolicy"] = failures.GetValueOrDefault("NoPolicy") + 1;
                    qualities.Add(state.Quality);
                    stepsList.Add(steps);
                    break;
                }

                var outcomes = simulator.EnumerateOutcomes(state, action.Value);
                var usable = outcomes
                    .Where(outcome => outcome.Status is TransitionStatus.Applied or TransitionStatus.Failed)
                    .ToList();
                if (usable.Count == 0)
                {
                    failures["UnmodeledTransition"] = failures.GetValueOrDefault("UnmodeledTransition") + 1;
                    qualities.Add(state.Quality);
                    stepsList.Add(steps);
                    break;
                }

                var roll = random.NextDouble();
                var cumulative = 0d;
                TransitionOutcome selected = usable[^1];
                foreach (var outcome in usable)
                {
                    cumulative += outcome.Probability;
                    if (roll <= cumulative)
                    {
                        selected = outcome;
                        break;
                    }
                }

                state = selected.State;
                steps++;
            }

            if (steps >= maxDepth)
            {
                failures["DepthLimit"] = failures.GetValueOrDefault("DepthLimit") + 1;
                qualities.Add(state.Quality);
                stepsList.Add(steps);
            }
        }

        var completionRate = completions / (double)rounds;
        var thresholdRate = thresholds / (double)rounds;
        var hqRate = hq / (double)rounds;
        var avgQuality = qualities.Count > 0 ? qualities.Average() : 0d;
        var avgSteps = stepsList.Count > 0 ? stepsList.Average() : 0d;
        var sorted = qualities.OrderBy(value => value).ToList();
        double Quantile(double q) => sorted.Count == 0
            ? 0d
            : sorted[Math.Clamp((int)Math.Floor(q * (sorted.Count - 1)), 0, sorted.Count - 1)];

        var completionDelta = expected == null ? 0d : completionRate - expected.CompletionProbability;
        var qualityDelta = expected == null ? 0d : avgQuality - expected.ExpectedQuality;
        var flagged = Math.Abs(completionDelta) > 0.15d || Math.Abs(qualityDelta) > Math.Max(50d, craft.CraftQualityMax * 0.15d);

        return new MonteCarloReport
        {
            Rounds = rounds,
            CompletionRate = completionRate,
            ThresholdRate = thresholdRate,
            HqRate = hqRate,
            AvgQuality = avgQuality,
            P10Quality = Quantile(0.10d),
            P50Quality = Quantile(0.50d),
            P90Quality = Quantile(0.90d),
            AvgSteps = avgSteps,
            FailureDistribution = failures,
            CompletionDelta = completionDelta,
            QualityDelta = qualityDelta,
            Flagged = flagged,
        };
    }

    private static bool IsSuccessful(CraftResult result) => result is
        CraftResult.SucceededMaxQuality
        or CraftResult.SucceededSomeQuality
        or CraftResult.SucceededNoQualityReq
        or CraftResult.SucceededMetQualityReq;
}
