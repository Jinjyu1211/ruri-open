using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Planning.Market;
using Xunit;

namespace Ruri.Tests;

public sealed class ProfitTreeBuilderTests
{
    private const uint Product = 100;
    private const uint OtherProduct = 101;
    private const uint Ingot = 200;
    private const uint Ore = 300;
    private const uint Abrasive = 400;

    private static readonly DateTimeOffset Now = new(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);

    private static MarketPriceQuote Quote(uint itemId, params (int Price, int Quantity, bool Hq)[] listings)
        => new(itemId, "陆行鸟", Now, Now, listings.Select(l => new MarketListing(l.Price, l.Quantity, l.Hq, 1, "宇宙和音", Now)).ToArray());

    private static CraftRecipe Recipe(uint recipeId, uint result, int yield, params (uint ItemId, int Quantity)[] ingredients)
        => new() { RecipeId = recipeId, ItemResultId = result, AmountResult = yield, Ingredients = ingredients };

    private static ProfitAnalysis Calculate(
        IReadOnlyList<ProfitProduct> products,
        IReadOnlyList<PlanStep> steps,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        params CraftRecipe[] recipes)
        => ProfitCalculator.Calculate(
            products,
            steps,
            quotes,
            new StrategyEstimate { EstimatedGil = 0, EstimatedDuration = TimeSpan.FromMinutes(5) },
            new Dictionary<uint, MaterialSourceType> { [Ore] = MaterialSourceType.Gather },
            id => new MaterialSourceOptions(id is Ingot or Product, id == Ore, true, false),
            recipeById: id => recipes.FirstOrDefault(r => r.RecipeId == id));

    [Fact]
    public void ProductExpandsThroughIntermediateCraftsDownToRawMaterials()
    {
        var result = Calculate(
            [new ProfitProduct(Product, 2, true)],
            [
                new PlanStep { Type = StepType.Purchase, ItemId = Abrasive, Quantity = 4, Source = MaterialSourceType.MarketBoard },
                new PlanStep { Type = StepType.Gather, ItemId = Ore, Quantity = 9 },
                new PlanStep { Type = StepType.Craft, ItemId = Ingot, Quantity = 3, OutputQuantity = 3, RequireHq = true, RecipeId = 2 },
                new PlanStep { Type = StepType.Craft, ItemId = Product, Quantity = 2, OutputQuantity = 2, RequireHq = true, RecipeId = 1 },
            ],
            new Dictionary<uint, MarketPriceQuote>
            {
                [Product] = Quote(Product, (120_000, 5, true)),
                [Abrasive] = Quote(Abrasive, (500, 2, false), (700, 10, false)),
                [Ingot] = Quote(Ingot, (3_000, 5, false), (4_000, 5, true)),
            },
            Recipe(1, Product, 1, (Ingot, 2), (Abrasive, 2)),
            Recipe(2, Ingot, 1, (Ore, 3)));

        var root = Assert.Single(result.Tree);
        Assert.True(root.IsProduct);
        Assert.Equal(MaterialSourceType.Craft, root.Source);
        Assert.Equal(2, root.Crafts);
        Assert.Equal(228_000, root.RevenueAfterTax);
        Assert.Equal(2 * 500 + 2 * 700, root.Cost);

        var ingot = root.Children.Single(c => c.ItemId == Ingot);
        Assert.Equal(4, ingot.Quantity);
        Assert.Equal(4, ingot.Crafts);
        Assert.True(ingot.Hq);
        Assert.Equal(0, ingot.Cost);
        Assert.Equal(4 * 4_000, ingot.BuyValue);

        var ore = Assert.Single(ingot.Children);
        Assert.Equal(12, ore.Quantity);
        Assert.Equal(MaterialSourceType.Gather, ore.Source);
        Assert.True(ore.Overridden);
        Assert.Equal(MaterialSourceType.Gather, ore.Pinned);
        Assert.Empty(ore.Children);

        var abrasive = root.Children.Single(c => c.ItemId == Abrasive);
        Assert.Equal(MaterialSourceType.MarketBoard, abrasive.Source);
        Assert.Equal(2_400, abrasive.Cost);
        Assert.False(abrasive.CostIncomplete);
    }

