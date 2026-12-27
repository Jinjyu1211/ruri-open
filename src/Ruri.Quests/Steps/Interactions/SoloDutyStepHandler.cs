using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Shared;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>The solo duty of the step that is run.</summary>
internal sealed class SoloDutyState(IQuestDuty duties, IQuestSoloDuty solo, Func<QuestInteractionSettings> settings)
{
    private static readonly TimeSpan PartyLimit = TimeSpan.FromSeconds(20);

    public IQuestDuty Duties => duties;

    public IQuestSoloDuty Solo => solo;

    public async Task<QuestDutyInfo?> FindAsync(QuestStepContext context, CancellationToken ct)
    {
        var found = SoloDutyScripts.Fixed(context.Quest) is { } known
            ? await duties.FindAsync(known.Duty, ct).ConfigureAwait(false)
            : await duties.FindSoloAsync(context.Quest, context.Step.SinglePlayerDutyOptions?.Index ?? 0, ct).ConfigureAwait(false);
        return found is not null && SoloDutyScripts.Fixed(context.Quest) is { } place ? found with { Territory = place.Territory } : found;
    }

    public async Task<bool> IsInsideAsync(QuestStepContext context, CancellationToken ct) =>
        context.Step.Type is QuestStepType.SinglePlayerDuty
        && await duties.CurrentAsync(ct).ConfigureAwait(false) is var current && current != 0
        && await FindAsync(context, ct).ConfigureAwait(false) is { } duty && duty.Id == current;

    /// <summary>Null when the duty is played for the player, otherwise why not.</summary>
    public async Task<string?> WhyNotAsync(QuestStepContext context, CancellationToken ct)
    {
        if (await FindAsync(context, ct).ConfigureAwait(false) is not { } duty)
            return $"客户端里找不到「{context.QuestName}」的单人任务，请自己打";
        if (!QuestDutyRules.MayRunSolo(duty.Id, settings()))
            return $"单人任务「{duty.Name}」不自动打，请自己打";
        return await solo.WhyNotAsync(Request(context, duty), ct).ConfigureAwait(false);
    }

    /// <summary>Null when a plugin waits for the duty (or plays it already), otherwise why not.</summary>
    public Task<string?> ArmAsync(QuestStepContext context, QuestDutyInfo duty, CancellationToken ct) => solo.ArmAsync(Request(context, duty), ct);

    private QuestSoloDutyRequest Request(QuestStepContext context, QuestDutyInfo duty) => new(
        duty, context.Options.SoloDutyPlugin, QuestDutyRules.IsAllowedSolo(duty.Id, context.Step.SinglePlayerDutyOptions, settings()));

    public Task<bool> LeavePartyAsync(QuestStepContext context, CancellationToken ct) =>
        QuestStepWaits.UntilAsync(context, solo.LeavePartyAsync, PartyLimit, ct);
}

/// <summary>Tells the player about steps that are left to them, and stops before such a solo duty is entered.</summary>
internal sealed class NotificationStepHandler(
    SoloDutyState soloDuty, IQuestNotifier? notifier, Func<QuestInteractionSettings> settings, bool canSnipe = false) : IQuestStepHandler
{
    public int Order => QuestInteractionOrder.Notification;

    public bool Handles(QuestStepContext context) => context.Step.Type is QuestStepType.SinglePlayerDuty or QuestStepType.Duty
        or QuestStepType.Snipe or QuestStepType.Instruction or QuestStepType.WaitForManualProgress;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        var step = context.Step;
        switch (step.Type)
        {
            case QuestStepType.SinglePlayerDuty:
                if (await soloDuty.WhyNotAsync(context, ct).ConfigureAwait(false) is { } why)
                {
                    notifier?.NeedsPlayer($"「{context.QuestName}」：{why}");
                    return QuestStepResult.NeedsPlayer(why);
                }

                break;
            case QuestStepType.Duty when step.DutyOptions is { } options:
                if (await soloDuty.Duties.FindAsync(options.ContentFinderConditionId, ct).ConfigureAwait(false) is { } duty
                    && (!QuestDutyRules.IsAllowed(options, settings()) || !await soloDuty.Duties.CanRunAsync(duty, ct).ConfigureAwait(false)))
                    notifier?.NeedsPlayer($"「{context.QuestName}」：请打副本「{duty.Name}」");
                break;
            // The player is told when it does not work.
            case QuestStepType.Snipe when canSnipe && context.Options.AutoSnipe:
                break;
            case QuestStepType.Snipe or QuestStepType.Instruction or QuestStepType.WaitForManualProgress
                when !await QuestStepWaits.HasMovedOnAsync(context, ct).ConfigureAwait(false):
                notifier?.NeedsPlayer($"「{context.QuestName}」有一步要你手动完成");
                break;
        }

        return QuestStepResult.Done;
    }
}

