using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Models;

namespace Ruri.Core.Preview;

/// <summary>Outcome state of a material preview calculation.</summary>
public enum MaterialPreviewState
{
    /// <summary>Recipe and inventory are available; the preview is valid.</summary>
    Ok,

    /// <summary>The item has no craft recipe (gather/fish only); there are no direct materials.</summary>
    NoRecipe,

    /// <summary>The inventory snapshot is unavailable; counts must not be treated as zero.</summary>
    InventoryUnavailable,

    /// <summary>The request is invalid (bad quantity, collectable + target mode, overflow, ...).</summary>
    InvalidRequest,
}

/// <summary>Aggregated direct-material requirement for one ingredient item.</summary>
public sealed record MaterialRequirement(
    uint ItemId,
    int Required,
    int TotalAvailable,
    int HqAvailable,
    int Deficit)
{
    /// <summary>NQ stock available for a normal recipe material: NQ and HQ both count.</summary>
    public int NqAvailable => Math.Max(0, TotalAvailable - HqAvailable);

    public bool IsSatisfied => Deficit == 0;
}

/// <summary>
/// Pure, deterministic material preview for the order editor. It mirrors the recipe/inventory
/// semantics used by the planning pipeline (same ceiling division, same HQ/total deduction rules)
/// but only inspects the selected recipe's direct ingredients; the recursive dependency tree is
/// produced by the real planner, not here.
/// </summary>
public sealed record MaterialPreview(
    MaterialPreviewState State,
    uint ItemId,
    uint? RecipeId,
    int RequestedQuantity,
    int ExistingFinished,
    int DeficitOutput,
    int CraftCount,
    int ProducedOutput,
    IReadOnlyList<MaterialRequirement> Materials,
    string? ErrorMessage)
{
    public static MaterialPreview NoRecipe(uint itemId)
        => new(
            MaterialPreviewState.NoRecipe,
            itemId,
            null,
            0,
            0,
            0,
            0,
            0,
            Array.Empty<MaterialRequirement>(),
            "该物品没有制作材料。");

    public static MaterialPreview InventoryUnavailable(uint itemId, string reason)
        => new(
            MaterialPreviewState.InventoryUnavailable,
            itemId,
            null,
            0,
            0,
            0,
            0,
            0,
            Array.Empty<MaterialRequirement>(),
            reason);

    public static MaterialPreview Invalid(uint itemId, string error)
        => new(
            MaterialPreviewState.InvalidRequest,
            itemId,
            null,
            0,
            0,
            0,
            0,
            0,
            Array.Empty<MaterialRequirement>(),
            error);
}

/// <summary>Calculates direct material requirements for one recipe selection.</summary>
public static class MaterialPreviewCalculator
{
    /// <summary>
    /// Computes the direct material preview. All arithmetic is overflow-checked; an overflow
    /// produces an InvalidRequest preview instead of throwing out of the UI frame.
    /// </summary>
    public static MaterialPreview Calculate(
        uint itemId,
        int requestedQuantity,
        bool requireHq,
        bool collectable,
        AmountMode mode,
        CraftRecipe? recipe,
        InventorySnapshot inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);

        if (requestedQuantity <= 0)
            return MaterialPreview.Invalid(itemId, "数量必须为正数。");

        if (collectable && mode == AmountMode.Restock)
            return MaterialPreview.Invalid(itemId, "收藏品订单不能使用“补到库存总量”模式。");

        if (!inventory.IsAvailable)
            return MaterialPreview.InventoryUnavailable(
                itemId,
                string.IsNullOrWhiteSpace(inventory.UnavailableReason)
                    ? "库存不可用。"
                    : $"库存不可用：{inventory.UnavailableReason}");

        if (recipe == null)
            return MaterialPreview.NoRecipe(itemId);

        try
        {
            var existingFinished = mode == AmountMode.Restock
                ? GetFinishedCount(inventory, itemId, requireHq)
                : 0;
            var deficitOutput = Math.Max(0, requestedQuantity - existingFinished);

            if (recipe.AmountResult <= 0)
                return MaterialPreview.Invalid(itemId, $"配方 #{recipe.RecipeId} 的单次产量无效。");

            var craftCount = DivideRoundUp(deficitOutput, recipe.AmountResult);
            var producedOutput = checked(craftCount * recipe.AmountResult);

            var mergedRequirements = new Dictionary<uint, long>();
            foreach (var (ingredientId, ingredientQuantity) in recipe.Ingredients)
            {
                if (ingredientId == 0 || ingredientQuantity <= 0)
                    continue;

                var required = checked((long)ingredientQuantity * craftCount);
                if (required == 0)
                    continue;

                mergedRequirements[ingredientId] =
                    mergedRequirements.TryGetValue(ingredientId, out var existing)
                        ? checked(existing + required)
                        : required;
            }

            var materials = new List<MaterialRequirement>(mergedRequirements.Count);
            foreach (var (ingredientId, requiredLong) in mergedRequirements)
            {
                if (requiredLong > int.MaxValue)
                    return MaterialPreview.Invalid(itemId, "材料需求超出可表示范围。");

                var required = (int)requiredLong;
                var (total, hq) = inventory.GetItemCount(ingredientId);
                var deficit = Math.Max(0, required - total);
                materials.Add(new MaterialRequirement(
                    ingredientId,
                    required,
                    total,
                    hq,
                    deficit));
            }

            materials.Sort(static (left, right) => left.ItemId.CompareTo(right.ItemId));

            return new MaterialPreview(
                MaterialPreviewState.Ok,
                itemId,
                recipe.RecipeId,
                requestedQuantity,
                existingFinished,
                deficitOutput,
                craftCount,
                producedOutput,
                materials,
                null);
        }
        catch (OverflowException)
        {
            return MaterialPreview.Invalid(itemId, "数量超出预览可计算范围。");
        }
    }

    private static int GetFinishedCount(InventorySnapshot inventory, uint itemId, bool requireHq)
    {
        var (total, hq) = inventory.GetItemCount(itemId);
        return requireHq ? hq : total;
    }

    private static int DivideRoundUp(int dividend, int divisor)
    {
        if (divisor <= 0)
            return 0;

        var result = ((long)dividend + divisor - 1) / divisor;
        return result > int.MaxValue
            ? throw new OverflowException("Ceiling division overflowed.")
            : (int)result;
    }
}

/// <summary>Responsive layout decision for the order editor, normalized to design width.</summary>
public enum OrderEditorLayout
{
    Wide,
    Narrow,
}

/// <summary>
/// Layout policy for the order editor. All measurements must be normalized by UI scale so the
/// wide/narrow switch behaves identically at 100%, 125% and 150% UI scale.
/// </summary>
public static class OrderLayoutPlanner
{
    /// <summary>Design-pixel width at which the editor switches to the two-column layout.</summary>
    public const float WideDesignBreakpoint = 860f;

    /// <summary>Design font size used to normalize pixels before comparing with breakpoints.</summary>
    public const float DesignFontSize = 17f;

    /// <summary>Normalizes a pixel measurement to design space using the current font size.</summary>
    public static float ToDesignWidth(float pixels, float fontSize)
        => fontSize > 0 ? pixels * DesignFontSize / fontSize : pixels;

    public static OrderEditorLayout GetLayout(float designWidth)
        => designWidth >= WideDesignBreakpoint ? OrderEditorLayout.Wide : OrderEditorLayout.Narrow;

    public static bool UseTwoColumns(float designWidth) => GetLayout(designWidth) == OrderEditorLayout.Wide;
}
