using System;
using System.Collections.Generic;
using Ruri.Gathering.Data;

namespace Ruri.Gathering.Runtime;

/// <summary>The node to go to next and when it is up.</summary>
public sealed record NodePlan(NodeInfo Node, UptimeWindow Window)
{
    public bool IsUp(DateTimeOffset now) => Window.IsAlways || Window.Contains(now);
}

/// <summary>
/// Picks the node for an item: nodes that are up beat nodes that are not; then the current
/// zone, then a node for the current job, then the one with a known aetheryte; nodes that are
/// not up are ordered by when they open. Timed nodes already gathered in their current window
/// are skipped. Pure; runs once per target change, not per frame.
/// </summary>
public static class NodePlanner
{
    public static NodePlan? Choose(
        GatherItemInfo item,
        DateTimeOffset now,
        uint currentTerritory,
        uint currentJob,
        Func<GatherJob, int> jobLevel,
        IReadOnlySet<uint> exhaustedTimedNodes,
        bool allowDiadem,
        out string detail,
        uint diademWeather = 0)
    {
        NodePlan? best = null;
        var reasons = new List<string>();
        foreach (var node in item.Nodes)
        {
            if (node.InDiadem && !allowDiadem)
            {
                reasons.Add("云冠群岛采集点暂不支持");
                continue;
            }

            // Item tiers unlock in steps of five levels.
            if (node.Level > (jobLevel(node.Job) + 5) / 5 * 5)
            {
                reasons.Add($"{JobName(node.Job)}等级不足（需要 {node.Level}）");
                continue;
            }

            // Clouded nodes only exist under their umbral weather, which is only known inside;
            // from outside they are a valid reason to go in (diademWeather = 0 means outside).
            if (node.Kind == NodeKind.Clouded && diademWeather != 0 && node.UmbralWeather != diademWeather)
            {
                reasons.Add("云冠群岛灵风天气未到");
                continue;
            }

            var window = node.Uptime.NextWindow(now);
            if (node.IsTimed && exhaustedTimedNodes.Contains(node.BaseId) && window.Contains(now))
                window = node.Uptime.NextWindow(window.End);

            var plan = new NodePlan(node, window);
            if (best == null || Better(plan, best, now, currentTerritory, currentJob))
                best = plan;
        }

        detail = best != null
            ? $"{best.Node.PlaceName}（{best.Node.Territory.Name}）"
            : reasons.Count > 0 ? string.Join("；", new HashSet<string>(reasons)) : "没有可用的采集点";
        return best;
    }

    private static bool Better(NodePlan a, NodePlan b, DateTimeOffset now, uint territory, uint job)
    {
        var aUp = a.IsUp(now);
        var bUp = b.IsUp(now);
        if (aUp != bUp)
            return aUp;
        if (!aUp)
            return a.Window.Start < b.Window.Start;

        var aHere = a.Node.Territory.Id == territory;
        var bHere = b.Node.Territory.Id == territory;
        if (aHere != bHere)
            return aHere;

        var aJob = (uint)a.Node.Job == job;
        var bJob = (uint)b.Node.Job == job;
        if (aJob != bJob)
            return aJob;

        var aEth = a.Node.ClosestAetheryte != null;
        var bEth = b.Node.ClosestAetheryte != null;
        if (aEth != bEth)
            return aEth;

        // Prefer the window that stays open longest.
        return a.Window.End > b.Window.End;
    }

    public static string JobName(GatherJob job)
        => job == GatherJob.Miner ? "采矿工" : "园艺工";
}
