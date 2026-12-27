using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Ruri.Quests.Dialogue;

/// <summary>What an exchange asks for one copy.</summary>
/// <param name="Owned">How much of it the player has.</param>
public readonly record struct QuestExchangeCost(string Name, long PerCopy, long Owned);

/// <summary>State a purchase in an exchange (seals, tomestones, items) is decided on.</summary>
/// <param name="Wanted">Number the step asks for.</param>
/// <param name="Owned">Bags and armoury, worn pieces not counted.</param>
public readonly record struct QuestExchangeState(int Wanted, int Owned, int Room, IReadOnlyList<QuestExchangeCost> Costs);

/// <summary>Amount of one purchase in an exchange.</summary>
public static class QuestExchangePlan
{
    /// <summary>Number to buy now; 0 = the step has enough, or <c>Problem</c> says why not.</summary>
    public static (int Count, string? Problem) Next(QuestExchangeState state)
    {
        var missing = Math.Max(1, state.Wanted) - state.Owned;
        if (missing <= 0)
            return (0, null);
        if (state.Costs.Count == 0 || state.Costs.Any(static cost => cost.PerCopy <= 0))
            return (0, "读不到兑换要的东西");
        // All or nothing, as in the gil shops.
        foreach (var cost in state.Costs)
        {
            if (cost.PerCopy * missing > cost.Owned)
                return (0, $"{cost.Name}不够：还差 {missing} 个，每个要 {cost.PerCopy}，现在有 {cost.Owned}");
        }

        return state.Room <= 0
            ? (0, "背包没有空位")
            : (Math.Min(Math.Min(missing, state.Room), QuestShopPlan.MaximumPerPurchase), null);
    }
}

/// <summary>A purchase ruri has ordered and the game asks to confirm.</summary>
public sealed record QuestExchangeOrder(string ItemName, int Count, long Cost)
{
    /// <summary>The question names the item and, besides it, only the ordered number and price.</summary>
    public bool Matches(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt) || ItemName.Length == 0)
            return false;
        var at = prompt.IndexOf(ItemName, StringComparison.Ordinal);
        if (at < 0)
            return false;
        var rest = prompt.Remove(at, ItemName.Length);
        return Numbers(rest).SequenceEqual([Count, Cost]);
    }

    private static IEnumerable<long> Numbers(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsAsciiDigit(text[i]))
                continue;
            var start = i;
            while (i < text.Length && (char.IsAsciiDigit(text[i]) || (text[i] == ',' && i + 1 < text.Length && char.IsAsciiDigit(text[i + 1]))))
                i++;
            yield return long.TryParse(text[start..i].Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value
                : -1;
        }
    }
}

/// <summary>Row of an item in an exchange window.</summary>
/// <param name="Index">Number the window takes for it.</param>
/// <param name="Costs">Item (0 = the window's own currency) and amount for one copy.</param>
public sealed record QuestExchangeRow(uint Index, IReadOnlyList<(uint Item, uint Amount)> Costs);

/// <summary>
/// Layout of the exchange windows ShopExchangeItem and ShopExchangeCurrency (window values by index). Anything that
/// does not look like it gives no row. Pending Manual Validation.
/// </summary>
public static class QuestExchangeWindow
{
    public const int OwnedCurrency = 86;
    public const int MaximumRows = 60;

    private const int Count = 4;
    private const int CurrencyCosts = 456;
    private const int Items = 1066;
    private const int Indexes = 1310;
    private const int ItemCosts = 2775;
    private const int ItemCostIds = 3141;
    private const int CostsPerRow = 3;

    /// <param name="value">Number at an index of the window's values; null when there is none.</param>
    /// <param name="currency">The window is paid in its own currency.</param>
    public static QuestExchangeRow? Find(Func<int, uint?> value, uint itemId, bool currency)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (itemId == 0 || value(Count) is not (> 0 and <= MaximumRows) || value(Count) is not { } count)
            return null;
        // An item that is listed twice (other price) is not decided here.
        var rows = Enumerable.Range(0, (int)count).Where(row => value(Items + row) == itemId).ToArray();
        if (rows is not [var found] || value(Indexes + found) is not { } index)
            return null;
        var costs = new List<(uint, uint)>();
        if (currency)
        {
            if (value(CurrencyCosts + found) is { } amount and > 0)
                costs.Add((0, amount));
        }
        else
        {
            for (var i = 0; i < CostsPerRow; i++)
            {
                var item = value(ItemCostIds + found * CostsPerRow + i) ?? 0;
                var amount = value(ItemCosts + found * CostsPerRow + i) ?? 0;
                if (item == 0 && amount == 0)
                    continue;
                if (item == 0 || amount == 0)
                    return null;
                costs.Add((item, amount));
            }
        }

        return costs.Count == 0 ? null : new QuestExchangeRow(index, costs);
    }
}

/// <summary>Row of an item in the grand company's shop, from the client's sheets.</summary>
/// <param name="Slot">Position in its list.</param>
public readonly record struct QuestSealShopEntry(byte GrandCompany, int Tier, int Category, int Slot, uint Cost, int Rank);

public static class QuestSealShop
{
    /// <summary>The list the window can be switched to (tier 1, materiel): the only one whose numbers are known.</summary>
    public const int KnownTier = 1;
    public const int KnownCategory = 1;

    /// <summary>Why the item is not bought, or null.</summary>
    public static string? WhyNot(QuestSealShopEntry? entry, byte grandCompany, int rank)
    {
        if (entry is not { } known || known.GrandCompany != grandCompany)
            return "你的大国防联军的军票商店里没有这件物品";
        if (known is not { Tier: KnownTier, Category: KnownCategory })
            return "这件物品不在军票商店的军需品里，请自己买好";
        return rank < known.Rank ? "军衔不够，买不了这件物品" : null;
    }
}
