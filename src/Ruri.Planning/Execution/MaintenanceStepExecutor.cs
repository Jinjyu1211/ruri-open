using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Automation;
using Ruri.Core.Execution;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Planning.Execution;

/// <summary>
/// Bridges maintenance operations into the same serialized plan-step pipeline as craft,
/// gather and purchase.  It intentionally does not claim an inventory increase: repair and
/// equipment steps are complete only when their adapter reports a confirmed result.
/// </summary>
public sealed class MaintenanceStepExecutor : IPlanStepExecutor
{
    private readonly IRepairService _repair;
    private readonly IEquipmentService _equipment;
    private readonly IDesynthesisService? _desynthesis;

    public MaintenanceStepExecutor(
        IRepairService repair,
        IEquipmentService equipment,
        IDesynthesisService? desynthesis = null)
    {
        _repair = repair ?? throw new ArgumentNullException(nameof(repair));
        _equipment = equipment ?? throw new ArgumentNullException(nameof(equipment));
        _desynthesis = desynthesis;
    }

    public IReadOnlyCollection<StepType> SupportedStepTypes { get; } =
        [StepType.Repair, StepType.EquipGear, StepType.Desynth];

    public async Task<PlanStepExecutionResult> ExecuteAsync(
        PlanStep step,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(step);

        AutomationResult result = step.Type switch
        {
            StepType.Repair => await _repair.RepairAsync(cancellationToken: cancellationToken).ConfigureAwait(false),
            StepType.EquipGear => await _equipment.EquipOptimalAsync(cancellationToken).ConfigureAwait(false),
            StepType.Desynth when _desynthesis is not null => await _desynthesis.DesynthAsync(
                step.ItemId,
                Math.Max(1, step.Quantity),
                cancellationToken).ConfigureAwait(false),
            StepType.Desynth => AutomationResult.Rejected("分解功能不可用。"),
            _ => AutomationResult.Rejected($"不支持的维护步骤 {step.Type}。"),
        };

        return result.Disposition switch
        {
            AutomationDisposition.Completed => PlanStepExecutionResult.Completed(result.Detail),
            AutomationDisposition.Cancelled => PlanStepExecutionResult.Cancelled(result.Detail),
            AutomationDisposition.Rejected => PlanStepExecutionResult.Rejected(result.Detail ?? "维护操作被拒绝。"),
            _ => PlanStepExecutionResult.Indeterminate(result.Detail ?? "维护结果无法确认。"),
        };
    }
}
