using System;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Shared;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>Uses an item: on an object, on the ground at an object or a position, or on the player.</summary>
internal sealed class UseItemStepHandler(QuestInteraction interaction, SoloDutyState? soloDuty = null) : IQuestStepHandler
{
    /// <summary>Ticket to the aetheryte at Vesper Bay.</summary>
    internal const uint VesperBayTicket = 30362;
    private const uint VesperBayTerritory = 140;
    private const uint LimsaTerritory = 129;
    private const uint FerryNpc = 1003540;
    private const string LimsaAetheryte = "Limsa Lominsa";
    private const string LimsaPlaza = "[Limsa Lominsa] Aetheryte Plaza";
    private const string ArcanistsGuild = "[Limsa Lominsa] Arcanists' Guild";

    private static readonly Vector3 VesperBayEntrance = new(-408.92343f, 23.167036f, -351.16223f);
    private static readonly Vector3 FerryPosition = new(-360.9217f, 8f, 38.92566f);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RetryTime = TimeSpan.FromSeconds(5);

    /// <summary>The ticket has a longer cast.</summary>
    private static readonly TimeSpan TicketRetryTime = TimeSpan.FromSeconds(11);
    private static readonly TimeSpan TravelLimit = TimeSpan.FromSeconds(60);
    private const int MaxUses = 6;

    public int Order => QuestInteractionOrder.UseItem;

