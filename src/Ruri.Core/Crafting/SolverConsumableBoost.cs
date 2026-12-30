using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Models;

namespace Ruri.Core.Crafting;

/// <summary>
/// Food/medicine bonus resolved for the offline solver preview.
/// </summary>
public sealed record SolverConsumableBoost(
    PlayerCraftingStats BaseStats,
    CraftingConsumableCandidate? Food,
    CraftingConsumableCandidate? Medicine,
    PlayerCraftingStats EffectiveStats,
    bool BaseStatsKnown)
{
    public bool IsEmpty => Food is null && Medicine is null;

    /// <summary>Short Chinese description, e.g. "椒麻鳗鱼 HQ + 魔匠药液 HQ".</summary>
    public string Describe()
        => IsEmpty
            ? "不使用食物/药酒"
            : string.Join(" + ", new[] { Food, Medicine }
                .Where(candidate => candidate is not null)
                .Select(candidate => candidate!.Name + (candidate.IsHq ? " HQ" : " NQ")));
}

/// <summary>
/// Resolves the solver's simulatable food/medicine bonuses from the full Lumina catalog.
/// Bonuses are always computed from unbuffed base stats: a buff already active in game is
/// replaced by the simulated choice rather than stacked on top of it.
/// </summary>
public static class SolverConsumableResolver
{
    public static SolverConsumableBoost Resolve(
        GameState state,
        IReadOnlyList<CraftingConsumableCandidate>? catalog,
        CraftingConsumablePreference? foodPreference,
        CraftingConsumablePreference? medicinePreference)
        => Resolve(
            state.BaseCraftingStats,
            new PlayerCraftingStats(state.Craftsmanship, state.Control, state.MaxCraftingPoints),
            catalog,
            foodPreference,
            medicinePreference);

    public static SolverConsumableBoost Resolve(
        PlayerCraftingStats? baseStats,
        PlayerCraftingStats currentStats,
        IReadOnlyList<CraftingConsumableCandidate>? catalog,
        CraftingConsumablePreference? foodPreference,
        CraftingConsumablePreference? medicinePreference)
    {
        var known = baseStats is not null;
        var effectiveBase = baseStats ?? currentStats;
        if (catalog is null || catalog.Count == 0)
            return new SolverConsumableBoost(effectiveBase, null, null, effectiveBase, known);

        var food = CraftingConsumableSelector.Select(catalog, CraftingConsumableKind.Food, effectiveBase, foodPreference);
        var medicine = CraftingConsumableSelector.Select(catalog, CraftingConsumableKind.Medicine, effectiveBase, medicinePreference);
        // No simulated bonus means keep the live stats (including whatever buff is active).
        var effective = food is null && medicine is null
            ? currentStats
            : CraftingConsumableCalculator.Apply(effectiveBase, food, medicine);
        return new SolverConsumableBoost(effectiveBase, food, medicine, effective, known);
    }
}
