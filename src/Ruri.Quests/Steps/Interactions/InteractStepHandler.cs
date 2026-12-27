using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Shared;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>Talks to npcs and uses objects: plain interactions, accepting, handing in, entering solo duties and registering taxi stands.</summary>
internal sealed class InteractStepHandler(QuestInteraction interaction, Func<QuestInteractionSettings> settings, SoloDutyState? soloDuty = null) : IQuestStepHandler
{
    /// <summary>This npc never shows a quest marker.</summary>
    private const uint MarkerlessNpc = 1052475;

    private const int TaxiLevel = 10;

    public int Order => QuestInteractionOrder.Interact;

    public bool Handles(QuestStepContext context)
    {
        var step = context.Step;
        return step.Type switch
        {
            QuestStepType.Interact or QuestStepType.UnlockTaxiStand => true,
            QuestStepType.AcceptQuest or QuestStepType.CompleteQuest or QuestStepType.SinglePlayerDuty =>
                step.Target is not null && step.Emote is null && step.ChatMessage is null && step.ItemId is null,
            _ => false,
        };
    }

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        var step = context.Step;
        if (step.Target is not { } target)
            return QuestStepResult.Failed("数据没有写要和谁交互");
        Func<CancellationToken, Task<bool>>? completed = null;
        switch (step.Type)
        {
            case QuestStepType.UnlockTaxiStand:
                if (step.TaxiStandId is not { } taxi)
                    return QuestStepResult.Failed("数据没有写是哪个陆行鸟车站");
                if ((await context.Game.JobAsync(ct).ConfigureAwait(false)).Level < TaxiLevel)
                    return QuestStepResult.Skipped($"陆行鸟车站要 {TaxiLevel} 级");
                completed = token => interaction.Game.IsTaxiStandUnlockedAsync(taxi, token);
                break;
            case QuestStepType.AcceptQuest when context.Sequence > 0 && (await QuestStepWaits.WorldAsync(context, ct).ConfigureAwait(false)).IsNewGamePlus == true:
                // Other quests cannot be accepted there.
                return QuestStepResult.Done;
            case QuestStepType.SinglePlayerDuty when soloDuty is not null && await soloDuty.IsInsideAsync(context, ct).ConfigureAwait(false):
                return QuestStepResult.Done;
            case QuestStepType.SinglePlayerDuty when soloDuty is not null:
                if (!await soloDuty.LeavePartyAsync(context, ct).ConfigureAwait(false))
                    return QuestStepResult.Failed("没能离开小队，单人任务进不去");
                break;
        }

        if (step.PickUpItemId is { } pickUp)
            completed = async token => (await context.Game.ItemStockAsync(pickUp, token).ConfigureAwait(false)).Total > 0;
        else if (completed is null && step.CompletionFlags is { Count: QuestVariableCount.Value } flags && flags.Any(static flag => flag is not null))
            completed = token => QuestStepWaits.FlagsMatchAsync(context, token);
        if (await KeepClassAsync(context, ct).ConfigureAwait(false) is { } why)
            context.Report(why);

        return await interaction.RunAsync(
            context,
            new QuestInteractRequest(target)
            {
                SkipMarker = SkipsMarker(context),
                Completed = completed,
                StepIf = step.SkipConditions?.StepIf,
            },
            ct).ConfigureAwait(false);
    }

    internal static bool SkipsMarker(QuestStepContext context) =>
        context.Step.TargetTerritory is not null
        || context.Quest.Kind is QuestElementKind.CustomDelivery
        || context.Step.SkipConditions?.StepIf is { Never: true }
        || context.Step.Type is QuestStepType.PurchaseItem
        || context.Step.Target == MarkerlessNpc;

    /// <summary>A quest bound to a class goes on only with that class. Why it was not changed, or null.</summary>
    private async Task<string?> KeepClassAsync(QuestStepContext context, CancellationToken ct)
    {
        if (!settings().KeepAcceptedClass || context.Sequence == 0
            || context.Step.Type is not (QuestStepType.CompleteQuest or QuestStepType.Interact))
            return null;
        var accepted = (await context.Game.ProgressAsync(context.Quest, ct).ConfigureAwait(false)).AcceptedClassJob;
        return accepted == 0 || (await context.Game.JobAsync(ct).ConfigureAwait(false)).ClassJob == accepted
            ? null
            : await QuestJobs.EnsureAsync(context, accepted, ct).ConfigureAwait(false);
    }
}

