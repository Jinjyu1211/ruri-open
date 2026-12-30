using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Ruri.Core.Inventory;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>Whether prices can be asked for now.</summary>
/// <param name="Ready">Omni answers and its market module can run.</param>
/// <param name="CanSearchHere">The place the character stands in has market access.</param>
public sealed record MarketLookupStatus(bool Ready, bool CanSearchHere, string Detail);

/// <summary>One offer as Omni reports it. Omni names the seller, not the retainer's id.</summary>
public sealed record OmniMarketListing(string ListingId, uint UnitPrice, int Quantity, bool Hq, string RetainerName);

/// <summary>The board's answer for one item.</summary>
public sealed record OmniMarketQuote(
    uint ItemId, DateTimeOffset ReadAt, IReadOnlyList<OmniMarketListing> Listings, IReadOnlyList<MarketSale> History)
{
    /// <summary>The client keeps at most this many offers; a full list may hide others.</summary>
    public const int OfferLimit = 100;

    /// <summary>Listing ids of mannequin offers; Omni does not mark them.</summary>
    public IReadOnlySet<string> Mannequins { get; init; } = new HashSet<string>();

    /// <summary>
    /// The quote for the price rules. Own retainers are recognised by name: they only sell on the home
    /// world, where the callers ask, and a retainer name exists once per world.
    /// </summary>
    public MarketSnapshot ToSnapshot(IReadOnlyDictionary<string, ulong> ownRetainers)
        => new(ItemId, ReadAt, Listings.Count < OfferLimit,
            Listings.Select(l => new MarketOffer(
                l.Hq, l.UnitPrice, l.Quantity, ownRetainers.GetValueOrDefault(l.RetainerName),
                Mannequins.Contains(l.ListingId))).ToArray())
        {
            History = History,
        };
}

/// <summary>
/// Market prices through Omni Toolbox's official IPC (<c>OmniToolbox.Market.StartSearch</c> /
/// <c>GetResult</c>, module VoidMarketBoard; IPC docs of 2026-12-29, Omni 1.2.3.4). It replaces
/// DailyRoutines' BetterMarketBoard and AutoRetainerWork as the price source for retainer listings.
/// One question at a time, spaced out: the server refuses faster ones (0x70000003).
/// </summary>
public sealed class OmniMarketPriceLookup
{
    internal const string StartSearchName = "OmniToolbox.Market.StartSearch";
    internal const string GetResultName = "OmniToolbox.Market.GetResult";
    private const int Attempts = 2;

    private readonly OmniToolboxIpcClient _ipc;
    private readonly IPluginLog _log;
    private readonly LookupTiming _timing;
    private readonly Func<uint, Task<IReadOnlySet<string>>>? _readMannequins;
    private readonly Func<Task>? _onFailure;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _nextQuery = DateTime.MinValue;
    private MarketLookupStatus _last = new(false, false, "正在检查 Omni Toolbox…");
    private int _refreshing;

