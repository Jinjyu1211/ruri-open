using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Shared;

/// <summary>Trips through the city aethernet.</summary>
internal static class QuestAethernet
{
    private const uint Firmament = 886;
    private const uint UldahAirship = 95;
    private const uint LimsaAirship = 93;

    /// <summary>The player counts as having left the start shard.</summary>
    private const float Moved = 20f;

    private const int Attempts = 2;

    /// <summary>Nearer than this the step is walked to: the trip to a shard and through the list takes longer.</summary>
    private const float Walk = 40f;
    private const float SameFloor = 10f;

    private static readonly TimeSpan ArrivalLimit = TimeSpan.FromSeconds(20);

    /// <param name="useSkipConditions">The trip is part of the data, not an automatic one.</param>
    public static async Task<QuestStepResult> RunAsync(QuestStepContext context, bool useSkipConditions, CancellationToken ct)
    {
        if (context.Step.AethernetShortcut is not { } shortcut)
            return QuestStepResult.Done;
        if (useSkipConditions)
        {
            var world = await QuestStepWaits.WorldAsync(context, ct).ConfigureAwait(false);
            if (QuestSkipEvaluator.AethernetShortcut(context.Step, world, context.Names).Skip)
                return QuestStepResult.Done;
        }

        var here = await context.Game.TerritoryAsync(ct).ConfigureAwait(false);
        if (context.Names.AethernetShard(shortcut.From) is not { } from || context.Names.AethernetShard(shortcut.To) is not { } to
            || context.Names.AethernetTerritory(shortcut.From) is not { } fromTerritory
            || context.Names.AethernetTerritory(shortcut.To) is not { } toTerritory)
        {
            return here == context.Step.Territory
                ? QuestStepResult.Done
                : QuestStepResult.Failed($"认不出城内以太之晶：{shortcut.From} → {shortcut.To}");
        }

        // A city aethernet cannot be reached from another city (CN-11).
        if (here != fromTerritory && here != toTerritory && here != context.Step.Territory)
        {
            var main = await context.Game.MainAetheryteAsync(fromTerritory, ct).ConfigureAwait(false);
            if (main == 0 || !await context.Game.IsAetheryteAttunedAsync(main, ct).ConfigureAwait(false))
                return QuestStepResult.Done;
            var result = await QuestTeleport.RunAsync(context, main, [fromTerritory], ct).ConfigureAwait(false);
            if (result.Outcome != QuestStepOutcome.Done)
                return result;
        }

        return await RunAsync(context, from, fromTerritory, to, toTerritory, ct).ConfigureAwait(false);
    }

    public static async Task<QuestStepResult> RunAsync(
        QuestStepContext context, uint from, uint fromTerritory, uint to, uint toTerritory, CancellationToken ct)
    {
        var here = await context.Game.TerritoryAsync(ct).ConfigureAwait(false);
        if (!await context.Game.IsAetheryteAttunedAsync(from, ct).ConfigureAwait(false)
            || !await context.Game.IsAetheryteAttunedAsync(to, ct).ConfigureAwait(false))
        {
            return here == toTerritory || here == context.Step.Territory
                ? QuestStepResult.Done
                : QuestStepResult.NeedsPlayer("城内以太之晶还没有交感，走不了城内以太网");
        }

        // Only from the start's territory; in the destination's one the player is closer already, unless it is the same.
        if (here != fromTerritory || await context.Game.PositionAsync(ct).ConfigureAwait(false) is not { } player)
            return QuestStepResult.Done;
        var start = await QuestTeleport.PositionOfAsync(context, from, fromTerritory, ct).ConfigureAwait(false);
        var end = toTerritory == here ? await QuestTeleport.PositionOfAsync(context, to, toTerritory, ct).ConfigureAwait(false) : null;
        if (start is { } near && end is { } far && Vector3.Distance(player, near) >= Vector3.Distance(player, far))
            return QuestStepResult.Done;
        if (here == context.Step.Territory && context.Step.Position is { } goal
            && Vector3.Distance(player, goal) < Walk && MathF.Abs(player.Y - goal.Y) < SameFloor)
            return QuestStepResult.Done;
        if ((to == UldahAirship && here == 130 && player.Y > 80) || (to == LimsaAirship && here == 128 && player.Y > 90))
            return QuestStepResult.Done;

        var result = await TripAsync(context, from, fromTerritory, start, to, toTerritory, end, Attempts, ct).ConfigureAwait(false);
        // Destinations can be locked although they are attuned (city gates, 2026-11-24); the rest is walked then.
        if (result.Outcome == QuestStepOutcome.Failed && toTerritory == fromTerritory)
        {
            context.Report("城内以太网用不了，走过去");
            return QuestStepResult.Done;
        }

        return result;
    }

