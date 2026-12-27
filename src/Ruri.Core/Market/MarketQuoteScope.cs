using System;

namespace Ruri.Core.Market;

public static class MarketQuoteScope
{
    /// <summary>Resolves the Universalis scope selected by the purchase-range setting.</summary>
    public static string Resolve(
        MarketPurchaseScope purchaseScope,
        string dataCenter,
        string currentWorld)
        => purchaseScope switch
        {
            MarketPurchaseScope.CurrentWorld => Normalize(currentWorld),
            MarketPurchaseScope.SameDataCenter => ResolveSameDataCenter(dataCenter, currentWorld),
            _ => throw new ArgumentOutOfRangeException(nameof(purchaseScope)),
        };

    public static string Resolve(string dataCenter, string currentWorld, bool liveExecution)
    {
        var scope = liveExecution ? currentWorld : dataCenter;
        return string.IsNullOrWhiteSpace(scope) ? string.Empty : scope.Trim();
    }

    private static string Normalize(string value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();

    /// <summary>Always returns the logical data-center scope used for same-DC world selection.</summary>
    public static string ResolveSameDataCenter(string dataCenter, string currentWorld)
    {
        // CurrentWorld is the runtime truth after a world visit. Prefer its known CN
        // membership over a stale or mismatched data-center value from another source.
        if (ChinaDataCenterCatalog.TryGetDataCenter(currentWorld, out var currentDataCenter))
            return currentDataCenter;

        var scope = !string.IsNullOrWhiteSpace(dataCenter) ? dataCenter : currentWorld;
        return string.IsNullOrWhiteSpace(scope) ? string.Empty : scope.Trim();
    }
}
