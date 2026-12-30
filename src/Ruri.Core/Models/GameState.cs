using System.Collections.Generic;

namespace Ruri.Core.Models;

/// <summary>
/// Read-only snapshot of current game state.
/// Populated by the adapter layer from Dalamud services.
/// </summary>
public sealed record GameState
{
    public bool IsLoggedIn { get; init; }
    public bool IsInCombat { get; init; }
    public bool IsInCutscene { get; init; }
    public bool IsInDuty { get; init; }
    public bool IsInCrafting { get; init; }
    public bool IsPreparingToCraft { get; init; }
    public bool IsBetweenAreas { get; init; }
    public bool IsDead { get; init; }
    /// <summary>Content ID of the logged-in character (0 when unknown or logged out).</summary>
    public ulong CharacterId { get; init; }

    public uint CurrentClassJobId { get; init; }
    public int CurrentLevel { get; init; }
    public int Craftsmanship { get; init; }
    public int Control { get; init; }
    public int MaxCraftingPoints { get; init; }
    public uint TerritoryId { get; init; }
    public string? TerritoryName { get; init; }
    public int FreeInventorySlots { get; init; }
    public int GearDurabilityPercent { get; init; }
    public bool IsGathering { get; init; }
    public bool IsOccupied { get; init; }

    /// <summary>Names of the occupied condition flags that are set, for block messages.</summary>
    public string? OccupiedDetail { get; init; }

    /// <summary>
    /// Whether the player has unlocked Manipulation (level 65+ crafting trait).
    /// </summary>
    public bool UnlockedManipulation { get; init; }

    /// <summary>
    /// Whether the player is a crafting specialist for the current class. The current client
    /// does not expose this flag; adapters must use the conservative false unless a reliable
    /// source becomes available.
    /// </summary>
    public bool Specialist { get; init; }
    public bool HasEnhancedGoodCondition { get; init; }

    /// <summary>
    /// Stat bonuses of the crafting food/medicine buffs active right now; they are already
    /// included in <see cref="Craftsmanship"/>, <see cref="Control"/> and
    /// <see cref="MaxCraftingPoints"/>.
    /// </summary>
    public IReadOnlyList<Crafting.CraftingStatBonus> ActiveCraftingBonuses { get; init; } = [];

    /// <summary>
    /// False when a food/medicine buff is active whose bonuses could not be read, so the
    /// unbuffed stats are unknown.
    /// </summary>
    public bool CraftingBuffsResolved { get; init; } = true;

    /// <summary>Current crafting stats without the active food/medicine buffs (null when unknown).</summary>
    public Crafting.PlayerCraftingStats? BaseCraftingStats => CraftingBuffsResolved
        ? Crafting.CraftingConsumableCalculator.RemoveBonuses(
            new Crafting.PlayerCraftingStats(Craftsmanship, Control, MaxCraftingPoints),
            ActiveCraftingBonuses)
        : null;

    /// <summary>
    /// Returns true if no known blockers prevent crafting.
    /// </summary>
    public bool CanCraft => IsLoggedIn
        && !IsInCombat
        && !IsInCutscene
        && !IsInDuty
        && !IsInCrafting
        && !IsBetweenAreas
        && !IsDead
        && !IsGathering
        && (!IsOccupied || IsPreparingToCraft)
        && FreeInventorySlots > 0
        && GearDurabilityPercent >= Safety.SecurityGuard.MinimumGearDurabilityPercent;
}
