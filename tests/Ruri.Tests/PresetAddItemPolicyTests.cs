using System.Collections.Generic;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Ui.Policy;
using Xunit;

namespace Ruri.Tests;

public sealed class PresetAddItemPolicyTests
{
    private static readonly ItemCatalogEntry Potion = new(49234, "4级刚力之宝药", 0, true, false, false);
    private static readonly CraftRecipe HqRecipe = new() { RecipeId = 7001, ItemResultId = 49234, CanHq = true };
    private static readonly CraftRecipe NqOnlyRecipe = new() { RecipeId = 7002, ItemResultId = 49234, CanHq = false };
    private static readonly CraftRecipe AlwaysCollectable = new() { RecipeId = 7003, IsCollectable = true };

    [Fact]
    public void HqCanBeChosenWhenAddingACraftedItem()
    {
        Assert.Null(PresetAddItemPolicy.Validate(OrderSourceIntent.Craft, HqRecipe, PresetItemQuality.Hq));

        var order = PresetAddItemPolicy.Build(Potion, 5, OrderSourceIntent.Craft, HqRecipe, PresetItemQuality.Hq, 0);

        Assert.True(order.Hq);
        Assert.False(order.Collectable);
        Assert.Equal(5, order.Quantity);
        Assert.Equal(OrderSourceIntent.Craft, order.SourceIntent);
        Assert.Equal(7001u, order.PreferredRecipeId);
        Assert.Equal(0, order.MaxUnitPrice);
    }

    [Fact]
    public void QualitiesTheRecipeCannotProduceAreRejectedAndCoerced()
    {
        Assert.NotNull(PresetAddItemPolicy.Validate(OrderSourceIntent.Craft, NqOnlyRecipe, PresetItemQuality.Hq));
        Assert.NotNull(PresetAddItemPolicy.Validate(OrderSourceIntent.Craft, HqRecipe, PresetItemQuality.Collectable));
        Assert.NotNull(PresetAddItemPolicy.Validate(OrderSourceIntent.Craft, null, PresetItemQuality.Normal));
        Assert.Equal(PresetItemQuality.Normal, PresetAddItemPolicy.Coerce(PresetItemQuality.Hq, NqOnlyRecipe));
        Assert.Equal(PresetItemQuality.Hq, PresetAddItemPolicy.Coerce(PresetItemQuality.Hq, HqRecipe));
        Assert.Equal(PresetItemQuality.Collectable, PresetAddItemPolicy.Coerce(PresetItemQuality.Normal, AlwaysCollectable));
    }

    [Fact]
    public void OptionalCollectableTiersAllowCollectableQuality()
    {
        var recipe = new CraftRecipe { RecipeId = 7004, CollectableQualityTiers = [5000, 6000] };

        Assert.True(PresetAddItemPolicy.CanCollect(recipe));
        Assert.Equal(PresetItemQuality.Normal, PresetAddItemPolicy.DefaultQuality(recipe));
        Assert.True(PresetAddItemPolicy.Build(Potion, 1, OrderSourceIntent.Craft, recipe, PresetItemQuality.Collectable, 0).Collectable);
    }

    [Fact]
    public void MarketPurchasesIgnoreQualityAndKeepThePriceCap()
    {
        Assert.Null(PresetAddItemPolicy.Validate(OrderSourceIntent.Purchase, null, PresetItemQuality.Hq));

        var order = PresetAddItemPolicy.Build(Potion, 3, OrderSourceIntent.Purchase, HqRecipe, PresetItemQuality.Hq, 4000);

        Assert.False(order.Hq);
        Assert.False(order.Collectable);
        Assert.Null(order.PreferredRecipeId);
        Assert.Equal(4000, order.MaxUnitPrice);
    }

    [Fact]
    public void AddingTheSameItemAndQualityMergesQuantity()
    {
        var hq = PresetAddItemPolicy.Build(Potion, 5, OrderSourceIntent.Craft, HqRecipe, PresetItemQuality.Hq, 0);
        var orders = new List<OrderImport> { hq };

        var (merged, index, wasMerged) = PresetAddItemPolicy.Merge(orders, hq with { Quantity = 2 });
        Assert.True(wasMerged);
        Assert.Equal(0, index);
        Assert.Single(merged);
        Assert.Equal(7, merged[0].Quantity);
        Assert.Equal(5, orders[0].Quantity); // the input list is not mutated

        var nq = PresetAddItemPolicy.Build(Potion, 1, OrderSourceIntent.Craft, HqRecipe, PresetItemQuality.Normal, 0);
        var (appended, appendedIndex, appendedMerged) = PresetAddItemPolicy.Merge(merged, nq);
        Assert.False(appendedMerged);
        Assert.Equal(1, appendedIndex);
        Assert.Equal(2, appended.Count);
    }

    [Fact]
    public void MergedQuantityIsCappedAtTheOrderMaximum()
    {
        var big = PresetAddItemPolicy.Build(Potion, QuantityPolicy.OrderMaximum, OrderSourceIntent.Craft, HqRecipe, PresetItemQuality.Normal, 0);

        var (merged, _, _) = PresetAddItemPolicy.Merge([big], big);

        Assert.Equal(QuantityPolicy.OrderMaximum, merged[0].Quantity);
    }
}
