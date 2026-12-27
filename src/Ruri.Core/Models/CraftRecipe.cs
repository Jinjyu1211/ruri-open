using System;
using System.Collections.Generic;

namespace Ruri.Core.Models;

/// <summary>
/// Lightweight recipe information — populated from Lumina at the adapter layer.
/// Core does not reference Lumina directly.
/// </summary>
public sealed record CraftRecipe
{
    public uint RecipeId { get; init; }
    public uint ItemResultId { get; init; }

    /// <summary>Number of result items produced by one craft.</summary>
    public int AmountResult { get; init; } = 1;

    /// <summary>Crafting class/job that owns this recipe, when known.</summary>
    public uint ClassJobId { get; init; }
    public int CraftLevel { get; init; }
    public int CraftDurability { get; init; }
    public int CraftProgress { get; init; }
    public int CraftQualityMax { get; init; }
    public int CraftProgressDivider { get; init; }
    public int CraftProgressModifier { get; init; }
    public int CraftQualityDivider { get; init; }
    public int CraftQualityModifier { get; init; }
    public bool CanHq { get; init; }
    public bool CanQuickSynth { get; init; }
    public bool IsExpert { get; init; }
    public ushort ConditionFlags { get; init; }
    public bool IsCollectable { get; init; }

    /// <summary>Main hand that must be worn to start the recipe (relic tool collectables); 0 = any.</summary>
    public uint RequiredItemId { get; init; }

    public int RequiredQuality { get; init; }

    /// <summary>
    /// Collectable turn-in tiers of the result item as quality thresholds (collectability × 10),
    /// ascending and distinct. Empty when the item has no collectable shop entry.
    /// </summary>
    public IReadOnlyList<int> CollectableQualityTiers { get; init; } = Array.Empty<int>();

    /// <summary>Percentage of the recipe's maximum quality contributed by all-HQ materials.</summary>
    public int MaterialQualityFactor { get; init; }

    /// <summary>Ingredient list: (ItemId, Quantity).</summary>
    public (uint ItemId, int Quantity)[] Ingredients { get; init; } = [];

    /// <summary>Quality metadata for one craft, in recipe ingredient order.</summary>
    public CraftIngredientQuality[] IngredientQuality { get; init; } = [];
}

public sealed record CraftIngredientQuality(
    uint ItemId,
    int Quantity,
    bool CanBeHq,
    int ItemLevel);
