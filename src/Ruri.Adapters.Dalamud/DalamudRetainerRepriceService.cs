using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using Ruri.Core.Inventory;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

public sealed record RetainerRepriceResult(bool Success, string Message, IReadOnlyList<RepriceDecision> Decisions, int Changed);

/// <summary>
/// 改价: opens every retainer that sells something once, reads its listings, looks every item up on the
/// home world's board once per run (through DailyRoutines' BetterMarketBoard, as new listings do) and
/// sets the prices <see cref="RetainerRepricePolicy"/> decides. Without <c>go</c> nothing is changed.
/// Every price set is read back; the first one that is not confirmed ends the run. Pending manual validation.
/// </summary>
public sealed class DalamudRetainerRepriceService
{
    /// <summary>Between two market questions: the server refuses faster ones (0x70000003).</summary>
    private static readonly TimeSpan QueryGap = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan RejectedPause = TimeSpan.FromSeconds(6);

    /// <summary>The client keeps at most this many offers; a full list may hide others.</summary>
    private const int OfferLimit = 100;

    private readonly RetainerBellSession _session;
    private readonly IFramework _framework;
    private readonly IDataManager _data;
    private readonly IPluginLog _log;
    private readonly DailyRoutinesRetainerBridge _dailyRoutines;
    private readonly IMarketRequestObserver _observer;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Random _random = new();
    private DateTime _nextQuery = DateTime.MinValue;

