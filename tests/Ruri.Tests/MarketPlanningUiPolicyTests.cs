using Ruri.Core.Market;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class MarketPlanningUiPolicyTests
{
    [Fact]
    public void ExplicitPlanCheckForcesMarketRefresh()
    {
        Assert.True(MarketPlanningUiPolicy.ShouldForceMarketRefresh(userInitiatedPlanCheck: true));
        Assert.False(MarketPlanningUiPolicy.ShouldForceMarketRefresh(userInitiatedPlanCheck: false));
    }

    [Fact]
    public void EstimateKeyChangesWhenPurchaseScopeChanges()
    {
        var currentWorld = MarketPlanningUiPolicy.BuildEstimateKey(
            AcquisitionStrategy.SpeedFirst,
            MarketPurchaseScope.CurrentWorld,
            "orders",
            "inventory");
        var sameDataCenter = MarketPlanningUiPolicy.BuildEstimateKey(
            AcquisitionStrategy.SpeedFirst,
            MarketPurchaseScope.SameDataCenter,
            "orders",
            "inventory");

        Assert.NotEqual(currentWorld, sameDataCenter);
    }
}
