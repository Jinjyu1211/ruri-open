using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Dailies;

/// <summary>A bait the fisher's method uses, and how many it likes to have.</summary>
public sealed record LeveBaitNeed(uint ItemId, int Wanted);

/// <summary>How a bait can be had.</summary>
/// <param name="GilPrice">Price at an NPC for gil; null = none sells it for gil.</param>
/// <param name="Exchange">Ways to get it for another currency.</param>
public sealed record LeveBaitMarket(int Owned, int? GilPrice, IReadOnlyList<LeveBaitExchange> Exchange)
{
    public static readonly LeveBaitMarket None = new(0, null, []);
}

/// <param name="UnitCost">For one bait.</param>
/// <param name="Window">A scrip exchange (bought before fishing); otherwise the fisher buys it at the NPC.</param>
public sealed record LeveBaitExchange(uint CurrencyId, int UnitCost, int Balance, bool Window);

/// <summary>What is done about bait for one fish leve.</summary>
/// <param name="Problem">Why it cannot be fished; null = it can.</param>
/// <param name="Buy">Bought at an NPC by the fisher: bait id to how many at most.</param>
/// <param name="Exchange">Exchanged for scrips before fishing.</param>
/// <param name="Versatile">万能拟饵 to buy (0 = none needed).</param>
/// <param name="UsesVersatile">万能拟饵 stands in for a bait that cannot be had.</param>
public sealed record LeveBaitPlan(
    string? Problem, long Gil, IReadOnlyDictionary<uint, int> Buy, IReadOnlyList<(uint ItemId, int Count, uint CurrencyId, int Cost)> Exchange,
    int Versatile, bool UsesVersatile)
{
    public static readonly LeveBaitPlan Nothing = new(null, 0, new Dictionary<uint, int>(), [], 0, false);
}

/// <summary>
/// Whether the bait for a fish leve is there or can be had within the limit: what the bag holds, NPCs
/// for gil, other currencies (not when only free leves are done), else 万能拟饵, which fits every water.
/// </summary>
public static class LeveBait
{
    public const uint VersatileLure = 29717;

    /// <summary>Gil for bait that still counts as nothing when only free leves are done.</summary>
    public const int CheapGil = 1500;

    /// <summary>Fewer than this are not worth a trip to the water.</summary>
    public static int Usable(int fish) => Math.Max(1, fish) + 2;

    /// <summary>Gil limit for bait under the request's spending limit.</summary>
    public static int GilLimit(int? maxSpend) => maxSpend is { } limit ? Math.Max(CheapGil, limit) : 5000;

    public static LeveBaitPlan Decide(
        IReadOnlyList<LeveBaitNeed> needs, Func<uint, LeveBaitMarket> market, int fish, int gilLimit, long gilOwned, bool allowCurrency, Func<uint, string> name)
    {
        ArgumentNullException.ThrowIfNull(needs);
        ArgumentNullException.ThrowIfNull(market);
        ArgumentNullException.ThrowIfNull(name);
        var usable = Usable(fish);
        var left = Math.Min(Math.Max(0, gilLimit), Math.Max(0, gilOwned));
        var gil = 0L;
        var buy = new Dictionary<uint, int>();
        var exchange = new List<(uint, int, uint, int)>();
        var spent = new Dictionary<uint, int>();
        string? lacking = null;
        foreach (var need in needs.Where(static n => n.ItemId != 0).DistinctBy(static n => n.ItemId))
        {
            var found = market(need.ItemId);
            if (found.Owned >= usable)
                continue;
            var wanted = Math.Max(usable, need.Wanted) - found.Owned;
            if (found.GilPrice is > 0 and var price)
            {
                var count = (int)Math.Min(wanted, left / price);
                if (found.Owned + count >= usable)
                {
                    if (count > 0)
                        buy[need.ItemId] = count;
                    gil += (long)count * price;
                    left -= (long)count * price;
                    continue;
                }
            }

            var way = allowCurrency
                ? found.Exchange.Where(e => e.UnitCost > 0 && found.Owned + Affordable(e) >= usable).OrderByDescending(static e => e.Window).FirstOrDefault()
                : null;
            if (way is not null)
            {
                var count = Math.Min(wanted, Affordable(way));
                spent[way.CurrencyId] = spent.GetValueOrDefault(way.CurrencyId) + (count * way.UnitCost);
                if (way.Window)
                    exchange.Add((need.ItemId, count, way.CurrencyId, count * way.UnitCost));
                else
                    buy[need.ItemId] = count;
                continue;
            }

            lacking ??= found.GilPrice is > 0 and var dear
                ? $"鱼饵 {name(need.ItemId)} 只有 {found.Owned} 个，买够要 {dear * (long)(usable - found.Owned):N0} 金币，超过上限"
                : found.Exchange.Count == 0
                    ? $"鱼饵 {name(need.ItemId)} 只有 {found.Owned} 个，没有 NPC 卖"
                    : $"鱼饵 {name(need.ItemId)} 只有 {found.Owned} 个，要用 "
                      + string.Join(" 或 ", found.Exchange.Select(e => $"{name(e.CurrencyId)}（每个 {e.UnitCost}，现有 {e.Balance}）"))
                      + (allowCurrency ? "，不够换" : "，只做免费的不换");

            int Affordable(LeveBaitExchange e) => Math.Max(0, e.Balance - spent.GetValueOrDefault(e.CurrencyId)) / Math.Max(1, e.UnitCost);
        }

        if (lacking is null)
            return new LeveBaitPlan(null, gil, buy, exchange, 0, false);
        var lure = market(VersatileLure);
        var lures = Math.Max(0, usable - lure.Owned);
        if (lures == 0)
            return new LeveBaitPlan(null, gil, buy, exchange, 0, true);
        if (lure.GilPrice is not (> 0 and var each) || (long)lures * each > left)
            return new LeveBaitPlan($"{lacking}；万能拟饵也没有", 0, new Dictionary<uint, int>(), [], 0, false);
        return new LeveBaitPlan(null, gil + ((long)lures * each), buy, exchange, lures, true);
    }
}