    public bool Handles(QuestStepContext context) => context.Step.Type switch
    {
        QuestStepType.UseItem => true,
        QuestStepType.SinglePlayerDuty or QuestStepType.CompleteQuest => context.Step.ItemId is not null,
        _ => false,
    };

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (soloDuty is not null && await soloDuty.IsInsideAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        return context.Step.ItemId == VesperBayTicket
            ? await VesperBayAsync(context, ct).ConfigureAwait(false)
            : await RunAsync(context, false, ct).ConfigureAwait(false);
    }

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, bool startsFight, CancellationToken ct)
    {
        var step = context.Step;
        if (step.ItemId is not { } item)
            return QuestStepResult.Failed("数据没有写用什么道具");
        if (step.GroundTarget && step.Target is null && step.Position is null)
            return QuestStepResult.Failed("数据没有写把道具用在哪里");
        if (!await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Retry("没能下坐骑");
        if (step.GroundTarget)
            await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        return await UseAsync(context, item, RetryTime, startsFight, ct).ConfigureAwait(false);
    }

    private async Task<QuestStepResult> UseAsync(QuestStepContext context, uint item, TimeSpan retryTime, bool startsFight, CancellationToken ct)
    {
        var step = context.Step;
        var owned = (await context.Game.ItemStockAsync(item, ct).ConfigureAwait(false)).Total;
        if (owned <= 0)
            return QuestStepResult.Failed($"背包里没有要用的道具（{item}）");
        var onTarget = item != VesperBayTicket && step.Target is not null;
        if (onTarget && await QuestInteraction.FindAsync(context, step.Target!.Value, ct).ConfigureAwait(false) is null)
            return QuestStepResult.Skipped($"附近没有目标（{step.Target}）");
        var hasFlags = !startsFight && step.CompletionFlags is { Count: QuestVariableCount.Value } flags && flags.Any(static flag => flag is not null);

        for (var uses = 0; uses < MaxUses; uses++)
        {
            ct.ThrowIfCancellationRequested();
            if (!await QuestStepWaits.IdleAsync(context, QuestStepWaits.IdleLimit, ct).ConfigureAwait(false))
                return QuestStepResult.Retry("一直忙碌，用不了道具");
            var before = await interaction.Game.ActionProgressAsync(ct).ConfigureAwait(false);
            QuestObject? target = null;
            if (onTarget)
            {
                target = await context.Game.FindObjectAsync(step.Target!.Value, ct).ConfigureAwait(false);
                // A used object that is gone has served its purpose.
                if (target is null && uses > 0)
                    return QuestStepResult.Done;
            }

            var ground = step.GroundTarget ? target?.Position ?? step.Position : null;
            var used = await context.Game.UseItemAsync(item, ground is null ? target : null, ground, ct).ConfigureAwait(false);
            var verdict = QuestActionVerdict.Nothing;
            var castSeen = false;
            var timer = new QuestTimer(context, retryTime);
            do
            {
                await context.Delay(Poll, ct).ConfigureAwait(false);
                if (hasFlags && await QuestStepWaits.FlagsMatchAsync(context, ct).ConfigureAwait(false))
                    return QuestStepResult.Done;
                var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
                if (state.HasFlag(QuestPlayerState.Dead))
                    return QuestStepResult.Retry("角色倒下了");
                if (startsFight && state.HasFlag(QuestPlayerState.InCombat))
                    return QuestStepResult.Done;
                if (await QuestStepWaits.HasMovedOnAsync(context, ct).ConfigureAwait(false))
                    return QuestStepResult.Done;
                var casting = state.HasFlag(QuestPlayerState.Casting);
                castSeen |= casting;
                verdict = QuestActionProgressRules.Judge(
                    before, await interaction.Game.ActionProgressAsync(ct).ConfigureAwait(false), castSeen, casting);
                if (verdict is QuestActionVerdict.Interrupted)
                    break;
                // Used: nothing more to see here when no flags tell of the effect. The ticket is judged by its stack.
                if (verdict is QuestActionVerdict.Completed && used && !hasFlags && item != VesperBayTicket && !startsFight)
                    break;
            }
            while (!timer.Expired());

            if (verdict is QuestActionVerdict.Interrupted
                || (!used && !startsFight && (await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.InCombat)))
            {
                if ((await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.InCombat))
                    return await interaction.InterruptedAsync(context, "用道具被打断", ct).ConfigureAwait(false);
                continue;
            }

            if (!used)
                continue;
            // The game accepts the ticket even where it cannot be used.
            if (item == VesperBayTicket && (await context.Game.ItemStockAsync(item, ct).ConfigureAwait(false)).Total >= owned)
                continue;
            return QuestStepResult.Done;
        }

        return QuestStepResult.Failed($"道具（{item}）用了 {MaxUses} 次都没成功");
    }

    private async Task<QuestStepResult> VesperBayAsync(QuestStepContext context, CancellationToken ct)
    {
        if ((await context.Game.ItemStockAsync(VesperBayTicket, ct).ConfigureAwait(false)).Total <= 0)
            return await FerryAsync(context, ct).ConfigureAwait(false);
        if (!await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Retry("没能下坐骑");
        var used = await UseAsync(context, VesperBayTicket, TicketRetryTime, false, ct).ConfigureAwait(false);
        if (used.Outcome is not QuestStepOutcome.Done)
            return used;
        if (!await QuestStepWaits.TerritoryAsync(context, [VesperBayTerritory], TravelLimit, ct).ConfigureAwait(false))
            return QuestStepResult.Retry("传送券用了，但没有到西萨纳兰");
        return await context.Travel.DirectAsync([VesperBayEntrance], false, 0.25f, ct).ConfigureAwait(false) is { } why
            ? QuestStepResult.Retry(why)
            : QuestStepResult.Done;
    }

    /// <summary>Without a ticket: the ferry of Limsa Lominsa, whose menu the dialogue choices of the step answer.</summary>
    private async Task<QuestStepResult> FerryAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Names.Aetheryte(LimsaAetheryte) is not { } limsa
            || context.Names.AethernetShard(LimsaPlaza) is not { } plaza
            || context.Names.AethernetShard(ArcanistsGuild) is not { } guild)
            return QuestStepResult.Failed("背包里没有去维斯珀湾的传送券，也认不出利姆萨的以太之光");
        if (await context.Game.TerritoryAsync(ct).ConfigureAwait(false) != LimsaTerritory)
        {
            if (!await context.Game.TeleportAsync(limsa, ct).ConfigureAwait(false)
                || !await QuestStepWaits.TerritoryAsync(context, [LimsaTerritory], TravelLimit, ct).ConfigureAwait(false))
                return QuestStepResult.Retry("没能传送到利姆萨·罗敏萨");
        }

        if (await QuestStepWaits.DistanceAsync(context, FerryPosition, ct).ConfigureAwait(false) > 40)
        {
            var plazas = await context.Game.AetherytePositionsAsync(LimsaTerritory, ct).ConfigureAwait(false);
            if (plazas.TryGetValue(plaza, out var position)
                && await context.Travel.MoveToAsync(LimsaStep(position), position, plaza, 10, false, ct).ConfigureAwait(false) is { } far)
                return QuestStepResult.Retry(far);
            // Without the shard the rest is walked.
            if (await context.Game.IsAetheryteAttunedAsync(guild, ct).ConfigureAwait(false))
            {
                await context.Game.AethernetAsync(plaza, guild, ct).ConfigureAwait(false);
                await QuestStepWaits.IdleAsync(context, TravelLimit, ct).ConfigureAwait(false);
            }
        }

        await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        if (await context.Travel.MoveToAsync(LimsaStep(FerryPosition), FerryPosition, FerryNpc, 3, false, ct).ConfigureAwait(false) is { } why)
            return QuestStepResult.Retry(why);
        return await interaction.RunAsync(context, new QuestInteractRequest(FerryNpc) { SkipMarker = true }, ct).ConfigureAwait(false);
    }

    private static QuestStep LimsaStep(Vector3 position) =>
        new() { Type = QuestStepType.WalkTo, Territory = LimsaTerritory, Position = position, Mount = false, Sprint = false };
}
