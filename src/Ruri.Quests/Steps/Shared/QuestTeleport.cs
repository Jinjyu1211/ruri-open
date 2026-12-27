using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;
using Ruri.Quests.Movement;

namespace Ruri.Quests.Steps.Shared;

/// <summary>Teleports to aetherytes: which one, whether it pays, and doing it.</summary>
internal static class QuestTeleport
{
    public const uint Horizon = 17;
    public const uint MorDhona = 24;
    public const uint SolutionNine = 217;
    public const uint RisingStones = 351;

    /// <summary>A teleport costs about as much time as walking this far.</summary>
    private const float Cost = 90f;

    /// <summary>The same for a flight, which is about twice as fast.</summary>
    internal const float FlightCost = 180f;

    /// <summary>Near enough to the aetheryte when a step has no position.</summary>
    private const float NearAetheryte = 100f;

    /// <summary>The player counts as moved by a teleport inside a territory.</summary>
    private const float Moved = 20f;

    private const int Attempts = 3;
    private const int Refusals = 15;

    private static readonly TimeSpan ReadyLimit = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CombatLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ArrivalLimit = TimeSpan.FromSeconds(40);

    /// <summary>No cast and no loading screen for this long: the teleport did not start or was cut off.</summary>
    private static readonly TimeSpan NotStarted = TimeSpan.FromSeconds(8);

    /// <summary>Actions that are used on a mount; the automatic teleport would take the mount away.</summary>
    private static readonly HashSet<uint> MountActions =
    [
        1764, 1765, 4583, 4585, 4931, 5872, 6293, 6294, 10013, 11499, 18187, 20030, 20121,
        29382, 29383, 29384, 29718, 31116, 37173, 39505, 44517, 44518,
    ];

    public static async Task<uint?> TerritoryOfAsync(QuestStepContext context, uint aetheryte, CancellationToken ct)
    {
        if (await context.Game.AetheryteAsync(aetheryte, ct).ConfigureAwait(false) is { } known)
            return known.Territory;
        var here = context.Step.Territory;
        return (await PositionsAsync(context, here, ct).ConfigureAwait(false)).ContainsKey(aetheryte) ? here : null;
    }

    public static async Task<Vector3?> PositionOfAsync(QuestStepContext context, uint aetheryte, uint territory, CancellationToken ct) =>
        (await PositionsAsync(context, territory, ct).ConfigureAwait(false)).TryGetValue(aetheryte, out var position) ? position : null;

    /// <summary>Why a teleport for the step is not worth it or not wanted; null = teleport.</summary>
    /// <param name="automatic">No aetheryte is named; the step is only in another territory.</param>
    public static async Task<string?> WhySkipAsync(
        QuestStepContext context, uint aetheryte, uint territory, bool automatic, CancellationToken ct)
    {
        var step = context.Step;
        // A lent mount that is lost already cannot be kept by staying (2026-11-24, quest 4279).
        var mounted = (await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.Mounted);
        if (automatic && step.Mount is not null)
            return "这一步指定了坐骑状态";
        if (automatic && mounted && IsMountAction(context, step))
            return "这一步要在坐骑上做";

        var world = await QuestStepWaits.WorldAsync(context, ct).ConfigureAwait(false);
        var skip = QuestSkipEvaluator.AetheryteShortcut(step, world, context.Names);
        if (skip.Skip)
            return "符合不传送的条件";
        var current = await context.Game.TerritoryAsync(ct).ConfigureAwait(false);
        var flies = QuestMoveRules.MayFly(step) && world.FlyingTerritories?.Contains(step.Territory) == true;
        if (!skip.Never && await IsCloserOnFootAsync(context, aetheryte, territory, current, flies ? FlightCost : Cost, ct).ConfigureAwait(false))
            return "走过去更近";
        if (await HasBlockingStatusAsync(context, ct).ConfigureAwait(false))
            return "身上有不能传送的状态";
        return aetheryte == MorDhona && step.Territory == RisingStones && current == RisingStones ? "已经在石之家" : null;
    }

    /// <summary>The step's action is used on a mount.</summary>
    public static bool IsMountAction(QuestStepContext context, QuestStep step) =>
        step.Action is { } action && context.Names.Action(action) is { } row && MountActions.Contains(row);

