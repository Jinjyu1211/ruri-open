using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Interfaces;
namespace Ruri.Core.Models;

/// <summary>
/// A production plan: a sequence of steps to fulfill orders.
/// </summary>
public sealed record Plan
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public List<PlanStep> Steps { get; init; } = [];
    public PlanStatus Status { get; set; } = PlanStatus.Pending;
}

public sealed record PlanStep
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public StepType Type { get; init; }
    public uint ItemId { get; init; }
    /// <summary>
    /// Number of operations to execute. For a craft this is the craft count, not the number
    /// of result items. For gather and purchase steps it is the number of items.
    /// </summary>
    public int Quantity { get; init; }

    /// <summary>Total item units supplied by the step, including recipe yield.</summary>
    public int OutputQuantity { get; init; }
    public bool RequireHq { get; init; }
    public bool Collectable { get; init; }
    /// <summary>Minimum requested collectability for constrained gathering; zero uses provider defaults.</summary>
    public int MinimumCollectability { get; init; }
    public uint RecipeId { get; init; }
    public MaterialSourceType Source { get; init; } = MaterialSourceType.Unknown;
    public GatheringSourceKind GatheringKind { get; init; } = GatheringSourceKind.Land;
    public string? FishingPresetName { get; init; }
    public int MaxUnitPrice { get; init; }
    /// <summary>Selected same-data-center world for a MarketBoard purchase.</summary>
    public uint MarketWorldId { get; init; }
    public string? MarketWorldName { get; init; }
    /// <summary>
    /// Explicit acquisition alternatives authorized by planning. All options default to false;
    /// executors must never infer quality or gathering fallbacks from provider error text.
    /// </summary>
    public MaterialFallbackPolicy FallbackPolicy { get; init; } = new();
    public StepStatus Status { get; set; } = StepStatus.Pending;

    /// <summary>
    /// Set by the orchestrator when the next step also gathers, so a gather step goes straight
    /// on to the next node instead of returning home in between.
    /// </summary>
    public bool MoreGatheringFollows { get; set; }

    /// <summary>
    /// Units an interrupted gather step has already put in the bag, as observed by the orchestrator;
    /// the step resumes for the rest.
    /// </summary>
    public int AlreadyGathered { get; set; }

    /// <summary>Set by the orchestrator when pending gathering is on timed nodes (see GatherExecutionRequest.Schedule).</summary>
    public Ruri.Core.Integrations.GatherSchedule? GatherSchedule { get; set; }

    /// <summary>Set by the orchestrator while other gather steps are still pending (see GatherExecutionRequest.MayDefer).</summary>
    public bool MayDefer { get; set; }

    /// <summary>When the soonest other pending gather step can start (see GatherExecutionRequest.OtherGatherReadyAt).</summary>
    public DateTimeOffset? OtherGatherReadyAt { get; set; }

    /// <summary>
    /// When this gather step's node is next up, as last checked by the orchestrator (null when
    /// unknown or up now). Shown in the progress overlay as a countdown.
    /// </summary>
    public DateTimeOffset? GatherableAt { get; set; }
    public string? FailureReason { get; set; }
}

public sealed record PurchaseConfirmationItem
{
    public uint ItemId { get; init; }
    public int Quantity { get; init; }
    public bool RequireHq { get; init; }
    public MaterialSourceType Source { get; init; }
    public int MaxUnitPrice { get; init; }
    public uint MarketWorldId { get; init; }
    public string? MarketWorldName { get; init; }
}

public sealed record PurchaseConfirmationSummary
{
    public IReadOnlyList<PurchaseConfirmationItem> Items { get; init; }
        = Array.Empty<PurchaseConfirmationItem>();

    public bool IsRequired => Items.Count > 0;

    public static PurchaseConfirmationSummary FromPlan(Plan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new PurchaseConfirmationSummary
        {
            Items = plan.Steps
                .Where(step => step.Type == StepType.Purchase)
                .Select(step => new PurchaseConfirmationItem
                {
                    ItemId = step.ItemId,
                    Quantity = step.OutputQuantity > 0 ? step.OutputQuantity : step.Quantity,
                    RequireHq = step.RequireHq,
                    Source = step.Source,
                    MaxUnitPrice = step.MaxUnitPrice,
                    MarketWorldId = step.MarketWorldId,
                    MarketWorldName = step.MarketWorldName,
                })
                .ToArray(),
        };
    }
}

public sealed record MaterialFallbackPolicy
{
    /// <summary>HQ market acquisition may retry as NQ only when quality was proven.</summary>
    public bool AllowNqMarketPurchase { get; init; }

    /// <summary>The HQ solver proved the final requested quality from NQ materials.</summary>
    public bool NqQualityProven { get; init; }

    /// <summary>The remaining NQ deficit may be fulfilled through the gathering executor.</summary>
    public bool AllowGather { get; init; }

    /// <summary>Land gathering or fishing executor selected from current client item data.</summary>
    public GatheringSourceKind GatheringKind { get; init; } = GatheringSourceKind.None;

    /// <summary>Optional same-data-center target for a proven NQ market retry.</summary>
    public MarketPurchaseTarget? NqMarketTarget { get; init; }
}

public enum PlanStatus
{
    Pending,
    InProgress,
    Completed,
    Failed,
    Cancelled,
}

public enum StepType
{
    Craft,
    Gather,
    Fisher,
    Purchase,
    TravelToCraftArea,
    SwitchJob,
    Repair,
    EquipGear,
    Desynth,
    QuickSynth,
    Retainer,
}

public enum StepStatus
{
    Pending,
    InProgress,
    Completed,
    Failed,
    Skipped,
    Deferred,
    Unsupported,
}
