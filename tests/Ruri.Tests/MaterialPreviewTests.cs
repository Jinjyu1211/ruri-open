using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Models;
using Ruri.Core.Preview;
using Xunit;

namespace Ruri.Tests;

public sealed class MaterialPreviewTests
{
    private const uint PalmSugarId = 36_080;       // 棕榈糖
    private const uint PalmSugarSyrupId = 36_086;  // 棕榈糖浆
    private const uint CaramelPopcornId = 49_240;  // 焦糖爆米花

    private static CraftRecipe Recipe(
        uint recipeId,
        uint resultId,
        int amountResult,
        params (uint ItemId, int Quantity)[] ingredients)
        => new()
        {
            RecipeId = recipeId,
            ItemResultId = resultId,
            AmountResult = amountResult,
            ClassJobId = 15,
            CraftLevel = 50,
            Ingredients = ingredients,
        };

    private static InventorySnapshot Inventory(params (uint ItemId, int Total, int Hq)[] items)
        => new()
        {
            IsAvailable = true,
            Items = items.ToDictionary(
                entry => entry.ItemId,
                entry => (entry.Total, entry.Hq)),
        };

    private static InventorySnapshot Unavailable()
        => new() { IsAvailable = false, UnavailableReason = "Expected 140 main-bag slots but observed 0" };

