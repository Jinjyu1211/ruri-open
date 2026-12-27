using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Combat;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Shared;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>Order of the interaction parts of a step.</summary>
public static class QuestInteractionOrder
{
    public const int EquipBeforeFight = 100;
    public const int Notification = 160;
    public const int NextQuest = 170;
    public const int AetherCurrent = 180;
    public const int AethernetShard = 190;
    public const int Aetheryte = 200;
    public const int FreeAetheryte = 210;
    public const int Combat = 220;
    public const int Duty = 230;
    public const int ArmSoloDuty = 235;
    public const int Emote = 240;
    public const int Action = 250;
    public const int StatusOff = 260;
    public const int Interact = 270;
    public const int Snipe = 275;
    public const int Jump = 280;
    public const int Dive = 290;
    public const int Say = 300;
    public const int UseItem = 310;
    public const int EquipItem = 320;
    public const int UnequipItem = 330;
    public const int EquipRecommended = 340;
    public const int SoloDuty = 380;
}

/// <summary>Counts time spent; busy time has its own, longer limit. Always runs out.</summary>
internal sealed class QuestTimer(QuestStepContext context, TimeSpan limit)
{
    private static readonly TimeSpan BusyLimit = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SmallestStep = TimeSpan.FromMilliseconds(20);
    private DateTimeOffset _last = context.Now();
    private TimeSpan _idle;
    private TimeSpan _busy;

    public bool Expired(bool busy = false)
    {
        var now = context.Now();
        var passed = now - _last;
        _last = now;
        // A clock that stands still must not make a wait endless.
        if (passed < SmallestStep)
            passed = SmallestStep;
        if (busy)
            _busy += passed;
        else
            _idle += passed;
        return _idle >= limit || _busy >= BusyLimit;
    }
}

/// <summary>One object to interact with.</summary>
internal sealed record QuestInteractRequest(uint Target)
{
    /// <summary>Interact without a quest marker over the head.</summary>
    public bool SkipMarker { get; init; }

    /// <summary>The only thing that counts as done; null = any reaction of the game does.</summary>
    public Func<CancellationToken, Task<bool>>? Completed { get; init; }

    /// <summary>Interact at least once, even when <see cref="Completed"/> already holds.</summary>
    public bool AtLeastOnce { get; init; }

    /// <summary>The interaction is meant to start a fight.</summary>
    public bool StartsFight { get; init; }

    public QuestSkipCondition? StepIf { get; init; }
}

