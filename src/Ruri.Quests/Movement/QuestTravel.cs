using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Travel;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;

namespace Ruri.Quests.Movement;

/// <summary>Step movement on top of <see cref="QuestMover"/>. Cancellation throws, as the engine expects.</summary>
public sealed class QuestTravel(QuestMover mover) : IQuestTravel
{
    private const float WayEnd = 15f;
    private const float WayEndHeight = 8f;

    private readonly QuestMover _mover = mover ?? throw new ArgumentNullException(nameof(mover));

    public async Task<string?> MoveToAsync(
        QuestStep step, Vector3 position, uint? target, float stopDistance, bool fly, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(step);
        var before = await _mover.Game.ReadAsync(ct).ConfigureAwait(false);
        var startedInTerritory = !before.Available || before.Loading || before.Territory == step.Territory;
        var result = await _mover.MoveAsync(
            new MoveRequest
            {
                Territory = step.Territory,
                Position = position,
                TargetBaseId = target,
                StopDistance = stopDistance,
                Fly = fly,
                FlightOptional = fly && step.Fly is null,
                // A flight the data does not know of ends on the ground, as the walk would have.
                Land = fly && (step.Land || step.Fly is null),
                Mount = step.Mount,
                Sprint = step.Sprint,
                DisableNavmesh = step.DisableNavmesh == true,
                IgnoreDistanceToObject = step.IgnoreDistanceToObject,
                RestartIfCancelled = step.RestartNavigationIfCancelled != false,
            },
            ct).ConfigureAwait(false);

        // Walking through a zone line is what such a step is for.
        if (result.Outcome == MoveOutcome.TerritoryChanged && step.TargetTerritory is { } next
            && (startedInTerritory || before.Territory == next))
        {
            var after = await _mover.Game.ReadAsync(ct).ConfigureAwait(false);
            if (after.Territory == next)
                return null;
        }

        return Reason(result, ct);
    }

    public async Task<string?> DirectAsync(IReadOnlyList<Vector3> waypoints, bool fly, float stopDistance, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(waypoints);
        if (waypoints.Count == 0)
            return null;
        var state = await _mover.Game.ReadAsync(ct).ConfigureAwait(false);
        var result = await _mover.MoveAsync(
            new MoveRequest
            {
                Territory = state.Territory,
                Position = waypoints[^1],
                Waypoints = waypoints,
                DisableNavmesh = true,
                StopDistance = stopDistance,
                Fly = fly,
            },
            ct).ConfigureAwait(false);
        return Reason(result, ct);
    }

    private const float LandedNear = 6f;

    public async Task<bool> LandAsync(CancellationToken ct)
    {
        var before = await _mover.Game.ReadAsync(ct).ConfigureAwait(false);
        var landed = await _mover.LandAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!landed || !before.InFlight)
            return landed;
        // Landed elsewhere: the rest of the way is on foot.
        var after = await _mover.Game.ReadAsync(ct).ConfigureAwait(false);
        if (after.Territory != before.Territory || MoveRules.FlatDistance(after.Position, before.Position) <= LandedNear)
            return landed;
        var back = await _mover.MoveAsync(
            new MoveRequest { Territory = before.Territory, Position = before.Position, StopDistance = 3f, VerticalStopDistance = 6f },
            ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return back.Arrived;
    }

    public Task StopAsync() => _mover.StopAsync();

    public async Task<float?> PathLengthAsync(Vector3 from, Vector3 to, CancellationToken ct)
    {
        IReadOnlyList<Vector3> path;
        try
        {
            path = await _mover.Game.PathfindAsync(from, to, false, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        if (path.Count == 0)
            return null;
        // Crystals and NPCs stand off the mesh, but not far; a search that ends further away found no way.
        return MoveRules.FlatDistance(path[^1], to) > WayEnd || MathF.Abs(path[^1].Y - to.Y) > WayEndHeight
            ? float.PositiveInfinity
            : MoveRules.PathLength(from, path);
    }

    public async Task<float> GroundSpeedAsync(CancellationToken ct)
    {
        var state = await _mover.Game.ReadAsync(ct).ConfigureAwait(false);
        return state.Mounted || state.CanMount ? CityTravelPlanner.MountSpeed : CityTravelPlanner.WalkSpeed;
    }

    public async Task<bool> IsUsableAsync(CancellationToken ct)
        => (await _mover.Game.ReadAsync(ct).ConfigureAwait(false)).NavAvailable;

    private static string? Reason(MoveResult result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return result.Arrived ? null : result.Detail;
    }
}
