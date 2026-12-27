using System;
using System.Collections.Generic;
using Ruri.Core.Execution;
using Ruri.Core.Models;

namespace Ruri.Ui.Policy;

/// <summary>One material of the craft the overlay is tracking: what is held vs. what the remaining crafts use.</summary>
internal sealed record TaskOverlayMaterial(uint ItemId, string Name, int Have, int Needed)
{
    public bool IsShort => Have < Needed;
}

public enum TaskOverlayLineState
{
    Pending,
    Current,
    Done,
    Failed,
}

/// <summary>One item step of the running order: how many it delivers and how many are in so far.</summary>
internal sealed record TaskOverlayOrderLine(
    uint ItemId,
    string Name,
    StepType StepType,
    bool Hq,
    int Have,
    int Needed,
    TaskOverlayLineState State,
    DateTimeOffset? GatherableAt = null)
{
    public int Missing => Math.Max(0, Needed - Have);

    /// <summary>"N 分钟后可采" while the line's timed node is not up yet, else null.</summary>
    public string? WaitLabel(DateTimeOffset now)
    {
        if (State is TaskOverlayLineState.Done or TaskOverlayLineState.Failed || GatherableAt is not { } at)
            return null;
        var left = at - now;
        if (left <= TimeSpan.Zero)
            return null;
        return left < TimeSpan.FromMinutes(1)
            ? $"{Math.Max(1, (int)Math.Ceiling(left.TotalSeconds))} 秒后可采"
            : $"{(int)Math.Ceiling(left.TotalMinutes)} 分钟后可采";
    }
}

/// <summary>Everything the task overlay draws for one frame, computed without ImGui.</summary>
internal sealed record TaskOverlayModel(
    string Title,
    string? Activity,
    string? StepLabel,
    StepType? StepType,
    string? ItemName,
    bool HasItemProgress,
    int Obtained,
    int Target,
    int Remaining,
    int? CraftsRemaining,
    IReadOnlyList<TaskOverlayMaterial> Materials,
    IReadOnlyList<TaskOverlayOrderLine>? OrderLines = null)
{
    /// <summary>Every item step of the whole order (empty when the plan is unknown).</summary>
    public IReadOnlyList<TaskOverlayOrderLine> Lines => OrderLines ?? Array.Empty<TaskOverlayOrderLine>();

    public string RemainingText => Remaining > 0
        ? $"还差 {Remaining} {TaskOverlayPolicy.Unit(StepType)}"
        : "已达到目标数量";
}

/// <summary>
/// Pure model for the small always-on-top task overlay: what ruri is doing right now and how
/// far the current fishing / gathering / crafting step is from its target.
/// </summary>
internal static class TaskOverlayPolicy
{
    /// <summary>Background housekeeping that is not a user task and never shows the overlay.</summary>
    private static readonly HashSet<string> HousekeepingOperations = new(StringComparer.Ordinal)
    {
        "game data initialization",
        "integration probe",
    };

    public static bool ShouldShow(bool enabled, PluginOperationStatus? status)
        => enabled
           && status is { Kind: PluginOperationKind.Execution } running
           && !HousekeepingOperations.Contains(running.Name);

    /// <summary>Steps whose result is an item count the overlay can track in the inventory.</summary>
    public static bool TracksItemCount(StepType type) => type is
        Core.Models.StepType.Craft or Core.Models.StepType.QuickSynth or Core.Models.StepType.Gather
        or Core.Models.StepType.Fisher or Core.Models.StepType.Purchase;

    public static string Unit(StepType? type) => type == Core.Models.StepType.Fisher ? "条" : "个";

    public static TaskOverlayModel Build(
        PluginOperationStatus status,
        ActiveStepInfo? active,
        Func<uint, (int Total, int Hq)> itemCount,
        Func<uint, string> itemName,
        Func<uint, CraftRecipe?> recipe)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(itemCount);
        ArgumentNullException.ThrowIfNull(itemName);
        ArgumentNullException.ThrowIfNull(recipe);

