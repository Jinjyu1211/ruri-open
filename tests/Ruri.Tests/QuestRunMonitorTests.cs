using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Automation;
using Ruri.Core.Execution;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestRunMonitorTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private static QuestRunMonitor Monitor(
        Func<int, bool> runningAtPoll,
        Func<int, string?>? questAtPoll = null,
        Func<int, Exception?>? failAtPoll = null)
    {
        var poll = 0;
        return new QuestRunMonitor(
            _ =>
            {
                var index = Interlocked.Increment(ref poll);
                if (failAtPoll?.Invoke(index) is { } error)
                    return Task.FromException<bool>(error);
                return Task.FromResult(runningAtPoll(index));
            },
            _ => Task.FromResult(questAtPoll?.Invoke(Volatile.Read(ref poll))))
        {
            StartTimeout = TimeSpan.FromMilliseconds(500),
            StartPollInterval = TimeSpan.FromMilliseconds(1),
            RunPollInterval = TimeSpan.FromMilliseconds(1),
            MaxConsecutiveReadFailures = 3,
        };
    }

    [Fact]
    public async Task LongQuestChain_IsFollowedUntilQuestionableStops()
    {
        // The old wait gave up after 15 s while Questionable kept questing; there is no
        // absolute limit any more — only Questionable stopping ends the run.
        var monitor = Monitor(poll => poll < 400);

        var result = await monitor.WaitForRunToFinishAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(AutomationDisposition.Completed, result.Disposition);
    }

    [Fact]
    public async Task RunThatNeverStarts_IsIndeterminate()
    {
        var monitor = Monitor(_ => false);

        var result = await monitor.WaitForRunToFinishAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(AutomationDisposition.Indeterminate, result.Disposition);
        Assert.Contains("未进入运行状态", result.Detail);
    }

    [Fact]
    public async Task Cancellation_EndsTheWaitPromptly()
    {
        var monitor = Monitor(_ => true);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => monitor.WaitForRunToFinishAsync(stop.Token).WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task TransientReadFailures_AreTolerated()
    {
        var monitor = Monitor(
            poll => poll < 20,
            failAtPoll: poll => poll is 5 or 6 ? new InvalidOperationException("ipc hiccup") : null);

        var result = await monitor.WaitForRunToFinishAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(AutomationDisposition.Completed, result.Disposition);
    }

    [Fact]
    public async Task PersistentReadFailures_EndFailClosed()
    {
        var monitor = Monitor(
            _ => true,
            failAtPoll: poll => poll >= 5 ? new InvalidOperationException("Questionable unloaded") : null);

        var result = await monitor.WaitForRunToFinishAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(AutomationDisposition.Indeterminate, result.Disposition);
        Assert.Contains("无法读取 Questionable 运行状态", result.Detail);
    }

    [Fact]
    public async Task QuestChanges_AreReportedToTheOperationWatchdog()
    {
        var sink = new RecordingSink();
        var monitor = Monitor(poll => poll < 30, questAtPoll: poll => poll < 15 ? "Q100" : "Q200");

        AutomationResult result;
        using (OperationProgress.Enter(sink))
            result = await monitor.WaitForRunToFinishAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(AutomationDisposition.Completed, result.Disposition);
        Assert.Contains(sink.Phases, phase => phase.Contains("Q100", StringComparison.Ordinal));
        Assert.Contains(sink.Phases, phase => phase.Contains("Q200", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StopWithTheLastQuestIncomplete_IsNotReportedAsCompleted()
    {
        var monitor = MonitorWithQuestLog(complete: false);

        var result = await monitor.WaitForRunToFinishAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(AutomationDisposition.Indeterminate, result.Disposition);
        Assert.Contains("Q100 未完成", result.Detail);
    }

    [Fact]
    public async Task StopWithTheLastQuestComplete_IsCompleted()
    {
        var monitor = MonitorWithQuestLog(complete: true);

        var result = await monitor.WaitForRunToFinishAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(AutomationDisposition.Completed, result.Disposition);
    }

    [Fact]
    public async Task StopWithAnUncheckableQuest_IsUnconfirmed()
    {
        var monitor = MonitorWithQuestLog(complete: null);

        var result = await monitor.WaitForRunToFinishAsync(CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(AutomationDisposition.Indeterminate, result.Disposition);
        Assert.Contains("无法从任务日志确认", result.Detail);
    }

    [Fact]
    public void StopWithoutAnyObservedQuest_IsUnconfirmed()
    {
        var result = QuestRunMonitor.Classify(null, null);

        Assert.Equal(AutomationDisposition.Indeterminate, result.Disposition);
    }

    private static QuestRunMonitor MonitorWithQuestLog(bool? complete)
    {
        var poll = 0;
        return new QuestRunMonitor(
            _ => Task.FromResult(Interlocked.Increment(ref poll) < 10),
            _ => Task.FromResult<string?>("Q100"),
            (_, _) => Task.FromResult(complete))
        {
            StartTimeout = TimeSpan.FromMilliseconds(500),
            StartPollInterval = TimeSpan.FromMilliseconds(1),
            RunPollInterval = TimeSpan.FromMilliseconds(1),
        };
    }

    private sealed class RecordingSink : IOperationProgressSink
    {
        private readonly object _gate = new();
        private readonly List<string> _phases = [];

        public IReadOnlyList<string> Phases
        {
            get
            {
                lock (_gate)
                    return _phases.ToArray();
            }
        }

        public void Report(string? phase)
        {
            if (phase is null)
                return;
            lock (_gate)
                _phases.Add(phase);
        }
    }
}
