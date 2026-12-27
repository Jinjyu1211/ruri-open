using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Automation;
using Ruri.Core.Execution;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Follows a Questionable run that Ruri started: first until Questionable reports it is running
/// (bounded), then until it stops. The second wait has no absolute limit — a quest chain
/// legitimately runs for minutes to hours (travel, cutscenes, combat). Ending it early made the
/// leveling operation finish (and stop PromeRotation combat) while Questionable kept questing.
/// Instead it honours cancellation, reports each quest change to the operation watchdog (so a
/// genuinely stuck chain is flagged), and ends fail-closed when Questionable's state can no
/// longer be read (for example after Questionable was unloaded).
/// Questionable stopping is not proof the chain finished: it also stops when the player stops
/// it, a step is unsupported, or it gives up. When <c>isQuestComplete</c> is supplied, the last
/// quest Questionable worked on must be complete in the game's quest log for the run to count
/// as completed; otherwise the stop is reported as unconfirmed.
/// </summary>
internal sealed class QuestRunMonitor(
    Func<CancellationToken, Task<bool>> isRunning,
    Func<CancellationToken, Task<string?>> currentQuest,
    Func<string, CancellationToken, Task<bool?>>? isQuestComplete = null)
{
    internal static readonly TimeSpan DefaultStartTimeout = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan DefaultStartPollInterval = TimeSpan.FromMilliseconds(100);
    internal static readonly TimeSpan DefaultRunPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>Ten consecutive failed reads (about five seconds) mean Questionable is gone.</summary>
    internal const int DefaultMaxConsecutiveReadFailures = 10;

    private readonly Func<CancellationToken, Task<bool>> _isRunning =
        isRunning ?? throw new ArgumentNullException(nameof(isRunning));

    private readonly Func<CancellationToken, Task<string?>> _currentQuest =
        currentQuest ?? throw new ArgumentNullException(nameof(currentQuest));

    public TimeSpan StartTimeout { get; init; } = DefaultStartTimeout;
    public TimeSpan StartPollInterval { get; init; } = DefaultStartPollInterval;
    public TimeSpan RunPollInterval { get; init; } = DefaultRunPollInterval;
    public int MaxConsecutiveReadFailures { get; init; } = DefaultMaxConsecutiveReadFailures;

    public async Task<AutomationResult> WaitForRunToFinishAsync(CancellationToken cancellationToken)
    {
        var startedDeadline = MonotonicClock.UtcNow + StartTimeout;
        var started = false;
        while (MonotonicClock.UtcNow < startedDeadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _isRunning(cancellationToken).ConfigureAwait(false))
            {
                started = true;
                break;
            }

            await Task.Delay(StartPollInterval, cancellationToken).ConfigureAwait(false);
        }

        if (!started)
            return AutomationResult.Indeterminate("Questionable 启动请求已发送，但未进入运行状态。");

        OperationProgress.Report("任务：Questionable 已开始运行");
        string? lastQuest = null;
        var failures = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool running;
            try
            {
                running = await _isRunning(cancellationToken).ConfigureAwait(false);
                failures = 0;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (++failures >= MaxConsecutiveReadFailures)
                {
                    return AutomationResult.Indeterminate(
                        $"连续 {failures} 次无法读取 Questionable 运行状态（{ex.GetType().Name}），任务链结果未确认。");
                }

                await Task.Delay(RunPollInterval, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (!running)
                return await ClassifyStopAsync(lastQuest, cancellationToken).ConfigureAwait(false);

            string? quest = null;
            try
            {
                quest = await _currentQuest(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // The quest id only feeds progress reporting; the running flag decides the outcome.
            }

            if (!string.IsNullOrWhiteSpace(quest) && !string.Equals(quest, lastQuest, StringComparison.Ordinal))
            {
                lastQuest = quest;
                OperationProgress.Report($"任务：Questionable 进行中（任务 {quest}）");
            }

            await Task.Delay(RunPollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<AutomationResult> ClassifyStopAsync(string? lastQuest, CancellationToken cancellationToken)
    {
        if (isQuestComplete is null)
            return AutomationResult.Completed("Questionable 任务链已完成。");
        return Classify(lastQuest, string.IsNullOrWhiteSpace(lastQuest)
            ? null
            : await isQuestComplete(lastQuest, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Maps "Questionable stopped" plus the quest-log check to a run result.</summary>
    internal static AutomationResult Classify(string? lastQuest, bool? lastQuestComplete)
        => lastQuestComplete switch
        {
            true => AutomationResult.Completed($"Questionable 任务链已完成（最后任务 {lastQuest} 已完成）。"),
            false => AutomationResult.Indeterminate(
                $"Questionable 已停止，但任务 {lastQuest} 未完成（可能被手动停止、卡住或遇到不支持的步骤）。"),
            null => AutomationResult.Indeterminate(string.IsNullOrWhiteSpace(lastQuest)
                ? "Questionable 已停止，但未观察到任何任务，无法确认任务链已完成。"
                : $"Questionable 已停止，无法从任务日志确认任务 {lastQuest} 是否完成。"),
        };
}
