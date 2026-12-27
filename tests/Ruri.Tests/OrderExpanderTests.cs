using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

public class OrderExpanderTests
{
    private sealed class MockRecipeProvider : IRecipeProvider
    {
        private readonly Dictionary<uint, CraftRecipe> _recipes = new();
        public void AddRecipe(CraftRecipe recipe) => _recipes[recipe.ItemResultId] = recipe;
        public CraftRecipe? FindRecipe(uint itemId) => _recipes.TryGetValue(itemId, out var r) ? r : null;
        public CraftRecipe? GetRecipe(uint recipeId) => _recipes.Values.FirstOrDefault(r => r.RecipeId == recipeId);
        public bool HasRecipe(uint itemId) => _recipes.ContainsKey(itemId);
    }

    private static InventorySnapshot EmptyInventory => new() { Items = new(), EmptySlots = 100 };

    [Fact]
    public async Task ExpandAsync_HqMaterialOverrideCreatesHqPurchaseDependency()
    {
        var provider = new MockRecipeProvider();
        provider.AddRecipe(new CraftRecipe
        {
            RecipeId = 1,
            ItemResultId = 100,
            AmountResult = 1,
            CanHq = true,
            Ingredients = [(300, 2)],
            IngredientQuality = [new CraftIngredientQuality(300, 2, true, 10)],
        });
        var order = new Order
        {
            ItemId = 100,
            Quantity = 1,
            Hq = true,
            MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>
            {
                [300] = MaterialSourceType.MarketBoard,
            },
            MaterialQualityOverrides = new Dictionary<uint, bool> { [300] = true },
            MaterialMarketTargets =
            [
                new MarketPurchaseTarget
                {
                    ItemId = 300,
                    Hq = true,
                    WorldId = 1167,
                    WorldName = "红玉海",
                },
            ],
        };

        var result = await new OrderExpander(provider).ExpandAsync(order, EmptyInventory);

        Assert.True(result.Success, result.ErrorMessage);
        var root = Assert.Single(result.SubOrders);
        var purchase = Assert.Single(root.Dependencies);
        Assert.Equal(MaterialSourceType.MarketBoard, purchase.Source);
        Assert.True(purchase.RequireHq);
        Assert.Equal(1167u, purchase.MarketWorldId);
    }

    [Fact]
    public async Task ExpandAsync_WhenItemInInventory_ReturnsInventorySource()
    {
        var provider = new MockRecipeProvider();
        var expander = new OrderExpander(provider);
        var inventory = new InventorySnapshot
        {
            Items = new Dictionary<uint, (int, int)> { [100u] = (5, 0) },
            EmptySlots = 95,
        };
        var order = new Order { ItemId = 100, Quantity = 3, SkipIfEnough = true };
        var result = await expander.ExpandAsync(order, inventory);
        Assert.True(result.Success);
        Assert.Single(result.SubOrders);
        Assert.Equal(MaterialSourceType.Inventory, result.SubOrders[0].Source);
    }

    [Fact]
    public async Task ExpandAsync_WhenNoRecipe_ReturnsUnsupported()
    {
        var provider = new MockRecipeProvider();
        var expander = new OrderExpander(provider);
        var order = new Order { ItemId = 999, Quantity = 1 };
        var result = await expander.ExpandAsync(order, EmptyInventory);
        Assert.False(result.Success);
        Assert.Contains(result.SubOrders, s => s.Source == MaterialSourceType.Unsupported);
    }

    [Fact]
    public async Task AutomaticFishSourcePreservesFallbackPresetName()
    {
        var expander = new OrderExpander(new MockRecipeProvider(), new FishSourceClassifier());
        var order = new Order
        {
            ItemId = 46188,
            Quantity = 3,
            SourceIntent = OrderSourceIntent.Automatic,
            FishingPresetName = "黄金鳗备用点",
        };

        var result = await expander.ExpandAsync(order, EmptyInventory);

        Assert.True(result.Success, result.ErrorMessage);
        var fish = Assert.Single(result.SubOrders);
        Assert.Equal(GatheringSourceKind.Fisher, fish.GatheringKind);
        Assert.Equal("黄金鳗备用点", fish.FishingPresetName);
    }

    [Fact]
    public async Task ExpandAsync_WithRecipeAndAllIngredients_ReturnsCraftSource()
    {
        var provider = new MockRecipeProvider();
        // Item 200 needs ingredient 300, and 300 also has a recipe using 400
        // Item 400 is in inventory
        provider.AddRecipe(new CraftRecipe { RecipeId = 1, ItemResultId = 200, Ingredients = [(300u, 2)] });
        provider.AddRecipe(new CraftRecipe { RecipeId = 2, ItemResultId = 300, Ingredients = [] });
        var expander = new OrderExpander(provider);
        var order = new Order { ItemId = 200, Quantity = 1 };
        var result = await expander.ExpandAsync(order, EmptyInventory);
        Assert.True(result.Success);
        Assert.Contains(result.SubOrders, s => s.Source == MaterialSourceType.Craft && s.ItemId == 200);
    }

