using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Automation;
using Ruri.Core.Execution;
using Ruri.Core.Interfaces;
using Ruri.Core.Leveling;
using Ruri.Core.Modes;
using Ruri.Core.Timing;

namespace Ruri.Modes;

/// <summary>
/// Leveling by quests: ruri's own quest engine, with Questionable behind it
/// (<see cref="EngineFirstQuestService"/>).  This runner accepts either a single QuestId in
/// the request payload or an encoded priority list supplied by configuration.  Around that run
/// Ruri owns the job (gearset), the PromeRotation ACR for that job, the target level, and recovery:
/// a death is revived and a stalled run restarted, each counting against a recovery budget.
/// A run stopping on its own only counts as completion when the last quest it worked
/// on is complete in the game's quest log.
/// </summary>
internal sealed class QuestionableLevelingModeRunner : IOperationModeRunner
{
    /// <summary>Consecutive unreadable status polls that mean the quest plugin was unloaded.</summary>
    internal const int MaxStatusFailures = 10;

    private readonly IQuestAutomationService _quests;
    private readonly ICombatAutomationService _combat;
    private readonly ILevelingGameService _game;
    private readonly Func<string> _questId;
    private readonly Func<string> _priority;
    private readonly Func<LevelingSettings> _settings;
    private readonly Func<DateTime> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public QuestionableLevelingModeRunner(
        IQuestAutomationService quests,
        ICombatAutomationService combat,
        ILevelingGameService game,
        Func<string> questId,
        Func<string> priority,
        Func<LevelingSettings> settings,
        Func<DateTime>? now = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _quests = quests;
        _combat = combat;
        _game = game;
        _questId = questId;
        _priority = priority;
        _settings = settings;
        _now = now ?? (() => MonotonicClock.UtcNow);
        _delay = delay ?? Task.Delay;
    }

    public OperationMode Mode => OperationMode.Leveling;

    private sealed record QuestSource(bool IsPriority, string Value);

    private enum OutcomeKind { TargetReached, ChainFinished, StoppedIncomplete, Died, Stuck, QuestionableGone }

    private readonly record struct Outcome(OutcomeKind Kind, string Detail, string? LastQuest, int Level);