    /// <summary>The trip itself, from anywhere in the start's territory. Failed = the aethernet did not take the player there.</summary>
    public static async Task<QuestStepResult> TripAsync(
        QuestStepContext context, uint from, uint fromTerritory, Vector3? start, uint to, uint toTerritory, Vector3? end,
        int attempts, CancellationToken ct)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (start is { } place
                && await ApproachAsync(context, from, fromTerritory, place, ct).ConfigureAwait(false) is { } why)
            {
                if (attempt + 1 < attempts)
                    continue;
                return QuestStepResult.Retry($"走不到城内以太之晶：{why}");
            }

            if (!await QuestStepWaits.IdleAsync(context, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false))
                return QuestStepResult.Retry("角色一直忙碌，用不了城内以太网");
            await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false);
            if (await context.Game.PositionAsync(ct).ConfigureAwait(false) is { } before
                && await context.Game.AethernetAsync(from, to, ct).ConfigureAwait(false)
                && await ArrivedAsync(context, before, fromTerritory, toTerritory, end, ct).ConfigureAwait(false))
            {
                await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
                return to == QuestTeleport.SolutionNine
                    ? await QuestTeleport.LeaveSolutionNineAsync(context, toTerritory, ct).ConfigureAwait(false)
                    : QuestStepResult.Done;
            }

            if ((await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.InCombat))
                return QuestStepResult.Retry("在战斗中，用不了城内以太网");
            await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        }

        return QuestStepResult.Failed($"城内以太网传送了 {attempts} 次都没有到{QuestStepWaits.Refusal(context)}");
    }

    private static async Task<string?> ApproachAsync(
        QuestStepContext context, uint shard, uint territory, Vector3 position, CancellationToken ct)
    {
        var firmament = territory == Firmament;
        var large = await context.Game.AetheryteAsync(shard, ct).ConfigureAwait(false) is { IsShard: false };
        var distance = await QuestStepWaits.DistanceAsync(context, position, ct).ConfigureAwait(false);
        // Where a teleport ends it is near enough; the trip there would wait for the mesh of the zone.
        if (distance < (firmament ? 11f : large && shard != QuestTeleport.SolutionNine ? 10.5f : 4f))
            return null;
        var stop = firmament ? 4.4f : large ? 10.9f : 5f;
        var target = position;
        if (shard == QuestTeleport.SolutionNine && await context.Game.PositionAsync(ct).ConfigureAwait(false) is { } player)
        {
            target = QuestTeleport.Nearest(
                player, [new(0, 8.443f, 9), new(0, 8.443f, -9), new(9, 8.443f, 0), new(-9, 8.443f, 0)]);
            stop = 0.25f;
        }

        var trip = new QuestStep
        {
            Type = QuestStepType.None,
            Territory = territory,
            Sprint = true,
            // The Gold Saucer's shards stand below the floor.
            IgnoreDistanceToObject = territory is 144 or 388 && !large,
        };
        return await context.Travel.MoveToAsync(trip, target, shard, stop, false, ct).ConfigureAwait(false);
    }

    private static Task<bool> ArrivedAsync(
        QuestStepContext context, Vector3 before, uint fromTerritory, uint toTerritory, Vector3? end, CancellationToken ct) =>
        QuestStepWaits.UntilAsync(
            context,
            async token =>
            {
                if ((await context.Game.StateAsync(token).ConfigureAwait(false) & QuestStepWaits.Busy) != 0
                    || await context.Game.TerritoryAsync(token).ConfigureAwait(false) != toTerritory)
                    return false;
                if (fromTerritory != toTerritory)
                    return true;
                if (await context.Game.PositionAsync(token).ConfigureAwait(false) is not { } now)
                    return false;
                // Airship landings put the player far from the shard, so having moved away counts as well.
                return Vector3.Distance(now, before) > Moved
                    || (end is { } place && Vector3.Distance(now, place) <= Moved && Vector3.Distance(before, place) > Moved);
            },
            ArrivalLimit,
            ct);
}
