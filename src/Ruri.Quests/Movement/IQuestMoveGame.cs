using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Quests.Movement;

/// <summary>What the mover needs to know about the running game, read in one go.</summary>
public sealed record MoveState
{
    /// <summary>The player object is readable.</summary>
    public bool Available { get; init; }

    /// <summary>A loading screen is up or the player is between areas.</summary>
    public bool Loading { get; init; }

    public uint Territory { get; init; }

    /// <summary>TerritoryType.TerritoryIntendedUse.</summary>
    public uint TerritoryIntendedUse { get; init; }

    public Vector3 Position { get; init; }

    public bool Mounted { get; init; }

    /// <summary>The mount animation or cast is running.</summary>
    public bool Mounting { get; init; }

    public bool InFlight { get; init; }

    public bool Diving { get; init; }

    public bool Swimming { get; init; }

    public bool InCombat { get; init; }

    public bool Casting { get; init; }

    public bool Jumping { get; init; }

    /// <summary>Any state in which the game takes no commands (casting and jumping included).</summary>
    public bool Occupied { get; init; }

    /// <summary>A talk, window or quest event holds the player.</summary>
    public bool InEvent { get; init; }

    public bool InCutscene { get; init; }

    /// <summary>Flying is unlocked here and not switched off.</summary>
    public bool CanFly { get; init; }

    /// <summary>The game accepts a mount right now and nothing forbids it.</summary>
    public bool CanMount { get; init; }

    /// <summary>The game accepts a sprint right now and no status forbids it.</summary>
    public bool CanSprint { get; init; }

    /// <summary>The player has the Jog status.</summary>
    public bool HasJog { get; init; }

    public bool AutoRunning { get; init; }

    /// <summary>vnavmesh answers its IPC.</summary>
    public bool NavAvailable { get; init; }

    public bool MeshReady { get; init; }

    /// <summary>Mesh build progress 0..1; negative when nothing is being built.</summary>
    public float MeshProgress { get; init; } = -1f;

    public bool PathRunning { get; init; }
}

public enum MoveTargetKind
{
    Other,

    /// <summary>NPC or player.</summary>
    Character,
    EventObject,
    LargeAetheryte,
    AethernetShard,
}

public readonly record struct MoveTarget(Vector3 Position, MoveTargetKind Kind);

/// <summary>
/// Game and vnavmesh access of <see cref="QuestMover"/>. Every call marshals to the framework thread
/// itself; a command that the game does not take returns false.
/// </summary>
public interface IQuestMoveGame
{
    Task<MoveState> ReadAsync(CancellationToken cancellationToken);

    Task<bool> MountAsync(CancellationToken cancellationToken);

    /// <summary>In the air this makes the mount descend.</summary>
    Task<bool> DismountAsync(CancellationToken cancellationToken);

    Task<bool> JumpAsync(CancellationToken cancellationToken);

    Task<bool> SprintAsync(CancellationToken cancellationToken);

    Task StopAutoRunAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Waypoints from <paramref name="from"/> to <paramref name="to"/> without the start point; empty when there
    /// is no path. Throws when the search cannot be made.
    /// </summary>
    Task<IReadOnlyList<Vector3>> PathfindAsync(Vector3 from, Vector3 to, bool fly, CancellationToken cancellationToken);

    /// <summary>Waypoints high above everything on the way (<see cref="Ruri.Core.Travel.FlightCruise"/>), or null.</summary>
    Task<IReadOnlyList<Vector3>?> CruiseAsync(Vector3 from, Vector3 to, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<Vector3>?>(null);

    /// <summary>Nothing stands between two points on one level, and there is floor all the way.</summary>
    Task<bool> IsWalkableLineAsync(Vector3 from, Vector3 to, CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>A ceiling as low as in a room.</summary>
    Task<bool> IsIndoorsAsync(Vector3 position, CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>No wall across the first part of a way.</summary>
    Task<bool> IsFreeWayAsync(IReadOnlyList<Vector3> way, float length, CancellationToken cancellationToken) => Task.FromResult(true);

    /// <summary>Where short steps on foot end; null when something is in the way. One call takes one frame.</summary>
    Task<IReadOnlyList<Vector3?>> WalkStepsAsync(IReadOnlyList<(Vector3 From, Vector3 To)> steps, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<Vector3?>>(new Vector3?[steps.Count]);

    /// <summary>Replaces the running path. False when vnavmesh does not move the player.</summary>
    Task<bool> FollowAsync(IReadOnlyList<Vector3> waypoints, bool fly, CancellationToken cancellationToken);

    /// <summary>Stops the path. Returns quickly and does not throw, also while the plugin unloads.</summary>
    Task StopAsync();

    Task<IReadOnlyList<Vector3>> RemainingWaypointsAsync(CancellationToken cancellationToken);

    /// <summary>The floor under a point (places where one cannot land included), or null.</summary>
    Task<Vector3?> PointOnFloorAsync(Vector3 position, CancellationToken cancellationToken);

    Task<Vector3?> NearestPointAsync(Vector3 position, float halfExtentXz, float halfExtentY, CancellationToken cancellationToken);

    /// <summary>The nearest loaded object with this base id (no players, pets or mounts).</summary>
    Task<MoveTarget?> FindObjectAsync(uint baseId, CancellationToken cancellationToken);

    /// <summary>Builds the mesh of the territory again.</summary>
    Task<bool> RebuildMeshAsync(CancellationToken cancellationToken);
}
