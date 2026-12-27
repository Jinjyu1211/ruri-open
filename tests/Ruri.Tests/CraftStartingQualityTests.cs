using System.Collections.Generic;
using Ruri.Core.Models;
using Ruri.Crafting.Execution;
using Xunit;

namespace Ruri.Tests;

public sealed class CraftStartingQualityTests
{
    [Fact]
    public void Calculate_WeightsOnlyHqEligibleIngredientsByItemLevel()
    {
        var recipe = new CraftRecipe
        {
            CraftQualityMax = 10_000,
            MaterialQualityFactor = 100,
            IngredientQuality =
            [
                new CraftIngredientQuality(100, Quantity: 2, CanBeHq: true, ItemLevel: 10),
                new CraftIngredientQuality(200, Quantity: 1, CanBeHq: true, ItemLevel: 20),
                new CraftIngredientQuality(300, Quantity: 5, CanBeHq: false, ItemLevel: 90),
            ],
        };
        var inventory = new InventorySnapshot
        {
            Items = new Dictionary<uint, (int Total, int Hq)>
            {
                [100] = (2, 1),
                [200] = (1, 1),
                [300] = (5, 5),
            },
            EmptySlots = 10,
        };

        var quality = CraftStartingQualityCalculator.Calculate(recipe, inventory);

        Assert.Equal(7_500, quality);
    }

    [Fact]
    public void Calculate_ClampsHqCountToOneCraftRequirement()
    {
        var recipe = new CraftRecipe
        {
            CraftQualityMax = 5_000,
            MaterialQualityFactor = 50,
            IngredientQuality =
            [
                new CraftIngredientQuality(100, Quantity: 2, CanBeHq: true, ItemLevel: 10),
            ],
        };
        var inventory = new InventorySnapshot
        {
            Items = new Dictionary<uint, (int Total, int Hq)> { [100] = (99, 99) },
            EmptySlots = 10,
        };

        Assert.Equal(2_500, CraftStartingQualityCalculator.Calculate(recipe, inventory));
    }
}