    public DalamudRetainerRepriceService(
        RetainerBellSession session, IDataManager data, IPluginLog log, DailyRoutinesRetainerBridge dailyRoutines, IMarketRequestObserver observer)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _framework = session.Framework;
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _dailyRoutines = dailyRoutines ?? throw new ArgumentNullException(nameof(dailyRoutines));
        _observer = observer ?? throw new ArgumentNullException(nameof(observer));
    }

    /// <param name="go">False: only log what would change.</param>
    /// <param name="onlyItem">0 = every listing.</param>
    /// <param name="onlyRetainer">Empty = every retainer that sells something.</param>
    /// <param name="maxChanges">Stops after this many changed prices.</param>
    /// <param name="approved">Only these listings (what a preview showed as changing); null = no such limit.</param>
    public async Task<RetainerRepriceResult> RunAsync(
        bool go, uint onlyItem, string onlyRetainer, int maxChanges, RepriceRules rules, CancellationToken cancellationToken,
        IReadOnlySet<RepriceKey>? approved = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return new RetainerRepriceResult(false, "已经有改价在运行。", [], 0);
        var decisions = new List<RepriceDecision>();
        var changed = 0;
        RetainerRepriceResult Fail(string message) => new(false, message, decisions, changed);
        try
        {
            Report("准备");
            var lookup = await _framework.Run(() =>
            {
                _dailyRoutines.RestoreMarketModules();
                return (Ok: _dailyRoutines.TryEnsurePriceLookup(out var detail), Detail: detail);
            }, cancellationToken).ConfigureAwait(false);
            if (!lookup.Ok)
                return Fail(lookup.Detail);
            if (!await _session.WaitForAsync(() => _dailyRoutines.PriceLookupReady, TimeSpan.FromSeconds(12), cancellationToken).ConfigureAwait(false))
                return Fail("DailyRoutines 的“优化市场板”模块没有就绪，查不了价。");
            if (!await _session.EnsureHomeWorldAsync(cancellationToken).ConfigureAwait(false))
                return Fail("无法返回角色所属服务器，雇员只能在所属服务器使用。");
            if (!await _session.EnsureBellOpenAsync(cancellationToken).ConfigureAwait(false))
                return Fail($"无法打开雇员列表：{_session.LastFailure}");
            var retainers = await _session.ReadRetainersAsync(cancellationToken).ConfigureAwait(false);
            var own = retainers.Select(static r => r.RetainerId).ToHashSet();
            var selling = retainers.Where(r => r.Available && r.MarketItemCount > 0 && (onlyRetainer.Length == 0 || r.Name == onlyRetainer)
                                               && (approved is null || approved.Any(key => key.RetainerId == r.RetainerId))).ToArray();
            if (selling.Length == 0)
                return new RetainerRepriceResult(true, "没有雇员在卖东西。", decisions, 0);
            var markets = new Dictionary<uint, MarketSnapshot?>();
            foreach (var retainer in selling)
            {
                Report($"进入雇员 {retainer.Name}");
                if (!await _session.EnterRetainerAsync(retainer, cancellationToken).ConfigureAwait(false)
                    || !await _session.OpenSellListAsync(cancellationToken).ConfigureAwait(false))
                    return Fail(_session.LastFailure);
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                var listings = (await _framework.Run(() => ReadListings(retainer), cancellationToken).ConfigureAwait(false))
                    .Where(l => (onlyItem == 0 || l.ItemId == onlyItem) && (approved is null || approved.Contains(RepriceKey.Of(l)))).ToArray();
                foreach (var listing in listings)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!markets.TryGetValue(listing.ItemId, out var market) || (market is not null && DateTimeOffset.UtcNow - market.ReadAt > rules.MaxAge))
                    {
                        Report($"查价 {listing.Name}");
                        market = await QueryAsync(listing.ItemId, cancellationToken).ConfigureAwait(false);
                        markets[listing.ItemId] = market;
                    }

                    var decision = RetainerRepricePolicy.Decide(listing, market, own, rules, DateTimeOffset.UtcNow);
                    decisions.Add(decision);
                    _log.Information($"[RetainerReprice] {retainer.Name} {listing.Slot + 1}号 {listing.Name}{(listing.Hq ? "HQ" : string.Empty)}×{listing.Quantity} {listing.Price:N0}"
                                     + (decision.Action == RepriceAction.Set ? $" → {decision.NewPrice:N0}（{decision.Reason}）" : $" 不变（{decision.Reason}）"));
                    if (!go || decision.Action != RepriceAction.Set)
                        continue;
                    if (changed >= maxChanges)
                        break;
                    if (!await SetPriceAsync(listing, decision.NewPrice, cancellationToken).ConfigureAwait(false))
                        return Fail($"{listing.Name} 的价格没有确认改成 {decision.NewPrice:N0}，已停止，请看一下这个栏位。");
                    changed++;
                    await Task.Delay(400 + _random.Next(400), cancellationToken).ConfigureAwait(false);
                }

                if (!await _session.LeaveRetainerAsync(cancellationToken).ConfigureAwait(false))
                    return Fail(_session.LastFailure);
                if (go && changed >= maxChanges)
                    break;
            }

            var wanted = decisions.Count(static d => d.Action == RepriceAction.Set);
            var message = go
                ? $"改价完成：看了 {decisions.Count} 个出售栏位，改了 {changed} 个。"
                : $"改价预览：看了 {decisions.Count} 个出售栏位，会改 {wanted} 个（没有改）。";
            return new RetainerRepriceResult(true, message, decisions, changed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "[RetainerReprice] failed.");
            return Fail($"改价出错：{ex.Message}");
        }
        finally
        {
            await _session.CleanupAsync().ConfigureAwait(false);
            try
            {
                await _framework.Run(_dailyRoutines.ReleasePriceLookup).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Warning($"[RetainerReprice] Releasing the price lookup module failed: {ex.Message}");
            }

            _gate.Release();
        }
    }

    private unsafe IReadOnlyList<OwnListing> ReadListings(RetainerEntry retainer)
    {
        var result = new List<OwnListing>();
        var manager = InventoryManager.Instance();
        var market = manager == null ? null : manager->GetInventoryContainer(InventoryType.RetainerMarket);
        if (market == null || !market->IsLoaded)
            return result;
        var items = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        for (var i = 0; i < Math.Min(20, (int)market->Size); i++)
        {
            var slot = market->GetInventorySlot(i);
            if (slot == null || slot->ItemId == 0)
                continue;
            var id = slot->GetBaseItemId();
            var row = items.GetRowOrDefault(id);
            var price = manager->GetRetainerMarketPrice((short)i);
            result.Add(new OwnListing(retainer.RetainerId, retainer.Name, i, id, row?.Name.ExtractText() ?? $"物品 {id}",
                slot->IsHighQuality(), (int)slot->Quantity, price > uint.MaxValue ? 0 : (uint)price)
            {
                VendorPrice = row?.PriceLow ?? 0,
            });
        }

        return result;
    }

    /// <summary>The board's answer for an item, asked for now; null when refused or not complete in time.</summary>
    private async Task<MarketSnapshot?> QueryAsync(uint itemId, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var wait = _nextQuery - MonotonicClock.UtcNow;
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
            var before = _observer.Read();
            var asked = await _framework.Run(() => _dailyRoutines.TrySearchItem(itemId), cancellationToken).ConfigureAwait(false);
            _nextQuery = MonotonicClock.UtcNow + QueryGap;
            if (!asked || !before.IsAvailable)
            {
                _log.Warning($"[RetainerReprice] {itemId}：查价没有发出（发送 {asked}，观察 {before.IsAvailable}）。");
                return null;
            }

            var deadline = MonotonicClock.UtcNow + QueryTimeout;
            var rejected = false;
            var lastCount = -1;
            var stableSince = DateTime.MinValue;
            while (MonotonicClock.UtcNow < deadline)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                var now = _observer.Read();
                if (now.ResultSequence <= before.ResultSequence || now.ResultItemId != itemId)
                    continue;
                if (now.ResultError != 0)
                {
                    rejected = true;
                    break;
                }

                var (ready, count, offers) = await _framework.Run(() => ReadOffers(itemId), cancellationToken).ConfigureAwait(false);
                if (!ready || count != lastCount)
                {
                    lastCount = ready ? count : -1;
                    stableSince = MonotonicClock.UtcNow;
                    continue;
                }

                // The list comes in pages of ten: only taken once it stopped growing. The proxy's own "waiting"
                // flag stays set on the CN client (seen live 2026-11-24), so an empty list just has to last longer.
                if (MonotonicClock.UtcNow - stableSince >= TimeSpan.FromMilliseconds(count > 0 ? 1000 : 3000))
                    return new MarketSnapshot(itemId, DateTimeOffset.UtcNow, count < OfferLimit, offers);
            }

            var board = await _framework.Run(DescribeBoard, cancellationToken).ConfigureAwait(false);
            _log.Information($"[RetainerReprice] {itemId}：查价{(rejected ? "被拒绝" : "没有结果")}（第 {attempt} 次），{board}。");
            _nextQuery = MonotonicClock.UtcNow + RejectedPause;
        }

        return null;
    }

    private static unsafe string DescribeBoard()
    {
        var proxy = InfoProxyItemSearch.Instance();
        return proxy == null ? "读不到交易板" : $"交易板物品 {proxy->SearchItemId} 条数 {proxy->ListingCount} 等待 {proxy->WaitingForListings}";
    }

    private static unsafe (bool Ready, int Count, IReadOnlyList<MarketOffer> Offers) ReadOffers(uint itemId)
    {
        var proxy = InfoProxyItemSearch.Instance();
        if (proxy == null || proxy->SearchItemId != itemId)
            return (false, 0, []);
        var count = (int)proxy->ListingCount;
        var listings = proxy->Listings;
        if (count > listings.Length)
            return (false, 0, []);
        var offers = new List<MarketOffer>(count);
        for (var i = 0; i < count; i++)
        {
            ref var listing = ref listings[i];
            if (listing.ItemId != itemId || listing.UnitPrice == 0)
                return (false, 0, []);
            offers.Add(new MarketOffer(listing.IsHqItem, listing.UnitPrice, (int)listing.Quantity, listing.RetainerId, listing.IsMannequin));
        }

        return (true, count, offers);
    }

    /// <summary>Sets one price when the slot still holds the same listing, and reads it back.</summary>
    private async Task<bool> SetPriceAsync(OwnListing listing, uint price, CancellationToken cancellationToken)
    {
        var sent = await _framework.Run(() =>
        {
            unsafe
            {
                var manager = InventoryManager.Instance();
                var market = manager == null ? null : manager->GetInventoryContainer(InventoryType.RetainerMarket);
                var slot = market == null || !market->IsLoaded ? null : market->GetInventorySlot(listing.Slot);
                if (slot == null || slot->GetBaseItemId() != listing.ItemId || slot->IsHighQuality() != listing.Hq
                    || (int)slot->Quantity != listing.Quantity || manager->GetRetainerMarketPrice((short)listing.Slot) != listing.Price
                    || !_session.SellListReady())
                    return false;
                manager->SetRetainerMarketPrice((short)listing.Slot, price);
                var atk = RaptureAtkModule.Instance();
                if (atk != null)
                    atk->AgentUpdateFlag |= RaptureAtkModule.AgentUpdateFlags.RetainerMarketInventoryUpdate;
                return true;
            }
        }, cancellationToken).ConfigureAwait(false);
        if (!sent)
            return false;
        return await _session.WaitForAsync(() =>
        {
            unsafe
            {
                var manager = InventoryManager.Instance();
                return manager != null && manager->GetRetainerMarketPrice((short)listing.Slot) == price;
            }
        }, TimeSpan.FromSeconds(6), CancellationToken.None).ConfigureAwait(false);
    }

    private static void Report(string text)
        => Ruri.Core.Execution.OperationProgress.Report($"改价：{text}");
}
