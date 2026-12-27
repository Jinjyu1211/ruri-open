using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Same-item consolidation: several orders for one item (however they were added)
/// must surface as a single aggregated plan step, not one step per order.
/// </summary>
public sealed class PlanMergeTests
{
    private sealed class MockRecipeProvider : IRecipeProvider
    {
        private readonly Dictionary<uint, CraftRecipe> _recipes = new();
        public void AddRecipe(CraftRecipe recipe) => _recipes[recipe.ItemResultId] = recipe;
        public CraftRecipe? FindRecipe(uint itemId) => _recipes.TryGetValue(itemId, out var r) ? r : null;
        public CraftRecipe? GetRecipe(uint recipeId) => _recipes.Values.FirstOrDefault(r => r.RecipeId == recipeId);
        public bool HasRecipe(uint itemId) => _recipes.ContainsKey(itemId);
    }

    private sealed class MockInventoryProvider : IInventoryProvider
    {
        public InventorySnapshot Snapshot { get; set; } = new() { Items = new(), EmptySlots = 100 };
        public InventorySnapshot GetSnapshot() => Snapshot;
    }

    private static CraftRecipe PopcornRecipe(uint id = 7001)
        => new()
        {
            RecipeId = id,
            ItemResultId = 4001,
            CanQuickSynth = false,
            Ingredients = [(9001u, 1)],
            IngredientQuality = [new CraftIngredientQuality(9001, 1, false, 10)],
            AmountResult = 1,
            CanHq = true,
            CraftDurability = 70,
            CraftProgress = 100,
            CraftQualityMax = 1000,
        };

    private MockRecipeProvider Recipes()
    {
        var recipes = new MockRecipeProvider();
        recipes.AddRecipe(PopcornRecipe());
        return recipes;
    }

    [Fact]
    public async Task FourIdenticalOrders_ProduceOneAggregatedStep()
    {
        var recipes = Recipes();
        var expander = new OrderExpander(recipes);
        var builder = new PlanBuilder(recipes);
        var inventory = new MockInventoryProvider
        {
            Snapshot = new InventorySnapshot
            {
                Items = new Dictionary<uint, (int, int)> { [9001u] = (99, 0) },
                EmptySlots = 100,
            },
        };

        var subOrders = new List<ExpandedSubOrder>();
        for (var i = 0; i < 4; i++)
        {
            var result = await expander.ExpandAsync(
                new Order { ItemId = 4001, Quantity = 3 },
                inventory.Snapshot);
            Assert.True(result.Success, result.ErrorMessage);
            subOrders.AddRange(result.SubOrders);
        }

        var plan = builder.BuildPlan(subOrders);
        var craftSteps = plan.Steps.Where(s => s.Type == StepType.Craft && s.ItemId == 4001).ToList();
        var step = Assert.Single(craftSteps);
        Assert.Equal(12, step.OutputQuantity);
    }

    [Fact]
    public void Importer_MergesSameItemOrdersAddedAcrossSessions()
    {
        // The reported case: the same item added several times (each add picked a
        // different default recipe depending on the active job) must import as ONE
        // order with the summed quantity instead of four fragmented rows.
        var importer = new OrderImporter();
        var json = """
            [
                {"ItemId":4001,"Quantity":3,"RecipeId":7001},
                {"ItemId":4001,"Quantity":3,"RecipeId":7002},
                {"ItemId":4001,"Quantity":3},
                {"ItemId":4001,"Quantity":3,"HQ":false}
            ]
            """;
        var result = importer.ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal(4001u, order.ItemId);
        Assert.Equal(12, order.Quantity);
        Assert.Equal(7001u, order.PreferredRecipeId);
    }

    [Fact]
    public void Importer_KeepsDifferentQualitySettingsSeparate()
    {
        var importer = new OrderImporter();
        var json = """
            [
                {"ItemId":4001,"Quantity":3},
                {"ItemId":4001,"Quantity":3,"HQ":true}
            ]
            """;
        var result = importer.ImportFromJson(json);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(2, result.Orders.Count);
    }
}