        var title = UiText.OperationName(status.Name);
        var phase = status.IsStopping ? "正在停止…" : status.Phase;
        if (active is null)
            return new TaskOverlayModel(title, phase, null, null, null, false, 0, 0, 0, null, []);

        var step = active.Step;
        // The orchestrator's own "订单步骤 i/N：…物品 <id>" phase duplicates the step line below.
        if (!status.IsStopping && phase is not null && phase.StartsWith("订单步骤", StringComparison.Ordinal))
            phase = null;

        var stepLabel = $"{UiText.PlanStep(step.Type)} · 第 {active.StepIndex + 1}/{active.StepCount} 步";
        var name = itemName(step.ItemId);
        var orderLines = BuildOrderLines(active, itemCount, itemName);
        if (!TracksItemCount(step.Type))
            return new TaskOverlayModel(title, phase, stepLabel, step.Type, name, false, 0, 0, 0, null, [], orderLines);

        var current = ActiveStepInfo.CountFor(step, itemCount(step.ItemId));
        var obtained = active.Obtained(current);
        var remaining = active.Remaining(current);

        int? craftsRemaining = null;
        var materials = new List<TaskOverlayMaterial>();
        if (step.Type is Core.Models.StepType.Craft or Core.Models.StepType.QuickSynth
            && step.RecipeId != 0
            && recipe(step.RecipeId) is { } craft)
        {
            var crafts = (remaining + Math.Max(1, craft.AmountResult) - 1) / Math.Max(1, craft.AmountResult);
            craftsRemaining = crafts;
            foreach (var (ingredientId, perCraft) in craft.Ingredients)
            {
                if (ingredientId == 0 || perCraft <= 0)
                    continue;
                materials.Add(new TaskOverlayMaterial(
                    ingredientId,
                    itemName(ingredientId),
                    itemCount(ingredientId).Total,
                    perCraft * crafts));
            }
        }

        return new TaskOverlayModel(
            title,
            phase,
            stepLabel,
            step.Type,
            name,
            true,
            obtained,
            active.TargetCount,
            remaining,
            craftsRemaining,
            materials,
            orderLines);
    }

    /// <summary>
    /// The whole order's item steps in plan order: finished steps count as delivered, the running
    /// step shows its live progress, later steps are still to do.
    /// </summary>
    public static IReadOnlyList<TaskOverlayOrderLine> BuildOrderLines(
        ActiveStepInfo active,
        Func<uint, (int Total, int Hq)> itemCount,
        Func<uint, string> itemName)
    {
        ArgumentNullException.ThrowIfNull(active);
        if (active.PlanSteps is not { Count: > 0 } steps)
            return Array.Empty<TaskOverlayOrderLine>();

        var lines = new List<TaskOverlayOrderLine>(steps.Count);
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (!TracksItemCount(step.Type) || step.ItemId == 0)
                continue;
            var needed = step.OutputQuantity > 0 ? step.OutputQuantity : step.Quantity;
            if (needed <= 0)
                continue;

            TaskOverlayLineState state;
            int have;
            if (ReferenceEquals(step, active.Step) || i == active.StepIndex)
            {
                state = TaskOverlayLineState.Current;
                have = active.Obtained(ActiveStepInfo.CountFor(step, itemCount(step.ItemId)));
            }
            else if (step.Status is StepStatus.Completed or StepStatus.Skipped)
            {
                state = TaskOverlayLineState.Done;
                have = needed;
            }
            else if (step.Status is StepStatus.Failed or StepStatus.Unsupported)
            {
                state = TaskOverlayLineState.Failed;
                have = 0;
            }
            else
            {
                state = i < active.StepIndex ? TaskOverlayLineState.Done : TaskOverlayLineState.Pending;
                have = state == TaskOverlayLineState.Done ? needed : Math.Min(needed, step.AlreadyGathered);
            }

            lines.Add(new TaskOverlayOrderLine(
                step.ItemId,
                itemName(step.ItemId),
                step.Type,
                step.RequireHq,
                have,
                needed,
                state,
                step.Type == StepType.Gather ? step.GatherableAt : null));
        }

        return lines;
    }
}
