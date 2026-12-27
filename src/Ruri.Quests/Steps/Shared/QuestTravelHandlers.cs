using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Travel;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Shared;

/// <summary>
/// The teleport named by a step, or the way into the places that have none of their own: the Waking Sands, the Rising
/// Stones and the upper city levels.
/// </summary>
public sealed class QuestAetheryteShortcutHandler : IQuestStepHandler
{
    private const uint WakingSands = 212;
    private const uint WesternThanalan = 140;
    private const uint MorDhonaTerritory = 156;

    /// <summary>Upper city levels: lower level and the shard up there.</summary>
    private static readonly Dictionary<uint, (uint Lower, uint Shard)> UpperLevels = new()
    {
        [128] = (129, 41),
        [131] = (130, 50),
        [133] = (132, 30),
        [419] = (418, 87),
    };

    public int Order => QuestStepOrder.AetheryteShortcut;

    /// <summary>Territory 1 marks steps that are done wherever the player is; a gather step travels by its point's steps.</summary>
    public bool Handles(QuestStepContext context) =>
        context.Step.AetheryteShortcut is not null
        || (context.Step.Type is not (QuestStepType.EquipRecommended or QuestStepType.Gather) && context.Step.Territory != 1);

    public Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step.AetheryteShortcut is { } name)
            return NamedAsync(context, name, ct);
        return context.Step.Territory switch
        {
            WakingSands => WakingSandsAsync(context, ct),
            QuestTeleport.RisingStones => RisingStonesAsync(context, ct),
            var territory when UpperLevels.TryGetValue(territory, out var level) => UpperLevelAsync(context, level.Lower, level.Shard, ct),
            _ => Task.FromResult(QuestStepResult.Done),
        };
    }

    private static async Task<QuestStepResult> NamedAsync(QuestStepContext context, string name, CancellationToken ct)
    {
        // Without a known or attuned aetheryte the move part walks, or takes another aetheryte.
        if (context.Names.Aetheryte(name) is not { } aetheryte)
        {
            context.Report($"认不出以太之光 {name}，改用其它方式前往");
            return QuestStepResult.Done;
        }

        if (!await context.Game.IsAetheryteAttunedAsync(aetheryte, ct).ConfigureAwait(false))
        {
            context.Report("这一步的以太之光还没有交感，改用其它方式前往");
            return QuestStepResult.Done;
        }

        var territory = await QuestTeleport.TerritoryOfAsync(context, aetheryte, ct).ConfigureAwait(false) ?? context.Step.Territory;
        if (await QuestTeleport.WhySkipAsync(context, aetheryte, territory, false, ct).ConfigureAwait(false) is not null)
            return QuestStepResult.Done;
        // In the city already, the aethernet can be faster than the teleport; the move part takes it.
        if (context.Step is { AethernetShortcut: null, Position: { } goal } step && territory == step.Territory
            && await context.Game.TerritoryAsync(ct).ConfigureAwait(false) == territory
            && !QuestSkipEvaluator.AetheryteShortcut(step, await QuestStepWaits.WorldAsync(context, ct).ConfigureAwait(false), context.Names).Never
            && await QuestCityWays.PlanAsync(
                context, territory, goal, true, CityTravelPlanner.QuestGain, true, ct).ConfigureAwait(false) is { Teleport: null, To: not null })
            return QuestStepResult.Done;
        var result = await QuestTeleport.RunAsync(context, aetheryte, [territory], ct).ConfigureAwait(false);
        if (result.Outcome != QuestStepOutcome.Done || aetheryte != QuestTeleport.SolutionNine)
            return result;
        var startsHere = context.Step.AethernetShortcut is { } shortcut
            && context.Names.AethernetShard(shortcut.From) == QuestTeleport.SolutionNine;
        return startsHere ? result : await QuestTeleport.LeaveSolutionNineAsync(context, territory, ct).ConfigureAwait(false);
    }

    private static async Task<QuestStepResult> WakingSandsAsync(QuestStepContext context, CancellationToken ct)
    {
        if (await context.Game.TerritoryAsync(ct).ConfigureAwait(false) != WakingSands)
        {
            var entered = await EnterAsync(
                context, QuestTeleport.Horizon, WesternThanalan,
                [(new(-492.96f, 21f, -380.82f), true), (new(-480.92f, 18f, -386.86f), false)],
                2001711, WakingSands, "沙之家", ct).ConfigureAwait(false);
            if (entered.Outcome != QuestStepOutcome.Done)
                return entered;
        }

        return await SolarAsync(
            context, QuestExtraCondition.WakingSandsSolar, WakingSands,
            (new(23.24f, 2.09f, -0.02f), 2001715), (new(25.5f, 2.09f, -0.02f), 2001717), ct).ConfigureAwait(false);
    }

    private static async Task<QuestStepResult> RisingStonesAsync(QuestStepContext context, CancellationToken ct)
    {
        if (await context.Game.TerritoryAsync(ct).ConfigureAwait(false) != QuestTeleport.RisingStones)
        {
            var entered = await EnterAsync(
                context, QuestTeleport.MorDhona, MorDhonaTerritory,
                [(new(21.13f, 22.32f, -631.28f), false)],
                2002881, QuestTeleport.RisingStones, "石之家", ct).ConfigureAwait(false);
            if (entered.Outcome != QuestStepOutcome.Done)
                return entered;
        }

        return await SolarAsync(
            context, QuestExtraCondition.RisingStonesSolar, QuestTeleport.RisingStones,
            (new(-0.02f, -1.02f, -26.78f), 2002878), (new(-0.02f, -1.02f, -29.25f), 2002880), ct).ConfigureAwait(false);
    }

    private static async Task<QuestStepResult> EnterAsync(
        QuestStepContext context, uint aetheryte, uint outside, IReadOnlyList<(Vector3 Position, bool Fly)> way,
        uint door, uint inside, string name, CancellationToken ct)
    {
        if (await context.Game.TerritoryAsync(ct).ConfigureAwait(false) != outside)
        {
            if (!await context.Game.IsAetheryteAttunedAsync(aetheryte, ct).ConfigureAwait(false))
                return QuestStepResult.NeedsPlayer($"去{name}要用的以太之光还没有交感");
            var teleported = await QuestTeleport.RunAsync(context, aetheryte, [outside], ct).ConfigureAwait(false);
            if (teleported.Outcome != QuestStepOutcome.Done)
                return teleported;
        }

        foreach (var (position, fly) in way)
        {
            if (await WalkAsync(context, outside, position, fly, ct).ConfigureAwait(false) is { } why)
                return QuestStepResult.Retry($"走不到{name}门口：{why}");
        }

        return await UseDoorAsync(
                context, door, token => QuestStepWaits.TerritoryAsync(context, [inside], TimeSpan.FromSeconds(20), token), ct).ConfigureAwait(false)
            ? QuestStepResult.Done
            : QuestStepResult.Retry($"没能进入{name}{QuestStepWaits.Refusal(context)}");
    }

    private static async Task<QuestStepResult> SolarAsync(
        QuestStepContext context, QuestExtraCondition solar, uint territory,
        (Vector3 Position, uint Door) entrance, (Vector3 Position, uint Door) exit, CancellationToken ct)
    {
        if (context.Step.Position is not { } position)
            return QuestStepResult.Done;
        var wanted = IsSolar(solar, territory, position);
        if (await context.Game.PositionAsync(ct).ConfigureAwait(false) is not { } player || IsSolar(solar, territory, player) == wanted)
            return QuestStepResult.Done;
        var (place, door) = wanted ? entrance : exit;
        if (await WalkAsync(context, territory, place, false, ct).ConfigureAwait(false) is { } why)
            return QuestStepResult.Retry($"走不到内室门口：{why}");
        var passed = await UseDoorAsync(
            context,
            door,
            token => QuestStepWaits.UntilAsync(
                context,
                async inner => (await context.Game.StateAsync(inner).ConfigureAwait(false) & QuestStepWaits.Busy) == 0
                    && await context.Game.PositionAsync(inner).ConfigureAwait(false) is { } now
                    && IsSolar(solar, territory, now) == wanted,
                TimeSpan.FromSeconds(20),
                token),
            ct).ConfigureAwait(false);
        return passed ? QuestStepResult.Done : QuestStepResult.Retry($"没能通过内室的门{QuestStepWaits.Refusal(context)}");
    }

    private static bool IsSolar(QuestExtraCondition solar, uint territory, Vector3 position) =>
        QuestExtraConditions.Evaluate(solar, new QuestWorld { Territory = territory, Position = position }) == QuestConditionState.Met;

    private static async Task<string?> WalkAsync(QuestStepContext context, uint territory, Vector3 position, bool fly, CancellationToken ct)
    {
        var trip = new QuestStep { Type = QuestStepType.WalkTo, Territory = territory, Fly = fly, Sprint = true };
        var world = await QuestStepWaits.WorldAsync(context, ct).ConfigureAwait(false);
        var flies = QuestMoveRules.Fly(
            trip,
            position,
            await context.Game.PositionAsync(ct).ConfigureAwait(false),
            await context.Game.StateAsync(ct).ConfigureAwait(false),
            world,
            context.Options.NeverFly);
        return await context.Travel.MoveToAsync(trip, position, null, 0.25f, flies, ct).ConfigureAwait(false);
    }

    private static async Task<bool> UseDoorAsync(
        QuestStepContext context, uint door, Func<CancellationToken, Task<bool>> passed, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false);
            QuestObject? target = null;
            await QuestStepWaits.UntilAsync(
                context,
                async token => (target = await context.Game.FindObjectAsync(door, token).ConfigureAwait(false)) is not null,
                TimeSpan.FromSeconds(5),
                ct).ConfigureAwait(false);
            if (target is null)
                return false;
            if (await context.Game.InteractAsync(target, ct).ConfigureAwait(false) && await passed(ct).ConfigureAwait(false))
            {
                await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
                return true;
            }
        }

        return false;
    }

    private static async Task<QuestStepResult> UpperLevelAsync(QuestStepContext context, uint lower, uint shard, CancellationToken ct)
    {
        var step = context.Step;
        if (step.AethernetShortcut is not null || await context.Game.TerritoryAsync(ct).ConfigureAwait(false) == step.Territory)
            return QuestStepResult.Done;
        // From anywhere in the city, to the shard that suits the step.
        if (await QuestCityWays.RideIntoAsync(context, step.Territory, step.Position, ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        if (!await context.Game.IsAetheryteAttunedAsync(shard, ct).ConfigureAwait(false)
            || await QuestTeleport.NearestAsync(context, lower, Vector3.Zero, ct).ConfigureAwait(false) is not { } aetheryte)
            return QuestStepResult.Done;
        if (await context.Game.TerritoryAsync(ct).ConfigureAwait(false) != lower)
        {
            if (await QuestTeleport.WhySkipAsync(context, aetheryte, lower, false, ct).ConfigureAwait(false) is not null)
                return QuestStepResult.Done;
            var result = await QuestTeleport.RunAsync(context, aetheryte, [lower], ct).ConfigureAwait(false);
            if (result.Outcome != QuestStepOutcome.Done)
                return result;
        }

        return await QuestCityWays.EnterAsync(context, step.Territory, step.Position, ct).ConfigureAwait(false)
            ? QuestStepResult.Done
            : await QuestAethernet.RunAsync(context, aetheryte, lower, shard, step.Territory, ct).ConfigureAwait(false);
    }
}

public sealed class QuestAethernetHandler : IQuestStepHandler
{
    public int Order => QuestStepOrder.AethernetShortcut;

    public bool Handles(QuestStepContext context) => context.Step.AethernetShortcut is not null;

    public Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct) =>
        QuestAethernet.RunAsync(context, true, ct);
}