/// <summary>Buys an item from an npc with ruri's own buyer.</summary>
internal sealed class PurchaseItemStepHandler : IQuestStepHandler
{
    public int Order => QuestInteractionOrder.Interact;

    public bool Handles(QuestStepContext context) => context.Step.Type is QuestStepType.PurchaseItem;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        var step = context.Step;
        if (step.Target is not { } npc || step.ItemId is not { } item)
            return QuestStepResult.Failed("数据没有写在哪里买什么");
        var wanted = Math.Max(step.ItemCount ?? 1, 1);
        var owned = (await context.Game.ItemStockAsync(item, ct).ConfigureAwait(false)).Total;
        if (owned >= wanted)
            return QuestStepResult.Done;
        if (!await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Retry("没能下坐骑");
        return await context.Work.BuyAsync(npc, item, wanted - owned, step.PurchaseMenu, ct).ConfigureAwait(false) is { } why
            ? QuestStepResult.Failed($"没买到要用的东西：{why}")
            : QuestStepResult.Done;
    }
}

/// <summary>Attunes to aether currents, aethernet shards and aetherytes, and registers free or favoured ones.</summary>
internal sealed class AttuneStepHandler(QuestInteraction interaction, QuestStepType type) : IQuestStepHandler
{
    public int Order => type switch
    {
        QuestStepType.AttuneAetherCurrent => QuestInteractionOrder.AetherCurrent,
        QuestStepType.AttuneAethernetShard => QuestInteractionOrder.AethernetShard,
        QuestStepType.AttuneAetheryte => QuestInteractionOrder.Aetheryte,
        _ => QuestInteractionOrder.FreeAetheryte,
    };

    public bool Handles(QuestStepContext context) => context.Step.Type == type;

    public Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct) => type switch
    {
        QuestStepType.AttuneAetherCurrent => AetherCurrentAsync(context, ct),
        QuestStepType.AttuneAethernetShard => AetheryteAsync(
            context, context.Step.AethernetShard is { } shard ? context.Names.AethernetShard(shard) : null, context.Step.AethernetShard, ct),
        QuestStepType.AttuneAetheryte => AetheryteAsync(
            context, context.Step.Aetheryte is { } aetheryte ? context.Names.Aetheryte(aetheryte) : null, context.Step.Aetheryte, ct),
        _ => RegisterAsync(context, ct),
    };

    private async Task<QuestStepResult> AetherCurrentAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step is not { Target: { } target, AetherCurrentId: { } current })
            return QuestStepResult.Failed("数据没有写是哪个风脉泉");
        return await interaction.RunAsync(
            context,
            new QuestInteractRequest(target) { SkipMarker = true, Completed = token => context.Game.IsAetherCurrentUnlockedAsync(current, token) },
            ct).ConfigureAwait(false);
    }

    private async Task<QuestStepResult> AetheryteAsync(QuestStepContext context, uint? row, string? name, CancellationToken ct)
    {
        if (row is not { } aetheryte)
            return QuestStepResult.Failed($"认不出以太之光 {name}");
        return await interaction.RunAsync(
            context,
            new QuestInteractRequest(aetheryte)
            {
                SkipMarker = true,
                AtLeastOnce = type is QuestStepType.AttuneAetheryte && context.Step.SkipConditions?.StepIf is { Never: true },
                Completed = token => context.Game.IsAetheryteAttunedAsync(aetheryte, token),
            },
            ct).ConfigureAwait(false);
    }

    private async Task<QuestStepResult> RegisterAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step.Aetheryte is not { } name || context.Names.Aetheryte(name) is not { } aetheryte)
            return QuestStepResult.Failed($"认不出以太之光 {context.Step.Aetheryte}");
        if (!await context.Game.IsAetheryteAttunedAsync(aetheryte, ct).ConfigureAwait(false))
            return QuestStepResult.Failed("这个以太之光还没有共鸣，不能登记");
        return await interaction.RunAsync(
            context,
            new QuestInteractRequest(aetheryte)
            {
                SkipMarker = true,
                Completed = async token => !await interaction.Game.CanRegisterAetheryteAsync(aetheryte, token).ConfigureAwait(false),
            },
            ct).ConfigureAwait(false);
    }
}