    [Fact]
    public void SharedMaterialSpendIsSplitByEachBranchsQuantity()
    {
        var result = Calculate(
            [new ProfitProduct(Product, 1, false), new ProfitProduct(OtherProduct, 1, false)],
            [
                new PlanStep { Type = StepType.Purchase, ItemId = Abrasive, Quantity = 4, Source = MaterialSourceType.MarketBoard },
                new PlanStep { Type = StepType.Craft, ItemId = Product, Quantity = 1, OutputQuantity = 1, RecipeId = 10 },
                new PlanStep { Type = StepType.Craft, ItemId = OtherProduct, Quantity = 1, OutputQuantity = 1, RecipeId = 11 },
            ],
            new Dictionary<uint, MarketPriceQuote> { [Abrasive] = Quote(Abrasive, (100, 10, false)) },
            Recipe(10, Product, 1, (Abrasive, 1)),
            Recipe(11, OtherProduct, 1, (Abrasive, 3)));

        Assert.Equal(100, result.Tree.Single(n => n.ItemId == Product).Cost);
        Assert.Equal(300, result.Tree.Single(n => n.ItemId == OtherProduct).Cost);
    }

    [Fact]
    public void RecipeYieldRoundsCraftsUpAndUnplannedMaterialsComeFromTheBag()
    {
        var result = Calculate(
            [new ProfitProduct(Product, 4, false)],
            [new PlanStep { Type = StepType.Craft, ItemId = Product, Quantity = 2, OutputQuantity = 6, RecipeId = 1 }],
            new Dictionary<uint, MarketPriceQuote>(),
            Recipe(1, Product, 3, (Abrasive, 2)));

        var root = Assert.Single(result.Tree);
        Assert.Equal(2, root.Crafts);
        var abrasive = Assert.Single(root.Children);
        Assert.Equal(4, abrasive.Quantity);
        Assert.Equal(MaterialSourceType.Unknown, abrasive.Source);
        Assert.Equal(0, abrasive.Cost);
        Assert.Null(abrasive.BuyValue);
    }

    [Fact]
    public void AllInBagPlanStillListsMaterialsWithTheirMarketValue()
    {
        // Only the product craft is planned; the bag already holds every ingredient.
        var result = Calculate(
            [new ProfitProduct(Product, 1, true)],
            [new PlanStep { Type = StepType.Craft, ItemId = Product, Quantity = 1, OutputQuantity = 1, RequireHq = true, RecipeId = 1 }],
            new Dictionary<uint, MarketPriceQuote>
            {
                [Product] = Quote(Product, (3_197, 3, true)),
                [Abrasive] = Quote(Abrasive, (40, 10, false)),
            },
            Recipe(1, Product, 1, (Abrasive, 3), (Ore, 2)));

        Assert.Equal(0, result.MaterialCost);
        var abrasive = result.Materials.Single(r => r.ItemId == Abrasive);
        Assert.Equal(MaterialSourceType.Inventory, abrasive.Source);
        Assert.Equal(3, abrasive.Quantity);
        Assert.Equal(120, abrasive.MarketValue);
        Assert.Equal(0, abrasive.CashCost);
        var ore = result.Materials.Single(r => r.ItemId == Ore);
        Assert.Equal(MaterialSourceType.Inventory, ore.Source);
        Assert.Null(ore.MarketValue);
        Assert.Equal(120, result.InventoryValue);
        Assert.True(result.InventoryValueIncomplete);
        Assert.Equal(result.Profit - 120, result.ProfitAfterInventory);
        Assert.Equal(2, Assert.Single(result.Tree).Children.Count);
    }

