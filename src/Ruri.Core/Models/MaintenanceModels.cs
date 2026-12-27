using System;
using System.Collections.Generic;

namespace Ruri.Core.Models;

public sealed record RepairStatusSnapshot(
    int MinimumDurabilityPercent,
    int DarkMatterCount,
    bool CanSelfRepair,
    bool CanNpcRepair,
    string? Detail = null)
{
    public static RepairStatusSnapshot Unavailable(string detail)
        => new(-1, 0, false, false, detail);
}

public sealed record MateriaExtractionCandidate(
    uint ItemId,
    string? ItemName,
    string Container,
    short Slot,
    int SpiritbondPercent,
    int MateriaCount);

public sealed record MateriaExtractionStatusSnapshot(
    IReadOnlyList<MateriaExtractionCandidate> Candidates,
    int FreeInventorySlots,
    bool IsUnlocked,
    string? Detail = null)
{
    public static MateriaExtractionStatusSnapshot Unavailable(string detail)
        => new(Array.Empty<MateriaExtractionCandidate>(), -1, false, detail);
}

/// <summary>
/// A deliberately explicit exchange target.  The target addon must already be open;
/// this prevents accidentally talking to an unrelated shop when a vendor transition
/// races the automation.
/// </summary>
public sealed record ExchangeTarget
{
    public string AddonName { get; init; } = "Shop";
    public uint ListNodeId { get; init; }
    public int ListIndex { get; init; }
    public int Quantity { get; init; } = 1;
    public uint OutputItemId { get; init; }
    public int ExpectedOutputPerExchange { get; init; } = 1;
    public string? TargetName { get; init; }
    public bool ConfirmYesNo { get; init; } = true;
    public string? Description { get; init; }
}

public sealed record ExchangeStatusSnapshot(
    string? AddonName,
    int Completed,
    int Requested,
    bool IsBusy,
    string? Detail = null)
{
    public static ExchangeStatusSnapshot Idle { get; } = new(null, 0, 0, false);
}
