using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Shared;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>An action named in the data.</summary>
/// <param name="General">Row of GeneralAction instead of Action.</param>
internal readonly record struct QuestAction(uint Id, bool General = false);

/// <summary>Actions with their own rules; rows pending validation on the CN client.</summary>
internal static class QuestActions
{
    public const uint Ninjutsu = 2260;
    public const uint Ten = 2259;
    public const uint Chi = 2261;
    public const uint FumaShuriken = 2265;
    public const uint Katon = 2266;
    public const uint Raiton = 2267;
    public const uint RabbitMedium = 2272;
    public const uint Diagnosis = 24284;
    public const uint EukrasiaStatus = 2606;

    /// <summary>Used from a mount.</summary>
    private static readonly HashSet<uint> MountActions =
    [
        1764, 1765, 4583, 4585, 4931, 5872, 6293, 6294, 10013, 11499, 18187, 20030, 20121, 29382, 29383, 29384, 29718, 31116, 37173, 39505, 44517, 44518,
    ];

    public static QuestAction? Resolve(string name, IQuestNameResolver names)
    {
        if (names.Action(name) is not { } row)
            return null;
        var (id, general) = QuestActionId.Decode(row);
        return new QuestAction(id, general);
    }

    public static bool NeedsMount(QuestAction action) => !action.General && MountActions.Contains(action.Id);

    public static bool IsNinjutsu(QuestAction action) => !action.General && action.Id is FumaShuriken or Katon or Raiton;

    /// <summary>The mudra to add, or null when the present state does not lead to the ninjutsu.</summary>
    /// <param name="adjusted">What "Ninjutsu" is at the moment.</param>
    public static uint? NextMudra(uint wanted, uint adjusted) => (wanted, adjusted) switch
    {
        (FumaShuriken, Ninjutsu) => Ten,
        (Raiton, Ninjutsu) => Ten,
        (Raiton, FumaShuriken) => Chi,
        (Katon, Ninjutsu) => Chi,
        (Katon, FumaShuriken) => Ten,
        _ => null,
    };
}