/// <summary>Interacts with objects and finds out whether the game reacted.</summary>
internal sealed class QuestInteraction(IQuestInteractionGame game, IQuestFight fight)
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Reaction = TimeSpan.FromSeconds(3);

    /// <summary>Leaves time for a message that the action was interrupted.</summary>
    private static readonly TimeSpan LastCheck = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan AppearLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(40);

    /// <summary>Markers come within moments; a talk without one does no harm, and waiting on does not help.</summary>
    private static readonly TimeSpan MarkerLimit = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan TalkLimit = TimeSpan.FromMinutes(5);
    private const int MaxAttempts = 8;
    private const int MaxUnmarkedAttempts = 2;
    private const QuestPlayerState Reacting = QuestPlayerState.Occupied | QuestPlayerState.Cutscene | QuestPlayerState.Loading;

    public IQuestInteractionGame Game => game;

    public IQuestFight Fight => fight;

    /// <summary>The object, waited for a moment while the area still loads.</summary>
    public static async Task<QuestObject?> FindAsync(QuestStepContext context, uint target, CancellationToken ct)
    {
        QuestObject? found = null;
        await QuestStepWaits.UntilAsync(
            context,
            async token => (found = await context.Game.FindObjectAsync(target, token).ConfigureAwait(false)) is not null,
            AppearLimit,
            ct).ConfigureAwait(false);
        return found;
    }

    /// <summary>After being hit or cut off: ends the fight, then the step is done again.</summary>
    public async Task<QuestStepResult> InterruptedAsync(QuestStepContext context, string why, CancellationToken ct)
    {
        var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
        if (state.HasFlag(QuestPlayerState.InCombat) && (state & (QuestPlayerState.InFlight | QuestPlayerState.InDuty)) == 0)
        {
            await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false);
            var fought = await fight.FightOffAsync(context, ct).ConfigureAwait(false);
            if (fought.Outcome is QuestStepOutcome.NeedsPlayer or QuestStepOutcome.Failed)
                return fought;
        }

        await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        return QuestStepResult.Retry(why);
    }

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, QuestInteractRequest request, CancellationToken ct)
    {
        if (!request.AtLeastOnce && await IsCompletedAsync(request, ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        if (await FindAsync(context, request.Target, ct).ConfigureAwait(false) is not { } found)
            return QuestStepResult.Skipped($"附近没有目标（{request.Target}）");
        if (!found.Targetable && request.StepIf is { Never: false, NotTargetable: true })
            return QuestStepResult.Skipped("目标不可选中");

        var start = await context.Game.TerritoryAsync(ct).ConfigureAwait(false);
        var timer = new QuestTimer(context, Limit);
        QuestTimer? marker = null;
        QuestTimer? unanswered = null;
        var attempts = 0;
        var unmarked = 0;
        var refusal = "目标一直不能交互";
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (context.Windows.LastRefusal is not { Length: > 0 })
                unanswered = null;
            else if ((unanswered ??= new QuestTimer(context, QuestStepWaits.RefusalLimit)).Expired())
                return Unanswered(context);
            if (attempts > 0 || !request.AtLeastOnce)
            {
                if (await IsCompletedAsync(request, ct).ConfigureAwait(false))
                    return await SettleAsync(context, request, ct).ConfigureAwait(false);
            }

            if (attempts > 0 && await HasLeftAsync(context, start, ct).ConfigureAwait(false))
                return QuestStepResult.Done;
            var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
            if (state.HasFlag(QuestPlayerState.Dead))
                return QuestStepResult.Retry("角色倒下了");
            var busy = (state & QuestStepWaits.Busy) != 0;
            if (timer.Expired(busy))
                return QuestStepResult.Failed($"{refusal}{QuestStepWaits.Refusal(context)}");
            if (busy || await context.Windows.IsBusyAsync(ct).ConfigureAwait(false))
            {
                await context.Delay(Poll, ct).ConfigureAwait(false);
                continue;
            }

            if (await context.Game.FindObjectAsync(request.Target, ct).ConfigureAwait(false) is not { } target)
            {
                if (attempts > 0 && request.Completed is null)
                    return QuestStepResult.Done;
                refusal = "目标消失了";
                await context.Delay(Poll, ct).ConfigureAwait(false);
                continue;
            }

            // Some quests are talked through on their own mount, so it is left only when the game does not react.
            if (state.HasFlag(QuestPlayerState.Mounted) && (attempts > 0 || !target.Targetable) && context.Step.Mount is not true
                && !await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false))
                return QuestStepResult.Retry("没能下坐骑");
            if (!target.Targetable)
            {
                refusal = "目标一直不可选中";
                await context.Delay(Poll, ct).ConfigureAwait(false);
                continue;
            }

            if (!request.SkipMarker && target.Kind is QuestObjectKind.Npc && target.NamePlateIconId == 0)
            {
                // No marker any more because the quest has moved on already (2026-11-24, quest 70052).
                if (await QuestStepWaits.HasMovedOnAsync(context, ct).ConfigureAwait(false))
                    return QuestStepResult.Done;
                refusal = "NPC 头顶一直没有任务标记";
                if (!(marker ??= new QuestTimer(context, MarkerLimit)).Expired())
                {
                    await context.Delay(Poll, ct).ConfigureAwait(false);
                    continue;
                }

                if (unmarked++ >= MaxUnmarkedAttempts)
                    return QuestStepResult.Failed($"{refusal}，交互也没有结果{QuestStepWaits.Refusal(context)}");
            }

            if (attempts >= MaxAttempts)
                return QuestStepResult.Failed($"和目标交互了 {MaxAttempts} 次都没有结果{QuestStepWaits.Refusal(context)}");
            attempts++;
            refusal = "交互了几次都没有结果";
            var before = await game.ActionProgressAsync(ct).ConfigureAwait(false);
            var questBefore = await context.Game.ProgressAsync(context.Quest, ct).ConfigureAwait(false);
            if (!await context.Game.InteractAsync(target, ct).ConfigureAwait(false))
            {
                await context.Delay(TimeSpan.FromSeconds(0.5), ct).ConfigureAwait(false);
                if (attempts >= 3 && !request.StartsFight && await InCombatAsync(context, ct).ConfigureAwait(false))
                    return await InterruptedAsync(context, "交互时被攻击", ct).ConfigureAwait(false);
                continue;
            }

            switch (await ObserveAsync(context, request, before, questBefore, start, ct).ConfigureAwait(false))
            {
                case QuestActionVerdict.Completed when request.Completed is null:
                    return await SettleAsync(context, request, ct).ConfigureAwait(false);
                case QuestActionVerdict.Interrupted when await InCombatAsync(context, ct).ConfigureAwait(false):
                    return await InterruptedAsync(context, "交互被打断", ct).ConfigureAwait(false);
                default:
                    await context.Delay(TimeSpan.FromSeconds(0.5), ct).ConfigureAwait(false);
                    break;
            }
        }
    }

    /// <summary>Waits until the talk or event is over; its windows are answered meanwhile.</summary>
    private static async Task<QuestStepResult> SettleAsync(QuestStepContext context, QuestInteractRequest request, CancellationToken ct)
    {
        // The fight the interaction started goes on by itself.
        if (request.StartsFight)
            return QuestStepResult.Done;
        var over = await QuestStepWaits.IdleAsync(context, TalkLimit, ct).ConfigureAwait(false);
        return over || context.Windows.LastRefusal is not { Length: > 0 } ? QuestStepResult.Done : Unanswered(context);
    }

    private static QuestStepResult Unanswered(QuestStepContext context) =>
        QuestStepResult.Failed($"有窗口没有处理{QuestStepWaits.Refusal(context)}");

    private async Task<QuestActionVerdict> ObserveAsync(
        QuestStepContext context, QuestInteractRequest request, QuestActionProgress before, QuestProgress questBefore, uint territory, CancellationToken ct)
    {
        var timer = new QuestTimer(context, Reaction);
        var castSeen = false;
        while (true)
        {
            await context.Delay(TimeSpan.FromMilliseconds(100), ct).ConfigureAwait(false);
            var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
            var casting = state.HasFlag(QuestPlayerState.Casting);
            castSeen |= casting;
            if (request.StartsFight && state.HasFlag(QuestPlayerState.InCombat))
                return QuestActionVerdict.Completed;
            if (!casting && (state & Reacting) != 0)
            {
                await context.Delay(LastCheck, ct).ConfigureAwait(false);
                return QuestActionVerdict.Completed;
            }

            if (await IsCompletedAsync(request, ct).ConfigureAwait(false)
                || await HasLeftAsync(context, territory, ct).ConfigureAwait(false)
                || await context.Windows.IsBusyAsync(ct).ConfigureAwait(false))
                return QuestActionVerdict.Completed;
            var verdict = QuestActionProgressRules.Judge(before, await game.ActionProgressAsync(ct).ConfigureAwait(false), castSeen, casting);
            if (verdict is QuestActionVerdict.Completed or QuestActionVerdict.Interrupted)
                return verdict;
            if (!casting)
            {
                var quest = await context.Game.ProgressAsync(context.Quest, ct).ConfigureAwait(false);
                if (quest.Accepted != questBefore.Accepted || quest.Sequence != questBefore.Sequence || !quest.Variables.SequenceEqual(questBefore.Variables))
                    return QuestActionVerdict.Completed;
                if (await context.Game.FindObjectAsync(request.Target, ct).ConfigureAwait(false) is not { Targetable: true })
                    return QuestActionVerdict.Completed;
            }

            if (timer.Expired(casting))
                return QuestActionVerdict.Nothing;
        }
    }

    private static Task<bool> IsCompletedAsync(QuestInteractRequest request, CancellationToken ct) =>
        request.Completed is { } completed ? completed(ct) : Task.FromResult(false);

    private static async Task<bool> HasLeftAsync(QuestStepContext context, uint territory, CancellationToken ct) =>
        await context.Game.TerritoryAsync(ct).ConfigureAwait(false) is var current && current != 0 && current != territory;

    private static async Task<bool> InCombatAsync(QuestStepContext context, CancellationToken ct) =>
        (await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.InCombat);
}