    public async Task<OperationModeResult> RunAsync(OperationModeRequest request, CancellationToken cancellationToken = default)
    {
        var source = ResolveSource(request);
        if (source is null)
            return OperationModeResult.Failed("任务练级要先在设置里填任务编号或任务优先级数据。");
        var settings = _settings();

        var player = await _game.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (!player.Available)
            return OperationModeResult.Failed($"无法读取角色状态：{player.Detail ?? "未知"}");
        var job = settings.JobId != 0 ? settings.JobId : player.JobId;
        var jobName = LevelingJobs.Name(job);
        if (player.JobId != job)
        {
            OperationProgress.Report($"练级：切换到{jobName}");
            var switched = await _game.SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
            if (switched.Disposition != AutomationDisposition.Completed)
                return OperationModeResult.Failed(switched.Detail ?? $"切换到{jobName}失败。", canRetry: false);
            player = await _game.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        if (Reached(settings, job, player))
            return OperationModeResult.Completed($"{jobName}已达到 {settings.TargetLevel} 级，无需练级。", 0);

        var ownsCombat = !_combat.GetStatus().IsRunning;
        var ownsQuest = false;
        try
        {
            var combat = await EnsureCombatAsync(settings, job, cancellationToken).ConfigureAwait(false);
            if (combat.Disposition != AutomationDisposition.Completed)
                return ToResult(combat);

            var recoveries = 0;
            string? resumeQuest = null;
            while (true)
            {
                var begin = source.IsPriority
                    ? await _quests.BeginPriorityAsync(source.Value, cancellationToken).ConfigureAwait(false)
                    : await _quests.BeginQuestAsync(resumeQuest ?? source.Value, cancellationToken).ConfigureAwait(false);
                if (begin.Disposition != AutomationDisposition.Completed)
                    return ToResult(begin);
                ownsQuest = true;

                var outcome = await SuperviseAsync(settings, job, cancellationToken).ConfigureAwait(false);
                switch (outcome.Kind)
                {
                    case OutcomeKind.TargetReached:
                        await _quests.StopAsync(CancellationToken.None).ConfigureAwait(false);
                        ownsQuest = false;
                        return OperationModeResult.Completed(outcome.Detail, recoveries + 1);
                    case OutcomeKind.ChainFinished:
                        ownsQuest = false;
                        return settings.TargetLevel > 0
                            ? OperationModeResult.Failed(
                                $"任务链已完成（最后任务 {outcome.LastQuest}），但{jobName}只有 {outcome.Level} 级，未达到 {settings.TargetLevel} 级。",
                                recoveries + 1,
                                canRetry: false)
                            : OperationModeResult.Completed(outcome.Detail, recoveries + 1);
                    case OutcomeKind.StoppedIncomplete:
                    case OutcomeKind.QuestionableGone:
                        // The run stopped itself (manual stop, unsupported step, gave up)
                        // or vanished: restarting would repeat it or fight the player.
                        ownsQuest = false;
                        return OperationModeResult.Failed(outcome.Detail, recoveries, canRetry: false);
                }

                // Died or stuck: stop the run, recover, resume.
                await _quests.StopAsync(CancellationToken.None).ConfigureAwait(false);
                ownsQuest = false;
                if (++recoveries > settings.MaxRecoveries)
                {
                    return OperationModeResult.Failed(
                        $"已恢复 {settings.MaxRecoveries} 次仍未能继续：{outcome.Detail}",
                        recoveries - 1,
                        canRetry: false);
                }
                OperationProgress.Report($"练级：{outcome.Detail}，第 {recoveries} 次恢复");

                if (outcome.Kind == OutcomeKind.Died)
                {
                    var revived = await _game.ReviveAsync(cancellationToken).ConfigureAwait(false);
                    if (revived.Disposition != AutomationDisposition.Completed)
                        return OperationModeResult.Failed(revived.Detail ?? "复活失败。", recoveries, canRetry: false);
                }

                combat = await EnsureCombatAsync(settings, job, cancellationToken).ConfigureAwait(false);
                if (combat.Disposition != AutomationDisposition.Completed)
                    return ToResult(combat);
                resumeQuest = outcome.LastQuest;
            }
        }
        finally
        {
            if (ownsQuest)
                await _quests.StopAsync(CancellationToken.None).ConfigureAwait(false);
            if (ownsCombat)
                await _combat.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Follows one run until it needs Ruri's attention.</summary>
    private async Task<Outcome> SuperviseAsync(LevelingSettings settings, uint job, CancellationToken cancellationToken)
    {
        string? lastQuest = null;
        var lastJob = job;
        var level = 0;
        var statusFailures = 0;
        var lastProgressAt = _now();
        (float X, float Y, float Z)? anchor = null;
        while (true)
        {
            await _delay(settings.PollInterval, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var quest = _quests.GetStatus();
            // Record the quest before anything can end this poll, so a resume picks it up.
            var progressed = false;
            if (quest is { Available: true, IsRunning: true }
                && !string.IsNullOrWhiteSpace(quest.CurrentQuestId)
                && !string.Equals(quest.CurrentQuestId, lastQuest, StringComparison.Ordinal))
            {
                lastQuest = quest.CurrentQuestId;
                progressed = true;
                OperationProgress.Report($"练级：正在做任务 {lastQuest}");
            }

            var player = await _game.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (player.Available)
            {
                level = player.Level;
                if (Reached(settings, job, player))
                {
                    return new Outcome(OutcomeKind.TargetReached,
                        $"{LevelingJobs.Name(job)}已达到 {settings.TargetLevel} 级。", lastQuest, level);
                }
                if (player.IsDead)
                    return new Outcome(OutcomeKind.Died, "角色死亡", lastQuest, level);
            }

            if (!quest.Available)
            {
                if (++statusFailures >= MaxStatusFailures)
                {
                    return new Outcome(OutcomeKind.QuestionableGone,
                        $"连续 {statusFailures} 次无法读取任务状态（{quest.Detail}），练级结果未确认。", lastQuest, level);
                }
                continue;
            }
            statusFailures = 0;

            if (!quest.IsRunning)
            {
                var complete = string.IsNullOrWhiteSpace(lastQuest)
                    ? null
                    : await _game.IsQuestCompleteAsync(lastQuest, cancellationToken).ConfigureAwait(false);
                return complete == true
                    ? new Outcome(OutcomeKind.ChainFinished, $"任务链已完成（最后任务 {lastQuest} 已完成）。", lastQuest, level)
                    : new Outcome(OutcomeKind.StoppedIncomplete, StopDetail(lastQuest, complete, quest.Detail), lastQuest, level);
            }

            if (player.Available)
            {
                if (player.IsBusy)
                    progressed = true;
                if (anchor is not { } a || Distance(a, player) >= settings.StuckDistance)
                {
                    progressed |= anchor is not null;
                    anchor = (player.X, player.Y, player.Z);
                }

                // Class quests switch jobs; keep PR on the matching ACR.
                if (player.JobId != 0 && player.JobId != lastJob)
                {
                    lastJob = player.JobId;
                    await EnsureCombatAsync(settings, lastJob, cancellationToken).ConfigureAwait(false);
                }
            }

            var now = _now();
            if (progressed)
            {
                lastProgressAt = now;
                OperationProgress.Touch();
            }
            else if (settings.StuckTimeout > TimeSpan.Zero && now - lastProgressAt >= settings.StuckTimeout)
            {
                return new Outcome(OutcomeKind.Stuck,
                    $"{(int)settings.StuckTimeout.TotalMinutes} 分钟没有移动或任务变化（任务 {lastQuest ?? "未知"}）", lastQuest, level);
            }
        }
    }

    /// <summary>Starts PromeRotation, or switches it to the ACR configured for <paramref name="job"/>.</summary>
    private async Task<AutomationResult> EnsureCombatAsync(LevelingSettings settings, uint job, CancellationToken cancellationToken)
    {
        var acr = settings.AcrByJob.TryGetValue(job, out var configured) && !string.IsNullOrWhiteSpace(configured)
            ? configured.Trim()
            : null;
        var status = _combat.GetStatus();
        if (status.IsRunning
            && (acr is null || string.Equals(status.CurrentRotation, acr, StringComparison.OrdinalIgnoreCase)))
            return AutomationResult.Completed();
        return await _combat.StartAsync(acr, cancellationToken).ConfigureAwait(false);
    }

    private QuestSource? ResolveSource(OperationModeRequest request)
    {
        var payload = request.OrderJson?.Trim() ?? string.Empty;
        if (payload.Length > 0 && payload != "[]")
            return new QuestSource(false, payload);
        var priority = _priority();
        if (!string.IsNullOrWhiteSpace(priority))
            return new QuestSource(true, priority);
        var questId = _questId();
        return string.IsNullOrWhiteSpace(questId) ? null : new QuestSource(false, questId.Trim());
    }

    private static bool Reached(LevelingSettings settings, uint job, LevelingPlayerSnapshot player)
        => settings.TargetLevel > 0
           && player.Available
           && player.JobId == job
           && player.Level >= settings.TargetLevel;

    private static float Distance((float X, float Y, float Z) a, LevelingPlayerSnapshot b)
    {
        var dx = a.X - b.X;
        var dy = a.Y - b.Y;
        var dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    /// <param name="why">The runner's own reason; Questionable gives none.</param>
    private static string StopDetail(string? lastQuest, bool? complete, string? why)
    {
        var reason = string.IsNullOrWhiteSpace(why) ? "可能被手动停止、卡住或遇到不支持的步骤" : why.Trim().TrimEnd('。');
        return complete == false
            ? $"任务停下了，{lastQuest} 未完成（{reason}）。"
            : string.IsNullOrWhiteSpace(lastQuest)
                ? "任务停下了，没有看到做过任何任务，无法确认任务链已完成。"
                : $"任务停下了，无法从任务日志确认任务 {lastQuest} 是否完成。";
    }

    private static OperationModeResult ToResult(AutomationResult result)
        => result.Disposition == AutomationDisposition.Completed
            ? OperationModeResult.Completed(result.Detail, 1)
            : OperationModeResult.Failed(result.Detail ?? "任务没有开始。", canRetry: result.Disposition != AutomationDisposition.Indeterminate);
}
