using System;
using Ruri.Core.Market;
using Ruri.Core.Models;

namespace Ruri;

internal static class MarketPlanningUiPolicy
{
    public static bool ShouldForceMarketRefresh(bool userInitiatedPlanCheck)
        => userInitiatedPlanCheck;

    public static string BuildEstimateKey(
        AcquisitionStrategy strategy,
        MarketPurchaseScope purchaseScope,
        string orderJson,
        string inventoryKey)
    {
        ArgumentNullException.ThrowIfNull(orderJson);
        ArgumentNullException.ThrowIfNull(inventoryKey);
        return $"{strategy}|{purchaseScope}|{orderJson}|{inventoryKey}";
    }
}
