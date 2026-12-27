namespace Ruri.Core.Models;

/// <summary>
/// The single same-data-center world selected for one market-board item/quality pair.
/// The world is carried through serialized orders so execution never has to guess from
/// a later, potentially different Universalis snapshot.
/// </summary>
public sealed record MarketPurchaseTarget
{
    public uint ItemId { get; init; }
    public bool Hq { get; init; }
    public uint WorldId { get; init; }
    public string WorldName { get; init; } = string.Empty;
}
