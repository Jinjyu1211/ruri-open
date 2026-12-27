using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Core.Travel;

/// <summary>A crystal of a city aethernet, or a place its list leads to.</summary>
/// <param name="Network">Crystals of one network reach each other.</param>
/// <param name="IsMain">One can teleport to it.</param>
public sealed record CityCrystal(uint Id, uint Territory, Vector3 Position, uint Network, bool IsMain, bool Attuned)
{
    /// <summary>It stands there; the airship landings and the Firmament's entrance are only destinations.</summary>
    public bool CanBoard { get; init; } = true;

    /// <summary>Only this crystal leads there; 0 = all of the network.</summary>
    public uint OnlyFrom { get; init; }

    public string Name { get; init; } = string.Empty;
}

/// <summary>Teleport, then aethernet, then the walk; parts that are null are left out.</summary>
public sealed record CityRoute(CityCrystal? Teleport, CityCrystal? From, CityCrystal? To, float Seconds)
{
    public bool IsWalk => Teleport is null && To is null;
}

public sealed record CityQuestion
{
    public required uint Territory { get; init; }

    public required Vector3 Position { get; init; }

    public required uint GoalTerritory { get; init; }

    /// <summary>Null = anywhere in the goal's territory.</summary>
    public Vector3? Goal { get; init; }

    public required IReadOnlyList<CityCrystal> Crystals { get; init; }

    public bool MayTeleport { get; init; }

    /// <summary>Yalms per second.</summary>
    public float Speed { get; init; } = CityTravelPlanner.WalkSpeed;

    /// <summary>Seconds an aethernet trip has to save.</summary>
    public float MinimumGain { get; init; } = CityTravelPlanner.TaskGain;

    /// <summary>Real length of the way on foot; null = not known, infinite = there is none.</summary>
    public Func<Vector3, Vector3, float?>? PathLength { get; init; }
}

/// <summary>Picks the fastest way into or through a city by estimated time. Pure.</summary>
public static class CityTravelPlanner
{
    public const float WalkSpeed = 6f;
    public const float MountSpeed = 9f;

    /// <summary>Gains worth a trip for a task, and for a quest step whose data names none.</summary>
    public const float TaskGain = 6f;
    public const float QuestGain = 20f;

    public const float TeleportSeconds = 10f;

    /// <summary>Menu, list, trip.</summary>
    public const float RideSeconds = 10f;

    /// <summary>The loading screen between two territories of a city.</summary>
    public const float CrossingSeconds = 4f;

    /// <summary>From where a teleport ends to its crystal.</summary>
    public const float AtMainSeconds = 2f;

    /// <summary>A teleport costs gil, so it has to save this much against ways without one.</summary>
    public const float TeleportGain = 5f;

    /// <summary>A crystal is used from this far.</summary>
    private const float Reach = 5f;
    private const float Detour = 1.4f;

    /// <summary>A walk that is shorter than this is never replaced by a trip.</summary>
    public static float WorthSeconds(float minimumGain) => RideSeconds + minimumGain;

    /// <summary>Length of a walk by the straight line; another floor counts extra.</summary>
    public static float Estimate(Vector3 from, Vector3 to) => Vector3.Distance(from, to) * Detour + MathF.Abs(from.Y - to.Y);

    /// <summary>Null when no known way leads to the goal's territory.</summary>
    public static CityRoute? Choose(CityQuestion question)
    {
        ArgumentNullException.ThrowIfNull(question);
        CityRoute? best = null;
        var bestCost = float.PositiveInfinity;
        // Ties (two ways without a known path) stay with the simpler one, which comes first.
        foreach (var (route, extra) in Routes(question))
        {
            var cost = route.Seconds + extra;
            if (best is null || cost < bestCost)
                (best, bestCost) = (route, cost);
        }

        return best;
    }

    /// <summary>The crystals to ask real path lengths for: where to board here, and where to get off.</summary>
    public static (IReadOnlyList<CityCrystal> Board, IReadOnlyList<CityCrystal> Leave) Shortlist(CityQuestion question, int board, int leave)
    {
        ArgumentNullException.ThrowIfNull(question);
        if (question.Goal is not { } goal)
            return ([], []);
        return (
            [.. Boarding(question).OrderBy(c => Estimate(question.Position, c.Position)).Take(board)],
            [.. Leaving(question).OrderBy(c => Estimate(c.Position, goal)).Take(leave)]);
    }

    private static IEnumerable<(CityRoute Route, float Extra)> Routes(CityQuestion question)
    {
        var stays = question.Territory == question.GoalTerritory;
        var gain = stays ? question.MinimumGain : 0f;
        if (stays)
            yield return (new CityRoute(null, null, null, WalkTime(question, question.Position, question.Goal)), 0f);
        foreach (var from in Boarding(question))
        {
            foreach (var to in Leaving(question).Where(to => Leads(from, to)))
                yield return (Ride(question, null, from, to), gain);
        }

        if (!question.MayTeleport)
            yield break;
        foreach (var main in question.Crystals.Where(static c => c is { IsMain: true, Attuned: true }))
        {
            var direct = main.Territory == question.GoalTerritory;
            if (direct)
                yield return (new CityRoute(main, null, null, TeleportSeconds + WalkTime(question, main.Position, question.Goal)), TeleportGain);
            foreach (var to in Leaving(question).Where(to => Leads(main, to)))
                yield return (Ride(question, main, main, to), TeleportGain + (direct ? question.MinimumGain : 0f));
        }
    }

    private static CityRoute Ride(CityQuestion question, CityCrystal? teleport, CityCrystal from, CityCrystal to)
    {
        var seconds = teleport is null
            ? Math.Max(0f, WalkTime(question, question.Position, from.Position) - Reach / question.Speed)
            : TeleportSeconds + AtMainSeconds;
        seconds += RideSeconds + (from.Territory == to.Territory ? 0f : CrossingSeconds);
        return new CityRoute(teleport, from, to, seconds + WalkTime(question, to.Position, question.Goal));
    }

    private static IEnumerable<CityCrystal> Boarding(CityQuestion question)
        => question.Crystals.Where(c => c is { Attuned: true, CanBoard: true } && c.Territory == question.Territory);

    private static IEnumerable<CityCrystal> Leaving(CityQuestion question)
        => question.Crystals.Where(c => c.Attuned && c.Territory == question.GoalTerritory);

    private static bool Leads(CityCrystal from, CityCrystal to)
        => from.Id != to.Id && from.Network == to.Network && (to.OnlyFrom == 0 || to.OnlyFrom == from.Id);

    private static float WalkTime(CityQuestion question, Vector3 from, Vector3? to)
        => to is { } end ? (question.PathLength?.Invoke(from, end) ?? Estimate(from, end)) / question.Speed : 0f;
}
