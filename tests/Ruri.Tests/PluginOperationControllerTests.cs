using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Ruri.Tests;

public sealed class PluginOperationControllerTests
{
    [Fact]
    public async Task TryStart_RejectsConcurrentOperation()
    {
        var controller = new PluginOperationController();
        var entered = NewSignal();
        var release = NewSignal();

        Assert.True(controller.TryStart("dry run", async cancellationToken =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
        }));

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(controller.IsRunning);
        Assert.Equal("dry run", controller.ActiveOperationName);
        Assert.Equal(PluginOperationKind.Execution, controller.ActiveOperationKind);
        Assert.False(controller.TryStart("live craft", _ => Task.CompletedTask));

        release.TrySetResult();
        Assert.True(controller.BeginShutdownAndWait(TimeSpan.FromSeconds(2)));
        Assert.False(controller.IsRunning);
    }

    [Fact]
    public async Task Cancel_KeepsOperationRunningUntilWorkActuallyExits()
    {
        var controller = new PluginOperationController();
        var entered = NewSignal();
        var cancellationObserved = NewSignal();
        var allowExit = NewSignal();

        Assert.True(controller.TryStart("dry run", async cancellationToken =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancellationObserved.TrySetResult();
                await allowExit.Task;
            }
        }));

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        controller.Cancel();
        await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(controller.IsRunning);
        Assert.False(controller.TryStart("second operation", _ => Task.CompletedTask));

        allowExit.TrySetResult();
        Assert.True(controller.BeginShutdownAndWait(TimeSpan.FromSeconds(2)));
        Assert.False(controller.IsRunning);
    }

    [Fact]
    public async Task BeginShutdown_CancelsWaitsAndRejectsFutureWork()
    {
        var controller = new PluginOperationController();
        var entered = NewSignal();
        var exited = NewSignal();

        Assert.True(controller.TryStart("dry run", async cancellationToken =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            finally
            {
                exited.TrySetResult();
            }
        }));

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(controller.BeginShutdownAndWait(TimeSpan.FromSeconds(2)));
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(controller.IsRunning);
        Assert.False(controller.TryStart("new work", _ => Task.CompletedTask));
    }

    [Fact]
    public async Task Cancel_ReportsThrowingCancellationCallbackWithoutEscaping()
    {
        var entered = NewSignal();
        var reported = new TaskCompletionSource<Exception>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new PluginOperationController((_, ex) => reported.TrySetResult(ex));

        Assert.True(controller.TryStart("callback test", async cancellationToken =>
        {
            // Deliberately not disposed by the operation: an eager dispose can race the LIFO
            // callback walk inside Cancel() (the Task.Delay registration cancels the await,
            // whose continuation could unregister this callback before it ever runs), which
            // would nondeterministically suppress the AggregateException under test. The
            // registration's lifetime ends with the controller-owned CancellationTokenSource.
            cancellationToken.Register(
                () => throw new InvalidOperationException("callback failed"));
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }));

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        controller.Cancel();

        Assert.IsType<AggregateException>(await reported.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(controller.BeginShutdownAndWait(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Cancel_InvokesExternalCleanupEvenWhenNoOperationIsAttached()
    {
        var cleanupCalls = 0;
        var controller = new PluginOperationController(
            onUnhandledException: null,
            onCancel: () => cleanupCalls++);

        controller.Cancel();

        Assert.Equal(1, cleanupCalls);
    }

    [Fact]
    public async Task Cancel_PlanCheckDoesNotInvokeExternalCleanup()
    {
        var cleanupCalls = 0;
        var entered = NewSignal();
        var exited = NewSignal();
        var controller = new PluginOperationController(
            onUnhandledException: null,
            onCancel: () => cleanupCalls++);

        Assert.True(controller.TryStart(
            "plan check",
            PluginOperationKind.PlanCheck,
            async cancellationToken =>
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                finally
                {
                    exited.TrySetResult();
                }
            }));

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(PluginOperationKind.PlanCheck, controller.ActiveOperationKind);

        controller.Cancel();

        await exited.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(0, cleanupCalls);
    }

    [Fact]
    public async Task Cancel_ExecutionInvokesExternalCleanup()
    {
        var cleanupCalls = 0;
        var entered = NewSignal();
        var exited = NewSignal();
        var controller = new PluginOperationController(
            onUnhandledException: null,
            onCancel: () => cleanupCalls++);

        Assert.True(controller.TryStart("live craft", async cancellationToken =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            finally
            {
                exited.TrySetResult();
            }
        }));

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        controller.Cancel();

        await exited.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(1, cleanupCalls);
    }

    private static TaskCompletionSource NewSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
