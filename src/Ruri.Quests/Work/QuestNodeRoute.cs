using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;

namespace Ruri.Quests.Work;

/// <summary>Which node of a gathering point to visit next and where to stand.</summary>
public static class QuestNodeRoute
{
    /// <summary>Objects this close are loaded for sure: an empty place means that the node is not there now.</summary>
    public const float LoadedRange = 50f;

    private const float SamePlace = 1f;
    private const float DefaultMinimum = 1f;
    private const float DefaultMaximum = 3f;
    private const float CenterHeight = 5f;

    /// <summary>Groups in order; in a group the nodes with fewer possible places first.</summary>
    public static IReadOnlyList<QuestGatheringNode> Nodes(QuestGatheringPoint point)
    {
        ArgumentNullException.ThrowIfNull(point);
        return point.Groups
            .SelectMany(static group => group.Nodes.OrderBy(static node => node.Locations.Count))
            .Where(static node => node.Locations.Count > 0)
            .ToArray();
    }

    /// <summary>Index of the next node worth a visit from <paramref name="start"/> on, or -1 when none is up.</summary>
    /// <param name="objects">Loaded objects; untargetable gathering points are not among them.</param>
    public static int Next(IReadOnlyList<QuestGatheringNode> nodes, int start, Vector3 player, IReadOnlyList<QuestObject> objects)
    {
        for (var offset = 0; offset < nodes.Count; offset++)
        {
            var index = (start + offset) % nodes.Count;
            var node = nodes[index];
            if (Find(node, objects) is not null
                || node.Locations.Any(location => Vector3.Distance(location.Position, player) > LoadedRange))
                return index;
        }

        return -1;
    }

    /// <summary>The node's object that can be gathered now, and the place it stands at.</summary>
    public static (QuestObject Object, QuestGatheringLocation Location)? Find(QuestGatheringNode node, IReadOnlyList<QuestObject> objects)
    {
        foreach (var entry in objects)
        {
            if (entry.BaseId != node.Target || entry.Kind != QuestObjectKind.GatheringPoint || !entry.Targetable)
                continue;
            if (node.Locations.FirstOrDefault(location => Vector3.Distance(location.Position, entry.Position) < SamePlace) is { } location)
                return (entry, location);
        }

        return null;
    }

    /// <summary>Where to go to load the node's possible places: their middle, a little above.</summary>
    public static Vector3 Center(QuestGatheringNode node)
    {
        if (node.Locations.Count == 1)
            return node.Locations[0].Position;
        return new Vector3(
            node.Locations.Average(static location => location.Position.X),
            node.Locations.Max(static location => location.Position.Y) + CenterHeight,
            node.Locations.Average(static location => location.Position.Z));
    }

    /// <summary>A place to stand at, in the part of the ring around the node that the data allows.</summary>
    /// <param name="angle">0..1 over the allowed angles.</param>
    /// <param name="distance">0..1 over the allowed distances.</param>
    public static Vector3 StandPoint(QuestGatheringLocation location, float angle, float distance)
    {
        var (from, to) = location is { MinimumAngle: { } minimum, MaximumAngle: { } maximum } ? (minimum, maximum) : (0, 360);
        var degrees = from + (to - from) * Math.Clamp(angle, 0f, 1f);
        var near = location.MinimumDistance ?? DefaultMinimum;
        var far = Math.Max(near, location.MaximumDistance ?? DefaultMaximum);
        var radius = near + (far - near) * Math.Clamp(distance, 0f, 1f);
        var radians = -degrees * MathF.PI / 180f;
        return location.Position + new Vector3(radius * MathF.Sin(radians), 0, radius * MathF.Cos(radians));
    }

    /// <summary>Whether to fly to the node (the mover decides whether it can).</summary>
    public static bool Flies(QuestGatheringPoint point, QuestGatheringNode node) => node.Fly ?? point.FlyBetweenNodes ?? true;
}
