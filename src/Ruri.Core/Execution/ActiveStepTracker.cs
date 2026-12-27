using System.Collections.Generic;
using System;
using System.Threading;
using Ruri.Core.Models;

namespace Ruri.Core.Execution;

/// <summary>The plan step an orchestrator is currently executing, as published for the UI.</summary>
/// <param name="Step">The executing step (read-only use only).</param>
/// <param name="StepIndex">Zero-based position of the step in its plan.</param>
/// <param name="StepCount">Number of steps in the plan.</param>
/// <param name="BaselineCount">
/// Inventory count of the step item when the step started, HQ-only when the step requires HQ.
/// Progress is the live count minus this baseline.
/// </param>
/// <param name="StartedAtUtc">When the step was dispatched.</param>
public sealed record ActiveStepInfo(
    PlanStep Step,
    int StepIndex,
    int StepCount,
    int BaselineCount,
    DateTimeOffset StartedAtUtc,
    IReadOnlyList<PlanStep>? PlanSteps = null)
{
    /// <summary>Item units the step must deliver (recipe yield included for crafts).</summary>
    public int TargetCount => Step.OutputQuantity > 0 ? Step.OutputQuantity : Step.Quantity;

    /// <summary>Units obtained so far for a live <paramref name="currentCount"/>, clamped to the target.</summary>
    public int Obtained(int currentCount) => Math.Clamp(currentCount - BaselineCount, 0, TargetCount);

    /// <summary>Units still missing for a live <paramref name="currentCount"/>.</summary>
    public int Remaining(int currentCount) => Math.Max(0, TargetCount - Obtained(currentCount));

    /// <summary>Counts an inventory entry the same way the baseline was counted.</summary>
    public static int CountFor(PlanStep step, (int Total, int Hq) count)
        => step.RequireHq ? count.Hq : count.Total;
}

/// <summary>
/// Thread-safe publication point for the step an orchestrator is executing. The orchestrator
/// writes from the operation flow; UI readers poll <see cref="Current"/> every frame.
/// </summary>
public sealed class ActiveStepTracker
{
    private ActiveStepInfo? _current;

    public ActiveStepInfo? Current => Volatile.Read(ref _current);

    public void Begin(ActiveStepInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        Volatile.Write(ref _current, info);
    }

    /// <summary>Clears the published step if it is still <paramref name="step"/>.</summary>
    public void End(PlanStep step)
    {
        var current = Volatile.Read(ref _current);
        if (current != null && ReferenceEquals(current.Step, step))
            Interlocked.CompareExchange(ref _current, null, current);
    }

    public void Clear() => Volatile.Write(ref _current, null);
}
