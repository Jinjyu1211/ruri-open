using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Planning;

/// <summary>Builds an aggregated, dependency-ordered execution plan.</summary>
public sealed class PlanBuilder
{
    private readonly IRecipeProvider _recipeProvider;

    public PlanBuilder(IRecipeProvider recipeProvider)
    {
        _recipeProvider = recipeProvider;
    }

    public Plan BuildPlan(List<ExpandedSubOrder> subOrders)
    {
        ArgumentNullException.ThrowIfNull(subOrders);

        var nodes = new Dictionary<StepKey, AggregateNode>();
        var discoveryOrder = 0;
        foreach (var subOrder in subOrders)
            Collect(subOrder, nodes, ref discoveryOrder);

        if (nodes.Count == 0)
            return new Plan { Status = PlanStatus.Completed };

        var ordered = TopologicalSort(nodes);
        if (ordered.Count != nodes.Count)
        {
            return new Plan
            {
                Status = PlanStatus.Failed,
                Steps = nodes.Values
                    .OrderBy(node => node.DiscoveryOrder)
                    .Select(node => CreateStep(node, true, "材料之间循环依赖"))
                    .ToList(),
            };
        }

        var blocked = new HashSet<StepKey>();
        var steps = new List<PlanStep>(ordered.Count);
        foreach (var node in ordered)
        {
            var unavailable = node.Source is MaterialSourceType.Unsupported
                or MaterialSourceType.NeedsAuthorizedService
                or MaterialSourceType.Unknown
                or MaterialSourceType.Retainer
                || node.Source == MaterialSourceType.Craft && node.Key.RecipeId == 0;
            var blockedByDependency = node.Dependencies.Any(blocked.Contains);
            var isBlocked = unavailable || blockedByDependency;
            if (isBlocked)
                blocked.Add(node.Key);

            var reason = unavailable
                ? node.Source == MaterialSourceType.Craft && node.Key.RecipeId == 0
                    ? "找不到可用的配方"
                    : $"没有可用的获取方式：{node.Source}"
                : blockedByDependency ? "依赖的材料无法获得" : null;
            steps.Add(CreateStep(node, isBlocked, reason));
        }

        return new Plan
        {
            Steps = GroupContiguousMarketPurchases(steps),
            Status = blocked.Count == nodes.Count ? PlanStatus.Failed : PlanStatus.Pending,
        };
    }

    private static List<PlanStep> GroupContiguousMarketPurchases(List<PlanStep> steps)
    {
        var grouped = new List<PlanStep>(steps.Count);
        var index = 0;
        while (index < steps.Count)
        {
            if (!IsTargetedMarketPurchase(steps[index]))
            {
                grouped.Add(steps[index++]);
                continue;
            }

            var end = index + 1;
            while (end < steps.Count && IsTargetedMarketPurchase(steps[end]))
                end++;

            foreach (var worldGroup in steps
                         .GetRange(index, end - index)
                         .GroupBy(MarketWorldKey, StringComparer.OrdinalIgnoreCase))
            {
                grouped.AddRange(worldGroup);
            }

            index = end;
        }

        return grouped;
    }

    private static bool IsTargetedMarketPurchase(PlanStep step)
        => step.Type == StepType.Purchase
           && step.Source == MaterialSourceType.MarketBoard
           && !string.IsNullOrWhiteSpace(step.MarketWorldName);

    private static string MarketWorldKey(PlanStep step)
        => step.MarketWorldId != 0
            ? $"id:{step.MarketWorldId}"
            : $"name:{step.MarketWorldName!.Trim()}";

