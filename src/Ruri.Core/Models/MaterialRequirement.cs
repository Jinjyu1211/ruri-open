using System;
namespace Ruri.Core.Models;

/// <summary>
/// Represents a material requirement for a crafting plan.
/// </summary>
public sealed record MaterialRequirement
{
    public uint ItemId { get; init; }
    public int RequiredQuantity { get; init; }
    public int AvailableQuantity { get; init; }
    public int DeficitQuantity => Math.Max(0, RequiredQuantity - AvailableQuantity);
    public MaterialSourceType Source { get; init; } = MaterialSourceType.Unknown;
}

public enum MaterialSourceType
{
    Unknown,
    Inventory,
    Craft,
    Gather,
    Vendor,
    MarketBoard,
    Retainer,
    Unsupported,
    NeedsAuthorizedService,
    /// <summary>
    /// User choice for a craftable material: craft it, gathering every gatherable material
    /// below it fresh instead of using bag stock. Only valid as a source override; plans show
    /// the resulting steps as Craft and Gather.
    /// </summary>
    GatherThenCraft,
}
