using System;
using System.Collections.Generic;
namespace Ruri.Core.Models;

/// <summary>
/// Represents a single production order.
/// </summary>
public sealed record Order
{
    /// <summary>Unique order identifier within a session.</summary>
    public Guid Id { get; init; } = Guid.NewGuid();

    /// <summary>Target item ID (Lumina Item.RowId).</summary>
    public uint ItemId { get; init; }

    /// <summary>Required quantity.</summary>
    public int Quantity { get; init; }

    /// <summary>Whether the item must be High Quality.</summary>
    public bool Hq { get; init; }

    /// <summary>Whether this is a collectable craft.</summary>
    public bool Collectable { get; init; }

    /// <summary>Whether to use Quick Synthesis.</summary>
    public bool QuickSynth { get; init; }

    /// <summary>User-facing name (optional, for display).</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Whether to skip if enough already in inventory.</summary>
    public bool SkipIfEnough { get; init; }

    /// <summary>
    /// Optional recipe selection for items with multiple recipes. A missing value lets the
    /// planner choose deterministically from all candidates.
    /// </summary>
    public uint? PreferredRecipeId { get; init; }

    /// <summary>
    /// Acquisition backend requested by an imported order. Automatic is used by the native
    /// order format; legacy Lisbeth source types are preserved instead of being guessed.
    /// </summary>
    public OrderSourceIntent SourceIntent { get; init; } = OrderSourceIntent.Automatic;

    /// <summary>Unused; kept so that older orders still load.</summary>
    public string? FishingPresetName { get; init; }

    /// <summary>
    /// Optional crafting class/job required by a legacy Lisbeth source type.
    /// </summary>
    public uint? PreferredClassJobId { get; init; }

    /// <summary>
    /// Optional per-item acquisition overrides for direct and recursive materials.
    /// Unknown means automatic selection; only non-unknown values are persisted by the UI.
    /// </summary>
    public IReadOnlyDictionary<uint, MaterialSourceType> MaterialSourceOverrides { get; init; }
        = new Dictionary<uint, MaterialSourceType>();

    /// <summary>
    /// Materials the user pinned to "gather": the whole requirement is gathered and bag stock
    /// of them is not counted against it. Planner-chosen gather sources are not listed here,
    /// so they still use bag stock first.
    /// </summary>
    public IReadOnlyCollection<uint> FreshGatherMaterialIds { get; init; } = [];

    /// <summary>
    /// "Use bag items first" switched off: every gatherable material is gathered and every
    /// craftable material crafted in full, ignoring bag stock; buy-only materials still use it.
    /// </summary>
    public bool FreshMaterials { get; init; }

    /// <summary>
    /// Per-material quality requirements. True requires HQ inventory/acquisition; false
    /// explicitly permits NQ. Missing entries are selected by the HQ planning policy.
    /// </summary>
    public IReadOnlyDictionary<uint, bool> MaterialQualityOverrides { get; init; }
        = new Dictionary<uint, bool>();

    /// <summary>
    /// Maximum unit price used for MarketBoard material purchases. Zero selects the lowest
    /// available listing without imposing a price ceiling.
    /// </summary>
    public int MaxUnitPrice { get; init; }

    /// <summary>
    /// Per-item MarketBoard ceilings for recursive materials. This takes precedence over
    /// <see cref="MaxUnitPrice"/> and prevents unrelated materials from sharing one limit.
    /// </summary>
    public IReadOnlyDictionary<uint, int> MaterialMaxUnitPrices { get; init; }
        = new Dictionary<uint, int>();

    /// <summary>
    /// Same-data-center market worlds selected by the price optimizer. Entries are keyed
    /// logically by item and quality because NQ and HQ depth can live on different worlds.
    /// </summary>
    public IReadOnlyList<MarketPurchaseTarget> MaterialMarketTargets { get; init; }
        = [];

    /// <summary>
    /// Planner-authorized runtime alternatives for market materials. Missing entries deny all
    /// fallbacks, preserving fail-closed behavior for imported/manual orders.
    /// </summary>
    public IReadOnlyDictionary<uint, MaterialFallbackPolicy> MaterialFallbackPolicies { get; init; }
        = new Dictionary<uint, MaterialFallbackPolicy>();

    /// <summary>Current execution status.</summary>
    public OrderStatus Status { get; set; } = OrderStatus.Pending;

    /// <summary>Result after execution.</summary>
    public OrderResult Result { get; set; } = OrderResult.None;
}

public enum OrderSourceIntent
{
    Automatic,
    Craft,
    Gather,
    Fisher,
    /// <summary>Purchase source executed through the configured market/vendor adapter.</summary>
    Purchase,
}

public enum OrderStatus
{
    Pending,
    Expanding,
    Planning,
    Executing,
    Completed,
    Failed,
    Cancelled,
    Deferred,
    Unsupported,
    NeedsAuthorizedService,
}

public enum OrderResult
{
    None,
    Success,
    PartialSuccess,
    Failed,
    Cancelled,
    Unsupported,
    NeedsAuthorizedService,
}
