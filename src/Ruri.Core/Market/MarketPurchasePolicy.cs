using System;
using Ruri.Core.Models;

namespace Ruri.Core.Market;

/// <summary>Validates the final market target immediately before a purchase is dispatched.</summary>
public static class MarketPurchasePolicy
{
    public static string? ValidateTarget(
        MarketPurchaseScope scope,
        string? currentWorld,
        MarketPurchaseTarget? target)
    {
        if (!Enum.IsDefined(scope))
            return "市场购买范围无效。";

        if (scope != MarketPurchaseScope.CurrentWorld)
            return null;

        if (string.IsNullOrWhiteSpace(currentWorld))
            return "当前服务器不可用，已拒绝当前服务器购买。";
        if (target is null || string.IsNullOrWhiteSpace(target.WorldName))
            return "当前服务器购买缺少目标服务器，已拒绝购买。";
        if (!string.Equals(
                currentWorld.Trim(),
                target.WorldName.Trim(),
                StringComparison.OrdinalIgnoreCase))
        {
            return $"当前服务器购买仅允许 {currentWorld.Trim()}，目标为 {target.WorldName.Trim()}。";
        }

        return null;
    }
}
