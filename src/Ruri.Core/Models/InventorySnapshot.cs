using System.Collections.Generic;
namespace Ruri.Core.Models;

/// <summary>
/// Snapshot of inventory state for planning purposes.
/// Populated by adapter layer, consumed by Core.
/// </summary>
public sealed record InventorySnapshot
{
    public bool IsAvailable { get; init; } = true;
    public string? UnavailableReason { get; init; }

    /// <summary>Map of ItemId -> (total count, HQ count).</summary>
    public Dictionary<uint, (int Total, int Hq)> Items { get; init; } = new();

    /// <summary>Number of empty inventory slots.</summary>
    public int EmptySlots { get; init; }

    public (int Total, int Hq) GetItemCount(uint itemId)
        => Items.TryGetValue(itemId, out var count) ? count : (0, 0);
}
