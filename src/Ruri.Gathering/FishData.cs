using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Gathering;

/// <summary>One fishing spot of a fish, in plain values (no engine types).</summary>
public sealed record FishSpotInfo(
    uint SpotId,
    string Name,
    uint TerritoryId,
    string TerritoryName,
    uint MapId,
    int IntegralX,
    int IntegralY,
    int Radius,
    uint AetheryteId,
    string AetheryteName,
    IReadOnlyList<Vector3> RecordedPositions,
    Vector3? MapMarkerPosition)
{
    /// <summary>Where to stand to fish this spot (line fishing), best first; empty when unknown.</summary>
    public IReadOnlyList<Data.FishingStandPoint> StandPoints { get; init; } = [];

    /// <summary>Next (or current) window in which the fish bites here; null when not computed.</summary>
    public Data.UptimeWindow? Window { get; init; }
}

public enum FishBite { Unknown, Weak, Strong, Legendary }

public enum FishHookSet { Unknown, Precise, Powerful }

public enum FishLure { None, Ambitious, Modest }

/// <summary>
/// Where and with what to catch a fish. Fishing itself is done elsewhere. Catch fields default
/// to Unknown/empty when the fish database has no entry.
/// </summary>
public sealed record FishInfo(
    uint ItemId,
    string Name,
    uint InitialBaitId,
    string InitialBaitName,
    FishSpotInfo? BestSpot,
    IReadOnlyList<FishSpotInfo> Spots)
{
    public FishBite Bite { get; init; }

    public FishHookSet HookSet { get; init; }

    /// <summary>Fish to catch and mooch in order, after the initial bait, before the target.</summary>
    public IReadOnlyList<uint> MoochChain { get; init; } = [];

    public IReadOnlyList<(uint ItemId, int Count)> Predators { get; init; } = [];

    /// <summary>Fisher's Intuition duration granted by the predators, in seconds (0 = none).</summary>
    public int IntuitionSeconds { get; init; }

    /// <summary>True = snagging required, false = not needed, null = unknown.</summary>
    public bool? RequiresSnagging { get; init; }

    public FishLure Lure { get; init; }

    public bool IsSpearfish { get; init; }

    public bool IsCollectable { get; init; }

    /// <summary>GatherBuddyReborn SpearfishSize value: 1 small, 2 average, 3 large; 0 unknown or not a spearfish.</summary>
    public byte SpearfishSize { get; init; }

    /// <summary>GatherBuddyReborn SpearfishSpeed value (100 super slow … 600 Lyn fast); 0 unknown or not a spearfish.</summary>
    public ushort SpearfishSpeed { get; init; }
}
