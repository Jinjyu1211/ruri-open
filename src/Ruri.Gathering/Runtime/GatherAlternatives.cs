using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Gathering.Data;

namespace Ruri.Gathering.Runtime;

/// <summary>
/// "Any of these items" runs in the Diadem: every top-tier material pays the same at the inspection, and
/// the nodes of one route lie next to each other only when every node counts (one item's nodes are
/// spread over the whole map). Regular Diadem nodes of one job only.
/// </summary>
public static class GatherAlternatives
{
    /// <summary>
    /// One node standing for the regular Diadem nodes of all the items, or null when the main item has
    /// none. Items with no such node for the same job are left out of <paramref name="used"/>.
    /// </summary>
    public static GatherItemInfo? Merge(GatherItemInfo main, IEnumerable<GatherItemInfo> others, out IReadOnlySet<uint> used)
    {
        ArgumentNullException.ThrowIfNull(main);
        ArgumentNullException.ThrowIfNull(others);
        used = new HashSet<uint> { main.ItemId };
        if (RegularNodes(main).FirstOrDefault() is not { } first)
            return null;
        var set = new HashSet<uint>();
        var points = new List<uint>();
        var level = 0;
        foreach (var item in others.Prepend(main))
        {
            var nodes = RegularNodes(item).Where(node => node.Job == first.Job).ToArray();
            if (item.Collectable || nodes.Length == 0 || !set.Add(item.ItemId))
                continue;
            foreach (var node in nodes)
            {
                points.AddRange(node.PointIds);
                level = Math.Max(level, node.Level);
            }
        }

        if (!set.Contains(main.ItemId))
            return null;
        used = set;
        var merged = new NodeInfo
        {
            BaseId = first.BaseId,
            Job = first.Job,
            Level = level,
            Kind = NodeKind.Regular,
            Uptime = first.Uptime,
            Territory = first.Territory,
            PlaceName = first.PlaceName,
            PointIds = points.Distinct().ToArray(),
            Center = first.Center,
            Radius = first.Radius,
        };
        var result = new GatherItemInfo
        {
            ItemId = main.ItemId,
            GatheringItemId = main.GatheringItemId,
            Name = main.Name,
            Level = main.Level,
            Hidden = false,
            Collectable = false,
            Crystal = false,
            TreasureMap = false,
        };
        result.Nodes.Add(merged);
        return result;
    }

    private static IEnumerable<NodeInfo> RegularNodes(GatherItemInfo item)
        => item.Nodes.Where(static node => node.InDiadem && node.Kind == NodeKind.Regular);

    /// <summary>
    /// The slot to gather: the surest one; among equals an item the bag already has some of (inspections
    /// take five of one kind). An empty slot (item 0) when the node offers none of them.
    /// </summary>
    public static GatheringSlot Pick(IEnumerable<GatheringSlot> slots, IReadOnlySet<uint> wanted, Func<uint, int> bagCount)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentNullException.ThrowIfNull(wanted);
        ArgumentNullException.ThrowIfNull(bagCount);
        return slots.Where(slot => slot.ItemId != 0 && slot.Chance > 0 && wanted.Contains(slot.ItemId))
            .OrderByDescending(static slot => slot.Chance)
            .ThenByDescending(slot => bagCount(slot.ItemId) > 0)
            .ThenBy(static slot => slot.Index)
            .FirstOrDefault();
    }
}