    [Fact]
    public void SingleOutput_AddNew_ComputesExactCraftCount()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 5, requireHq: false, collectable: false,
            AmountMode.Absolute, recipe, Inventory());

        Assert.Equal(MaterialPreviewState.Ok, preview.State);
        Assert.Equal(5, preview.CraftCount);
        Assert.Equal(5, preview.ProducedOutput);
        var material = Assert.Single(preview.Materials);
        Assert.Equal((PalmSugarId, 10, 0, 10), (material.ItemId, material.Required, material.TotalAvailable, material.Deficit));
    }

    [Fact]
    public void MultiOutput_RoundsUp()
    {
        var recipe = Recipe(1, CaramelPopcornId, 3, (PalmSugarId, 2));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 5, requireHq: false, collectable: false,
            AmountMode.Absolute, recipe, Inventory());

        Assert.Equal(MaterialPreviewState.Ok, preview.State);
        Assert.Equal(2, preview.CraftCount);
        Assert.Equal(6, preview.ProducedOutput);
        Assert.Equal(4, preview.Materials[0].Required);
    }

    [Fact]
    public void MultiOutput_ExactDivision_NoRounding()
    {
        var recipe = Recipe(1, CaramelPopcornId, 3, (PalmSugarId, 2));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 6, requireHq: false, collectable: false,
            AmountMode.Absolute, recipe, Inventory());

        Assert.Equal(2, preview.CraftCount);
        Assert.Equal(6, preview.ProducedOutput);
        Assert.Equal(4, preview.Materials[0].Required);
    }

    [Fact]
    public void QuantityChange_UpdatesRequirements()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        var one = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 1, false, false, AmountMode.Absolute, recipe, Inventory());
        var ten = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 10, false, false, AmountMode.Absolute, recipe, Inventory());

        Assert.Equal(2, one.Materials[0].Required);
        Assert.Equal(20, ten.Materials[0].Required);
    }

    [Fact]
    public void TargetInventory_DeductsExistingNormalFinishedGoods()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        var inventory = Inventory((CaramelPopcornId, 3, 1), (PalmSugarId, 0, 0));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 5, requireHq: false, collectable: false,
            AmountMode.Restock, recipe, inventory);

        Assert.Equal(MaterialPreviewState.Ok, preview.State);
        Assert.Equal(3, preview.ExistingFinished);
        Assert.Equal(2, preview.DeficitOutput);
        Assert.Equal(2, preview.CraftCount);
    }

    [Fact]
    public void TargetInventory_HqFinishedGoods_OnlyHqStockDeducts()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        // 3 total finished, only 1 is HQ. An HQ order may deduct only HQ stock.
        var inventory = Inventory((CaramelPopcornId, 3, 1), (PalmSugarId, 0, 0));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 5, requireHq: true, collectable: false,
            AmountMode.Restock, recipe, inventory);

        Assert.Equal(1, preview.ExistingFinished);
        Assert.Equal(4, preview.DeficitOutput);
    }

    [Fact]
    public void AddNew_DoesNotDeductExistingFinishedGoods()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        var inventory = Inventory((CaramelPopcornId, 99, 0), (PalmSugarId, 0, 0));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 5, false, false, AmountMode.Absolute, recipe, inventory);

        Assert.Equal(0, preview.ExistingFinished);
        Assert.Equal(5, preview.DeficitOutput);
    }

    [Fact]
    public void Material_NqStock_SatisfiesRequirement()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 3, false, false, AmountMode.Absolute,
            recipe, Inventory((PalmSugarId, 6, 0)));

        var material = Assert.Single(preview.Materials);
        Assert.True(material.IsSatisfied);
        Assert.Equal(0, material.Deficit);
        Assert.Equal(6, material.NqAvailable);
    }

    [Fact]
    public void Material_HqStock_CountsTowardRequirement()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 3, false, false, AmountMode.Absolute,
            recipe, Inventory((PalmSugarId, 6, 6)));

        var material = Assert.Single(preview.Materials);
        Assert.Equal(0, material.Deficit);
        Assert.Equal(6, material.HqAvailable);
        Assert.Equal(0, material.NqAvailable);
    }

    [Fact]
    public void Material_MixedNqAndHq_ReportsBothAndDeficit()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 5));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 3, false, false, AmountMode.Absolute,
            recipe, Inventory((PalmSugarId, 10, 4)));

        var material = Assert.Single(preview.Materials);
        Assert.Equal(15, material.Required);
        Assert.Equal(10, material.TotalAvailable);
        Assert.Equal(4, material.HqAvailable);
        Assert.Equal(6, material.NqAvailable);
        Assert.Equal(5, material.Deficit);
    }

    [Fact]
    public void DuplicateIngredientIds_AreMerged()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2), (PalmSugarId, 3));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 1, false, false, AmountMode.Absolute,
            recipe, Inventory());

        var material = Assert.Single(preview.Materials);
        Assert.Equal(5, material.Required);
    }

    [Fact]
    public void RecipeSwitch_ChangesRequirements()
    {
        var recipeA = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        var recipeB = Recipe(2, CaramelPopcornId, 2, (PalmSugarSyrupId, 1));
        var previewA = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 3, false, false, AmountMode.Absolute, recipeA, Inventory());
        var previewB = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 3, false, false, AmountMode.Absolute, recipeB, Inventory());

        Assert.Equal(1u, previewA.RecipeId);
        Assert.Equal(2u, previewB.RecipeId);
        Assert.Equal(PalmSugarId, previewA.Materials[0].ItemId);
        Assert.Equal(PalmSugarSyrupId, previewB.Materials[0].ItemId);
        Assert.Equal(2, previewB.CraftCount);
    }

    [Fact]
    public void NoRecipe_ReportsNoMaterials()
    {
        var preview = MaterialPreviewCalculator.Calculate(
            PalmSugarId, 5, false, false, AmountMode.Absolute,
            recipe: null, Inventory());

        Assert.Equal(MaterialPreviewState.NoRecipe, preview.State);
        Assert.Empty(preview.Materials);
    }

    [Fact]
    public void EmptyIngredients_YieldsZeroMaterialsAndCorrectCraftCount()
    {
        var recipe = Recipe(1, CaramelPopcornId, 2, Array.Empty<(uint, int)>());
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 5, false, false, AmountMode.Absolute, recipe, Inventory());

        Assert.Equal(MaterialPreviewState.Ok, preview.State);
        Assert.Equal(3, preview.CraftCount);
        Assert.Empty(preview.Materials);
    }

    [Fact]
    public void InventoryUnavailable_DoesNotPretendZero()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 5, false, false, AmountMode.Absolute,
            recipe, Unavailable());

        Assert.Equal(MaterialPreviewState.InventoryUnavailable, preview.State);
        Assert.Empty(preview.Materials);
        Assert.False(string.IsNullOrWhiteSpace(preview.ErrorMessage));
    }

    [Fact]
    public void CollectableWithTargetInventory_IsInvalid()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 5, false, collectable: true,
            AmountMode.Restock, recipe, Inventory());

        Assert.Equal(MaterialPreviewState.InvalidRequest, preview.State);
        Assert.Contains("补到库存总量", preview.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void NonPositiveQuantity_IsInvalid()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 0, false, false, AmountMode.Absolute, recipe, Inventory());

        Assert.Equal(MaterialPreviewState.InvalidRequest, preview.State);
    }

    [Fact]
    public void OverflowingRequirement_IsInvalidNotCrash()
    {
        // A recipe with an enormous per-craft ingredient count and the maximum quantity
        // must fail closed instead of overflowing the total.
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, int.MaxValue));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 999_999, false, false, AmountMode.Absolute, recipe, Inventory());

        Assert.Equal(MaterialPreviewState.InvalidRequest, preview.State);
    }

    [Fact]
    public void TargetInventory_WhenStockExceedsTarget_DeficitIsZero()
    {
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        var inventory = Inventory((CaramelPopcornId, 9, 0), (PalmSugarId, 0, 0));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 5, false, false, AmountMode.Restock, recipe, inventory);

        Assert.Equal(0, preview.DeficitOutput);
        Assert.Equal(0, preview.CraftCount);
        Assert.Empty(preview.Materials);
    }

    [Fact]
    public void TargetInventory_MultiOutput_RoundsCraftCountBeforeMaterials()
    {
        // Target 5 with 2 finished in stock → deficit 3 → one craft of 3 (not two).
        var recipe = Recipe(1, CaramelPopcornId, 3, (PalmSugarId, 2), (PalmSugarSyrupId, 1));
        var inventory = Inventory((CaramelPopcornId, 2, 0), (PalmSugarId, 0, 0), (PalmSugarSyrupId, 0, 0));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 5, false, false, AmountMode.Restock, recipe, inventory);

        Assert.Equal(MaterialPreviewState.Ok, preview.State);
        Assert.Equal(2, preview.ExistingFinished);
        Assert.Equal(3, preview.DeficitOutput);
        Assert.Equal(1, preview.CraftCount);
        Assert.Equal(3, preview.ProducedOutput);
        Assert.Equal(2, preview.Materials.Count);
        Assert.Equal(2, preview.Materials[0].Required);
        Assert.Equal(1, preview.Materials[1].Required);
    }

    [Fact]
    public void HqMaterialCount_ClampsToTotal_WhenSnapshotIsCorrupt()
    {
        // A defensive snapshot with HQ > total must not produce a negative NQ column.
        var recipe = Recipe(1, CaramelPopcornId, 1, (PalmSugarId, 2));
        var inventory = Inventory((PalmSugarId, 3, 99));
        var preview = MaterialPreviewCalculator.Calculate(
            CaramelPopcornId, 1, false, false, AmountMode.Absolute, recipe, inventory);

        var material = Assert.Single(preview.Materials);
        Assert.Equal(3, material.TotalAvailable);
        Assert.Equal(0, material.NqAvailable);
        Assert.Equal(99, material.HqAvailable);
        Assert.Equal(0, material.Deficit);
    }
}

