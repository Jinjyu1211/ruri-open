using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Ruri.SolverBench;

/// <summary>Markdown summaries of benchmark records.</summary>
internal static class Report
{
    public static string Coverage(IReadOnlyList<CoverageRecord> records)
    {
        var builder = new StringBuilder();
        builder.AppendLine("| profile | goal | budget | n | Solved | verified | Partial | TimedOut | Infeasible | Unsupported | other | p50 ms | p95 ms | max ms | mean plan len |");
        builder.AppendLine("|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var group in records.GroupBy(r => (r.Profile, r.Goal, r.Budget)).OrderBy(g => g.Key.Profile)
                     .ThenBy(g => GoalOrder(g.Key.Goal)).ThenBy(g => g.Key.Budget))
        {
            var list = group.ToList();
            int Count(string status) => list.Count(r => r.Status == status);
            var known = new[] { "Solved", "Partial", "TimedOut", "Infeasible", "Unsupported" };
            var times = list.Select(r => r.ElapsedMs).OrderBy(t => t).ToList();
            var solved = list.Where(r => r.Status == "Solved").ToList();
            builder.Append(CultureInfo.InvariantCulture,
                $"| {group.Key.Profile} | {group.Key.Goal} | {group.Key.Budget} | {list.Count} | {Count("Solved")} | "
                + $"{solved.Count(r => r.ReplayMeetsGoal)} | {Count("Partial")} | {Count("TimedOut")} | {Count("Infeasible")} | "
                + $"{Count("Unsupported")} | {list.Count(r => !known.Contains(r.Status))} | {Percentile(times, 0.5):0.#} | "
                + $"{Percentile(times, 0.95):0.#} | {(times.Count == 0 ? 0 : times[^1]):0.#} | "
                + $"{(solved.Count == 0 ? 0 : solved.Average(r => r.PlanLength)):0.0} |");
            builder.AppendLine();
        }

        builder.AppendLine();
        builder.AppendLine("Solved-but-not-verified (should be 0): "
            + records.Count(r => r.Status == "Solved" && !r.ReplayMeetsGoal && r.PlanLength > 0));
        builder.AppendLine("Algorithms (Solved): " + string.Join(", ", records.Where(r => r.Status == "Solved")
            .GroupBy(r => r.Algorithm).OrderByDescending(g => g.Count()).Select(g => $"{g.Key}={g.Count()}")));
        return builder.ToString();
    }

    public static string Replay(IReadOnlyList<ReplayRecord> records)
    {
        var builder = new StringBuilder();
        builder.AppendLine("| profile | goal | scenarios | preflight ok | episodes | success | goal missed | aborted | success % (of preflight-ok) | mean actions | decision mean ms | decision p95 ms | decision max ms |");
        builder.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var group in records.GroupBy(r => (r.Profile, r.Goal)).OrderBy(g => g.Key.Profile).ThenBy(g => GoalOrder(g.Key.Goal)))
        {
            var list = group.ToList();
            var ok = list.Where(r => r.PreflightOk).ToList();
            var episodes = ok.Sum(r => r.Episodes);
            var success = ok.Sum(r => r.Success);
            var actions = ok.Sum(r => r.ActionsTotal);
            var weighted = ok.Where(r => r.ActionsTotal > 0).ToList();
            var decisionMean = weighted.Count == 0 ? 0 : weighted.Sum(r => r.DecisionMsMean * r.ActionsTotal) / weighted.Sum(r => r.ActionsTotal);
            builder.Append(CultureInfo.InvariantCulture,
                $"| {group.Key.Profile} | {group.Key.Goal} | {list.Count} | {ok.Count} | {episodes} | {success} | "
                + $"{ok.Sum(r => r.CompletedGoalMissed)} | {ok.Sum(r => r.Aborted)} | "
                + $"{(episodes == 0 ? 0 : 100.0 * success / episodes):0.0} | {(episodes == 0 ? 0 : actions / (double)episodes):0.0} | "
                + $"{decisionMean:0.0} | {(ok.Count == 0 ? 0 : ok.Max(r => r.DecisionMsP95)):0.0} | "
                + $"{(ok.Count == 0 ? 0 : ok.Max(r => r.DecisionMsMax)):0.0} |");
            builder.AppendLine();
        }

