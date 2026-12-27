using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Models;

namespace Ruri.Core.Execution;

public enum PlanStepExecutionDisposition
{
    Rejected,
    Completed,
    Cancelled,
    Indeterminate,
}

public readonly record struct PlanStepExecutionResult(
    PlanStepExecutionDisposition Disposition,
    string? Detail = null,
    bool? InventoryRequireHq = null,
    bool Deferred = false,
    int OutputSpent = 0)
{
    // OutputSpent: copies of the step's own item the step used up itself (a crafter eating the food it is making,
    // 2026-11-29 椒麻鳗鱼 HQ): the inventory check expects that many fewer.

    /// <summary>Stopped early (possibly with part of it done); run the rest after the other queued work.</summary>
    public static PlanStepExecutionResult Defer(string detail)
        => new(PlanStepExecutionDisposition.Rejected, detail, null, Deferred: true);

    public static PlanStepExecutionResult Rejected(string detail)
        => new(PlanStepExecutionDisposition.Rejected, detail);

    public static PlanStepExecutionResult Completed(
        string? detail = null,
        bool? inventoryRequireHq = null,
        int outputSpent = 0)
        => new(PlanStepExecutionDisposition.Completed, detail, inventoryRequireHq, OutputSpent: outputSpent);

    public static PlanStepExecutionResult Cancelled(string? detail = null)
        => new(PlanStepExecutionDisposition.Cancelled, detail);

    public static PlanStepExecutionResult Indeterminate(string detail)
        => new(PlanStepExecutionDisposition.Indeterminate, detail);
}

public interface IPlanStepExecutor
{
    IReadOnlyCollection<StepType> SupportedStepTypes { get; }

    /// <summary>
    /// Cheap, read-only readiness check before any plan step is dispatched. Report only
    /// prerequisites that earlier steps cannot satisfy (for example an unavailable action map).
    /// Per-step game-state and inventory checks still belong to ExecuteAsync.
    /// </summary>
    string? UnavailableReason => null;

    Task<PlanStepExecutionResult> ExecuteAsync(
        PlanStep step,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Read-only readiness probe the plan check runs for step types it cannot simulate (for
/// example purchases through an external provider). Returns the user-facing reason when the
/// step could not run right now, or null when it is ready. Sends no game or provider action.
/// </summary>
public interface IPlanStepReadinessProbe
{
    Task<string?> CheckReadinessAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Readiness that differs by a step's material source (Omni Toolbox enables its market board
/// and NPC shop modules separately). The plan check probes once per executor and source.
/// </summary>
public interface IPlanStepSourceReadinessProbe
{
    Task<string?> CheckReadinessAsync(
        MaterialSourceType source,
        CancellationToken cancellationToken = default);
}

public interface IPlanStepBatchExecutor
{
    Task<PlanStepExecutionResult> BeginBatchAsync(
        IReadOnlyList<PlanStep> steps,
        CancellationToken cancellationToken = default);

    Task<PlanStepExecutionResult> CompleteBatchAsync(
        CancellationToken cancellationToken = default);
}

public interface IPlanStepExecutorRegistry
{
    bool TryGetExecutor(StepType stepType, out IPlanStepExecutor executor);

    Task<PlanStepExecutionResult> ExecuteAsync(
        PlanStep step,
        CancellationToken cancellationToken = default);
}

public sealed class PlanStepExecutorRegistry : IPlanStepExecutorRegistry
{
    private readonly IReadOnlyDictionary<StepType, IPlanStepExecutor> _executors;

    public PlanStepExecutorRegistry(IEnumerable<IPlanStepExecutor> executors)
    {
        ArgumentNullException.ThrowIfNull(executors);

        var registered = new Dictionary<StepType, IPlanStepExecutor>();
        foreach (var executor in executors)
        {
            ArgumentNullException.ThrowIfNull(executor);
            ArgumentNullException.ThrowIfNull(executor.SupportedStepTypes);

            foreach (var stepType in executor.SupportedStepTypes)
            {
                if (!registered.TryAdd(stepType, executor))
                {
                    throw new ArgumentException(
                        $"A plan-step executor is already registered for {stepType}.",
                        nameof(executors));
                }
            }
        }

        _executors = registered;
    }

    public bool TryGetExecutor(StepType stepType, out IPlanStepExecutor executor)
        => _executors.TryGetValue(stepType, out executor!);

    public Task<PlanStepExecutionResult> ExecuteAsync(
        PlanStep step,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(step);

        return TryGetExecutor(step.Type, out var executor)
            ? executor.ExecuteAsync(step, cancellationToken)
            : Task.FromResult(PlanStepExecutionResult.Rejected(
                $"没有能执行“{step.Type}”步骤的模块。"));
    }
}