    private void Collect(
        ExpandedSubOrder subOrder,
        Dictionary<StepKey, AggregateNode> nodes,
        ref int discoveryOrder)
    {
        var dependencyKeys = new HashSet<StepKey>();
        foreach (var dependency in subOrder.Dependencies)
        {
            Collect(dependency, nodes, ref discoveryOrder);
            if (TryGetKey(dependency, out var dependencyKey))
                dependencyKeys.Add(dependencyKey);
        }

        if (!TryGetKey(subOrder, out var key))
            return;

        if (!nodes.TryGetValue(key, out var node))
        {
            node = new AggregateNode(key, subOrder.Source, subOrder.FishingPresetName, discoveryOrder++);
            nodes.Add(key, node);
        }

        node.Dependencies.UnionWith(dependencyKeys);
        if (subOrder.Source == MaterialSourceType.Craft)
        {
            node.OperationQuantity = checked(node.OperationQuantity + subOrder.CraftCount);
            node.OutputQuantity = checked(node.OutputQuantity + subOrder.ProducedQuantity);
        }
        else
        {
            node.OperationQuantity = checked(node.OperationQuantity + subOrder.Quantity);
            node.OutputQuantity = checked(node.OutputQuantity + subOrder.Quantity);
        }
    }

    private bool TryGetKey(ExpandedSubOrder subOrder, out StepKey key)
    {
        if (subOrder.Source == MaterialSourceType.Inventory)
        {
            key = default;
            return false;
        }

        var recipeId = subOrder.RecipeId ?? 0;

        key = new StepKey(
            subOrder.Source,
            subOrder.ItemId,
            recipeId,
            subOrder.RequireHq,
            subOrder.Collectable,
            subOrder.QuickSynth,
            subOrder.GatheringKind,
            subOrder.FishingPresetName,
            subOrder.Source == MaterialSourceType.MarketBoard ? subOrder.MaxUnitPrice : 0,
            subOrder.Source == MaterialSourceType.MarketBoard ? subOrder.MarketWorldId : 0,
            subOrder.Source == MaterialSourceType.MarketBoard ? subOrder.MarketWorldName : null,
            subOrder.Source == MaterialSourceType.MarketBoard
                ? subOrder.FallbackPolicy
                : new MaterialFallbackPolicy());
        return true;
    }

    /// <summary>
    /// Dependency order that also minimises travel and setup. Among the steps whose dependencies
    /// are done, acquisition comes first (market purchases, then vendor purchases, then gathering,
    /// then fishing) and crafts last; crafts keep the current crafting job while any ready craft uses it. Purchases
    /// and gathers are always leaves, so this is still a valid topological order. Discovery order
    /// breaks ties, which keeps the result deterministic.
    /// The former order (discovery order only) interleaved each branch's purchases with its crafts,
    /// so an order with N crafted branches made up to N separate market trips (each purchase batch
    /// travels out and back) and switched gearsets back and forth between jobs.
    /// </summary>
    private List<AggregateNode> TopologicalSort(Dictionary<StepKey, AggregateNode> nodes)
    {
        var indegree = nodes.Values.ToDictionary(node => node.Key, node => 0);
        var dependents = nodes.Values.ToDictionary(node => node.Key, _ => new List<StepKey>());

        foreach (var node in nodes.Values)
        {
            foreach (var dependency in node.Dependencies.Where(nodes.ContainsKey))
            {
                indegree[node.Key]++;
                dependents[dependency].Add(node.Key);
            }
        }

        var ready = nodes.Values.Where(node => indegree[node.Key] == 0).ToList();
        var result = new List<AggregateNode>(nodes.Count);
        uint currentJob = 0;
        while (ready.Count > 0)
        {
            var bestIndex = 0;
            for (var index = 1; index < ready.Count; index++)
            {
                if (Precedes(ready[index], ready[bestIndex], currentJob))
                    bestIndex = index;
            }

            var next = ready[bestIndex];
            ready.RemoveAt(bestIndex);
            result.Add(next);
            if (IsCraftPhase(next) && CraftJob(next) is var job and not 0)
                currentJob = job;
            foreach (var dependent in dependents[next.Key])
            {
                indegree[dependent]--;
                if (indegree[dependent] == 0)
                    ready.Add(nodes[dependent]);
            }
        }

        return result;
    }