        var reasons = records.SelectMany(r => r.AbortReasons).GroupBy(pair => pair.Key)
            .Select(g => $"{g.Key}={g.Sum(pair => pair.Value)}");
        builder.AppendLine();
        builder.AppendLine("Abort reasons: " + string.Join(", ", reasons));
        return builder.ToString();
    }

    /// <summary>Before/after comparison of two coverage runs on identical scenarios.</summary>
    public static string CompareCoverage(IReadOnlyList<CoverageRecord> before, IReadOnlyList<CoverageRecord> after)
    {
        var baseline = before.ToDictionary(r => (r.Scenario, r.Budget));
        var builder = new StringBuilder();
        builder.AppendLine("| profile | goal | budget | n | Solved before | Solved after | newly solved | lost | Infeasible proven after | p50 ms before/after | p95 ms before/after | mean plan len (both solved, len>3) before/after |");
        builder.AppendLine("|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var group in after.GroupBy(r => (r.Profile, r.Goal, r.Budget)).OrderBy(g => g.Key.Profile)
                     .ThenBy(g => GoalOrder(g.Key.Goal)).ThenBy(g => g.Key.Budget))
        {
            var pairs = group.Where(r => baseline.ContainsKey((r.Scenario, r.Budget)))
                .Select(r => (Before: baseline[(r.Scenario, r.Budget)], After: r)).ToList();
            if (pairs.Count == 0)
                continue;
            var solvedBefore = pairs.Count(p => p.Before.Status == "Solved");
            var solvedAfter = pairs.Count(p => p.After.Status == "Solved");
            var gained = pairs.Count(p => p.After.Status == "Solved" && p.Before.Status != "Solved");
            var lost = pairs.Count(p => p.After.Status != "Solved" && p.Before.Status == "Solved");
            var infeasible = pairs.Count(p => p.After.Status == "Infeasible");
            var both = pairs.Where(p => p.After.Status == "Solved" && p.Before.Status == "Solved"
                                        && p.Before.PlanLength > 3).ToList();
            var timesBefore = pairs.Select(p => p.Before.ElapsedMs).OrderBy(t => t).ToList();
            var timesAfter = pairs.Select(p => p.After.ElapsedMs).OrderBy(t => t).ToList();
            var lengths = both.Count == 0
                ? "-"
                : string.Format(CultureInfo.InvariantCulture, "{0:0.0} / {1:0.0} (n={2})",
                    both.Average(p => p.Before.PlanLength), both.Average(p => p.After.PlanLength), both.Count);
            builder.Append(CultureInfo.InvariantCulture,
                $"| {group.Key.Profile} | {group.Key.Goal} | {group.Key.Budget} | {pairs.Count} | {solvedBefore} | {solvedAfter} | "
                + $"{gained} | {lost} | {infeasible} | {Percentile(timesBefore, 0.5):0.#} / {Percentile(timesAfter, 0.5):0.#} | "
                + $"{Percentile(timesBefore, 0.95):0.#} / {Percentile(timesAfter, 0.95):0.#} | {lengths} |");
            builder.AppendLine();
        }

        return builder.ToString();
    }

    /// <summary>Before/after comparison of two live-replay runs on identical scenarios.</summary>
    public static string CompareReplay(IReadOnlyList<ReplayRecord> before, IReadOnlyList<ReplayRecord> after)
    {
        var baseline = before.ToDictionary(r => r.Scenario);
        var builder = new StringBuilder();
        builder.AppendLine("| profile | goal | scenarios | preflight ok before/after | episodes after | success after (of preflight-ok) | aborted after | mean actions/craft (both preflight-ok) before/after | decision mean ms before/after | decision max ms before/after |");
        builder.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var group in after.GroupBy(r => (r.Profile, r.Goal)).OrderBy(g => g.Key.Profile).ThenBy(g => GoalOrder(g.Key.Goal)))
        {
            var pairs = group.Where(r => baseline.ContainsKey(r.Scenario))
                .Select(r => (Before: baseline[r.Scenario], After: r)).ToList();
            if (pairs.Count == 0)
                continue;
            var okAfter = pairs.Where(p => p.After.PreflightOk).ToList();
            var both = pairs.Where(p => p.After.PreflightOk && p.Before.PreflightOk).ToList();
            var episodes = okAfter.Sum(p => p.After.Episodes);
            double MeanActions(IEnumerable<ReplayRecord> records)
            {
                var list = records.ToList();
                var count = list.Sum(r => r.Episodes);
                return count == 0 ? 0 : list.Sum(r => r.ActionsTotal) / (double)count;
            }

            double DecisionMean(IEnumerable<ReplayRecord> records)
            {
                var list = records.Where(r => r.ActionsTotal > 0).ToList();
                var count = list.Sum(r => r.ActionsTotal);
                return count == 0 ? 0 : list.Sum(r => r.DecisionMsMean * r.ActionsTotal) / count;
            }

            builder.Append(CultureInfo.InvariantCulture,
                $"| {group.Key.Profile} | {group.Key.Goal} | {pairs.Count} | {pairs.Count(p => p.Before.PreflightOk)} / {okAfter.Count} | "
                + $"{episodes} | {(episodes == 0 ? 0 : 100.0 * okAfter.Sum(p => p.After.Success) / episodes):0.0}% | "
                + $"{okAfter.Sum(p => p.After.Aborted)} | {MeanActions(both.Select(p => p.Before)):0.00} / {MeanActions(both.Select(p => p.After)):0.00} | "
                + $"{DecisionMean(both.Select(p => p.Before)):0.00} / {DecisionMean(both.Select(p => p.After)):0.00} | "
                + $"{(both.Count == 0 ? 0 : both.Max(p => p.Before.DecisionMsMax)):0} / {(both.Count == 0 ? 0 : both.Max(p => p.After.DecisionMsMax)):0} |");
            builder.AppendLine();
        }

        return builder.ToString();
    }

    private static int GoalOrder(string goal) => goal switch
    {
        "Nq" => 0,
        "Hq0" => 1,
        "HqMat" => 2,
        _ => 3,
    };

    private static double Percentile(List<double> sorted, double q)
        => sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1)];
}
