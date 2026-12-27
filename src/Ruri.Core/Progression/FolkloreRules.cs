using System;
using System.Collections.Generic;

namespace Ruri.Core.Progression;

/// <summary>When a folklore tome is needed, and when it may be bought on its own.</summary>
public static class FolkloreRules
{
    /// <summary>
    /// The GatheringSubCategory an item needs (0 = none). A fish has its own. A gathered item needs
    /// one only when every node holding it belongs to one: an ordinary node gives it without.
    /// </summary>
    public static uint RequiredCategory(uint fishCategory, IEnumerable<uint> nodeCategories)
    {
        ArgumentNullException.ThrowIfNull(nodeCategories);
        if (fishCategory != 0)
            return fishCategory;
        var found = 0u;
        foreach (var category in nodeCategories)
        {
            if (category == 0)
                return 0;
            if (found == 0)
                found = category;
        }

        return found;
    }

    /// <summary>
    /// Why the tome is not bought, or null. The balance must stay at or above the tome's price, so a
    /// purchase the player did not ask for never empties the purse.
    /// </summary>
    public static string? BuyProblem(bool autoBuy, int balance, int price, string tomeName, string costName)
    {
        if (!autoBuy)
            return $"还没读 {tomeName}，自动买传承录的设置是关的。";
        if (price <= 0)
            return $"读不到 {tomeName} 的价格，没有买。";
        if (balance < price)
            return $"{tomeName} 要 {price} {costName}，现在只有 {balance}，没有买。";
        return null;
    }

    public static string PurchaseNote(string itemName, string tomeName, int price, string costName, int balance)
        => $"{itemName} 需要 {tomeName}：花 {price} {costName}兑换（现有 {balance}，买完剩 {balance - price}）";
}
