using System.Collections.Generic;
using System.Threading.Tasks;
using Ruri.Core.Models;

namespace Ruri.Core.Interfaces;

/// <summary>
/// Expands a high-level order into sub-orders including material requirements.
/// Default: local Lumina-based expansion.
/// Alternative: Lisbeth remote service (Needs Authorized Service).
/// </summary>
public interface IOrderExpander
{
    /// <summary>
    /// Expand an order into sub-orders with material dependencies.
    /// </summary>
    /// <param name="order">The order to expand.</param>
    /// <param name="inventory">Current inventory snapshot for deficit calculation.</param>
    /// <returns>Expanded order tree with material requirements.</returns>
    Task<ExpansionResult> ExpandAsync(Order order, InventorySnapshot inventory)
        => ExpandAsync(order, inventory, RecipeSelectionContext.Unrestricted);

    /// <summary>
    /// Expand an order while constraining automatic recipe selection to a crafting-job context.
    /// Explicit recipe IDs remain authoritative.
    /// </summary>
    Task<ExpansionResult> ExpandAsync(
        Order order,
        InventorySnapshot inventory,
        RecipeSelectionContext selectionContext);

    /// <summary>
    /// Expand several orders against one consumable inventory ledger. This prevents the same
    /// stack from satisfying more than one order.
    /// </summary>
    Task<ExpansionResult> ExpandAsync(IReadOnlyList<Order> orders, InventorySnapshot inventory)
        => ExpandAsync(orders, inventory, RecipeSelectionContext.Unrestricted);

    /// <summary>
    /// Expand several orders against one ledger with a shared crafting-job selection context.
    /// Implementations must honor the context for every root and recursive dependency.
    /// </summary>
    Task<ExpansionResult> ExpandAsync(
        IReadOnlyList<Order> orders,
        InventorySnapshot inventory,
        RecipeSelectionContext selectionContext);
}

public sealed record ExpansionResult
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public List<ExpandedSubOrder> SubOrders { get; init; } = [];
}

public sealed record ExpandedSubOrder
{
    public uint ItemId { get; init; }
    public int Quantity { get; init; }

    /// <summary>Number of recipe executions required for a craft source.</summary>
    public int CraftCount { get; init; }

    /// <summary>Number of item units produced by the planned craft executions.</summary>
    public int ProducedQuantity { get; init; }
    public bool RequireHq { get; init; }
    public bool Collectable { get; init; }
    public bool QuickSynth { get; init; }
    public uint? RecipeId { get; init; }
    public MaterialSourceType Source { get; init; }
    public GatheringSourceKind GatheringKind { get; init; } = GatheringSourceKind.Land;
    public string? FishingPresetName { get; init; }
    public int MaxUnitPrice { get; init; }
    public uint MarketWorldId { get; init; }
    public string? MarketWorldName { get; init; }
    public MaterialFallbackPolicy FallbackPolicy { get; init; } = new();
    public List<ExpandedSubOrder> Dependencies { get; init; } = [];
}
