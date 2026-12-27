using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Shared;

/// <summary>Limits of the waits at the end of a step.</summary>
public sealed record QuestWaitLimits
{
    /// <summary>Quest variables, accepting, handing in, a territory or a place.</summary>
    public TimeSpan Progress { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The same once nothing goes on any more: the game shows such effects within moments.</summary>
    public TimeSpan IdleProgress { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>The same for a quest whose npc shows no marker: it most likely does not offer it.</summary>
    public TimeSpan IdleUnmarked { get; init; } = TimeSpan.FromSeconds(8);

    public TimeSpan Combat { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>An npc that walks to a place.</summary>
    public TimeSpan Npc { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>The player doing something by hand.</summary>
    public TimeSpan Manual { get; init; } = TimeSpan.FromMinutes(3);
}

/// <summary>
/// Waits at the end of a step until it had its effect. Every wait ends by itself:
/// with a redo of the step when its effect did not come, or with the reason the player has to read.
/// </summary>
public sealed class QuestWaitAtEndHandler(QuestRewardHandler rewards, QuestWaitLimits? limits = null) : IQuestStepHandler
{
    private static readonly TimeSpan TalkAfter = TimeSpan.FromSeconds(20);

    private readonly QuestWaitLimits _limits = limits ?? new QuestWaitLimits();

    public int Order => QuestStepOrder.WaitAtEnd;

    public bool Handles(QuestStepContext context) => true;

    public Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        var step = context.Step;
        var manual = step.Type is QuestStepType.WaitForManualProgress or QuestStepType.Instruction or QuestStepType.Snipe;
        if (QuestVariableFlags.IsValid(step.CompletionFlags))
            return FlagsAsync(context, manual, ct);
        if (manual)
            return ManualAsync(context, ct);
        return step.Type switch
        {
            QuestStepType.Combat when step.EnemySpawnType == QuestEnemySpawnType.FinishCombatIfAny => Task.FromResult(QuestStepResult.Done),
            QuestStepType.Combat => CombatAsync(context, ct),
            QuestStepType.WalkTo or QuestStepType.Jump => Task.FromResult(QuestStepResult.Done),
            QuestStepType.WaitForNpcAtPosition => NpcAsync(context, ct),
            QuestStepType.Interact or QuestStepType.UseItem when step.TargetTerritory is { } target => TerritoryAsync(context, target, ct),
            QuestStepType.AcceptQuest => AcceptAsync(context, ct),
            QuestStepType.CompleteQuest => CompleteAsync(context, ct),
            QuestStepType.None => SettleAsync(context, ct),
            _ => IdleAsync(context, ct),
        };
    }

    private async Task<QuestStepResult> FlagsAsync(QuestStepContext context, bool manual, CancellationToken ct)
    {
        if (manual)
            context.Report("这一步要手动完成，做完会自动继续");
        var matched = await QuestStepWaits.UntilAsync(
            context,
            async token => await QuestStepWaits.FlagsMatchAsync(context, token).ConfigureAwait(false)
                || await QuestStepWaits.HasMovedOnAsync(context, token).ConfigureAwait(false),
            manual ? _limits.Manual : _limits.Progress,
            ct,
            manual ? null : _limits.IdleProgress,
            manual).ConfigureAwait(false);
        if (!matched)
        {
            return manual
                ? QuestStepResult.NeedsPlayer("这一步要手动完成")
                : QuestStepResult.Retry($"做完了这一步，但任务进度没有变化{QuestStepWaits.Refusal(context)}");
        }

        // The variables change in the middle of the talk or animation.
        await QuestStepWaits.IdleAsync(context, TalkAfter, ct).ConfigureAwait(false);
        return QuestStepResult.Done;
    }

    /// <summary>The quest's variables or sequence change, or the player has to be asked.</summary>
    private async Task<QuestStepResult> ManualAsync(QuestStepContext context, CancellationToken ct)
    {
        context.Report("这一步要手动完成，做完会自动继续");
        var before = await VariablesAsync(context, ct).ConfigureAwait(false);
        var changed = await QuestStepWaits.UntilAsync(
            context,
            async token => await QuestStepWaits.HasMovedOnAsync(context, token).ConfigureAwait(false)
                || await VariablesAsync(context, token).ConfigureAwait(false) != before,
            _limits.Manual,
            ct,
            manual: true).ConfigureAwait(false);
        return changed ? QuestStepResult.Done : QuestStepResult.NeedsPlayer("这一步要手动完成");
    }

    private static async Task<string> VariablesAsync(QuestStepContext context, CancellationToken ct) =>
        string.Join(',', (await context.Game.ProgressAsync(context.Quest, ct).ConfigureAwait(false)).Variables ?? []);

    private async Task<QuestStepResult> CombatAsync(QuestStepContext context, CancellationToken ct)
    {
        await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        return await QuestStepWaits.FreeOfAsync(context, QuestPlayerState.InCombat, _limits.Combat, ct).ConfigureAwait(false)
            ? QuestStepResult.Done
            : QuestStepResult.Retry("战斗一直没有结束");
    }

    private async Task<QuestStepResult> NpcAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step is not { Target: { } target, Position: { } position })
            return QuestStepResult.Failed("数据没有写要等谁、等在哪里");
        var distance = context.Step.NpcWaitDistance ?? 0.5f;
        var there = await QuestStepWaits.UntilAsync(
            context,
            async token => await context.Game.FindObjectAsync(target, token).ConfigureAwait(false) is { } found
                    && Vector3.Distance(found.Position, position) < distance
                || await QuestStepWaits.HasMovedOnAsync(context, token).ConfigureAwait(false),
            _limits.Npc,
            ct).ConfigureAwait(false);
        if (!there)
            return QuestStepResult.Retry("等的人一直没有走到位");
        await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        return QuestStepResult.Done;
    }

    private async Task<QuestStepResult> TerritoryAsync(QuestStepContext context, uint target, CancellationToken ct)
    {
        var step = context.Step;
        if (target != step.Territory)
        {
            if (!await QuestStepWaits.TerritoryAsync(context, [target], _limits.Progress, ct, _limits.IdleProgress).ConfigureAwait(false)
                && !await QuestStepWaits.HasMovedOnAsync(context, ct).ConfigureAwait(false))
                return QuestStepResult.Retry($"没有进入目标地图{QuestStepWaits.Refusal(context)}");
        }
        else if (step.Position is { } position)
        {
            var left = await QuestStepWaits.UntilAsync(
                context,
                async token => await context.Game.PositionAsync(token).ConfigureAwait(false) is { } player
                        && Vector3.Distance(player, position) > 2f
                    || await QuestStepWaits.HasMovedOnAsync(context, token).ConfigureAwait(false),
                _limits.Progress,
                ct,
                _limits.IdleProgress).ConfigureAwait(false);
            if (!left)
                return QuestStepResult.Retry($"没有被传送走{QuestStepWaits.Refusal(context)}");
        }

        return await IdleAsync(context, ct).ConfigureAwait(false);
    }

    private async Task<QuestStepResult> AcceptAsync(QuestStepContext context, CancellationToken ct)
    {
        var other = context.Step.PickUpQuestId;
        if (other is not null && (await QuestStepWaits.WorldAsync(context, ct).ConfigureAwait(false)).IsNewGamePlus == true)
        {
            await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
            return QuestStepResult.Done;
        }

        if ((other is { } row ? QuestElementId.FromQuestRow(row) : context.Quest) is not { } quest)
            return QuestStepResult.Failed($"认不出要接的任务 {other}");
        // The talk is over: an npc without a marker that gave nothing will not give it the next time either
        // (2026-11-24, quest 3231 before its delivery rank).
        var unmarked = context.Step.Target is { } npc
            && await context.Game.FindObjectAsync(npc, ct).ConfigureAwait(false) is { Kind: QuestObjectKind.Npc, NamePlateIconId: 0 };
        var accepted = await QuestStepWaits.UntilAsync(
            context,
            async token =>
            {
                var progress = await context.Game.ProgressAsync(quest, token).ConfigureAwait(false);
                // A quest that completes at once is never in the journal; a repeatable one is completed beforehand.
                return progress.Accepted
                    || (progress.Completed && await context.Game.WhyNotAcceptableAsync(quest, token).ConfigureAwait(false) is not null);
            },
            _limits.Progress,
            ct,
            unmarked ? _limits.IdleUnmarked : _limits.IdleProgress).ConfigureAwait(false);
        if (!accepted)
        {
            return unmarked && context.Windows.LastRefusal is not { Length: > 0 }
                ? QuestStepResult.Retry("任务没有接到：NPC 头顶没有任务标记，对话里也没有给出这个任务") with { MaxRetries = 1 }
                : QuestStepResult.Retry($"任务没有接到{QuestStepWaits.Refusal(context)}");
        }

        await QuestStepWaits.IdleAsync(context, TalkAfter, ct).ConfigureAwait(false);
        return QuestStepResult.Done;
    }

    private async Task<QuestStepResult> CompleteAsync(QuestStepContext context, CancellationToken ct)
    {
        var complete = await QuestStepWaits.UntilAsync(
            context,
            async token => !(await context.Game.ProgressAsync(context.Quest, token).ConfigureAwait(false)).Accepted,
            _limits.Progress,
            ct,
            _limits.IdleProgress).ConfigureAwait(false);
        if (!complete)
            return QuestStepResult.Retry($"任务没有交掉{QuestStepWaits.Refusal(context)}");
        // Only the rewards need the player free; without them the next step waits for itself.
        if (!context.Options.UseRewardItems)
            return QuestStepResult.Done;
        await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        await QuestStepWaits.IdleAsync(context, QuestStepWaits.IdleLimit, ct).ConfigureAwait(false);
        return await rewards.RunAsync(context, ct).ConfigureAwait(false);
    }

    private static async Task<QuestStepResult> SettleAsync(QuestStepContext context, CancellationToken ct)
    {
        await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        return QuestStepResult.Done;
    }

    /// <summary>The talk, cutscene or animation the step started is over.</summary>
    private static async Task<QuestStepResult> IdleAsync(QuestStepContext context, CancellationToken ct)
    {
        await context.Delay(QuestStepWaits.Settle, ct).ConfigureAwait(false);
        return await QuestStepWaits.IdleAsync(context, QuestStepWaits.IdleLimit, ct).ConfigureAwait(false)
            ? QuestStepResult.Done
            : QuestStepResult.Failed($"对话或窗口一直没有结束{QuestStepWaits.Refusal(context)}");
    }
}