/// <summary>Uses the step's action, on its object or without a target.</summary>
internal sealed class ActionStepHandler(QuestInteraction interaction) : IQuestStepHandler
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan UsePause = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    /// <summary>Time for the quest to count the action before it is used again.</summary>
    private static readonly TimeSpan CountTime = TimeSpan.FromSeconds(8);
    private const int MaxUses = 8;

    public int Order => QuestInteractionOrder.Action;

    public bool Handles(QuestStepContext context) => context.Step.Type is QuestStepType.Action;

    public Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct) => RunAsync(context, false, ct);

    /// <param name="startsFight">A started fight counts as done, and the quest's flags are left to the fight.</param>
    public async Task<QuestStepResult> RunAsync(QuestStepContext context, bool startsFight, CancellationToken ct)
    {
        var step = context.Step;
        if (step.Action is not { } name || QuestActions.Resolve(name, context.Names) is not { } action)
            return QuestStepResult.Failed($"认不出技能 {step.Action}");
        if (!QuestActions.NeedsMount(action) && !await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Retry("没能下坐骑");
        if (step.Target is { } wanted && await QuestInteraction.FindAsync(context, wanted, ct).ConfigureAwait(false) is null)
            return QuestStepResult.Skipped($"附近没有目标（{wanted}）");
        if (QuestActions.IsNinjutsu(action) && step.Target is { } ninjutsuTarget)
            return await NinjutsuAsync(context, action, ninjutsuTarget, startsFight, ct).ConfigureAwait(false);

        var hasFlags = !startsFight && step.CompletionFlags is { Count: QuestVariableCount.Value } flags && flags.Any(static flag => flag is not null);
        var timer = new QuestTimer(context, Limit);
        for (var uses = 0; ;)
        {
            ct.ThrowIfCancellationRequested();
            if (hasFlags && await QuestStepWaits.FlagsMatchAsync(context, ct).ConfigureAwait(false))
                return QuestStepResult.Done;
            var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
            if (state.HasFlag(QuestPlayerState.Dead))
                return QuestStepResult.Retry("角色倒下了");
            var busy = (state & QuestStepWaits.Busy) != 0;
            if (timer.Expired(busy))
                return QuestStepResult.Failed($"技能「{name}」一直用不出来");
            if (startsFight && state.HasFlag(QuestPlayerState.InCombat))
                return QuestStepResult.Done;
            QuestObject? target = null;
            var ready = !busy;
            if (ready && step.Target is { } id)
            {
                target = await context.Game.FindObjectAsync(id, ct).ConfigureAwait(false);
                ready = target is { Targetable: true };
            }

            if (!ready)
            {
                await context.Delay(Poll, ct).ConfigureAwait(false);
                continue;
            }

            // Under Eukrasia it would be another action.
            if (action is { General: false, Id: QuestActions.Diagnosis }
                && await context.Game.HasStatusAsync(QuestActions.EukrasiaStatus, ct).ConfigureAwait(false))
            {
                await context.Game.RemoveStatusAsync(QuestActions.EukrasiaStatus, ct).ConfigureAwait(false);
                await context.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }

            var ground = step.GroundTarget ? target?.Position ?? step.Position : null;
            var used = await context.Game.UseActionAsync(action.Id, action.General, ground is null ? target : null, ground, ct).ConfigureAwait(false);
            await context.Delay(UsePause, ct).ConfigureAwait(false);
            if (!used)
            {
                if (!startsFight && await IsAttackedAsync(context, ct).ConfigureAwait(false))
                    return await interaction.InterruptedAsync(context, "用技能时被攻击", ct).ConfigureAwait(false);
                continue;
            }

            if (!hasFlags)
                return QuestStepResult.Done;
            if (await QuestStepWaits.UntilAsync(context, token => QuestStepWaits.FlagsMatchAsync(context, token), CountTime, ct).ConfigureAwait(false))
                return QuestStepResult.Done;
            if (++uses >= MaxUses)
                return QuestStepResult.Failed($"技能「{name}」用了 {MaxUses} 次，任务没有反应");
        }
    }

    private async Task<QuestStepResult> NinjutsuAsync(QuestStepContext context, QuestAction action, uint targetId, bool startsFight, CancellationToken ct)
    {
        var timer = new QuestTimer(context, Limit);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
            if (startsFight && state.HasFlag(QuestPlayerState.InCombat))
                return QuestStepResult.Done;
            if (timer.Expired((state & QuestStepWaits.Busy) != 0))
                return QuestStepResult.Failed("忍术结印一直没有成功");
            var adjusted = await interaction.Game.AdjustedActionAsync(QuestActions.Ninjutsu, ct).ConfigureAwait(false);
            var pause = Poll;
            if (adjusted == QuestActions.RabbitMedium)
                pause = TimeSpan.FromSeconds(1);
            else if (await context.Game.FindObjectAsync(targetId, ct).ConfigureAwait(false) is { Targetable: true } target)
            {
                if (adjusted == action.Id)
                {
                    if (await context.Game.UseActionAsync(action.Id, false, target, null, ct).ConfigureAwait(false))
                    {
                        await context.Delay(UsePause, ct).ConfigureAwait(false);
                        return QuestStepResult.Done;
                    }
                }
                else if (QuestActions.NextMudra(action.Id, adjusted) is { } mudra)
                {
                    await context.Game.UseActionAsync(mudra, false, null, null, ct).ConfigureAwait(false);
                }
            }

            await context.Delay(pause, ct).ConfigureAwait(false);
        }
    }

    private static async Task<bool> IsAttackedAsync(QuestStepContext context, CancellationToken ct) =>
        (await context.Game.StateAsync(ct).ConfigureAwait(false) & (QuestPlayerState.InCombat | QuestPlayerState.InDuty)) == QuestPlayerState.InCombat
        // Attacking the target of an action is part of the step.
        && context.Step.Target is null;
}

/// <summary>Takes off a status.</summary>
internal sealed class StatusOffStepHandler : IQuestStepHandler
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    public int Order => QuestInteractionOrder.StatusOff;

    public bool Handles(QuestStepContext context) => context.Step.Type is QuestStepType.StatusOff;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step.Status is not { } name || context.Names.Status(name) is not { } status)
            return QuestStepResult.Failed($"认不出状态 {context.Step.Status}");
        var timer = new QuestTimer(context, Limit);
        while (await context.Game.HasStatusAsync(status, ct).ConfigureAwait(false))
        {
            if (timer.Expired())
                return QuestStepResult.Failed($"状态「{name}」一直解除不了");
            await context.Game.RemoveStatusAsync(status, ct).ConfigureAwait(false);
            await context.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }

        return QuestStepResult.Done;
    }
}

/// <summary>What an emote or a line of chat brought about.</summary>
internal static class QuestReaction
{
    /// <summary>The game gives no answer, so at most the time of the animation is waited.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    /// <summary>Before this nothing tells of the emote itself.</summary>
    private static readonly TimeSpan Start = TimeSpan.FromSeconds(1);

