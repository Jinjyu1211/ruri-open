using System;
using System.Collections.Generic;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Ui.Policy;

/// <summary>Quality requested for a crafted preset row (the editor's 普通 / HQ / 收藏品 pills).</summary>
internal enum PresetItemQuality
{
    Normal,
    Hq,
    Collectable,
}

/// <summary>
/// Rules for the preset editor's "添加物品" form: which qualities a recipe can offer, and how a
/// new row is built or merged into an existing identical row. The table below the form edits the
/// same fields, so adding and editing stay consistent.
/// </summary>
internal static class PresetAddItemPolicy
{
    public static bool CanHq(CraftRecipe? recipe) => recipe?.CanHq == true;

    public static bool CanCollect(CraftRecipe? recipe)
        => recipe is not null && (recipe.IsCollectable || recipe.CollectableQualityTiers.Count > 0);

    /// <summary>Quality preselected when an item is picked: always-collectable recipes start on 收藏品.</summary>
    public static PresetItemQuality DefaultQuality(CraftRecipe? recipe)
        => recipe?.IsCollectable == true ? PresetItemQuality.Collectable : PresetItemQuality.Normal;

    /// <summary>Drops a quality the current recipe cannot produce back to 普通 (or 收藏品 for always-collectables).</summary>
    public static PresetItemQuality Coerce(PresetItemQuality quality, CraftRecipe? recipe) => quality switch
    {
        PresetItemQuality.Hq when CanHq(recipe) => PresetItemQuality.Hq,
        PresetItemQuality.Collectable when CanCollect(recipe) => PresetItemQuality.Collectable,
        _ => DefaultQuality(recipe),
    };

    /// <summary>Why the row cannot be added, or null when it can.</summary>
    public static string? Validate(OrderSourceIntent source, CraftRecipe? recipe, PresetItemQuality quality)
    {
        if (source == OrderSourceIntent.Purchase)
            return null;
        if (recipe is null)
            return "该物品没有可用制作配方，请改用交易板来源。";
        if (quality == PresetItemQuality.Hq && !CanHq(recipe))
            return "该配方的成品不能是 HQ。";
        if (quality == PresetItemQuality.Collectable && !CanCollect(recipe))
            return "该配方的成品不能做成收藏品。";
        return null;
    }

    public static OrderImport Build(
        ItemCatalogEntry item,
        int quantity,
        OrderSourceIntent source,
        CraftRecipe? recipe,
        PresetItemQuality quality,
        int maxUnitPrice)
    {
        var craft = source != OrderSourceIntent.Purchase;
        return new OrderImport
        {
            Name = item.Name,
            ItemId = item.ItemId,
            Quantity = Math.Clamp(quantity, QuantityPolicy.OrderMinimum, QuantityPolicy.OrderMaximum),
            SourceIntent = craft ? OrderSourceIntent.Craft : OrderSourceIntent.Purchase,
            PreferredRecipeId = craft ? recipe?.RecipeId : null,
            // Market purchases are bought as NQ, matching the table editor.
            Hq = craft && quality == PresetItemQuality.Hq,
            Collectable = craft && quality == PresetItemQuality.Collectable,
            MaxUnitPrice = craft ? 0 : Math.Max(0, maxUnitPrice),
        };
    }

    /// <summary>
    /// Appends <paramref name="added"/>, or adds its quantity to an existing row with the same
    /// item, source, quality and price cap. Returns the new list and the index of the touched row.
    /// </summary>
    public static (List<OrderImport> Orders, int Index, bool Merged) Merge(IReadOnlyList<OrderImport> orders, OrderImport added)
    {
        var result = new List<OrderImport>(orders.Count + 1);
        foreach (var order in orders)
            result.Add(order);

        for (var i = 0; i < result.Count; i++)
        {
            var existing = result[i];
            if (existing.ItemId != added.ItemId
                || existing.SourceIntent != added.SourceIntent
                || existing.Hq != added.Hq
                || existing.Collectable != added.Collectable
                || existing.MaxUnitPrice != added.MaxUnitPrice)
                continue;

            var total = (long)existing.Quantity + added.Quantity;
            result[i] = existing with
            {
                Quantity = (int)Math.Min(total, QuantityPolicy.OrderMaximum),
                MaterialSourceOverrides = new(existing.MaterialSourceOverrides),
            };
            return (result, i, true);
        }

        result.Add(added);
        return (result, result.Count - 1, false);
    }
}
