using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Ruri.Adapters.Dalamud;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// The gate blocks a pool thread while the framework thread services a read. During plugin
/// unload the framework thread is busy running Dispose, so every waiting reader must be
/// released immediately with its fail-closed value.
/// </summary>
public sealed class FrameworkThreadGateTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(4);

    [Fact]
    public void FrameworkThreadReads_RunInline()
    {
        var framework = new QueuedFramework { IsInFrameworkUpdateThread = true };

        var value = FrameworkThreadGate.Read(framework, () => 42, _ => -1);

        Assert.Equal(42, value);
        Assert.Equal(0, framework.Dispatches);
    }

    [Fact]
    public void ServicedOffThreadRead_ReturnsTheValue()
    {
        var framework = new QueuedFramework { CompleteImmediately = true };

        var value = FrameworkThreadGate.Read(framework, () => 7, _ => -1);

        Assert.Equal(7, value);
        Assert.Equal(1, framework.Dispatches);
    }

    [Fact]
    public async Task Shutdown_ReleasesBlockedReadersImmediatelyWithTheFailClosedValue()
    {
        // The framework never services the queued read, exactly like Dispose blocking it.
        var framework = new QueuedFramework();
        string? reason = null;
        var read = Task.Run(() => FrameworkThreadGate.Read(
            framework,
            () => "game state",
            failure =>
            {
                reason = failure;
                return "fail-closed";
            }));
        await framework.Dispatched.Task.WaitAsync(TestTimeout);

        var started = DateTime.UtcNow;
        FrameworkThreadGateLifetime.BeginShutdown(framework);
        var value = await read.WaitAsync(TestTimeout);

        Assert.Equal("fail-closed", value);
        Assert.Contains("正在卸载", reason, StringComparison.Ordinal);
        // Without the shutdown signal this waited the full 5-second read timeout.
        Assert.True(DateTime.UtcNow - started < FrameworkThreadGate.ReadTimeout);
        Assert.True(FrameworkThreadGate.IsShuttingDown(framework));
    }

    [Fact]
    public void AfterShutdown_OffThreadReadsFailClosedWithoutQueuing()
    {
        var framework = new QueuedFramework { CompleteImmediately = true };
        FrameworkThreadGateLifetime.BeginShutdown(framework);

        var value = FrameworkThreadGate.Read(framework, () => 1, _ => -1);

        Assert.Equal(-1, value);
        Assert.Equal(0, framework.Dispatches);
    }

    [Fact]
    public void AfterShutdown_FrameworkThreadReadsStillRunInline()
    {
        var framework = new QueuedFramework { IsInFrameworkUpdateThread = true };
        FrameworkThreadGateLifetime.BeginShutdown(framework);

        Assert.Equal(3, FrameworkThreadGate.Read(framework, () => 3, _ => -1));
    }

    [Fact]
    public void ShutdownIsScopedToOneFrameworkInstance()
    {
        var unloading = new QueuedFramework();
        var other = new QueuedFramework { CompleteImmediately = true };
        FrameworkThreadGateLifetime.BeginShutdown(unloading);

        Assert.Equal(5, FrameworkThreadGate.Read(other, () => 5, _ => -1));
        Assert.False(FrameworkThreadGate.IsShuttingDown(other));
    }

    [Fact]
    public void DispatcherCancellation_FailsClosedInsteadOfThrowingCancellation()
    {
        var framework = new QueuedFramework { CancelImmediately = true };

        var value = FrameworkThreadGate.Read(framework, () => 1, _ => -1);

        Assert.Equal(-1, value);
    }

    [Fact]
    public void ReadExceptions_AreRethrownUnchanged()
    {
        var framework = new QueuedFramework { CompleteImmediately = true };

        Assert.Throws<InvalidOperationException>(() => FrameworkThreadGate.Read<int>(
            framework,
            () => throw new InvalidOperationException("read failed"),
            _ => -1));
    }

    private sealed class QueuedFramework : IFramework
    {
        private int _dispatches;

        public bool IsInFrameworkUpdateThread { get; set; }
        public bool CompleteImmediately { get; init; }
        public bool CancelImmediately { get; init; }
        public int Dispatches => Volatile.Read(ref _dispatches);
        public TaskCompletionSource Dispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<TResult> RunOnFrameworkThread<TResult>(Func<TResult> function)
        {
            Interlocked.Increment(ref _dispatches);
            Dispatched.TrySetResult();
            if (CancelImmediately)
                return Task.FromCanceled<TResult>(new CancellationToken(canceled: true));
            if (!CompleteImmediately)
                return new TaskCompletionSource<TResult>().Task;
            try
            {
                return Task.FromResult(function());
            }
            catch (Exception ex)
            {
                return Task.FromException<TResult>(ex);
            }
        }

        public Task<TResult> Run<TResult>(Func<TResult> function, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task Run(Action action, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