    private bool Precedes(AggregateNode candidate, AggregateNode best, uint currentJob)
    {
        var candidatePhase = SchedulePhase(candidate);
        var bestPhase = SchedulePhase(best);
        if (candidatePhase != bestPhase)
            return candidatePhase < bestPhase;
        if (IsCraftPhase(candidate) && currentJob != 0)
        {
            var candidateSameJob = CraftJob(candidate) == currentJob;
            var bestSameJob = CraftJob(best) == currentJob;
            if (candidateSameJob != bestSameJob)
                return candidateSameJob;
        }

        return candidate.DiscoveryOrder < best.DiscoveryOrder;
    }

    /// <summary>
    /// 0 market purchase, 1 vendor purchase, 2 land gathering, 3 fishing, 4 crafting, 5 other.
    /// Mining/botany and fishing are separate jobs and areas, so they are not interleaved.
    /// </summary>
    private static int SchedulePhase(AggregateNode node) => node.Source switch
    {
        MaterialSourceType.MarketBoard => 0,
        MaterialSourceType.Vendor => 1,
        MaterialSourceType.Gather => node.Key.GatheringKind == GatheringSourceKind.Fisher ? 3 : 2,
        MaterialSourceType.Craft => 4,
        _ => 5,
    };

    private static bool IsCraftPhase(AggregateNode node) => node.Source == MaterialSourceType.Craft;

    private uint CraftJob(AggregateNode node)
        => node.Key.RecipeId == 0 ? 0 : _recipeProvider.GetRecipe(node.Key.RecipeId)?.ClassJobId ?? 0;

    private static PlanStep CreateStep(AggregateNode node, bool blocked, string? reason)
    {
        var type = node.Source switch
        {
            MaterialSourceType.Gather => node.Key.GatheringKind == GatheringSourceKind.Fisher
                ? StepType.Fisher
                : StepType.Gather,
            MaterialSourceType.Vendor or MaterialSourceType.MarketBoard => StepType.Purchase,
            MaterialSourceType.Retainer => StepType.Retainer,
            MaterialSourceType.Craft when node.Key.QuickSynth => StepType.QuickSynth,
            _ => StepType.Craft,
        };

        return new PlanStep
        {
            Id = Guid.NewGuid(),
            Type = type,
            ItemId = node.Key.ItemId,
            RecipeId = node.Key.RecipeId,
            Quantity = node.OperationQuantity,
            OutputQuantity = node.OutputQuantity,
            RequireHq = node.Key.RequireHq,
            Collectable = node.Key.Collectable,
            Source = node.Source,
            GatheringKind = node.Key.GatheringKind,
            FishingPresetName = node.Key.FishingPresetName,
            MaxUnitPrice = node.Key.MaxUnitPrice,
            MarketWorldId = node.Key.MarketWorldId,
            MarketWorldName = node.Key.MarketWorldName,
            FallbackPolicy = node.Key.FallbackPolicy,
            Status = blocked ? StepStatus.Deferred : StepStatus.Pending,
            FailureReason = reason,
        };
    }

    private readonly record struct StepKey(
        MaterialSourceType Source,
        uint ItemId,
        uint RecipeId,
        bool RequireHq,
        bool Collectable,
        bool QuickSynth,
        GatheringSourceKind GatheringKind,
        string? FishingPresetName,
        int MaxUnitPrice,
        uint MarketWorldId,
        string? MarketWorldName,
        MaterialFallbackPolicy FallbackPolicy);

    private sealed class AggregateNode
    {
        public AggregateNode(StepKey key, MaterialSourceType source, string? fishingPresetName, int discoveryOrder)
        {
            Key = key;
            Source = source;
            FishingPresetName = fishingPresetName;
            DiscoveryOrder = discoveryOrder;
        }

        public StepKey Key { get; }
        public MaterialSourceType Source { get; }
        public string? FishingPresetName { get; }
        public int DiscoveryOrder { get; }
        public int OperationQuantity { get; set; }
        public int OutputQuantity { get; set; }
        public HashSet<StepKey> Dependencies { get; } = [];
    }
}
