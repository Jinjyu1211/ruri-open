using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Travel;
using Ruri.Quests.Engine;

namespace Ruri.Quests.Steps.Shared;

/// <summary>Chooses aethernet trips that no data names, and makes them with <see cref="QuestAethernet"/>.</summary>
internal static class QuestCityWays
{
    /// <summary>Crystals near the player and near the goal whose real ways are measured.</summary>
    private const int Board = 2;
    private const int Leave = 3;
    private const float SameFloor = 10f;

    /// <summary>All path searches of one choice together.</summary>
    private static readonly TimeSpan SearchLimit = TimeSpan.FromSeconds(5);

    /// <summary>Destinations that did not work (locked although attuned) are left out until the plugin loads again.</summary>
    private static readonly ConditionalWeakTable<IQuestGame, ConcurrentDictionary<uint, bool>> Refused = [];

    /// <summary>The fastest way; null when the territory is no city or no known way leads there.</summary>
    /// <param name="mounts">What is not flown to is ridden to where that is allowed.</param>
    public static async Task<CityRoute?> PlanAsync(
        QuestStepContext context, uint territory, Vector3? goal, bool mayTeleport, float gain, bool mounts, CancellationToken ct)
    {
        var game = context.Game;
        if (await game.CityCrystalsAsync(territory, ct).ConfigureAwait(false) is not { Count: > 0 } crystals
            || await game.PositionAsync(ct).ConfigureAwait(false) is not { } position)
            return null;
        if ((await game.StateAsync(ct).ConfigureAwait(false) & (QuestPlayerState.InCombat | QuestPlayerState.InDuty)) != 0
            || await QuestTeleport.HasBlockingStatusAsync(context, ct).ConfigureAwait(false))
            return null;
        if (Refused.TryGetValue(game, out var refused))
            crystals = [.. crystals.Where(c => !refused.ContainsKey(c.Id))];
        var here = await game.TerritoryAsync(ct).ConfigureAwait(false);
        var question = new CityQuestion
        {
            Territory = here,
            Position = position,
            GoalTerritory = territory,
            Goal = goal,
            Crystals = crystals,
            MayTeleport = mayTeleport,
            MinimumGain = gain,
            Speed = mounts && here == territory ? await context.Travel.GroundSpeedAsync(ct).ConfigureAwait(false) : CityTravelPlanner.WalkSpeed,
        };
        // Only the mesh of the present territory is loaded.
        if (here == territory && goal is { } end)
            question = question with { PathLength = await MeasureAsync(context, question, end, ct).ConfigureAwait(false) };
        return CityTravelPlanner.Choose(question);
    }

    /// <summary>Takes the aethernet inside the territory when it saves <paramref name="gain"/> seconds; true when it did.</summary>
    public static async Task<bool> ShortenAsync(QuestStepContext context, Vector3 goal, float gain, bool mounts, CancellationToken ct)
    {
        var here = await context.Game.TerritoryAsync(ct).ConfigureAwait(false);
        if (await PlanAsync(context, here, goal, false, gain, mounts, ct).ConfigureAwait(false) is not { From: { } from, To: { } to } route)
            return false;
        context.Report($"坐城内以太网去{to.Name}（到目的地约 {route.Seconds:0} 秒）");
        return await RideAsync(context, from, to, ct).ConfigureAwait(false);
    }

    /// <summary>From another territory of the same city by the aethernet, unless a teleport is faster.</summary>
    public static async Task<bool> RideIntoAsync(QuestStepContext context, uint territory, Vector3? goal, CancellationToken ct)
        => await PlanAsync(context, territory, goal, true, CityTravelPlanner.QuestGain, true, ct).ConfigureAwait(false)
                is { Teleport: null, From: { } from, To: { } to }
            && await RideAsync(context, from, to, ct).ConfigureAwait(false);

    /// <summary>Into a district that has no aetheryte of its own: by teleport to its city and the aethernet.</summary>
    public static async Task<bool> EnterAsync(QuestStepContext context, uint territory, Vector3? goal, CancellationToken ct)
    {
        if (await PlanAsync(context, territory, goal, true, CityTravelPlanner.QuestGain, true, ct).ConfigureAwait(false)
            is not { From: { } from, To: { } to } route)
            return false;
        if (route.Teleport is { } main
            && (await QuestTeleport.RunAsync(context, main.Id, [main.Territory], ct).ConfigureAwait(false)).Outcome != QuestStepOutcome.Done)
            return false;
        return await RideAsync(context, from, to, ct).ConfigureAwait(false);
    }

    /// <summary>One trip. True when it ended where it should; otherwise the way is walked, or another one is taken.</summary>
    public static async Task<bool> RideAsync(QuestStepContext context, CityCrystal from, CityCrystal to, CancellationToken ct)
    {
        // One that only saves time is not tried twice.
        var attempts = from.Territory == to.Territory ? 1 : 2;
        var result = await QuestAethernet.TripAsync(
            context, from.Id, from.Territory, from.Position, to.Id, to.Territory, to.Position, attempts, ct).ConfigureAwait(false);
        if (result.Outcome == QuestStepOutcome.Done)
            return true;
        // A fight or a blocked way to the crystal says nothing about the destination.
        if (result.Outcome == QuestStepOutcome.Failed)
            Refused.GetOrCreateValue(context.Game)[to.Id] = true;
        context.Report($"城内以太网没坐成，换个走法{(result.Detail.Length > 0 ? $"（{result.Detail}）" : string.Empty)}");
        return false;
    }

    /// <summary>Real lengths of the walks that decide, as far as they are found in time.</summary>
    private static async Task<Func<Vector3, Vector3, float?>?> MeasureAsync(
        QuestStepContext context, CityQuestion question, Vector3 goal, CancellationToken ct)
    {
        var worth = CityTravelPlanner.WorthSeconds(question.MinimumGain);
        if (Vector3.Distance(question.Position, goal) < worth * question.Speed / 2
            && MathF.Abs(question.Position.Y - goal.Y) < SameFloor)
            return null;
        var lengths = new Dictionary<(Vector3, Vector3), float?>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(SearchLimit);
        try
        {
            async Task<float?> MeasuredAsync(Vector3 from, Vector3 to)
                => lengths[(from, to)] = await context.Travel.PathLengthAsync(from, to, limit.Token).ConfigureAwait(false);

            if (await MeasuredAsync(question.Position, goal).ConfigureAwait(false) is not { } walk || walk / question.Speed >= worth)
            {
                var (board, leave) = CityTravelPlanner.Shortlist(question, Board, Leave);
                foreach (var crystal in leave)
                    await MeasuredAsync(crystal.Position, goal).ConfigureAwait(false);
                foreach (var crystal in board)
                    await MeasuredAsync(question.Position, crystal.Position).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Too slow: the rest is estimated.
        }

        return (from, to) => lengths.GetValueOrDefault((from, to));
    }
}