public sealed class QuestStartDelayHandler : IQuestStepHandler
{
    public int Order => QuestStepOrder.StartDelay;

    public bool Handles(QuestStepContext context) => context.Step.DelaySecondsAtStart > 0;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        await context.Delay(TimeSpan.FromSeconds(context.Step.DelaySecondsAtStart ?? 0), ct).ConfigureAwait(false);
        return QuestStepResult.Done;
    }
}

/// <summary>Brings the player into the step's territory and to its position.</summary>
public sealed class QuestMoveHandler : IQuestStepHandler
{
    private static readonly TimeSpan TerritoryLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ObjectLimit = TimeSpan.FromSeconds(5);

    /// <summary>A teleport to the aetheryte changes nothing from here.</summary>
    private const float AtAetheryte = 25f;

    public int Order => QuestStepOrder.Move;

    public bool Handles(QuestStepContext context) =>
        context.Step.Position is not null
        || (context.Step.Target is not null && context.Step.StopDistance is not null)
        || context.Step.Type is QuestStepType.AttuneAetheryte or QuestStepType.RegisterFreeOrFavoredAetheryte
            or QuestStepType.AttuneAethernetShard;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        var step = context.Step;
        if (step is { Type: QuestStepType.Jump, JumpDestination: { } jump }
            && await QuestStepWaits.DistanceAsync(context, jump.Position, ct).ConfigureAwait(false) < (jump.StopDistance ?? 1f))
            return QuestStepResult.Done;

