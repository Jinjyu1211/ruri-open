using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Progression;

/// <summary>Item ids of the crafter / gatherer scrips and how shop sheets refer to them.</summary>
public static class ScripIds
{
    public const uint PurpleCrafter = 33913;
    public const uint PurpleGatherer = 33914;
    public const uint OrangeCrafter = 41784;
    public const uint OrangeGatherer = 41785;

    /// <summary>Every scrip currency caps at 4000.</summary>
    public const int Cap = 4000;

    /// <summary>
    /// CollectablesShopRewardScrip.Currency and SpecialShop costs with UseCurrencyType 16 use a
    /// small currency index instead of an item id (client data 2026.11: 2/4 purple, 6/7 orange).
    /// </summary>
    public static uint FromCurrencyIndex(uint index) => index switch
    {
        2 => PurpleCrafter,
        4 => PurpleGatherer,
        6 => OrangeCrafter,
        7 => OrangeGatherer,
        _ => 0,
    };

    public static bool IsScrip(uint itemId)
        => itemId is PurpleCrafter or PurpleGatherer or OrangeCrafter or OrangeGatherer;

    public static bool IsCrafterScrip(uint itemId) => itemId is PurpleCrafter or OrangeCrafter;

    public static string Name(uint itemId) => itemId switch
    {
        PurpleCrafter => "巧手紫票",
        PurpleGatherer => "大地紫票",
        OrangeCrafter => "巧手橙票",
        OrangeGatherer => "大地橙票",
        _ => itemId.ToString(),
    };
}

public enum CurrencyKind
{
    Scrip,
    Tomestone,
}

/// <summary>One currency balance read from the game (Currency container / tomestone API).</summary>
public sealed record CurrencyBalance(
    uint ItemId,
    string Name,
    CurrencyKind Kind,
    int Count,
    int Cap,
    int? WeeklyCount = null,
    int? WeeklyCap = null)
{
    public int RoomToCap => Cap <= 0 ? int.MaxValue : Math.Max(0, Cap - Count);
}

/// <summary>
/// Where an exchange entry sits in a scrip-exchange window (InclusionShop): category position,
/// sub-category position (both counted in sheet order) and the NPCs that open that window.
/// </summary>
public sealed record ExchangeRoute(uint InclusionShopId, int Page, int SubPage, IReadOnlyList<uint> NpcIds);

/// <summary>One NPC exchange entry paid with a scrip or tomestone (SpecialShop).</summary>
public sealed record ExchangeOffer
{
    public required uint ShopId { get; init; }
    public string ShopName { get; init; } = string.Empty;
    public required uint ItemId { get; init; }
    public string ItemName { get; init; } = string.Empty;
    public int ReceiveCount { get; init; } = 1;
    public required uint CostItemId { get; init; }
    public string CostName { get; init; } = string.Empty;
    public required int UnitCost { get; init; }

    /// <summary>NPCs that open this shop (ENpcBase ids); empty when none was found.</summary>
    public IReadOnlyList<uint> NpcIds { get; init; } = [];

    /// <summary>Scrip-exchange windows that list this entry (empty for plain exchange shops).</summary>
    public IReadOnlyList<ExchangeRoute> Routes { get; init; } = [];

    /// <summary>Quest that must be complete before the entry is listed (0 = none).</summary>
    public uint RequiredQuestId { get; init; }

    public int Affordable(int balance) => UnitCost <= 0 ? 0 : balance / UnitCost;
}

public sealed class ExchangeCatalog
{
    public static ExchangeCatalog Empty { get; } = new([]);

    public ExchangeCatalog(IEnumerable<ExchangeOffer> offers)
    {
        ArgumentNullException.ThrowIfNull(offers);
        // The same entry is often sold by several shop copies (and NPCs): keep the cheapest row
        // per item and cost, with every NPC that sells it (the builder lists located NPCs first).
        Offers = offers
            .Where(static offer => offer.ItemId != 0 && offer.CostItemId != 0 && offer.UnitCost > 0)
            .GroupBy(static offer => (offer.ItemId, offer.CostItemId))
            .Select(static group =>
            {
                var best = group.OrderBy(static offer => offer.UnitCost).ThenBy(static offer => offer.NpcIds.Count == 0).First();
                return best with
                {
                    NpcIds = group.SelectMany(static offer => offer.NpcIds).Distinct().ToArray(),
                    Routes = group.SelectMany(static offer => offer.Routes).Distinct().ToArray(),
                };
            })
            .OrderBy(static offer => offer.CostItemId)
            .ThenBy(static offer => offer.ShopId)
            .ThenBy(static offer => offer.UnitCost)
            .ToArray();
    }

    public IReadOnlyList<ExchangeOffer> Offers { get; }

    public IReadOnlyList<uint> Currencies => Offers.Select(static offer => offer.CostItemId).Distinct().ToArray();

    public IEnumerable<ExchangeOffer> ForCurrency(uint costItemId)
        => Offers.Where(offer => offer.CostItemId == costItemId);

    public IEnumerable<ExchangeOffer> Search(uint costItemId, string? text)
        => ForCurrency(costItemId).Where(offer => string.IsNullOrWhiteSpace(text)
            || offer.ItemName.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase)
            || offer.ShopName.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase));

    public ExchangeOffer? Find(uint itemId, uint costItemId)
        => Offers.FirstOrDefault(offer => offer.ItemId == itemId && offer.CostItemId == costItemId);
}

/// <summary>Result of checking an exchange request against the current balance.</summary>
public sealed record ExchangeCheck(bool Ok, int Quantity, int TotalCost, string Message);

public static class ExchangePlanner
{
    /// <summary>
    /// Clamps a requested exchange to what the balance pays for. <paramref name="quantity"/> 0
    /// means "as many as affordable".
    /// </summary>
    public static ExchangeCheck Check(ExchangeOffer offer, int quantity, int balance, int maxStack = 999)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var affordable = Math.Min(offer.Affordable(balance), Math.Max(1, maxStack));
        if (affordable <= 0)
            return new ExchangeCheck(false, 0, 0,
                $"{offer.CostName}不够：兑换 {offer.ItemName} 一次需要 {offer.UnitCost}，现在只有 {balance}。");
        var wanted = quantity <= 0 ? affordable : quantity;
        if (wanted > affordable)
            return new ExchangeCheck(false, 0, 0,
                $"{offer.CostName}不够：{offer.ItemName} ×{wanted} 需要 {wanted * offer.UnitCost}，现在只有 {balance}，最多换 {affordable} 个。");
        return new ExchangeCheck(true, wanted, wanted * offer.UnitCost,
            $"兑换 {offer.ItemName} ×{wanted}，花费 {offer.CostName} {wanted * offer.UnitCost}（剩 {balance - wanted * offer.UnitCost}）。");
    }
}
