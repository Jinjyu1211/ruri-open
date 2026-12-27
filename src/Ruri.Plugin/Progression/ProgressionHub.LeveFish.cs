using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Catalog;
using Ruri.Core.Dailies;
using Ruri.Core.Execution;
using Ruri.Core.Models;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>Fishing leves: whether the fish can be caught (place, window, bait within the spending limit), and getting the bait.</summary>
internal sealed partial class ProgressionHub
{
    /// <summary>Fish leves looked at per plan (each asks the fish guide).</summary>
    private const int FishLevesChecked = 24;

    /// <summary>What was found out about a fish leve.</summary>
    /// <param name="Bait">What is done about bait, for the player.</param>
    private sealed record LeveFishCheck(LeveBaitPlan Plan, string Bait)
    {
        public string? Problem => Plan.Problem;
    }

    /// <summary>Checks the best-paying fish leves of the candidates that were not checked yet.</summary>
    private async Task CheckFishLevesAsync(LeveRoundState state, IReadOnlyList<LeveInfo> candidates, LevePlanRequest request, CancellationToken cancellationToken)
    {
        var open = candidates.Where(l => l.Kind == LeveKind.Fish && !state.Fish.ContainsKey(l.LeveId)
                                         && LevePlanner.IsPlayable(l, state.Levels, state.AcceptedIds, request))
            .OrderByDescending(l => LevePlanner.Gil(l, request.Hq)).ThenByDescending(static l => l.Level).Take(FishLevesChecked).ToList();
        if (open.Count == 0)
            return;
        await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var leve in open)
        {
            cancellationToken.ThrowIfCancellationRequested();
            state.Fish[leve.LeveId] = await CheckFishAsync(leve, request, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<LeveFishCheck> CheckFishAsync(LeveInfo leve, LevePlanRequest request, CancellationToken cancellationToken)
    {
        LeveFishCheck No(string problem) => new(LeveBaitPlan.Nothing with { Problem = problem }, problem);
        if (Fishing is not { } fishing)
            return No("钓鱼不可用");
        var missing = leve.TotalItems - await _game.ReadItemCountAsync(leve.ItemId, false, cancellationToken).ConfigureAwait(false);
        if (missing <= 0)
            return new LeveFishCheck(LeveBaitPlan.Nothing, "包里已经够了");
        if (await fishing.NeedsAsync(leve.ItemId, missing, cancellationToken).ConfigureAwait(false) is not { } needs)
            return No("鱼类数据里没有这条鱼");
        if (!needs.HasPlace)
            return No("没有钓场坐标");
        if (needs.Window is { IsActive: false } window)
        {
            if (window.Start is not { } opens)
                return No("近期没有可钓的天气/时间");
            if (opens - DateTimeOffset.UtcNow > fishing.LongestWindowWait)
                return No($"现在钓不到，{opens.ToLocalTime():MM-dd HH:mm} 才行");
        }

        if (needs.Spearfish)
            return new LeveFishCheck(LeveBaitPlan.Nothing, "刺鱼（要装着渔叉）");
        var free = request.MaxSpend == 0;
        var markets = new Dictionary<uint, LeveBaitMarket>();
        foreach (var id in needs.Baits.Select(static b => b.ItemId).Append(LeveBait.VersatileLure).Distinct())
            markets[id] = await ReadBaitMarketAsync(id, cancellationToken).ConfigureAwait(false);
        var gil = await _game.ReadItemCountAsync(GilItem, false, cancellationToken).ConfigureAwait(false);
        var plan = LeveBait.Decide(needs.Baits.Select(static b => new LeveBaitNeed(b.ItemId, b.Wanted)).ToList(), id => markets[id], missing,
            LeveBait.GilLimit(request.MaxSpend), gil, allowCurrency: !free, ItemName);
        if (plan.Problem is { } problem)
            return new LeveFishCheck(plan, problem);
        var parts = needs.Baits.Where(b => markets[b.ItemId].Owned > 0).Select(b => $"{ItemName(b.ItemId)} 有 {markets[b.ItemId].Owned} 个").ToList();
        parts.AddRange(plan.Buy.Where(b => markets[b.Key].GilPrice is > 0).Select(b => $"买 {ItemName(b.Key)}×{b.Value}"));
        parts.AddRange(plan.Buy.Where(b => markets[b.Key].GilPrice is not > 0).Select(b => $"兑换 {ItemName(b.Key)}×{b.Value}"));
        parts.AddRange(plan.Exchange.Select(e => $"用 {ItemName(e.CurrencyId)} {e.Cost} 换 {ItemName(e.ItemId)}×{e.Count}"));
        if (plan.UsesVersatile)
            parts.Add(plan.Versatile > 0 ? $"买 万能拟饵×{plan.Versatile} 代替" : $"用万能拟饵代替（有 {markets[LeveBait.VersatileLure].Owned} 个）");
        return new LeveFishCheck(plan, "鱼饵：" + (parts.Count == 0 ? "不用" : string.Join("，", parts)) + (plan.Gil > 0 ? $"，约 {plan.Gil:N0} 金币" : string.Empty));
    }

    private async Task<LeveBaitMarket> ReadBaitMarketAsync(uint itemId, CancellationToken cancellationToken)
    {
        var owned = await _game.ReadItemCountAsync(itemId, false, cancellationToken).ConfigureAwait(false);
        var offers = _vendors.GetOffers(itemId);
        int? price = _vendors.BestGilOffer(itemId)?.GilUnitPrice is { } unit ? (int)Math.Ceiling(unit) : null;
        var exchange = new List<LeveBaitExchange>();
        var catalogs = await _catalogTask.ConfigureAwait(false);
        foreach (var offer in catalogs.Exchanges.Offers.Where(o => o.ItemId == itemId))
        {
            if (offer.RequiredQuestId != 0
                && (await _game.ReadCompletedQuestsAsync([offer.RequiredQuestId], cancellationToken).ConfigureAwait(false)).Count == 0)
                continue;
            exchange.Add(new LeveBaitExchange(offer.CostItemId, UnitCost(offer.UnitCost, offer.ReceiveCount),
                await CurrencyOwnedAsync(offer.CostItemId, cancellationToken).ConfigureAwait(false), Window: true));
        }

        foreach (var offer in offers.Where(o => o.Currency == VendorCurrencyKind.Item && exchange.All(e => e.CurrencyId != o.CostItemId)).DistinctBy(static o => o.CostItemId))
            exchange.Add(new LeveBaitExchange(offer.CostItemId, UnitCost((int)offer.Cost, (int)offer.ReceiveCount),
                await CurrencyOwnedAsync(offer.CostItemId, cancellationToken).ConfigureAwait(false), Window: false));
        return new LeveBaitMarket(owned, price, exchange);

        static int UnitCost(int cost, int receive) => (cost + Math.Max(1, receive) - 1) / Math.Max(1, receive);
    }

    private async Task<int> CurrencyOwnedAsync(uint itemId, CancellationToken cancellationToken)
        => Math.Max(Balance(itemId), await _game.ReadItemCountAsync(itemId, false, cancellationToken).ConfigureAwait(false));

    /// <summary>Catches the fish of a leve with the bait that was decided on (read again: an earlier fish may have used it up).</summary>
    private async Task<bool> FishForLeveAsync(LeveInfo leve, int missing, LevePlanRequest request, ProgressionCatalogs catalogs, CancellationToken cancellationToken)
    {
        _obtainProblem = null;
        await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
        var check = await CheckFishAsync(leve, request, cancellationToken).ConfigureAwait(false);
        if (check.Problem is { } problem)
        {
            _obtainProblem = problem;
            Report($"理符 {leve.Name}：不钓 {ItemName(leve.ItemId)}，{problem}");
            return false;
        }

        _log.Information($"[Leves] {leve.Name}: {check.Bait}");
        try
        {
            foreach (var (itemId, count, currencyId, _) in check.Plan.Exchange)
            {
                var offer = catalogs.Exchanges.Offers.First(o => o.ItemId == itemId && o.CostItemId == currencyId);
                Report($"理符：换鱼饵 {ItemName(itemId)}×{count}");
                await ExchangeAsync(offer, count, cancellationToken).ConfigureAwait(false);
            }

            if (check.Plan.Versatile > 0)
            {
                Report($"理符：买万能拟饵×{check.Plan.Versatile}");
                await BuyAsync(LeveBait.VersatileLure, check.Plan.Versatile, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (ProgressionException ex)
        {
            _obtainProblem = ex.Message;
            Report($"理符 {leve.Name}：{ex.Message}");
            return false;
        }

        // The fisher stocks up to 20: here only what was decided on.
        var left = check.Plan.Buy.ToDictionary(static b => b.Key, static b => b.Value);
        using var limit = BaitPurchases.Limit((baitId, _) => left.GetValueOrDefault(baitId));
        return await ObtainForJobAsync(leve.ItemId, missing, leve.JobId, false, catalogs, $"理符 {leve.Name}", cancellationToken).ConfigureAwait(false);
    }
}
