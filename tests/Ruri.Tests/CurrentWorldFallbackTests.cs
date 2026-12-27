using System;
using System.Linq;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Planning;
using Ruri.Planning.Market;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Home-world-first purchase routing: CurrentWorld scope keeps buying on the current
/// world while its listings cover the need, falls back to the cheapest world in the
/// SAME data center (never cross-DC) when local depth runs short, and only fails when
/// no single world in the data center has enough. The cross-world fallback is exactly
/// what surfaces in the purchase confirmation popup.
/// </summary>
public sealed class CurrentWorldFallbackTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static InventorySnapshot EmptyInventory
        => new() { Items = new System.Collections.Generic.Dictionary<uint, (int, int)>(), EmptySlots = 100 };

    private static MaterialStrategyOptimizer Optimizer()
        => new(new EmptyRecipeProvider(), new EverythingPurchaseClassifier());

    private sealed class EmptyRecipeProvider : Ruri.Core.Interfaces.IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId) => null;
        public CraftRecipe? GetRecipe(uint recipeId) => null;
        public bool HasRecipe(uint itemId) => false;
    }

    private sealed class EverythingPurchaseClassifier : Ruri.Core.Interfaces.IMaterialSourceClassifier
    {
        public MaterialSourceType Classify(uint itemId) => MaterialSourceType.MarketBoard;
    }

    [Fact]
    public void CurrentWorldDepthShort_FallsBackToSameDataCenterWorld()
    {
        var optimizer = Optimizer();
        var quote = new MarketPriceQuote(
            49228, "莫古力", Now, Now,
            [
                new MarketListing(6_999, 10, false, 1044, "白银乡", Now),
                new MarketListing(6_899, 30, false, 1175, "梦羽宝境", Now),
            ]);

        var result = optimizer.Optimize(
            [new Order { ItemId = 49228, Quantity = 20, SourceIntent = OrderSourceIntent.Purchase }],
            EmptyInventory,
            new System.Collections.Generic.Dictionary<uint, MarketPriceQuote> { [49228] = quote },
            AcquisitionStrategy.SpeedFirst,
            Now,
            allowStaleQuotes: false,
            purchaseScope: MarketPurchaseScope.CurrentWorld,
            currentWorld: "白银乡");

        Assert.True(result.Success, result.ErrorMessage);
        var target = Assert.Single(Assert.Single(result.Orders).MaterialMarketTargets);
        Assert.Equal("梦羽宝境", target.WorldName);
        Assert.Equal(1175u, target.WorldId);
    }

    [Fact]
    public void CurrentWorldDepthSufficient_StaysOnCurrentWorld()
    {
        var optimizer = Optimizer();
        // 白银乡 has enough depth and a HIGHER price than the sibling world: the home
        // world still wins under CurrentWorld scope.
        var quote = new MarketPriceQuote(
            49228, "莫古力", Now, Now,
            [
                new MarketListing(6_999, 30, false, 1044, "白银乡", Now),
                new MarketListing(5_999, 30, false, 1175, "梦羽宝境", Now),
            ]);

        var result = optimizer.Optimize(
            [new Order { ItemId = 49228, Quantity = 20, SourceIntent = OrderSourceIntent.Purchase }],
            EmptyInventory,
            new System.Collections.Generic.Dictionary<uint, MarketPriceQuote> { [49228] = quote },
            AcquisitionStrategy.SpeedFirst,
            Now,
            allowStaleQuotes: false,
            purchaseScope: MarketPurchaseScope.CurrentWorld,
            currentWorld: "白银乡");

        Assert.True(result.Success, result.ErrorMessage);
        var target = Assert.Single(Assert.Single(result.Orders).MaterialMarketTargets);
        Assert.Equal("白银乡", target.WorldName);
        Assert.Equal(1044u, target.WorldId);
    }

    [Fact]
    public void NoSingleWorldDeepEnough_FailsWithBigZoneMessage()
    {
        var optimizer = Optimizer();
        var quote = new MarketPriceQuote(
            49228, "莫古力", Now, Now,
            [
                new MarketListing(6_999, 10, false, 1044, "白银乡", Now),
                new MarketListing(6_899, 5, false, 1175, "梦羽宝境", Now),
            ]);

        var result = optimizer.Optimize(
            [new Order { ItemId = 49228, Quantity = 20, SourceIntent = OrderSourceIntent.Purchase }],
            EmptyInventory,
            new System.Collections.Generic.Dictionary<uint, MarketPriceQuote> { [49228] = quote },
            AcquisitionStrategy.SpeedFirst,
            Now,
            allowStaleQuotes: false,
            purchaseScope: MarketPurchaseScope.CurrentWorld,
            currentWorld: "白银乡");

        Assert.False(result.Success);
        Assert.Contains("大区 莫古力", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("白银乡", result.ErrorMessage, StringComparison.Ordinal);
    }
}
