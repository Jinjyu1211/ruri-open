using System.Collections.Generic;
using System.Numerics;

namespace Ruri.Quests.Movement;

/// <summary>One trip inside a territory.</summary>
public sealed record MoveRequest
{
    /// <summary>A step without a stop distance needs no trip within this distance.</summary>
    public const float DefaultStepDistance = 3f;

    /// <summary>Arrival radius of a trip without its own stop distance.</summary>
    public const float DefaultStopDistance = DefaultStepDistance - 0.2f;

    public const float DefaultVerticalStopDistance = 1.95f;

    public required uint Territory { get; init; }

    public required Vector3 Position { get; init; }

    /// <summary>Object at the destination; used by the vertical arrival rule.</summary>
    public uint? TargetBaseId { get; init; }

    /// <summary>Null: <see cref="DefaultStopDistance"/>.</summary>
    public float? StopDistance { get; init; }

    /// <summary>How far above the destination the player may be; null: <see cref="DefaultVerticalStopDistance"/>.</summary>
    public float? VerticalStopDistance { get; init; }

    public bool Fly { get; init; }

    /// <summary>Walking is as good: a flight that does not simply get there is not worth fighting for.</summary>
    public bool FlightOptional { get; init; }

    /// <summary>Land after a flight.</summary>
    public bool Land { get; init; }

    /// <summary>True mounts first, false dismounts first, null decides by distance.</summary>
    public bool? Mount { get; init; }

    /// <summary>Null: allowed.</summary>
    public bool? Sprint { get; init; }

    /// <summary>Follow <see cref="Waypoints"/> (or go straight) without path search.</summary>
    public bool DisableNavmesh { get; init; }

    /// <summary>Waypoints of a direct trip, without the start.</summary>
    public IReadOnlyList<Vector3>? Waypoints { get; init; }

    /// <summary>The height above the destination does not matter.</summary>
    public bool IgnoreDistanceToObject { get; init; }

    /// <summary>Set off again when something stopped the path far from the destination.</summary>
    public bool RestartIfCancelled { get; init; } = true;

    internal float EffectiveStopDistance => StopDistance ?? DefaultStopDistance;

    internal float EffectiveVerticalStopDistance
        => IgnoreDistanceToObject ? float.PositiveInfinity : VerticalStopDistance ?? DefaultVerticalStopDistance;

    /// <summary>Distance beyond which a trip is needed at all.</summary>
    internal float NeedDistance => StopDistance ?? DefaultStepDistance;
}

public enum MoveOutcome
{
    Arrived,

    /// <summary>No path to the destination, or no usable mesh.</summary>
    NotOnMesh,

    Stuck,
    TimedOut,
    TerritoryChanged,
    Cancelled,

    /// <summary>The player or vnavmesh could not be used at all.</summary>
    Unavailable,
}

/// <param name="Detail">Plain Chinese text for the player; empty for an ordinary arrival.</param>
public readonly record struct MoveResult(MoveOutcome Outcome, string Detail = "")
{
    public bool Arrived => Outcome == MoveOutcome.Arrived;
}
