using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Shared;

/// <summary>
/// Uses reward items that still unlock something. The same item in the same number is tried once per session, as a
/// coffer never counts as unlocked. A failure here never stops the quest.
/// </summary>
public sealed class QuestRewardHandler : IQuestStepHandler
{
    private static readonly TimeSpan UseTime = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private readonly HashSet<(uint Item, int Count)> _tried = [];

    public int Order => QuestStepOrder.RedeemRewards;

    public bool Handles(QuestStepContext context) =>
        context.Step.Type == QuestStepType.AcceptQuest && context.Options.UseRewardItems;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (!context.Options.UseRewardItems)
            return QuestStepResult.Done;
        foreach (var item in await context.Game.RewardItemsAsync(context.Quest, ct).ConfigureAwait(false) ?? [])
        {
            if (item.Count <= 0 || _tried.Contains((item.ItemId, item.Count)))
                continue;
            if (item.NeedsFreeSlot && await context.Game.FreeBagSlotsAsync(ct).ConfigureAwait(false) == 0)
                continue;
            _tried.Add((item.ItemId, item.Count));
            await UseAsync(context, item, ct).ConfigureAwait(false);
        }

        return QuestStepResult.Done;
    }

    private static async Task UseAsync(QuestStepContext context, QuestRewardItem item, CancellationToken ct)
    {
        await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false);
        var pause = item.CastTime > UseTime ? item.CastTime : UseTime;
        for (var waited = TimeSpan.Zero; waited < Limit; waited += pause)
        {
            var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
            const QuestPlayerState blocked = QuestStepWaits.Busy | QuestPlayerState.InCombat | QuestPlayerState.Mounted | QuestPlayerState.Dead;
            if ((state & blocked) == 0)
                await context.Game.UseItemAsync(item.ItemId, null, null, ct).ConfigureAwait(false);
            await context.Delay(pause, ct).ConfigureAwait(false);
            if ((await context.Game.ItemStockAsync(item.ItemId, ct).ConfigureAwait(false)).Total < item.Count)
                return;
        }
    }
}
