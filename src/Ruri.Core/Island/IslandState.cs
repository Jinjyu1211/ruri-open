using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Island;

/// <param name="Level">Usable level, counted from 1; 0 = not built or not finished yet. An upgrade keeps the old level usable.</param>
public sealed record IslandBuilding(int Slot, int PlaceId, int Level, bool UnderConstruction, int HoursLeft)
{
    /// <summary>Finished, but the player has not confirmed it at the board.</summary>
    public bool AwaitsConfirmation => UnderConstruction && HoursLeft == 0;

    /// <summary>
    /// From the client's bytes. The client itself calls a building usable when it has a place and either is not
    /// under construction or has a level above 0: the byte is the level being built, counted from 0.
    /// </summary>
    public static IslandBuilding FromClient(int slot, byte place, byte level, bool underConstruction, byte hours)
        => place == 0 ? new IslandBuilding(slot, 0, 0, false, 0)
            : new IslandBuilding(slot, place, underConstruction ? level : level + 1, underConstruction, underConstruction ? hours : 0);
}

public sealed record IslandGranaryState(int Slot, int AreaId, int DaysLeft, int RarePouchId, int RareCount, IReadOnlyDictionary<int, int> Normal)
{
    /// <summary>Something waits to be collected. A new expedition is refused until it is.</summary>
    public bool HasResources => RareCount > 0 || Normal.Values.Any(static n => n > 0);
}

public sealed record IslandFarmSlot(int Slot, int SeedPouchId, int Growth, int Water, int Yield, bool UnderCare);

public sealed record IslandAnimalState(int Slot, int KindId, int Food, int Mood, bool UnderCare, int Leavings1, int Leavings2, bool ManualLeavings);

/// <summary>What the cycle in progress still brings: products (id → count) and groove that has not started yet.</summary>
public sealed record IslandToday(IReadOnlyDictionary<int, int> Output, int GrooveToCome);

/// <summary>
/// One read-only look at the island. A part that could not be read or did not pass its checks is null
/// (or empty) and named in <see cref="Problems"/>; the planners then leave that part out.
/// </summary>
public sealed record IslandState(
    bool InSanctuary,
    int Rank,
    uint Experience,
    int Progress,
    int VillageLevel,
    int Landmarks,
    IReadOnlyList<IslandBuilding> Workshops,
    IReadOnlyList<IslandBuilding> Granaries,
    int? Day,
    int? Groove,
    IReadOnlyList<int>? RestDays,
    int? Popularity,
    int? NextPopularity,
    IReadOnlyDictionary<int, (IslandSupply Supply, IslandDemandShift Shift)>? Board,
    IReadOnlyDictionary<int, int>? Pouch,
    int FarmLevel,
    int PastureLevel,
    int? FarmSlots,
    int? PastureSlots,
    IReadOnlyList<IslandFarmSlot>? Farm,
    IReadOnlyList<IslandAnimalState>? Animals,
    IReadOnlyList<IslandGranaryState>? GranaryRuns,
    (float X, float Z)? Position,
    IReadOnlyList<string> Problems)
{
    /// <summary>Null when the schedule of the running cycle could not be read.</summary>
    public IslandToday? Today { get; init; }

    public static IslandState Unavailable(string reason) => new(
        false, 0, 0, 0, 0, 0, [], [], null, null, null, null, null, null, null, 0, 0, null, null, null, null, null, null, [reason]);
}

/// <summary>Checks on raw client values. Anything out of range is refused as a whole.</summary>
public static class IslandStateChecks
{
    /// <summary>
    /// The supply board: one byte per product, supply in the upper half and demand shift in the lower.
    /// Null when any real product is out of range or the whole board is empty (not loaded yet).
    /// </summary>
    public static IReadOnlyDictionary<int, (IslandSupply Supply, IslandDemandShift Shift)>? Board(
        ReadOnlySpan<byte> raw,
        IEnumerable<int> productIds)
    {
        ArgumentNullException.ThrowIfNull(productIds);
        var board = new Dictionary<int, (IslandSupply, IslandDemandShift)>();
        var any = false;
        foreach (var id in productIds)
        {
            if (id < 0 || id >= raw.Length)
                return null;
            var value = raw[id];
            var supply = value >> 4;
            var shift = value & 0xF;
            if (supply > 4 || shift > 4)
                return null;
            any |= value != 0;
            board[id] = ((IslandSupply)supply, (IslandDemandShift)shift);
        }

        return any ? board : null;
    }

    /// <summary>
    /// The four rest days, ascending: two of this season (0-6), then two of the next (7-13). The client keeps each
    /// pair in the order it got them, and all zero until the workshop window was opened (null then).
    /// </summary>
    public static IReadOnlyList<int>? RestDays(ReadOnlySpan<byte> raw)
        => raw.Length == 4 && raw[0] <= 6 && raw[1] <= 6 && raw[0] != raw[1]
            && raw[2] is >= 7 and <= 13 && raw[3] is >= 7 and <= 13 && raw[2] != raw[3]
            ? [Math.Min(raw[0], raw[1]), Math.Max(raw[0], raw[1]), Math.Min(raw[2], raw[3]), Math.Max(raw[2], raw[3])]
            : null;
}