    /// <summary>A status that a teleport would end (carrying something, a transformation …).</summary>
    public static async Task<bool> HasBlockingStatusAsync(QuestStepContext context, CancellationToken ct)
    {
        foreach (var status in MoveRules.SprintBlockingStatuses)
        {
            if (await context.Game.HasStatusAsync(status, ct).ConfigureAwait(false))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The aetheryte to use when none is named: nearest to the step in its territory, then in the territory of the
    /// aethernet start.
    /// </summary>
    public static async Task<uint?> ChooseAsync(QuestStepContext context, CancellationToken ct)
    {
        var step = context.Step;
        if (await NearestAsync(context, step.Territory, step.Position ?? Vector3.Zero, ct).ConfigureAwait(false) is { } direct)
            return direct;
        return step.AethernetShortcut is { } shortcut && context.Names.AethernetTerritory(shortcut.From) is { } start
            ? await NearestAsync(context, start, step.Position ?? Vector3.Zero, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>Nearest attuned aetheryte of a territory, shards left out.</summary>
    public static async Task<uint?> NearestAsync(QuestStepContext context, uint territory, Vector3 position, CancellationToken ct)
    {
        foreach (var entry in (await PositionsAsync(context, territory, ct).ConfigureAwait(false))
                     .OrderBy(entry => Vector3.Distance(entry.Value, position)))
        {
            if (await context.Game.AetheryteAsync(entry.Key, ct).ConfigureAwait(false) is { IsShard: true })
                continue;
            if (await context.Game.IsAetheryteAttunedAsync(entry.Key, ct).ConfigureAwait(false))
                return entry.Key;
        }

        var main = await context.Game.MainAetheryteAsync(territory, ct).ConfigureAwait(false);
        return main != 0 && await context.Game.IsAetheryteAttunedAsync(main, ct).ConfigureAwait(false) ? main : null;
    }

    /// <summary>Teleports and waits until the player stands in one of the territories.</summary>
    public static async Task<QuestStepResult> RunAsync(
        QuestStepContext context, uint aetheryte, IReadOnlyCollection<uint> territories, CancellationToken ct)
    {
        context.Report("传送");
        var refusals = 0;
        for (var attempt = 0; attempt < Attempts;)
        {
            if (!await QuestStepWaits.IdleAsync(context, ReadyLimit, ct).ConfigureAwait(false))
                return QuestStepResult.Retry("角色一直忙碌，传送不了");
            // Enemies that were only run past give up after a while.
            if (!await QuestStepWaits.FreeOfAsync(context, QuestPlayerState.InCombat, CombatLimit, ct).ConfigureAwait(false))
                return QuestStepResult.Retry("在战斗中，传送不了");
            var startTerritory = await context.Game.TerritoryAsync(ct).ConfigureAwait(false);
            var start = await context.Game.PositionAsync(ct).ConfigureAwait(false);
            if (!await context.Game.TeleportAsync(aetheryte, ct).ConfigureAwait(false))
            {
                // Usually the cooldown of the last teleport.
                if (++refusals >= Refusals)
                    return QuestStepResult.Failed($"游戏不让传送{QuestStepWaits.Refusal(context)}");
                await context.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                continue;
            }

            attempt++;
            switch (await WaitArrivalAsync(context, territories, startTerritory, start, ct).ConfigureAwait(false))
            {
                case Arrival.Arrived:
                    await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
                    return QuestStepResult.Done;
                case Arrival.Fighting:
                    return QuestStepResult.Retry("传送被战斗打断");
            }
        }

        return QuestStepResult.Failed($"传送了 {Attempts} 次都没有到{QuestStepWaits.Refusal(context)}");
    }

    /// <summary>Walks clear of the Solution Nine aetheryte, where the path search gets stuck.</summary>
    public static async Task<QuestStepResult> LeaveSolutionNineAsync(QuestStepContext context, uint territory, CancellationToken ct)
    {
        if (!await QuestStepWaits.TerritoryAsync(context, [territory], TimeSpan.FromSeconds(30), ct).ConfigureAwait(false)
            || await context.Game.PositionAsync(ct).ConfigureAwait(false) is not { } player
            || await PositionOfAsync(context, SolutionNine, territory, ct).ConfigureAwait(false) is not { } aetheryte
            || Vector3.Distance(player, aetheryte) >= 20f)
            return QuestStepResult.Done;
        var exit = Nearest(player, [new(0, 8.8f, 15.5f), new(0, 8.8f, -15.5f), new(15.5f, 8.8f, 0), new(-15.5f, 8.8f, 0)]);
        return await context.Travel.DirectAsync([exit], false, 0.25f, ct).ConfigureAwait(false) is { } why
            ? QuestStepResult.Retry($"离开以太之光时卡住：{why}")
            : QuestStepResult.Done;
    }

    public static Vector3 Nearest(Vector3 player, IReadOnlyList<Vector3> points) =>
        points.OrderBy(point => Vector3.Distance(player, point)).First();

    private enum Arrival
    {
        Arrived,
        Fighting,
        NotYet,
    }

    private static async Task<Arrival> WaitArrivalAsync(
        QuestStepContext context, IReadOnlyCollection<uint> territories, uint startTerritory, Vector3? start, CancellationToken ct)
    {
        var loaded = false;
        var still = TimeSpan.Zero;
        for (var waited = TimeSpan.Zero; waited < ArrivalLimit; waited += QuestStepWaits.Poll)
        {
            ct.ThrowIfCancellationRequested();
            var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
            loaded |= state.HasFlag(QuestPlayerState.Loading);
            if ((state & QuestStepWaits.Busy) == 0)
            {
                var current = await context.Game.TerritoryAsync(ct).ConfigureAwait(false);
                var here = await context.Game.PositionAsync(ct).ConfigureAwait(false);
                var moved = loaded || current != startTerritory
                    || (start is { } from && here is { } to && Vector3.Distance(from, to) > Moved);
                if (moved && territories.Contains(current))
                    return Arrival.Arrived;
                if (state.HasFlag(QuestPlayerState.InCombat))
                    return Arrival.Fighting;
                still += QuestStepWaits.Poll;
                if (still >= NotStarted)
                    return Arrival.NotYet;
            }
            else
            {
                still = TimeSpan.Zero;
            }

            await context.Delay(QuestStepWaits.Poll, ct).ConfigureAwait(false);
        }

        return Arrival.NotYet;
    }

    private static async Task<bool> IsCloserOnFootAsync(
        QuestStepContext context, uint aetheryte, uint territory, uint current, float cost, CancellationToken ct)
    {
        var step = context.Step;
        // Done again after the way on from the aetheryte's territory: a teleport would lead back.
        if (current == step.Territory && territory != current && step.AethernetShortcut is null)
            return true;
        var destination = step.AethernetShortcut is { } shortcut ? context.Names.AethernetShard(shortcut.To) : null;
        var destinationTerritory = step.AethernetShortcut is { } to ? context.Names.AethernetTerritory(to.To) : null;
        if (current != territory && current != destinationTerritory)
            return false;
        var fromPlayer = current == territory && await PositionOfAsync(context, aetheryte, territory, ct).ConfigureAwait(false) is { } place
            ? await QuestStepWaits.DistanceAsync(context, place, ct).ConfigureAwait(false)
            : float.PositiveInfinity;
        // Straight lines between territories mean nothing: near the aetheryte there is nothing to gain.
        if (step.Position is not { } position || current != step.Territory)
        {
            if (fromPlayer < NearAetheryte)
                return true;
            if (step.Position is not null || current != step.Territory)
                return false;
            return step.Type == QuestStepType.AttuneAetheryte
                || !await context.Game.IsAetheryteAttunedAsync(aetheryte, ct).ConfigureAwait(false);
        }

        var distance = await QuestStepWaits.DistanceAsync(context, position, ct).ConfigureAwait(false);
        if (distance < QuestMoveRules.StopDistance(step))
            return true;
        Vector3? alternative;
        if (step.AethernetShortcut is not null)
        {
            alternative = destination is { } shard && destinationTerritory == current
                ? await PositionOfAsync(context, shard, current, ct).ConfigureAwait(false)
                : null;
        }
        else
        {
            alternative = territory == current ? await PositionOfAsync(context, aetheryte, territory, ct).ConfigureAwait(false) : null;
        }

        return alternative is not { } arrival || distance < Vector3.Distance(position, arrival) + cost;
    }

    private static async Task<IReadOnlyDictionary<uint, Vector3>> PositionsAsync(QuestStepContext context, uint territory, CancellationToken ct) =>
        await context.Game.AetherytePositionsAsync(territory, ct).ConfigureAwait(false) ?? new Dictionary<uint, Vector3>();
}
