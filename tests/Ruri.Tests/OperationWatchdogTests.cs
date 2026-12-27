using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Freeze/hang audit regressions for the single-operation owner: operations never run on the
/// caller thread, progress flows to the owner, stalls are reported, and a stop that never
/// completes cannot wedge the plugin.
/// </summary>
public sealed class OperationWatchdogTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task TryStart_NeverRunsTheSynchronousPrefixOnTheCaller()
    {
        var controller = new PluginOperationController(watchdog: ManualOptions(new ManualClock()));
        using var prefixGate = new ManualResetEventSlim(false);
        using var prefixDone = new ManualResetEventSlim(false);
        var entered = NewSignal();

        Assert.True(controller.TryStart("plan check", _ =>
        {
            entered.TrySetResult();
            // A slow synchronous prefix (import, preflight, cached solve) used to block the
            // ImGui frame that started the operation until it reached its first real await.
            prefixGate.Wait(TestTimeout);
            prefixDone.Set();
            return Task.CompletedTask;
        }));

        // Inline execution would only return after the prefix gave up waiting.
        Assert.False(prefixDone.IsSet);
        await entered.Task.WaitAsync(TestTimeout);
        Assert.True(controller.IsRunning);
        Assert.False(prefixDone.IsSet);

        prefixGate.Set();
        Assert.True(controller.BeginShutdownAndWait(TestTimeout));
    }

    [Fact]
    public async Task StopRequestedBeforeThePoolStarts_StillRunsTheDelegateWithACancelledToken()
    {
        var controller = new PluginOperationController(watchdog: ManualOptions(new ManualClock()));
        var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);

        Assert.True(controller.TryStart("init", async token =>
        {
            release.Wait(TestTimeout);
            observed.TrySetResult(token.IsCancellationRequested);
            await Task.Yield();
            token.ThrowIfCancellationRequested();
        }));
        controller.Cancel();
        release.Set();

        // Operations that publish their own terminal state must always get to run.
        Assert.True(await observed.Task.WaitAsync(TestTimeout));
        await WaitUntilAsync(() => !controller.IsRunning);
    }

    [Fact]
    public async Task ProgressReportsFlowFromContinuationsToTheStatus()
    {
        var clock = new ManualClock();
        var controller = new PluginOperationController(watchdog: ManualOptions(clock));
        var reported = NewSignal();
        var release = NewSignal();

        Assert.True(controller.TryStart("order", async token =>
        {
            await Task.Yield();
            await Task.Run(() => OperationProgress.Report("订单步骤 1/2：制作"), token);
            clock.Advance(TimeSpan.FromSeconds(3));
            reported.TrySetResult();
            await release.Task.WaitAsync(token);
        }));

        await reported.Task.WaitAsync(TestTimeout);
        var status = controller.GetStatus();
        Assert.NotNull(status);
        Assert.Equal("order", status!.Name);
        Assert.Equal("订单步骤 1/2：制作", status.Phase);
        Assert.Equal(TimeSpan.FromSeconds(3), status.SinceLastProgress);
        Assert.False(status.IsStopping);
        Assert.False(status.IsStalled);

        release.TrySetResult();
        Assert.True(controller.BeginShutdownAndWait(TestTimeout));
        Assert.Null(controller.GetStatus());
    }

    [Fact]
    public void ProgressOutsideAnOperation_IsANoOpAndSinkFailuresAreSwallowed()
    {
        OperationProgress.Report("没有任务");
        OperationProgress.Touch();
        Assert.Null(OperationProgress.Current);

        using (OperationProgress.Enter(new ThrowingSink()))
        {
            OperationProgress.Report("会抛出异常的接收器");
            OperationProgress.Touch();
        }

        Assert.Null(OperationProgress.Current);
    }

    [Fact]
    public async Task NoProgress_WarnsOncePerThresholdMultiple_AndProgressRearms()
    {
        var clock = new ManualClock();
        var stalls = new ConcurrentQueue<PluginOperationStatus>();
        var options = ManualOptions(clock) with
        {
            StallWarningThreshold = () => TimeSpan.FromMinutes(10),
            OnStalled = stalls.Enqueue,
        };
        var controller = new PluginOperationController(watchdog: options);
        var started = NewSignal();
        var progress = NewSignal();
        var progressed = NewSignal();
        var release = NewSignal();

        Assert.True(controller.TryStart("fishing", async token =>
        {
            OperationProgress.Report("钓鱼：等待咬钩");
            started.TrySetResult();
            await progress.Task.WaitAsync(token);
            OperationProgress.Report("钓鱼：物品 1/3");
            progressed.TrySetResult();
            await release.Task.WaitAsync(token);
        }));
        await started.Task.WaitAsync(TestTimeout);

        clock.Advance(TimeSpan.FromMinutes(9));
        controller.EvaluateWatchdog();
        Assert.Empty(stalls);

        clock.Advance(TimeSpan.FromMinutes(1));
        controller.EvaluateWatchdog();
        controller.EvaluateWatchdog();
        var first = Assert.Single(stalls);
        Assert.True(first.IsStalled);
        Assert.Equal("钓鱼：等待咬钩", first.Phase);
        Assert.True(controller.GetStatus()!.IsStalled);

        clock.Advance(TimeSpan.FromMinutes(10));
        controller.EvaluateWatchdog();
        Assert.Equal(2, stalls.Count);

        progress.TrySetResult();
        await progressed.Task.WaitAsync(TestTimeout);
        Assert.False(controller.GetStatus()!.IsStalled);
        clock.Advance(TimeSpan.FromMinutes(9));
        controller.EvaluateWatchdog();
        Assert.Equal(2, stalls.Count);
        clock.Advance(TimeSpan.FromMinutes(1));
        controller.EvaluateWatchdog();
        Assert.Equal(3, stalls.Count);

        // The watchdog only diagnoses; it never cancels work.
        Assert.True(controller.IsRunning);
        Assert.False(controller.IsStopping);
        release.TrySetResult();
        Assert.True(controller.BeginShutdownAndWait(TestTimeout));
    }

    [Fact]
    public async Task StopThatNeverCompletes_IsForceReleasedAfterTheGracePeriod()
    {
        var clock = new ManualClock();
        var abandoned = new ConcurrentQueue<PluginOperationStatus>();
        var exited = new TaskCompletionSource<AbandonedOperationInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupCalls = 0;
        var options = ManualOptions(clock) with
        {
            StopGracePeriod = TimeSpan.FromSeconds(45),
            OnAbandoned = abandoned.Enqueue,
            OnAbandonedExited = info => exited.TrySetResult(info),
        };
        var controller = new PluginOperationController(
            onUnhandledException: null,
            onCancel: () => Interlocked.Increment(ref cleanupCalls),
            watchdog: options);
        var entered = NewSignal();
        var zombieRelease = NewSignal();

        // A provider wait that ignores its cancellation token (the bug class this protects).
        Assert.True(controller.TryStart("gather", async _ =>
        {
            OperationProgress.Report("采集：等待 GatherBuddy");
            entered.TrySetResult();
            await zombieRelease.Task;
        }));
        await entered.Task.WaitAsync(TestTimeout);

        controller.Cancel();
        Assert.True(controller.IsStopping);
        Assert.Equal(1, cleanupCalls);
        Assert.Equal(TimeSpan.Zero, controller.GetStatus()!.SinceStopRequested);

        clock.Advance(TimeSpan.FromSeconds(44));
        controller.EvaluateWatchdog();
        Assert.True(controller.IsRunning);
        Assert.Empty(abandoned);

        clock.Advance(TimeSpan.FromSeconds(1));
        controller.EvaluateWatchdog();
        var released = Assert.Single(abandoned);
        Assert.Equal("采集：等待 GatherBuddy", released.Phase);
        Assert.True(released.IsStopping);
        Assert.False(controller.IsRunning);
        Assert.False(controller.IsStopping);
        Assert.Equal(1, controller.LiveAbandonedOperationCount);
        var info = controller.LastAbandonedOperation;
        Assert.NotNull(info);
        Assert.Equal("gather", info!.Name);
        Assert.False(info.HasExited);

        // The plugin is no longer wedged: a new operation can start immediately.
        var second = NewSignal();
        Assert.True(controller.TryStart("next", _ =>
        {
            second.TrySetResult();
            return Task.CompletedTask;
        }));
        await second.Task.WaitAsync(TestTimeout);
        await WaitUntilAsync(() => !controller.IsRunning);

        zombieRelease.TrySetResult();
        var exitInfo = await exited.Task.WaitAsync(TestTimeout);
        Assert.True(exitInfo.HasExited);
        await WaitUntilAsync(() => controller.LiveAbandonedOperationCount == 0);
        Assert.True(controller.LastAbandonedOperation!.HasExited);
    }

    [Fact]
    public async Task HealthyStop_IsNeverAbandoned()
    {
        var clock = new ManualClock();
        var abandoned = 0;
        var options = ManualOptions(clock) with
        {
            OnAbandoned = _ => Interlocked.Increment(ref abandoned),
        };
        var controller = new PluginOperationController(watchdog: options);
        var entered = NewSignal();

        Assert.True(controller.TryStart("craft", async token =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }));
        await entered.Task.WaitAsync(TestTimeout);

        controller.Cancel();
        await WaitUntilAsync(() => !controller.IsRunning);
        clock.Advance(TimeSpan.FromMinutes(5));
        controller.EvaluateWatchdog();

        Assert.Equal(0, abandoned);
        Assert.Null(controller.LastAbandonedOperation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OperationFailures_AlwaysReleaseOwnership(bool throwSynchronously)
    {
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new PluginOperationController(
            (_, ex) => reported.TrySetResult(ex),
            watchdog: ManualOptions(new ManualClock()));

        Assert.True(controller.TryStart("failing", throwSynchronously
            ? _ => throw new InvalidOperationException("sync failure")
            : async _ =>
            {
                await Task.Yield();
                throw new InvalidOperationException("async failure");
            }));

        var exception = await reported.Task.WaitAsync(TestTimeout);
        Assert.IsType<InvalidOperationException>(exception);
        await WaitUntilAsync(() => !controller.IsRunning);
        Assert.True(controller.TryStart("after failure", _ => Task.CompletedTask));
        await WaitUntilAsync(() => !controller.IsRunning);
    }

    [Fact]
    public async Task NullTask_IsReportedAndReleased()
    {
        var reported = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new PluginOperationController(
            (_, ex) => reported.TrySetResult(ex),
            watchdog: ManualOptions(new ManualClock()));

        Assert.True(controller.TryStart("null", _ => null!));

        Assert.IsType<InvalidOperationException>(await reported.Task.WaitAsync(TestTimeout));
        await WaitUntilAsync(() => !controller.IsRunning);
    }

    [Fact]
    public async Task WatchdogCallbackFailures_DoNotEscapeOrWedgeTheOperation()
    {
        var clock = new ManualClock();
        var reported = 0;
        var options = ManualOptions(clock) with
        {
            StallWarningThreshold = () => throw new InvalidOperationException("bad config"),
            OnStalled = _ => throw new InvalidOperationException("logger failed"),
        };
        var controller = new PluginOperationController(
            (_, _) => Interlocked.Increment(ref reported),
            watchdog: options);
        var entered = NewSignal();
        var release = NewSignal();

        Assert.True(controller.TryStart("op", async token =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        }));
        await entered.Task.WaitAsync(TestTimeout);

        // A throwing threshold falls back to the 10-minute default.
        clock.Advance(PluginOperationWatchdogOptions.DefaultStallWarningThreshold);
        controller.EvaluateWatchdog();
        Assert.Equal(1, reported);
        Assert.True(controller.IsRunning);

        release.TrySetResult();
        Assert.True(controller.BeginShutdownAndWait(TestTimeout));
    }

    [Fact]
    public void DefaultWatchdogValues_AreGenerous()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), PluginOperationWatchdogOptions.DefaultStallWarningThreshold);
        Assert.True(PluginOperationWatchdogOptions.DefaultStopGracePeriod >= TimeSpan.FromSeconds(30));
        Assert.True(PluginOperationWatchdogOptions.DefaultEvaluationInterval <= TimeSpan.FromSeconds(10));
    }

    private static PluginOperationWatchdogOptions ManualOptions(ManualClock clock) => new()
    {
        TimeProvider = clock,
        EvaluationInterval = Timeout.InfiniteTimeSpan,
    };

    private static TaskCompletionSource NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow + TestTimeout;
        while (!predicate())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for controller state.");
            await Task.Delay(10);
        }
    }

    private sealed class ThrowingSink : IOperationProgressSink
    {
        public void Report(string? phase) => throw new InvalidOperationException("sink failed");
    }
}

/// <summary>Deterministic monotonic clock for watchdog tests (no real waiting).</summary>
internal sealed class ManualClock : TimeProvider
{
    private static readonly DateTimeOffset Origin = new(2026, 10, 13, 0, 0, 0, TimeSpan.Zero);
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    public override DateTimeOffset GetUtcNow() => Origin + TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

    public void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
}
