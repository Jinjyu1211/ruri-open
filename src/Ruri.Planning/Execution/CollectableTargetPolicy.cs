using System;
using System.Collections.Generic;
using Ruri.Core.Models;

namespace Ruri.Planning.Execution;

/// <summary>
/// Chooses the quality target of a collectable craft from the result item's turn-in tiers
/// (CollectablesShopRefine). The executor tries tiers from the highest down and keeps the first
/// one its preflight can guarantee; without tiers the recipe's own RequiredQuality applies.
/// </summary>
public static class CollectableTargetPolicy
{
    /// <summary>Ascending quality tiers to consider; empty unless the order asks for a collectable.</summary>
    public static IReadOnlyList<int> Tiers(CraftRecipe recipe, bool collectableOrder)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        return collectableOrder && recipe.CollectableQualityTiers.Count > 0
            ? recipe.CollectableQualityTiers
            : Array.Empty<int>();
    }

    /// <summary>
    /// Index of the first tier to try: the highest one (never above the tier accepted earlier in
    /// the step), or only the lowest one when the player prefers the shortest route.
    /// </summary>
    public static int FirstTierToTry(
        int tierCount,
        int? acceptedEarlier,
        CollectableTierPreference preference = CollectableTierPreference.Highest)
    {
        if (tierCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(tierCount));
        if (preference == CollectableTierPreference.Lowest)
            return 0;
        var top = tierCount - 1;
        return acceptedEarlier is { } earlier ? Math.Clamp(earlier, 0, top) : top;
    }

    /// <summary>Quality the craft must reach for a tier; never below the recipe's own requirement.</summary>
    public static int RequiredQuality(CraftRecipe recipe, int tierQuality)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        return Math.Max(recipe.RequiredQuality, tierQuality);
    }
}
