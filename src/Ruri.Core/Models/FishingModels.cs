using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Models;

public sealed record FishLocationQuery
{
    public FishLocationQuery(uint itemId, bool preferBestCurrentWindow = true)
    {
        if (itemId == 0)
            throw new ArgumentOutOfRangeException(nameof(itemId), "Fish itemId must be positive.");

        ItemId = itemId;
        PreferBestCurrentWindow = preferBestCurrentWindow;
    }

    public uint ItemId { get; }
    public bool PreferBestCurrentWindow { get; }
}

public sealed record FishingWorldPosition(
    float X,
    float Y,
    float Z,
    float Rotation,
    string Source = "Unknown")
{
    public FishingPositionKind Kind { get; init; } = FishingPositionKind.Unknown;
}

/// <summary>What a fishing world position stands for, which decides how navigation treats it.</summary>
public enum FishingPositionKind
{
    Unknown,

    /// <summary>A recorded place where a player stood and fished (rotation = facing).</summary>
    Stand,

    /// <summary>A spearfishing node position.</summary>
    Node,

    /// <summary>The spot's map marker: centre of the water at height 0.</summary>
    Marker,
}

public sealed record FishingWindowSnapshot(
    DateTimeOffset? Start,
    DateTimeOffset? End,
    bool IsActive);

public sealed record FishSpotSnapshot(
    uint SpotId,
    string Name,
    uint TerritoryId,
    uint MapId,
    float MapX,
    float MapY,
    float Radius,
    uint ClosestAetheryteId,
    string ClosestAetheryteName,
    IReadOnlyList<FishingWorldPosition> WorldPositions,
    FishingWindowSnapshot? Window)
{
    public string TerritoryName { get; init; } = string.Empty;
    public bool HasWorldPosition => WorldPositions.Count > 0;
}

public sealed record FishLocationSnapshot(
    uint ItemId,
    string Name,
    uint InitialBaitId,
    string InitialBaitName,
    FishSpotSnapshot? BestSpot,
    IReadOnlyList<FishSpotSnapshot> Spots)
{
    public bool HasWorldPosition => Spots.Any(spot => spot.HasWorldPosition);

    /// <summary>Other baits the plan uses (predator fish for Fisher's Intuition).</summary>
    public IReadOnlyList<uint> AdditionalBaitIds { get; init; } = [];
}

public readonly record struct FishLocationResult(
    bool Success,
    FishLocationSnapshot? Snapshot,
    string? Detail)
{
    public static FishLocationResult Available(FishLocationSnapshot snapshot)
        => new(true, snapshot, null);

    public static FishLocationResult Unavailable(string detail)
        => new(false, null, detail);
}

/// <summary>
/// Runtime options for one fishing execution. <see cref="FishingSpotId"/> is kept for
/// diagnostics only. <see cref="InitialBaitId"/> is the bait the built-in fisher keeps on when
/// it has no catch facts for the fish. <see cref="HookActionOverride"/> replaces every hook action
/// on a wanted bite (Cosmic Exploration's 华丽提钩); 0 keeps normal hooking.
/// </summary>
public sealed record FishingExecutionOptions(
    string? PresetName = null,
    TimeSpan? Timeout = null,
    uint FishingSpotId = 0,
    MaterialSourceType BaitSource = MaterialSourceType.Vendor,
    int BaitMaxUnitPrice = 0,
    uint InitialBaitId = 0,
    uint HookActionOverride = 0)
{
    /// <summary>Collector's Glove on or off; null = on for every fish that can be a collectable.</summary>
    public bool? Collectable { get; init; }

    /// <summary>Collectables below this are let go; 0 keeps all.</summary>
    public int MinimumCollectability { get; init; }

    /// <summary>Stops when only this many bag slots are left; 0 = fish on.</summary>
    public int MinimumFreeSlots { get; init; }
}