    [Fact]
    public async Task ExpandAsync_WithRecipeButMissingIngredient_ReturnsPartialExpansion()
    {
        var provider = new MockRecipeProvider();
        // Item 200 needs ingredient 300, which has no recipe
        provider.AddRecipe(new CraftRecipe { RecipeId = 1, ItemResultId = 200, Ingredients = [(300u, 2)] });
        var expander = new OrderExpander(provider);
        var order = new Order { ItemId = 200, Quantity = 1 };
        var result = await expander.ExpandAsync(order, EmptyInventory);
        // Not fully successful because ingredient 300 can't be obtained
        Assert.False(result.Success);
        // But the craft sub-order for 200 should still exist
        Assert.Contains(result.SubOrders, s => s.Source == MaterialSourceType.Craft && s.ItemId == 200);
    }

    [Fact]
    public async Task ExpandAsync_CircularDependency_ReturnsError()
    {
        var provider = new MockRecipeProvider();
        provider.AddRecipe(new CraftRecipe { RecipeId = 1, ItemResultId = 100, Ingredients = [(101u, 1)] });
        provider.AddRecipe(new CraftRecipe { RecipeId = 2, ItemResultId = 101, Ingredients = [(100u, 1)] });
        var expander = new OrderExpander(provider);
        var order = new Order { ItemId = 100, Quantity = 1 };
        var result = await expander.ExpandAsync(order, EmptyInventory);

        Assert.False(result.Success);
        Assert.Contains("循环依赖", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        var root = Assert.Single(result.SubOrders);
        Assert.Equal(100u, root.ItemId);
        var dependency = Assert.Single(root.Dependencies);
        Assert.Equal(101u, dependency.ItemId);
        var repeatedCycleNode = Assert.Single(dependency.Dependencies);
        Assert.Equal(100u, repeatedCycleNode.ItemId);
        Assert.Equal(MaterialSourceType.Unsupported, repeatedCycleNode.Source);
        Assert.Null(repeatedCycleNode.RecipeId);
        Assert.Equal(0, repeatedCycleNode.ProducedQuantity);
    }

    [Fact]
    public async Task ExpandAsync_MarketMaterialsUseTheirOwnUnitPriceCeilings()
    {
        var provider = new MockRecipeProvider();
        provider.AddRecipe(new CraftRecipe
        {
            RecipeId = 10,
            ItemResultId = 100,
            Ingredients = [(200u, 1), (300u, 1)],
        });
        var order = new Order
        {
            ItemId = 100,
            Quantity = 1,
            MaxUnitPrice = 999,
            MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>
            {
                [200] = MaterialSourceType.MarketBoard,
                [300] = MaterialSourceType.MarketBoard,
            },
            MaterialMaxUnitPrices = new Dictionary<uint, int>
            {
                [200] = 120,
                [300] = 450,
            },
        };

        var result = await new OrderExpander(provider).ExpandAsync(order, EmptyInventory);

        Assert.True(result.Success, result.ErrorMessage);
        var dependencies = Assert.Single(result.SubOrders).Dependencies;
        Assert.Equal(120, Assert.Single(dependencies, item => item.ItemId == 200).MaxUnitPrice);
        Assert.Equal(450, Assert.Single(dependencies, item => item.ItemId == 300).MaxUnitPrice);
    }

    [Fact]
    public async Task ExpandAsync_GatherPinUsesBagFirstUnlessBagItemsFirstIsOff()
    {
        // The bag already covers the 6 materials and the user chose "gather" for them.
        var bagFirst = new OrderImport
        {
            ItemId = 100,
            Quantity = 3,
            MaterialSourceOverrides = new() { [300] = MaterialSourceType.Gather },
        };
        var expander = new OrderExpander(CornRecipe(), new LandSourceClassifier());

        var kept = await expander.ExpandAsync(bagFirst.ToOrder(), CornInventory);
        var fresh = await expander.ExpandAsync((bagFirst with { FreshMaterials = true }).ToOrder(), CornInventory);

        Assert.True(kept.Success, kept.ErrorMessage);
        Assert.Equal(MaterialSourceType.Inventory, Assert.Single(Assert.Single(kept.SubOrders).Dependencies).Source);
        Assert.True(fresh.Success, fresh.ErrorMessage);
        var gather = Assert.Single(Assert.Single(fresh.SubOrders).Dependencies);
        Assert.Equal(MaterialSourceType.Gather, gather.Source);
        Assert.Equal(6, gather.Quantity);
    }

    [Fact]
    public async Task ExpandAsync_PlannerGatherChoiceStillUsesBagStock()
    {
        // Planner output lists no user pins explicitly; its gather choice only fills the gap.
        var order = new OrderImport
        {
            ItemId = 100,
            Quantity = 3,
            MaterialSourceOverrides = new() { [300] = MaterialSourceType.Gather },
            FreshGatherMaterialIds = [],
        }.ToOrder();

        var result = await new OrderExpander(CornRecipe(), new LandSourceClassifier())
            .ExpandAsync(order, CornInventory);

        Assert.True(result.Success, result.ErrorMessage);
        var material = Assert.Single(Assert.Single(result.SubOrders).Dependencies);
        Assert.Equal(MaterialSourceType.Inventory, material.Source);
    }

    [Fact]
    public async Task ExpandAsync_GatherThenCraftGathersTheShortfallBelow()
    {
        var order = new Order
        {
            ItemId = 100,
            Quantity = 1,
            MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>
            {
                [200] = MaterialSourceType.GatherThenCraft,
                // A planner choice below the pin does not stop the gather.
                [300] = MaterialSourceType.MarketBoard,
            },
        };

        // Bag: no intermediate, 2 of the 6 gatherable materials, enough of the buy-only one.
        var inventory = new InventorySnapshot
        {
            Items = new Dictionary<uint, (int, int)> { [300u] = (2, 0), [400u] = (10, 0) },
            EmptySlots = 98,
        };

        var result = await new OrderExpander(IntermediateRecipes(), new LandSourceClassifier())
            .ExpandAsync(order, inventory);

        Assert.True(result.Success, result.ErrorMessage);
        var intermediate = Assert.Single(Assert.Single(result.SubOrders).Dependencies);
        Assert.Equal(MaterialSourceType.Craft, intermediate.Source);
        Assert.Equal(2, intermediate.Quantity);
        var gather = Assert.Single(intermediate.Dependencies, d => d.ItemId == 300);
        Assert.Equal(MaterialSourceType.Gather, gather.Source);
        Assert.Equal(4, gather.Quantity);
        Assert.Equal(MaterialSourceType.Inventory, Assert.Single(intermediate.Dependencies, d => d.ItemId == 400).Source);
    }

    [Fact]
    public async Task ExpandAsync_CraftPinUsesBagStock()
    {
        var order = new Order
        {
            ItemId = 100,
            Quantity = 1,
            MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType> { [200] = MaterialSourceType.Craft },
        };

        var result = await new OrderExpander(IntermediateRecipes(), new LandSourceClassifier())
            .ExpandAsync(order, IntermediateInventory);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(MaterialSourceType.Inventory, Assert.Single(Assert.Single(result.SubOrders).Dependencies).Source);
    }

    [Fact]
    public async Task ExpandAsync_FreshMaterialsLeavesTheOrderItemsOwnSourceAlone()
    {
        // "Use bag items first" off on a buy order: the item is still bought, not crafted.
        var order = new Order
        {
            ItemId = 200,
            Quantity = 1,
            SourceIntent = OrderSourceIntent.Purchase,
            FreshMaterials = true,
        };

        var result = await new OrderExpander(IntermediateRecipes(), new LandSourceClassifier())
            .ExpandAsync(order, EmptyInventory);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(MaterialSourceType.MarketBoard, Assert.Single(result.SubOrders).Source);
    }

    [Fact]
    public void ToOrder_DropsGatherPinsOnCrystals()
    {
        var order = new OrderImport
        {
            ItemId = 100,
            Quantity = 1,
            MaterialSourceOverrides = new() { [8] = MaterialSourceType.Gather, [300] = MaterialSourceType.Gather },
            FreshMaterials = true,
        }.ToOrder();

        Assert.False(order.MaterialSourceOverrides.ContainsKey(8));
        Assert.Equal([300u], order.FreshGatherMaterialIds);
    }

    private static InventorySnapshot IntermediateInventory => new()
    {
        Items = new Dictionary<uint, (int, int)> { [200u] = (5, 0), [300u] = (44, 0), [400u] = (10, 0) },
        EmptySlots = 97,
    };

    private static MockRecipeProvider IntermediateRecipes()
    {
        var provider = new MockRecipeProvider();
        provider.AddRecipe(new CraftRecipe { RecipeId = 1, ItemResultId = 100, AmountResult = 1, Ingredients = [(200, 2)] });
        provider.AddRecipe(new CraftRecipe { RecipeId = 2, ItemResultId = 200, AmountResult = 1, Ingredients = [(300, 3), (400, 1)] });
        return provider;
    }

    private static InventorySnapshot CornInventory => new()
    {
        Items = new Dictionary<uint, (int, int)> { [300u] = (44, 0) },
        EmptySlots = 99,
    };

    private static MockRecipeProvider CornRecipe()
    {
        var provider = new MockRecipeProvider();
        provider.AddRecipe(new CraftRecipe
        {
            RecipeId = 1,
            ItemResultId = 100,
            AmountResult = 3,
            Ingredients = [(300, 6)],
        });
        return provider;
    }

    private sealed class LandSourceClassifier : IMaterialSourceClassifier
    {
        public MaterialSourceType Classify(uint itemId)
            => itemId == 300 ? MaterialSourceType.Gather : MaterialSourceType.Unknown;

        public GatheringSourceKind ClassifyGathering(uint itemId)
            => itemId == 300 ? GatheringSourceKind.Land : GatheringSourceKind.None;
    }

    private sealed class FishSourceClassifier : IMaterialSourceClassifier
    {
        public MaterialSourceType Classify(uint itemId) => MaterialSourceType.Gather;

        public GatheringSourceKind ClassifyGathering(uint itemId) => GatheringSourceKind.Fisher;
    }
}