    [Fact]
    public void PartlyBaggedIntermediateDoesNotCountItsIngredientsAsBagged()
    {
        var result = Calculate(
            [new ProfitProduct(Product, 2, true)],
            [
                new PlanStep { Type = StepType.Purchase, ItemId = Abrasive, Quantity = 4, Source = MaterialSourceType.MarketBoard },
                new PlanStep { Type = StepType.Gather, ItemId = Ore, Quantity = 9 },
                new PlanStep { Type = StepType.Craft, ItemId = Ingot, Quantity = 3, OutputQuantity = 3, RequireHq = true, RecipeId = 2 },
                new PlanStep { Type = StepType.Craft, ItemId = Product, Quantity = 2, OutputQuantity = 2, RequireHq = true, RecipeId = 1 },
            ],
            new Dictionary<uint, MarketPriceQuote> { [Ingot] = Quote(Ingot, (3_000, 5, false)) },
            Recipe(1, Product, 1, (Ingot, 2), (Abrasive, 2)),
            Recipe(2, Ingot, 1, (Ore, 3)));

        // 4 ingots needed, 3 crafted: one comes from the bag, and its ore is not needed.
        var bagged = Assert.Single(result.Materials, r => r.Source == MaterialSourceType.Inventory);
        Assert.Equal(Ingot, bagged.ItemId);
        Assert.Equal(1, bagged.Quantity);
        Assert.Equal(3_000, result.InventoryValue);
        Assert.False(result.InventoryValueIncomplete);
    }

    [Fact]
    public void IngredientIdsCoverEveryCraftStepRecipe()
    {
        var recipes = new[] { Recipe(1, Product, 1, (Ingot, 2), (Abrasive, 2)), Recipe(2, Ingot, 1, (Ore, 3)) };
        var ids = ProfitTreeBuilder.IngredientIds(
            [
                new PlanStep { Type = StepType.Craft, ItemId = Product, RecipeId = 1 },
                new PlanStep { Type = StepType.Gather, ItemId = Ore, RecipeId = 2 },
            ],
            id => recipes.FirstOrDefault(r => r.RecipeId == id));

        Assert.Equal(new uint[] { Ingot, Abrasive }.OrderBy(static i => i), ids.OrderBy(static i => i));
    }

    [Fact]
    public void UnpricedPurchaseMarksTheBranchIncomplete()
    {
        var result = Calculate(
            [new ProfitProduct(Product, 1, false)],
            [
                new PlanStep { Type = StepType.Purchase, ItemId = Abrasive, Quantity = 1, Source = MaterialSourceType.MarketBoard },
                new PlanStep { Type = StepType.Craft, ItemId = Product, Quantity = 1, OutputQuantity = 1, RecipeId = 1 },
            ],
            new Dictionary<uint, MarketPriceQuote>(),
            Recipe(1, Product, 1, (Abrasive, 1)));

        Assert.True(Assert.Single(result.Tree).CostIncomplete);
    }

    [Fact]
    public void WithoutRecipeDataThereIsNoTree()
    {
        var result = ProfitCalculator.Calculate(
            [new ProfitProduct(Product, 1, false)],
            [new PlanStep { Type = StepType.Craft, ItemId = Product, Quantity = 1, OutputQuantity = 1, RecipeId = 1 }],
            new Dictionary<uint, MarketPriceQuote>(),
            new StrategyEstimate(),
            new Dictionary<uint, MaterialSourceType>(),
            _ => default);

        Assert.Empty(result.Tree);
    }

    [Fact]
    public void RecipeCyclesStopInsteadOfRecursingForever()
    {
        var result = Calculate(
            [new ProfitProduct(Product, 1, false)],
            [
                new PlanStep { Type = StepType.Craft, ItemId = Ingot, Quantity = 1, OutputQuantity = 1, RecipeId = 2 },
                new PlanStep { Type = StepType.Craft, ItemId = Product, Quantity = 1, OutputQuantity = 1, RecipeId = 1 },
            ],
            new Dictionary<uint, MarketPriceQuote>(),
            Recipe(1, Product, 1, (Ingot, 1)),
            Recipe(2, Ingot, 1, (Product, 1)));

        var ingot = Assert.Single(Assert.Single(result.Tree).Children);
        var loop = Assert.Single(ingot.Children);
        Assert.Equal(Product, loop.ItemId);
        Assert.Empty(loop.Children);
    }
}