public sealed class OrderLayoutPlannerTests
{
    [Theory]
    [InlineData(860f, OrderEditorLayout.Wide)]
    [InlineData(860.5f, OrderEditorLayout.Wide)]
    [InlineData(859.9f, OrderEditorLayout.Narrow)]
    [InlineData(500f, OrderEditorLayout.Narrow)]
    [InlineData(0f, OrderEditorLayout.Narrow)]
    public void GetLayout_SwitchesAtBreakpoint(float designWidth, OrderEditorLayout expected)
        => Assert.Equal(expected, OrderLayoutPlanner.GetLayout(designWidth));

    [Fact]
    public void ToDesignWidth_NormalizesByFontSize()
    {
        // 860 px at the design font size stays 860 design px.
        Assert.Equal(860f, OrderLayoutPlanner.ToDesignWidth(860f, OrderLayoutPlanner.DesignFontSize), 2);
        // 860 px at 125% font (21.25) maps below the breakpoint.
        Assert.True(OrderLayoutPlanner.ToDesignWidth(860f, 21.25f) < OrderLayoutPlanner.WideDesignBreakpoint);
        // 860 px at 150% font (25.5) maps further down.
        Assert.True(OrderLayoutPlanner.ToDesignWidth(860f, 25.5f) < OrderLayoutPlanner.ToDesignWidth(860f, 21.25f));
    }

    [Fact]
    public void Layout_IsScaleInvariantAcrossUiScales()
    {
        // The same physical 860 px window must decide the same layout regardless of UI scale
        // once normalized: 100% -> wide, 125% -> narrow (same physical width now spans less design).
        Assert.Equal(
            OrderEditorLayout.Wide,
            OrderLayoutPlanner.GetLayout(OrderLayoutPlanner.ToDesignWidth(860f, 17f)));
        Assert.Equal(
            OrderEditorLayout.Narrow,
            OrderLayoutPlanner.GetLayout(OrderLayoutPlanner.ToDesignWidth(860f, 21.25f)));
        Assert.Equal(
            OrderEditorLayout.Narrow,
            OrderLayoutPlanner.GetLayout(OrderLayoutPlanner.ToDesignWidth(860f, 25.5f)));
    }
}
