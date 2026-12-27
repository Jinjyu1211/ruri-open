using System;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class ExecutionLocationPolicyTests
{
    [Fact]
    public void ConfigurationDefaultsPreserveCurrentLocationAndSameDataCenterPurchases()
    {
        var configuration = new PluginConfiguration();

        Assert.Equal(CraftingLocation.Current, configuration.CraftingLocation);
        Assert.Equal(MarketPurchaseScope.SameDataCenter, configuration.MarketPurchaseScope);
    }

    [Theory]
    [InlineData(MarketPurchaseScope.CurrentWorld, "莫古力", "白银乡", "白银乡")]
    [InlineData(MarketPurchaseScope.SameDataCenter, "莫古力", "白银乡", "莫古力")]
    public void MarketQuoteScope_ResolvesConfiguredPurchaseScope(
        MarketPurchaseScope purchaseScope,
        string dataCenter,
        string currentWorld,
        string expected)
    {
        var scope = MarketQuoteScope.Resolve(purchaseScope, dataCenter, currentWorld);

        Assert.Equal(expected, scope);
    }

    [Fact]
    public void CurrentWorldPurchaseRejectsTargetFromAnotherWorld()
    {
        var error = MarketPurchasePolicy.ValidateTarget(
            MarketPurchaseScope.CurrentWorld,
            "白银乡",
            new MarketPurchaseTarget { ItemId = 1, WorldName = "红玉海" });

        Assert.Contains("白银乡", error, StringComparison.Ordinal);
    }

    [Fact]
    public void SameDataCenterPurchaseAllowsAnotherWorldTarget()
    {
        var error = MarketPurchasePolicy.ValidateTarget(
            MarketPurchaseScope.SameDataCenter,
            "白银乡",
            new MarketPurchaseTarget { ItemId = 1, WorldName = "红玉海" });

        Assert.Null(error);
    }
}
