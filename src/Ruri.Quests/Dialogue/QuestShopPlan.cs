using System;

namespace Ruri.Quests.Dialogue;

/// <summary>State a shop purchase is decided on.</summary>
/// <param name="Wanted">Number the step asks for.</param>
/// <param name="Owned">Bags and armoury, worn pieces not counted.</param>
/// <param name="Room">Copies that still fit into the bags.</param>
public readonly record struct QuestShopState(int Wanted, int Owned, long Gil, long UnitPrice, int Room);

/// <summary>Amount of one shop purchase for a PurchaseItem step.</summary>
public static class QuestShopPlan
{
    public const int MaximumPerPurchase = 99;

    /// <summary>Number to buy now; 0 = the step has enough, or <c>Problem</c> says why not.</summary>
    public static (int Count, string? Problem) Next(QuestShopState state)
    {
        var missing = Math.Max(1, state.Wanted) - state.Owned;
        if (missing <= 0)
            return (0, null);
        if (state.UnitPrice <= 0)
            return (0, "读不到商品价格");
        // All or nothing: half of what a quest needs is gil spent for no progress.
        if (missing * state.UnitPrice > state.Gil)
            return (0, $"金币不够：还差 {missing} 个，每个 {state.UnitPrice} 金币");
        if (state.Room <= 0)
            return (0, "背包没有空位");
        return (Math.Min(Math.Min(missing, state.Room), MaximumPerPurchase), null);
    }
}