/// <summary>Lets the fighting plugin wait for the duty before anything leads into it.</summary>
internal sealed class SoloDutyArmStepHandler(SoloDutyState state) : IQuestStepHandler
{
    public int Order => QuestInteractionOrder.ArmSoloDuty;

    public bool Handles(QuestStepContext context) => context.Step.Type is QuestStepType.SinglePlayerDuty;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (await state.FindAsync(context, ct).ConfigureAwait(false) is not { } duty)
            return QuestStepResult.Done;
        return await state.ArmAsync(context, duty, ct).ConfigureAwait(false) is { } refused
            ? QuestStepResult.NeedsPlayer(refused)
            : QuestStepResult.Done;
    }
}

/// <summary>Plays the solo duty that the earlier parts of the step have opened.</summary>
internal sealed class SoloDutyStepHandler(SoloDutyState state, QuestInteraction interaction) : IQuestStepHandler, IQuestStepCleanup
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan EnterLimit = TimeSpan.FromMinutes(2);

    /// <summary>No talk, window or loading screen: nothing leads into the duty any more.</summary>
    private static readonly TimeSpan EnterIdle = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan AfterEnter = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RunLimit = TimeSpan.FromMinutes(45);

    /// <summary>One wait of a script; the fight goes on after it.</summary>
    private static readonly TimeSpan ScriptWait = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TargetWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan OutcomeGrace = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan OutcomeLimit = TimeSpan.FromMinutes(10);
    private const int MaxFailures = 5;
    private const float StopDistance = 3f;

    private readonly Dictionary<(QuestElementId Quest, uint Duty, byte Sequence), int> _failures = [];
    private string? _reported;

    public int Order => QuestInteractionOrder.SoloDuty;

    public bool Handles(QuestStepContext context) => context.Step.Type is QuestStepType.SinglePlayerDuty;

    /// <summary>However the step ended, also when it did not get here: nothing waits for the duty any more.</summary>
    public Task StepEndedAsync() => state.Solo.DisableAsync();

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (await state.FindAsync(context, ct).ConfigureAwait(false) is not { } duty)
            return QuestStepResult.NeedsPlayer($"客户端里找不到「{context.QuestName}」的单人任务，请自己打");
        if (await state.WhyNotAsync(context, ct).ConfigureAwait(false) is { } why)
            return QuestStepResult.NeedsPlayer(why);
        var key = (context.Quest, duty.Id, context.Sequence);
        _reported = null;
        try
        {
            if (await state.ArmAsync(context, duty, ct).ConfigureAwait(false) is { } unarmed)
                return QuestStepResult.NeedsPlayer(unarmed);
            await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false);
            var entered = await EnterAsync(context, duty, ct).ConfigureAwait(false);
            if (entered is not null)
                return entered.Value;

            await context.Delay(AfterEnter, ct).ConfigureAwait(false);
            var deadline = context.Now() + RunLimit;
            // A plugin that plays all of it needs no help, and two would move the player.
            var whole = state.Solo.PlaysWholeDuty;
            foreach (var action in whole ? SoloDutyScripts.Plain : SoloDutyScripts.Of(duty.Territory))
            {
                if (!await IsInsideAsync(duty, ct).ConfigureAwait(false))
                    break;
                if (await DoAsync(context, duty, action, ct).ConfigureAwait(false) is { } refused)
                    return QuestStepResult.NeedsPlayer(refused);
            }

            if (!whole && context.Step.SinglePlayerDutyOptions?.Target is { } target
                && await DoAsync(context, duty, new SoloDutyAction.SetTarget(target), ct).ConfigureAwait(false) is { } gone)
                return QuestStepResult.NeedsPlayer(gone);
            while (await IsInsideAsync(duty, ct).ConfigureAwait(false))
            {
                if (context.Now() > deadline)
                    return QuestStepResult.NeedsPlayer($"单人任务「{duty.Name}」打了 {RunLimit.TotalMinutes:0} 分钟还没有结束");
                if (await KeepAsync(context, duty, ct).ConfigureAwait(false) is { } lost)
                    return QuestStepResult.NeedsPlayer(lost);
                await context.Delay(Poll, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            _failures.Remove(key);
            throw;
        }
        finally
        {
            await context.Travel.StopAsync().ConfigureAwait(false);
            await state.Solo.DisableAsync().ConfigureAwait(false);
        }

        if (await HasSucceededAsync(context, duty, ct).ConfigureAwait(false))
        {
            _failures.Remove(key);
            return QuestStepResult.Done;
        }

        var failures = _failures[key] = _failures.GetValueOrDefault(key) + 1;
        if (failures < MaxFailures)
            return QuestStepResult.Retry($"单人任务「{duty.Name}」第 {failures} 次没打过");
        _failures.Remove(key);
        return QuestStepResult.NeedsPlayer($"单人任务「{duty.Name}」打了 {MaxFailures} 次都没过");
    }

    /// <summary>Keeps the plugin at it and tells the player how it gets on; why it does not play any more, or null.</summary>
    private async Task<string?> KeepAsync(QuestStepContext context, QuestDutyInfo duty, CancellationToken ct)
    {
        var playerState = await context.Game.StateAsync(ct).ConfigureAwait(false);
        var busy = (playerState & (QuestPlayerState.Loading | QuestPlayerState.Cutscene | QuestPlayerState.Dead)) != 0;
        var pulse = await state.Solo.KeepAsync(busy, ct).ConfigureAwait(false);
        if (pulse.Lost is { } lost)
            return $"{lost}，请自己打完单人任务「{duty.Name}」";
        if (pulse.Text is { } text && text != _reported)
        {
            _reported = text;
            context.Report($"单人任务「{duty.Name}」：{text}");
        }

        return null;
    }

    private async Task<bool> IsInsideAsync(QuestDutyInfo duty, CancellationToken ct) =>
        await state.Duties.CurrentAsync(ct).ConfigureAwait(false) == duty.Id;

    /// <summary>Null when inside, otherwise how the step ends.</summary>
    private async Task<QuestStepResult?> EnterAsync(QuestStepContext context, QuestDutyInfo duty, CancellationToken ct)
    {
        var timer = new QuestTimer(context, EnterLimit);
        var queued = duty.Territory == SoloDutyScripts.ConfirmedTerritory;
        var idle = TimeSpan.Zero;
        var unanswered = TimeSpan.Zero;
        while (!await IsInsideAsync(duty, ct).ConfigureAwait(false))
        {
            if (await QuestStepWaits.HasMovedOnAsync(context, ct).ConfigureAwait(false))
                return QuestStepResult.Done;
            var playerState = await context.Game.StateAsync(ct).ConfigureAwait(false);
            var working = (playerState & QuestStepWaits.Busy) != 0 || await context.Windows.IsBusyAsync(ct).ConfigureAwait(false);
            idle = working || queued ? TimeSpan.Zero : idle + Poll;
            unanswered = context.Windows.LastRefusal is { Length: > 0 } ? unanswered + Poll : TimeSpan.Zero;
            if (timer.Expired((playerState & (QuestPlayerState.Loading | QuestPlayerState.Cutscene)) != 0)
                || idle >= EnterIdle || unanswered >= QuestStepWaits.RefusalLimit)
                return QuestStepResult.Retry($"没有进入单人任务「{duty.Name}」{QuestStepWaits.Refusal(context)}");
            if (queued)
                await state.Solo.CommenceAsync(ct).ConfigureAwait(false);
            await context.Delay(Poll, ct).ConfigureAwait(false);
        }

        await QuestStepWaits.FreeOfAsync(context, QuestPlayerState.Loading | QuestPlayerState.Cutscene, OutcomeLimit, ct).ConfigureAwait(false);
        return null;
    }

    /// <summary>Why the duty cannot be played on, or null.</summary>
    private async Task<string?> DoAsync(QuestStepContext context, QuestDutyInfo duty, SoloDutyAction action, CancellationToken ct)
    {
        switch (action)
        {
            case SoloDutyAction.Ai ai:
                return await state.Solo.EnableAsync(ai.Mode, ct).ConfigureAwait(false);
            case SoloDutyAction.AiOff:
                await state.Solo.PauseAsync().ConfigureAwait(false);
                break;
            case SoloDutyAction.SetTarget target:
                return await InsideUntilAsync(
                    context,
                    duty,
                    async token => await context.Game.FindObjectAsync(target.BaseId, token).ConfigureAwait(false) is { } found
                        && await context.Game.SetTargetAsync(found, token).ConfigureAwait(false),
                    TargetWait,
                    ct).ConfigureAwait(false);
            case SoloDutyAction.Move move:
                var step = new QuestStep { Type = QuestStepType.WalkTo, Territory = duty.Territory, Position = move.Position, Mount = false };
                if (await context.Travel.MoveToAsync(step, move.Position, null, StopDistance, false, ct).ConfigureAwait(false) is { } far)
                    context.Report($"单人任务里没走到位：{far}");
                break;
            case SoloDutyAction.Interact use:
                await interaction.RunAsync(context, new QuestInteractRequest(use.BaseId) { SkipMarker = true }, ct).ConfigureAwait(false);
                break;
            case SoloDutyAction.UseAction use:
                var enemy = await context.Game.FindObjectAsync(use.BaseId, ct).ConfigureAwait(false);
                if (enemy is not null)
                    await context.Game.UseActionAsync(use.ActionId, false, enemy, null, ct).ConfigureAwait(false);
                await context.Delay(TimeSpan.FromSeconds(use.Seconds), ct).ConfigureAwait(false);
                break;
            case SoloDutyAction.Wait wait:
                await context.Delay(TimeSpan.FromSeconds(wait.Seconds), ct).ConfigureAwait(false);
                return await KeepAsync(context, duty, ct).ConfigureAwait(false);
            case SoloDutyAction.WaitFor wait:
                return await InsideUntilAsync(
                    context,
                    duty,
                    async token => await state.Solo.HasConditionAsync(wait.Condition, token).ConfigureAwait(false) == wait.Holds,
                    ScriptWait,
                    ct).ConfigureAwait(false);
            case SoloDutyAction.WaitForObject wait:
                return await InsideUntilAsync(
                    context,
                    duty,
                    async token => await context.Game.FindObjectAsync(wait.BaseId, token).ConfigureAwait(false) is not null,
                    ScriptWait,
                    ct).ConfigureAwait(false);
            case SoloDutyAction.WaitNear wait:
                return await InsideUntilAsync(
                    context,
                    duty,
                    async token => await QuestStepWaits.DistanceAsync(context, wait.Position, token).ConfigureAwait(false) < wait.Distance,
                    ScriptWait,
                    ct).ConfigureAwait(false);
            case SoloDutyAction.Dismount:
                await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false);
                break;
        }

        return null;
    }

    /// <summary>
    /// Waits within the duty; leaving it ends the wait as well. Falling there is the game's business. Gives why the plugin
    /// does not play any more, or null.
    /// </summary>
    private async Task<string?> InsideUntilAsync(
        QuestStepContext context, QuestDutyInfo duty, Func<CancellationToken, Task<bool>> condition, TimeSpan limit, CancellationToken ct)
    {
        for (var waited = TimeSpan.Zero; waited < limit; waited += Poll)
        {
            if (await condition(ct).ConfigureAwait(false) || !await IsInsideAsync(duty, ct).ConfigureAwait(false))
                return null;
            if (await KeepAsync(context, duty, ct).ConfigureAwait(false) is { } lost)
                return lost;
            await context.Delay(Poll, ct).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>The quest moved on within a while after the duty; cutscenes and loading do not count.</summary>
    private static async Task<bool> HasSucceededAsync(QuestStepContext context, QuestDutyInfo duty, CancellationToken ct)
    {
        var idle = TimeSpan.Zero;
        for (var waited = TimeSpan.Zero; waited < OutcomeLimit; waited += Poll)
        {
            if (await QuestStepWaits.HasMovedOnAsync(context, ct).ConfigureAwait(false))
                return true;
            var playerState = await context.Game.StateAsync(ct).ConfigureAwait(false);
            idle = (playerState & (QuestStepWaits.Busy | QuestPlayerState.InDuty)) != 0 ? TimeSpan.Zero : idle + Poll;
            if (idle >= OutcomeGrace)
                return await QuestStepWaits.FlagsMatchAsync(context, ct).ConfigureAwait(false);
            await context.Delay(Poll, ct).ConfigureAwait(false);
        }

        return false;
    }
}
