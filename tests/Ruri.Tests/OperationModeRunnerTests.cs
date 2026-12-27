using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Modes;
using Ruri.Modes;
using Xunit;

namespace Ruri.Tests;

public sealed class OperationModeRunnerTests
{
    [Fact]
    public async Task RegistryRoutesExactOperationMode()
    {
        var orders = new RecordingModeRunner(OperationMode.Orders);
        var developer = new RecordingModeRunner(OperationMode.Developer);
        var registry = new OperationModeRunnerRegistry([orders, developer]);

        var result = await registry.RunAsync(
            OperationMode.Developer,
            new OperationModeRequest("[]"));

        Assert.True(result.Success);
        Assert.Equal(0, orders.CallCount);
        Assert.Equal(1, developer.CallCount);
    }

    [Fact]
    public async Task PerpetualOrdersBuildsFreshExecutionForEveryCycle()
    {
        var calls = new List<string>();
        var runner = new PerpetualOrdersModeRunner(
            (json, _) =>
            {
                calls.Add(json);
                return Task.FromResult(OperationModeResult.Completed());
            },
            PerpetualOrdersOptions.Immediate);

        var result = await runner.RunAsync(
            new OperationModeRequest("original", MaxCycles: 3));

        Assert.True(result.Success);
        Assert.Equal(3, result.CompletedCycles);
        Assert.Equal(["original", "original", "original"], calls);
    }

    [Fact]
    public async Task PerpetualOrdersWaitIsCancellable()
    {
        using var cancellation = new CancellationTokenSource();
        var enteredDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new PerpetualOrdersModeRunner(
            (_, _) => Task.FromResult(OperationModeResult.Completed()),
            new PerpetualOrdersOptions(
                TimeSpan.FromMinutes(1),
                TimeSpan.FromMinutes(1),
                (_, token) =>
                {
                    enteredDelay.TrySetResult();
                    return Task.Delay(Timeout.InfiniteTimeSpan, token);
                }));

        var execution = runner.RunAsync(
            new OperationModeRequest("[]"),
            cancellation.Token);
        await enteredDelay.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
    }

    [Fact]
    public async Task PerpetualOrdersUsesBoundedBackoffAfterFailures()
    {
        var delays = new List<TimeSpan>();
        var runner = new PerpetualOrdersModeRunner(
            (_, _) => Task.FromResult(OperationModeResult.Failed("failure")),
            new PerpetualOrdersOptions(
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(4),
                (delay, _) =>
                {
                    delays.Add(delay);
                    return Task.CompletedTask;
                }));

        var result = await runner.RunAsync(
            new OperationModeRequest("[]", MaxCycles: 4));

        Assert.False(result.Success);
        Assert.Equal(
            [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)],
            delays);
    }

    [Fact]
    public async Task PerpetualOrdersDoesNotRetryIndeterminateFailure()
    {
        var calls = 0;
        var delays = 0;
        var runner = new PerpetualOrdersModeRunner(
            (_, _) =>
            {
                calls++;
                return Task.FromResult(OperationModeResult.Failed(
                    "Indeterminate: purchase command may still be running",
                    canRetry: false));
            },
            new PerpetualOrdersOptions(
                TimeSpan.Zero,
                TimeSpan.Zero,
                (_, _) =>
                {
                    delays++;
                    return Task.CompletedTask;
                }));

        var result = await runner.RunAsync(new OperationModeRequest("[]", MaxCycles: 3));

        Assert.False(result.Success);
        Assert.False(result.CanRetry);
        Assert.Equal(1, calls);
        Assert.Equal(0, delays);
    }

    [Fact]
    public async Task OrdersExecutesExactlyOneImmutableSnapshot()
    {
        string? received = null;
        var runner = new OrdersModeRunner((json, _) =>
        {
            received = json;
            return Task.FromResult(OperationModeResult.Completed());
        });

        var result = await runner.RunAsync(new OperationModeRequest("snapshot"));

        Assert.True(result.Success);
        Assert.Equal("snapshot", received);
    }

    [Fact]
    public async Task DeveloperRunsConfiguredDiagnosticProbe()
    {
        var calls = 0;
        var runner = new DeveloperModeRunner(_ =>
        {
            calls++;
            return Task.FromResult("all probes complete");
        });

        var result = await runner.RunAsync(new OperationModeRequest(""));

        Assert.True(result.Success);
        Assert.Equal("all probes complete", result.Detail);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task UnavailableModeReportsConcreteReason()
    {
        var runner = new UnavailableOperationModeRunner(
            OperationMode.Leveling,
            "quest and turn-in adapters are not validated");

        var result = await runner.RunAsync(new OperationModeRequest(""));

        Assert.False(result.Success);
        Assert.Contains("not validated", result.Detail, StringComparison.Ordinal);
    }

    private sealed class RecordingModeRunner(OperationMode mode) : IOperationModeRunner
    {
        public OperationMode Mode => mode;
        public int CallCount { get; private set; }

        public Task<OperationModeResult> RunAsync(
            OperationModeRequest request,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(OperationModeResult.Completed());
        }
    }
}