    /// <summary>Waits until the quest, a talk or (if asked) a fight shows that it was noticed.</summary>
    public static async Task WaitAsync(QuestStepContext context, QuestProgress before, bool startsFight, CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; waited < Limit; waited += QuestStepWaits.Poll)
        {
            var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
            if (startsFight && state.HasFlag(QuestPlayerState.InCombat))
                return;
            var now = await context.Game.ProgressAsync(context.Quest, ct).ConfigureAwait(false);
            if (now.Accepted != before.Accepted || now.Sequence != before.Sequence || !now.Variables.SequenceEqual(before.Variables))
                return;
            if (waited >= Start && !startsFight
                && ((state & (QuestPlayerState.Occupied | QuestPlayerState.Cutscene | QuestPlayerState.Loading)) != 0
                    || await context.Windows.IsBusyAsync(ct).ConfigureAwait(false)))
                return;
            await context.Delay(QuestStepWaits.Poll, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Emotes at an object or alone.</summary>
internal sealed class EmoteStepHandler(QuestInteraction interaction, SoloDutyState? soloDuty = null) : IQuestStepHandler
{
    public int Order => QuestInteractionOrder.Emote;

    public bool Handles(QuestStepContext context) => context.Step.Type switch
    {
        QuestStepType.Emote => true,
        QuestStepType.AcceptQuest or QuestStepType.CompleteQuest or QuestStepType.SinglePlayerDuty => context.Step.Emote is not null,
        _ => false,
    };

    public Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct) => RunAsync(context, false, ct);

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, bool startsFight, CancellationToken ct)
    {
        var step = context.Step;
        if (soloDuty is not null && await soloDuty.IsInsideAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        if (step.Emote is not { } name || context.Names.Emote(name) is not { } emote)
            return QuestStepResult.Failed($"认不出情感动作 {step.Emote}");
        if (!await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Retry("没能下坐骑");
        await QuestStepWaits.IdleAsync(context, QuestStepWaits.IdleLimit, ct).ConfigureAwait(false);
        QuestObject? target = null;
        if (step.Target is { } id && (target = await QuestInteraction.FindAsync(context, id, ct).ConfigureAwait(false)) is null)
            return QuestStepResult.Retry($"附近没有目标（{id}）");
        var before = await context.Game.ProgressAsync(context.Quest, ct).ConfigureAwait(false);
        if (!await context.Game.EmoteAsync(emote, target, ct).ConfigureAwait(false))
        {
            return (await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.InCombat) && !startsFight
                ? await interaction.InterruptedAsync(context, "做动作时被攻击", ct).ConfigureAwait(false)
                : QuestStepResult.Retry($"情感动作「{name}」没做出来");
        }

        await QuestReaction.WaitAsync(context, before, startsFight, ct).ConfigureAwait(false);
        return QuestStepResult.Done;
    }
}

/// <summary>Says a text of the quest in chat.</summary>
internal sealed class SayStepHandler(QuestInteraction interaction, Dialogue.IQuestTextSource texts) : IQuestStepHandler
{
    public int Order => QuestInteractionOrder.Say;

    public bool Handles(QuestStepContext context) => context.Step.Type switch
    {
        QuestStepType.Say => true,
        QuestStepType.AcceptQuest or QuestStepType.CompleteQuest => context.Step.ChatMessage is not null,
        _ => false,
    };

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step.ChatMessage is not { } message)
            return QuestStepResult.Failed("数据没有写要说的话");
        var text = texts.QuestSheet(context.Quest) is { } sheet ? texts.Key(sheet, message.Key)?.ToString().Trim() : null;
        if (string.IsNullOrEmpty(text))
            return QuestStepResult.Failed($"游戏里找不到要说的话（{message.Key}）");
        if (!await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Retry("没能下坐骑");
        await QuestStepWaits.IdleAsync(context, QuestStepWaits.IdleLimit, ct).ConfigureAwait(false);
        // The quest only hears what is said at its npc.
        if (context.Step.Target is { } id && await context.Game.FindObjectAsync(id, ct).ConfigureAwait(false) is { } target)
            await context.Game.SetTargetAsync(target, ct).ConfigureAwait(false);
        var before = await context.Game.ProgressAsync(context.Quest, ct).ConfigureAwait(false);
        if (!await context.Game.SayAsync(text, ct).ConfigureAwait(false))
        {
            return (await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.InCombat)
                ? await interaction.InterruptedAsync(context, "说话时被攻击", ct).ConfigureAwait(false)
                : QuestStepResult.Retry("话没说出去");
        }

        await QuestReaction.WaitAsync(context, before, false, ct).ConfigureAwait(false);
        return QuestStepResult.Done;
    }
}
