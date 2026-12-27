using System;

namespace Ruri.Core.Models;

/// <summary>
/// Crafting stats last observed for one character on one crafting job (ClassJob 8–15).
/// Stats are only readable for the current job, so these snapshots let planning estimate
/// recipes of other jobs. Since 2026-10-25 they are recorded without the food/medicine buffs
/// active at the time (<see cref="IsBaseStats"/>); older snapshots may include them. Consumers
/// treat them as estimates; the per-craft preflight always uses live stats.
/// </summary>
public sealed class CrafterStatsSnapshot
{
    /// <summary>Content ID of the character the stats belong to (alts have their own).</summary>
    public ulong CharacterId { get; set; }

    public uint ClassJobId { get; set; }
    public int Level { get; set; }
    public int Craftsmanship { get; set; }
    public int Control { get; set; }
    public int CraftingPoints { get; set; }
    public bool UnlockedManipulation { get; set; }
    public bool Specialist { get; set; }

    /// <summary>
    /// True when the stats exclude food/medicine buffs. False for snapshots persisted before
    /// buffs were removed, which may or may not include them.
    /// </summary>
    public bool IsBaseStats { get; set; }

    /// <summary>
    /// True when the stats were summed from a saved gear set instead of read live. A live
    /// observation always replaces an estimate, never the other way round.
    /// </summary>
    public bool IsGearsetEstimate { get; set; }

    public DateTimeOffset ObservedAtUtc { get; set; }

    public bool IsUsable => CharacterId != 0 && IsCrafterJob(ClassJobId)
        && Level > 0 && Craftsmanship > 0 && Control > 0 && CraftingPoints > 0;

    public static bool IsCrafterJob(uint classJobId) => classJobId is >= 8 and <= 15;

    public CrafterStatsSnapshot Clone() => (CrafterStatsSnapshot)MemberwiseClone();

    /// <summary>Same stats (the observation time is ignored).</summary>
    public bool HasSameStats(CrafterStatsSnapshot other)
        => other.CharacterId == CharacterId
           && other.ClassJobId == ClassJobId
           && other.Level == Level
           && other.Craftsmanship == Craftsmanship
           && other.Control == Control
           && other.CraftingPoints == CraftingPoints
           && other.UnlockedManipulation == UnlockedManipulation
           && other.Specialist == Specialist
           && other.IsBaseStats == IsBaseStats
           && other.IsGearsetEstimate == IsGearsetEstimate;
}

/// <summary>Which collectable turn-in tier a collectable craft aims for.</summary>
public enum CollectableTierPreference
{
    /// <summary>The highest tier the preflight can guarantee (most rewards).</summary>
    Highest,

    /// <summary>The lowest turn-in tier only (shortest route, fastest crafting).</summary>
    Lowest,
}
