using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Ruri.Tests;

public sealed class PluginDataInitializerTests
{
    [Fact]
    public async Task FailedAttemptCanRetryAndBecomeReady()
    {
        var operations = new PluginOperationController();
        var attempts = 0;
        var initializer = new PluginDataInitializer(
            operations,
            _ => ++attempts == 1
                ? Task.FromException(new InvalidOperationException("sheet failed"))
                : Task.CompletedTask);

        Assert.True(initializer.TryStartOrRetry());
        await WaitUntilAsync(() => initializer.Snapshot.State == PluginDataInitializationState.Failed
            && !operations.IsRunning);
        Assert.Equal("sheet failed", initializer.Snapshot.ErrorMessage);
        Assert.True(initializer.Snapshot.CanRetry);

        Assert.True(initializer.TryStartOrRetry());
        await WaitUntilAsync(() => initializer.Snapshot.State == PluginDataInitializationState.Ready
            && !operations.IsRunning);
        Assert.Equal(2, initializer.Snapshot.Attempt);
        Assert.Null(initializer.Snapshot.ErrorMessage);
    }

    [Fact]
    public async Task RunningAndReadyStatesRejectDuplicateStarts()
    {
        var operations = new PluginOperationController();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initializer = new PluginDataInitializer(operations, _ => release.Task);

        Assert.True(initializer.TryStartOrRetry());
        Assert.Equal(PluginDataInitializationState.Running, initializer.Snapshot.State);
        Assert.False(initializer.TryStartOrRetry());
        release.SetResult();
        await WaitUntilAsync(() => initializer.Snapshot.State == PluginDataInitializationState.Ready
            && !operations.IsRunning);
        Assert.False(initializer.TryStartOrRetry());
    }

    [Fact]
    public async Task CancelledAttemptCanRetry()
    {
        var operations = new PluginOperationController();
        var attempts = 0;
        var initializer = new PluginDataInitializer(
            operations,
            async cancellationToken =>
            {
                if (++attempts == 1)
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            });

        Assert.True(initializer.TryStartOrRetry());
        operations.Cancel();
        await WaitUntilAsync(() => initializer.Snapshot.State == PluginDataInitializationState.Cancelled
            && !operations.IsRunning);
        Assert.True(initializer.Snapshot.CanRetry);

        Assert.True(initializer.TryStartOrRetry());
        await WaitUntilAsync(() => initializer.Snapshot.State == PluginDataInitializationState.Ready
            && !operations.IsRunning);
        Assert.Equal(2, initializer.Snapshot.Attempt);
    }

    [Fact]
    public async Task BusyOperationDoesNotMutateInitializationState()
    {
        var operations = new PluginOperationController();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(operations.TryStart("other", _ => release.Task));
        var initializer = new PluginDataInitializer(operations, _ => Task.CompletedTask);

        Assert.False(initializer.TryStartOrRetry());
        Assert.Equal(PluginDataInitializationState.NotStarted, initializer.Snapshot.State);
        Assert.Equal(0, initializer.Snapshot.Attempt);

        release.SetResult();
        await WaitUntilAsync(() => !operations.IsRunning);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!predicate())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for initializer state.");
            await Task.Delay(10);
        }
    }
}
