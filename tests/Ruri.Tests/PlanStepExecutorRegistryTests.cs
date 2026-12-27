using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class PlanStepExecutorRegistryTests
{
    [Fact]
    public async Task ExecuteAsync_RoutesToExecutorRegisteredForExactStepType()
    {
        var craft = new RecordingExecutor(StepType.Craft);
        var gather = new RecordingExecutor(StepType.Gather);
        var registry = new PlanStepExecutorRegistry([craft, gather]);
        var step = new PlanStep { Type = StepType.Gather, ItemId = 42, Quantity = 3 };

        var result = await registry.ExecuteAsync(step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Null(craft.LastStep);
        Assert.Same(step, gather.LastStep);
    }

    [Fact]
    public void Constructor_RejectsDuplicateStepTypeRegistration()
    {
        var error = Assert.Throws<ArgumentException>(() => new PlanStepExecutorRegistry(
        [
            new RecordingExecutor(StepType.Craft),
            new RecordingExecutor(StepType.Craft),
        ]));

        Assert.Contains(nameof(StepType.Craft), error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsStepWithoutRegisteredExecutor()
    {
        var registry = new PlanStepExecutorRegistry([]);

        var result = await registry.ExecuteAsync(new PlanStep { Type = StepType.QuickSynth });

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Contains(nameof(StepType.QuickSynth), result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_PropagatesCancellationToExecutor()
    {
        var executor = new RecordingExecutor(StepType.Purchase);
        var registry = new PlanStepExecutorRegistry([executor]);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.ExecuteAsync(
            new PlanStep { Type = StepType.Purchase },
            cancellation.Token));

        Assert.True(executor.ObservedCancellation);
    }

    private sealed class RecordingExecutor(params StepType[] supportedTypes) : IPlanStepExecutor
    {
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = supportedTypes;

        public PlanStep? LastStep { get; private set; }

        public bool ObservedCancellation { get; private set; }

        public Task<PlanStepExecutionResult> ExecuteAsync(
            PlanStep step,
            CancellationToken cancellationToken = default)
        {
            LastStep = step;
            ObservedCancellation = cancellationToken.IsCancellationRequested;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(PlanStepExecutionResult.Completed("recorded"));
        }
    }
}