        if (step.Position is null && step is { Target: { } near, StopDistance: { } limit })
            return await NearObjectAsync(context, near, limit, ct).ConfigureAwait(false);
        if (await DestinationAsync(context, ct).ConfigureAwait(false) is not { } destination)
            return QuestStepResult.Done;
        var reached = await EnterTerritoryAsync(context, ct).ConfigureAwait(false);
        if (reached.Outcome != QuestStepOutcome.Done)
            return reached;
        // The data leaves out shortcuts that are worth it.
        if (MayShorten(context))
            await QuestCityWays.ShortenAsync(context, destination, CityTravelPlanner.QuestGain, true, ct).ConfigureAwait(false);
        var moved = await MoveAsync(context, destination, ct).ConfigureAwait(false);
        return moved.Outcome == QuestStepOutcome.Done && step is { Type: QuestStepType.WalkTo, TargetTerritory: { } next } && next != step.Territory
            ? await CrossBorderAsync(context, destination, next, ct).ConfigureAwait(false)
            : moved;
    }

    /// <summary>Nothing about the step asks for the way itself.</summary>
    private static bool MayShorten(QuestStepContext context) =>
        context.Step is { AethernetShortcut: null, Mount: null, Type: not QuestStepType.Jump } step
        && step.Fly != true && step.DisableNavmesh != true && !QuestTeleport.IsMountAction(context, step);

    /// <summary>A walk over a zone line: the trip can end a step before the line, so it goes straight on.</summary>
    private static async Task<QuestStepResult> CrossBorderAsync(QuestStepContext context, Vector3 destination, uint next, CancellationToken ct)
    {
        if (await QuestStepWaits.TerritoryAsync(context, [next], TimeSpan.FromSeconds(4), ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        if (await context.Game.PositionAsync(ct).ConfigureAwait(false) is { } here)
        {
            var ahead = destination - here;
            ahead.Y = 0;
            if (ahead.Length() > 0.1f)
            {
                await context.Travel.DirectAsync(
                    [destination, destination + Vector3.Normalize(ahead) * 6f], false, 0.5f, ct).ConfigureAwait(false);
            }
        }

        return await QuestStepWaits.TerritoryAsync(context, [next], TerritoryLimit, ct).ConfigureAwait(false)
            ? QuestStepResult.Done
            : QuestStepResult.Retry("走到边界了，但没有换地图");
    }

    private static async Task<Vector3?> DestinationAsync(QuestStepContext context, CancellationToken ct)
    {
        var step = context.Step;
        if (step.Position is { } position)
            return position;
        var row = step.Type switch
        {
            QuestStepType.AttuneAetheryte or QuestStepType.RegisterFreeOrFavoredAetheryte when step.Aetheryte is { } name =>
                context.Names.Aetheryte(name),
            QuestStepType.AttuneAethernetShard when step.AethernetShard is { } name => context.Names.AethernetShard(name),
            _ => null,
        };
        return row is { } id ? await QuestTeleport.PositionOfAsync(context, id, step.Territory, ct).ConfigureAwait(false) : null;
    }

    /// <summary>The data gives no position: the object has to be there, and a step or two away at most.</summary>
    private static async Task<QuestStepResult> NearObjectAsync(QuestStepContext context, uint target, float limit, CancellationToken ct)
    {
        QuestObject? found = null;
        await QuestStepWaits.UntilAsync(
            context,
            async token => (found = await context.Game.FindObjectAsync(target, token).ConfigureAwait(false)) is not null,
            ObjectLimit,
            ct).ConfigureAwait(false);
        if (found is null)
            return QuestStepResult.Failed("附近没有这一步的目标，数据里也没有坐标");
        if (await QuestStepWaits.DistanceAsync(context, found.Position, ct).ConfigureAwait(false) <= limit)
            return QuestStepResult.Done;
        return await MoveAsync(context, found.Position, ct).ConfigureAwait(false);
    }

    /// <summary>Teleports when the step is in another territory.</summary>
    private static async Task<QuestStepResult> EnterTerritoryAsync(QuestStepContext context, CancellationToken ct)
    {
        var step = context.Step;
        if (await context.Game.TerritoryAsync(ct).ConfigureAwait(false) == step.Territory || step.Territory == 1)
            return QuestStepResult.Done;
        if (MayShorten(context) && await QuestCityWays.RideIntoAsync(context, step.Territory, step.Position, ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        uint[] accepted = step.AethernetShortcut is { } shortcut
            ? [step.Territory, context.Names.AethernetTerritory(shortcut.From) ?? 0, context.Names.AethernetTerritory(shortcut.To) ?? 0]
            : [step.Territory];
        var known = true;
        if (await QuestTeleport.ChooseAsync(context, ct).ConfigureAwait(false) is { } aetheryte)
        {
            var territory = await QuestTeleport.TerritoryOfAsync(context, aetheryte, ct).ConfigureAwait(false) ?? step.Territory;
            if (await QuestTeleport.WhySkipAsync(context, aetheryte, territory, true, ct).ConfigureAwait(false) is null)
            {
                var result = await QuestTeleport.RunAsync(context, aetheryte, [territory, .. accepted], ct).ConfigureAwait(false);
                if (result.Outcome != QuestStepOutcome.Done)
                    return result;
            }
        }
        else if (!MayShorten(context) || !await QuestCityWays.EnterAsync(context, step.Territory, step.Position, ct).ConfigureAwait(false))
        {
            known = false;
        }

        if (step.AethernetShortcut is not null && await context.Game.TerritoryAsync(ct).ConfigureAwait(false) != step.Territory)
        {
            var result = await QuestAethernet.RunAsync(context, false, ct).ConfigureAwait(false);
            if (result.Outcome != QuestStepOutcome.Done)
                return result;
        }

        if (await QuestStepWaits.TerritoryAsync(context, [step.Territory], TerritoryLimit, ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        return QuestStepResult.NeedsPlayer(known
            ? $"到不了这一步所在的地图（{step.Territory}）"
            : $"这一步所在的地图（{step.Territory}）没有已交感的以太之光，要你先走过去");
    }

    /// <summary>
    /// Teleports to the aetheryte of the zone nearest to the destination. Done when the player stands there; Skipped
    /// with the reason when a teleport is not possible or would cost the quest something.
    /// </summary>
    private static async Task<QuestStepResult> EscapeAsync(QuestStepContext context, Vector3 destination, CancellationToken ct)
    {
        var step = context.Step;
        if (!await context.Travel.IsUsableAsync(ct).ConfigureAwait(false))
            return QuestStepResult.Skipped("导航插件不能用");
        if ((await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.InDuty))
            return QuestStepResult.Skipped("副本里不能传送");
        if (step.Mount is true || QuestTeleport.IsMountAction(context, step))
            return QuestStepResult.Skipped("这一步要在坐骑上做，没有传送");
        if (await QuestTeleport.HasBlockingStatusAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Skipped("身上有不能传送的状态");
        if (await QuestTeleport.NearestAsync(context, step.Territory, destination, ct).ConfigureAwait(false) is not { } aetheryte)
            return QuestStepResult.Skipped("这张图没有可以传送的以太之光");
        if (!(await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.InFlight)
            && await QuestTeleport.PositionOfAsync(context, aetheryte, step.Territory, ct).ConfigureAwait(false) is { } place
            && await QuestStepWaits.DistanceAsync(context, place, ct).ConfigureAwait(false) < AtAetheryte)
            return QuestStepResult.Skipped("已经在以太之光旁边");
        context.Report("移动卡住，传送回以太之光重走");
        var result = await QuestTeleport.RunAsync(context, aetheryte, [step.Territory], ct).ConfigureAwait(false);
        return result.Outcome == QuestStepOutcome.Failed ? QuestStepResult.Skipped(result.Detail) : result;
    }

    /// <summary>One trip; null when there. Otherwise why not, and whether the step is done again for it.</summary>
    private static async Task<(string Why, QuestStepResult? Result)?> TripAsync(
        QuestStepContext context, Vector3 destination, bool fly, CancellationToken ct)
    {
        var step = context.Step;
        var why = await context.Travel.MoveToAsync(
            step, destination, step.Target, QuestMoveRules.StopDistance(step), fly, ct).ConfigureAwait(false);
        if (why is null)
            return null;
        if ((await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.InCombat))
            return (why, QuestStepResult.Retry($"移动被战斗打断：{why}"));
        return await context.Game.TerritoryAsync(ct).ConfigureAwait(false) != step.Territory
            ? (why, QuestStepResult.Retry($"移动中换了地图：{why}"))
            : (why, null);
    }

    private static async Task<QuestStepResult> MoveAsync(QuestStepContext context, Vector3 destination, CancellationToken ct)
    {
        var step = context.Step;
        if (!await QuestStepWaits.FreeOfAsync(
                context, QuestPlayerState.Loading | QuestPlayerState.Cutscene, QuestStepWaits.IdleLimit, ct).ConfigureAwait(false))
            return QuestStepResult.Retry("过场或读图一直没有结束");
        var world = await QuestStepWaits.WorldAsync(context, ct).ConfigureAwait(false);
        var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
        var player = await context.Game.PositionAsync(ct).ConfigureAwait(false);
        var fly = QuestMoveRules.Fly(step, destination, player, state, world, context.Options.NeverFly);
        // What is carried would be dropped by the mount.
        if (fly && step.Fly is null && await QuestTeleport.HasBlockingStatusAsync(context, ct).ConfigureAwait(false))
            fly = false;
        // A flight can end inside the terrain where nothing works any more (2026-11-24): back to the aetheryte and once
        // more the same way, and from there on foot at last. What the data leaves open is walked to when the flight fails.
        (bool Fly, bool Teleport)[] ways = fly
            ? step.Fly is null ? [(true, false), (false, false), (false, true)] : [(true, false), (true, true), (false, true)]
            : [(false, false), (false, true)];
        var first = string.Empty;
        var last = string.Empty;
        var hindrance = string.Empty;
        bool? flown = null;
        var arrived = false;
        foreach (var way in ways)
        {
            if (way.Teleport)
            {
                var escape = await EscapeAsync(context, destination, ct).ConfigureAwait(false);
                if (escape.Outcome == QuestStepOutcome.Skipped)
                {
                    hindrance = $"（{escape.Detail}）";
                    // From the same place only another kind of trip is worth a try.
                    if (way.Fly == flown)
                        continue;
                }
                else if (escape.Outcome != QuestStepOutcome.Done)
                {
                    return escape;
                }
            }
            else if (flown is not null && await QuestTeleport.HasBlockingStatusAsync(context, ct).ConfigureAwait(false))
            {
                // Nothing to ride while carrying something.
                continue;
            }

            flown = way.Fly;
            if (await TripAsync(context, destination, way.Fly, ct).ConfigureAwait(false) is not { } trip)
            {
                arrived = true;
                break;
            }

            if (trip.Result is { } redo)
                return redo;
            if (first.Length == 0)
                first = trip.Why;
            else
                last = $"；换个走法也不行：{trip.Why}";
        }

        if (!arrived)
            return QuestStepResult.Failed($"走不到目的地：{first}{last}{hindrance}") with { Final = true };

        if (step is { Fly: true, Land: true }
            && (await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.InFlight)
            && !await context.Travel.LandAsync(ct).ConfigureAwait(false))
            return QuestStepResult.Retry("没能降落");
        return QuestStepResult.Done;
    }
}
