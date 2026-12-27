using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Quests.Movement;

/// <summary>Pure rules of quest movement (spec-movement-combat-ui sections 2 to 4).</summary>
public static class MoveRules
{
    /// <summary>A flight that lands aims this far above the destination.</summary>
    public const float LandingLift = 2.6f;

    /// <summary>Camp Dragonhead (aetheryte row and base id), where a flight search from the ground fails.</summary>
    public const uint DragonheadAetheryte = 23;
    public const uint DragonheadTerritory = 155;
    public const float DragonheadRange = 11f;

    public const uint JogStatus = 4209;
    public const float SprintDistance = 100f;
    public const float SprintDistanceInTowns = 30f;

    /// <summary>Statuses that forbid both sprinting and mounting.</summary>
    public static readonly IReadOnlySet<uint> SprintBlockingStatuses = new HashSet<uint> { 565, 416, 404, 4376, 2729, 2730 };

    /// <summary>Statuses that forbid mounting (the ones above included).</summary>
    public static readonly IReadOnlySet<uint> MountBlockingStatuses = new HashSet<uint>(SprintBlockingStatuses) { 1151, 1945 };

    private static readonly HashSet<uint> TownIntendedUses = [0, 7, 13, 14, 15, 19, 23, 29];

    /// <summary>Start height correction of a flight search.</summary>
    public static float FlightStartLift(bool nearDragonhead) => nearDragonhead ? 1.0f : 0.2f;

    /// <summary>
    /// Arrival: inside <paramref name="stopDistance"/>, and not too far above the destination. The height limit is
    /// signed on purpose (the quest data relies on it); above it the target object decides.
    /// </summary>
    public static bool IsArrived(
        Vector3 player,
        Vector3 destination,
        float stopDistance,
        float verticalStopDistance,
        MoveTarget? target)
    {
        if (!(Vector3.Distance(player, destination) < stopDistance))
            return false;
        if (player.Y - destination.Y <= verticalStopDistance || target is not { } found)
            return true;
        return found.Kind switch
        {
            MoveTargetKind.Character or MoveTargetKind.EventObject or MoveTargetKind.AethernetShard
                => MathF.Abs(player.Y - found.Position.Y) < MoveRequest.DefaultVerticalStopDistance,
            _ => true,
        };
    }

    public static float SprintThreshold(bool hasJog, uint territoryIntendedUse)
        => !hasJog && TownIntendedUses.Contains(territoryIntendedUse) ? SprintDistanceInTowns : SprintDistance;

    /// <summary>Length of the way from <paramref name="start"/> through <paramref name="waypoints"/>.</summary>
    public static float PathLength(Vector3 start, IReadOnlyList<Vector3> waypoints)
    {
        var length = 0f;
        foreach (var waypoint in waypoints)
        {
            length += Vector3.Distance(start, waypoint);
            start = waypoint;
        }

        return length;
    }

    public static float FlatDistance(Vector3 a, Vector3 b)
        => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));

    /// <summary>
    /// Drops the start point of a search result: the first point, when it lies where the search began. A path
    /// that holds only the destination keeps it.
    /// </summary>
    public static IReadOnlyList<Vector3> WithoutStart(Vector3 start, IReadOnlyList<Vector3> path)
        => path.Count > 0 && FlatDistance(path[0], start) <= 1f && MathF.Abs(path[0].Y - start.Y) <= 3f
            ? path.Skip(1).ToArray()
            : path;

    /// <summary>A point counts as in the air when the floor below it is further than this.</summary>
    public static bool IsInAir(Vector3 point, Vector3? floor)
        => floor is { } below && point.Y - below.Y > 0.5f;

    /// <summary>Total time allowed for a trip: three times a walk of that length and some slack. The minimum lets the watchdog finish first.</summary>
    public static TimeSpan TripBudget(float yalms)
        => TimeSpan.FromSeconds(Math.Max(150, 60 + 3 * Math.Max(0, yalms) / 6f));

    public static bool IsFinite(Vector3 position)
        => float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);
}