    /// <summary>Waits between and inside questions; tests shorten them.</summary>
    internal sealed record LookupTiming(
        TimeSpan Gap, TimeSpan Timeout, TimeSpan RejectedPause, TimeSpan Poll, TimeSpan Settle, TimeSpan EmptySettle)
    {
        public static LookupTiming Default { get; } = new(
            TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(6),
            TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));
    }

    /// <param name="readMannequins">Listing ids of the mannequin offers in the game's copy of the search.</param>
    /// <param name="onFailure">Runs after a failed question, before it is asked again (quiets other market plugins).</param>
    public OmniMarketPriceLookup(
        IDalamudPluginInterface pluginInterface, IPluginLog log,
        Func<uint, Task<IReadOnlySet<string>>>? readMannequins, Func<Task>? onFailure)
        : this(pluginInterface, log, null, readMannequins, onFailure)
    {
    }

    internal OmniMarketPriceLookup(
        IDalamudPluginInterface pluginInterface, IPluginLog log, LookupTiming? timing,
        Func<uint, Task<IReadOnlySet<string>>>? readMannequins = null, Func<Task>? onFailure = null)
    {
        _readMannequins = readMannequins;
        _onFailure = onFailure;
        _ipc = new OmniToolboxIpcClient(pluginInterface);
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _timing = timing ?? LookupTiming.Default;
    }

    /// <summary>The last known status, without waiting; also asks for a new one in the background.</summary>
    public MarketLookupStatus ReadStatus()
    {
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) == 0)
            _ = RefreshAsync();
        return Volatile.Read(ref _last);
    }

    private async Task RefreshAsync()
    {
        try
        {
            await ProbeAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning($"[MarketLookup] Status check failed: {OmniToolboxIpcClient.Describe(ex)}");
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    public async Task<MarketLookupStatus> ProbeAsync(CancellationToken cancellationToken)
    {
        var status = await ProbeCoreAsync(cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _last, status);
        return status;
    }

    private async Task<MarketLookupStatus> ProbeCoreAsync(CancellationToken cancellationToken)
    {
        static MarketLookupStatus No(string detail) => new(false, false, detail);
        if (!_ipc.TryGate(OmniToolboxIpcMarketBridge.GetStatusName, out var getStatus, out var problem))
            return No(_ipc.DescribeMissingHost(OmniToolboxIpcMarketBridge.GetStatusName, problem));
        if (!_ipc.TryGate<uint>(StartSearchName, out _, out problem))
            return No(_ipc.DescribeMissingHost(StartSearchName, problem));
        if (!_ipc.TryGate<string>(GetResultName, out _, out problem))
            return No(_ipc.DescribeMissingHost(GetResultName, problem));

        JsonElement root;
        try
        {
            root = await _ipc.InvokeAsync(() => getStatus!.InvokeFunc(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return No($"查询 Omni 市场状态失败：{OmniToolboxIpcClient.Describe(ex)}");
        }

        var available = OmniJson.Bool(root, "available") ?? false;
        var here = OmniJson.Bool(root, "canPurchaseInCurrentArea") == true;
        // A place without market access may itself make canExecute false: that is not a missing module.
        if (available && (OmniJson.Bool(root, "canExecute") == true || OmniJson.Bool(root, "busy") == true))
            return new MarketLookupStatus(true, here, $"Omni Toolbox {_ipc.InstalledVersion()} 市场查价已就绪。");
        var (enabled, module) = await _ipc.ReadModuleAsync(OmniToolboxIpcMarketBridge.ModuleName, cancellationToken).ConfigureAwait(false);
        if (available && enabled == true && !here)
            return new MarketLookupStatus(true, false, "Omni Toolbox 已就绪；这里不能查市场，开始后会先去主城的传唤铃。");
        return No(OmniIpcText.Unavailable("市场查价", available, OmniJson.Text(root, "error"), OmniJson.Text(root, "statusKey"), module));
    }

    /// <summary>Asks the board for an item now. Null quote: <c>Problem</c> says why (Chinese).</summary>
    public async Task<(OmniMarketQuote? Quote, string? Problem)> QueryAsync(uint itemId, CancellationToken cancellationToken)
    {
        if (itemId == 0)
            return (null, "物品无效");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string? problem = null;
            for (var attempt = 1; attempt <= Attempts; attempt++)
            {
                var wait = _nextQuery - MonotonicClock.UtcNow;
                if (wait > TimeSpan.Zero)
                    await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
                OmniMarketQuote? quote;
                try
                {
                    (quote, problem) = await AskAsync(itemId, cancellationToken).ConfigureAwait(false);
                    if (quote is not null && _readMannequins is not null)
                        quote = quote with { Mannequins = await _readMannequins(itemId).ConfigureAwait(false) };
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    (quote, problem) = (null, OmniToolboxIpcClient.Describe(ex));
                }

                if (quote is not null)
                {
                    _nextQuery = MonotonicClock.UtcNow + _timing.Gap;
                    return (quote, null);
                }

                _nextQuery = MonotonicClock.UtcNow + _timing.RejectedPause;
                _log.Warning($"[MarketLookup] {itemId}：第 {attempt} 次查价失败：{problem}");
                if (_onFailure is not null)
                    await _onFailure().ConfigureAwait(false);
            }

            return (null, problem);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(OmniMarketQuote? Quote, string? Problem)> AskAsync(uint itemId, CancellationToken cancellationToken)
    {
        if (!_ipc.TryGate<uint>(StartSearchName, out var start, out var problem))
            return (null, _ipc.DescribeMissingHost(StartSearchName, problem));
        if (!_ipc.TryGate<string>(GetResultName, out var getResult, out problem))
            return (null, _ipc.DescribeMissingHost(GetResultName, problem));

        cancellationToken.ThrowIfCancellationRequested();
        var request = OmniToolboxIpcClient.ParseRequest(
            await _ipc.InvokeAsync(() => start!.InvokeFunc(itemId)).ConfigureAwait(false));
        if (!request.Accepted || request.OperationId is not { } id)
            return (null, OmniIpcText.Explain(request.Error));

        var finished = false;
        try
        {
            var deadline = MonotonicClock.UtcNow + _timing.Timeout;
            var lastCount = -1;
            var since = DateTime.MinValue;
            while (MonotonicClock.UtcNow < deadline)
            {
                await Task.Delay(_timing.Poll, cancellationToken).ConfigureAwait(false);
                var root = await _ipc.InvokeAsync(() => getResult!.InvokeFunc(id), cancellationToken).ConfigureAwait(false);
                var operation = OmniToolboxIpcClient.ParseOperation(root, id);
                if (operation is { IsTerminal: true, State: not OmniOperationState.Succeeded })
                {
                    finished = true;
                    return (null, $"Omni 查价没有完成（{operation.State}，{OmniIpcText.Explain(operation.Error)}）");
                }

                if (OmniJson.Bool(root, "dataReady") != true || OmniJson.Bool(root, "matchesSearch") != true
                    || OmniJson.Int(root, "itemID") != (int)itemId)
                {
                    lastCount = -1;
                    continue;
                }

                if (!TryParse(root, itemId, out var quote, out var error))
                    return (null, error);

                // Offers come in pages of ten: only taken once the list stopped growing.
                if (quote!.Listings.Count != lastCount)
                {
                    lastCount = quote.Listings.Count;
                    since = MonotonicClock.UtcNow;
                    continue;
                }

                if (OmniJson.Bool(root, "busy") != true
                    && MonotonicClock.UtcNow - since >= (lastCount > 0 ? _timing.Settle : _timing.EmptySettle))
                {
                    finished = true;
                    return (quote, null);
                }
            }

            return (null, "Omni 查价超时");
        }
        finally
        {
            if (!finished)
                await CancelAsync(id).ConfigureAwait(false);
        }
    }

    private async Task CancelAsync(string operationId)
    {
        try
        {
            if (_ipc.TryGate<string>(OmniToolboxIpcMarketBridge.CancelName, out var cancel, out _))
                await _ipc.InvokeAsync(() => cancel!.InvokeFunc(operationId)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning($"[MarketLookup] Could not cancel the search: {OmniToolboxIpcClient.Describe(ex)}");
        }
    }

    /// <summary>
    /// Fails on any offer it cannot read: a skipped cheap one would lead to a wrong price.
    /// Sales only help when nobody sells, so unreadable ones are left out.
    /// </summary>
    internal static bool TryParse(JsonElement root, uint itemId, out OmniMarketQuote? quote, out string? error)
    {
        quote = null;
        error = "Omni 返回的市场数据格式不认识";
        if (!root.TryGetProperty("listings", out var listings) || listings.ValueKind != JsonValueKind.Array)
            return false;
        var offers = new List<OmniMarketListing>();
        foreach (var item in listings.EnumerateArray())
        {
            if (OmniJson.Int(item, "unitPrice") is not (> 0 and var price) || OmniJson.Int(item, "quantity") is not (> 0 and var quantity)
                || OmniJson.Bool(item, "isHQ") is not { } hq || OmniJson.Text(item, "retainerName") is not { } seller
                || (OmniJson.Int(item, "itemID") is { } id && id != (int)itemId))
                return false;
            offers.Add(new OmniMarketListing(OmniJson.Text(item, "listingID") ?? string.Empty, (uint)price, quantity, hq, seller));
        }

        var sales = new List<MarketSale>();
        if (root.TryGetProperty("history", out var history) && history.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in history.EnumerateArray())
            {
                if (OmniJson.Int(item, "unitPrice") is > 0 and var price && OmniJson.Bool(item, "isHQ") is { } hq
                    && DateTimeOffset.TryParse(OmniJson.Text(item, "purchaseTime"), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var at))
                    sales.Add(new MarketSale(hq, (uint)price, at));
            }
        }

        quote = new OmniMarketQuote(itemId, DateTimeOffset.UtcNow, offers, sales);
        error = null;
        return true;
    }
}
