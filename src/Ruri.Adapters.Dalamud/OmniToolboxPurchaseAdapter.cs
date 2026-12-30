using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Ruri.Core.Catalog;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Buys market-board and NPC materials through Omni Toolbox's official IPC. Each accepted
/// request is tracked and cancelled by the operation ID Omni returns, and success still
/// requires the inventory increase to be observed (Omni's state alone never completes a step).
/// </summary>
public sealed class OmniToolboxPurchaseAdapter : IExternalPurchaseService, ISourceAwarePurchaseProbe
{
    private const string IntegrationName = "Omni Toolbox";
    private const string LoadingStatusKey = "Feature.MarketPurchase.Status.Loading";
    private static readonly TimeSpan DefaultPurchaseTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DefaultNoProgressTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultRequestAcceptanceTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ProviderCancellationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultMarketRequestInterval = TimeSpan.FromSeconds(3);

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly IInventoryProvider _inventoryProvider;
    private readonly IPluginLog _log;
    private readonly IOmniMarketPurchaseBridge _marketBridge;
    private readonly IOmniNpcPurchaseBridge _npcBridge;
    private readonly IVendorCatalog? _vendorCatalog;
    private readonly TimeSpan _purchaseTimeout;
    private readonly TimeSpan _noProgressTimeout;
    private readonly TimeSpan _pollInterval;
    private readonly TimeSpan _requestAcceptanceTimeout;
    private readonly TimeSpan _providerSettleTimeout;
    private readonly TimeSpan _marketRequestInterval;
    private readonly IMarketRequestObserver? _marketObserver;
    private readonly IMarketQueryNoiseSilencer _noiseSilencer;
    private readonly TimeSpan _marketRecoveryBackoff;
    private readonly TimeSpan _marketQuietTimeout;
    private readonly TimeSpan _marketRejectionInterval;
    private const int MaxMarketQueryRetries = 2;
    // Protected by _runGate. Measure from the end of the previous market operation,
    // since one purchase can issue more than one query inside Omni.
    private long? _lastMarketOperationEndedAt;
    // Item of the latest market result seen while waiting for quiet (another source's query).
    private uint _lastBackgroundQueryItemId;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly object _sync = new();
    private readonly CancellationTokenSource _unloadCancellation = new();
    private IntegrationStatus _status = IntegrationStatus.Unavailable(
        IntegrationName, "Omni Toolbox 还没检测。");
    private CancellationTokenSource? _activeCancellation;
    private MaterialSourceType? _activeSource;
    private bool _activeProviderCancellationDispatched;
    private bool _activeProviderInvoked;
    private bool _activeProviderNeedsCleanup;
    private string? _activeOperationId;
    private bool _disposed;

    public OmniToolboxPurchaseAdapter(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IInventoryProvider inventoryProvider,
        IPluginLog log,
        IOmniMarketPurchaseBridge? marketBridge = null,
        IOmniNpcPurchaseBridge? npcBridge = null,
        TimeSpan? purchaseTimeout = null,
        TimeSpan? noProgressTimeout = null,
        TimeSpan? pollInterval = null,
        TimeSpan? requestAcceptanceTimeout = null,
        TimeSpan? providerSettleTimeout = null,
        TimeSpan? marketRequestInterval = null,
        IMarketRequestObserver? marketObserver = null,
        TimeSpan? marketRecoveryBackoff = null,
        TimeSpan? marketQuietTimeout = null,
        TimeSpan? marketRejectionInterval = null,
        IMarketQueryNoiseSilencer? marketNoiseSilencer = null,
        IVendorCatalog? vendorCatalog = null,
        Func<uint, string, float, float, CancellationToken, Task<bool>>? ensureInTerritory = null,
        Func<uint, uint, string, float, float, CancellationToken, Task<bool>>? walkToNpc = null)
    {
        _vendorCatalog = vendorCatalog;
        _ensureInTerritory = ensureInTerritory;
        _walkToNpc = walkToNpc;
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _inventoryProvider = inventoryProvider ?? throw new ArgumentNullException(nameof(inventoryProvider));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _marketBridge = marketBridge ?? new OmniToolboxIpcMarketBridge(pluginInterface, log);
        _npcBridge = npcBridge ?? new OmniToolboxIpcNpcBridge(pluginInterface, log);
        _purchaseTimeout = RequirePositive(purchaseTimeout ?? DefaultPurchaseTimeout, nameof(purchaseTimeout));
        _noProgressTimeout = RequirePositive(
            noProgressTimeout ?? DefaultNoProgressTimeout,
            nameof(noProgressTimeout));
        _pollInterval = RequirePositive(pollInterval ?? DefaultPollInterval, nameof(pollInterval));
        _requestAcceptanceTimeout = RequirePositive(
            requestAcceptanceTimeout ?? DefaultRequestAcceptanceTimeout,
            nameof(requestAcceptanceTimeout));
        _providerSettleTimeout = RequirePositive(
            providerSettleTimeout ?? TimeSpan.FromSeconds(5), nameof(providerSettleTimeout));
        _marketRequestInterval = RequirePositive(
            marketRequestInterval ?? DefaultMarketRequestInterval, nameof(marketRequestInterval));
        _marketObserver = marketObserver;
        _noiseSilencer = marketNoiseSilencer ?? new DailyRoutinesMarketBoardSilencer(pluginInterface, log);
        _marketRecoveryBackoff = RequirePositive(
            marketRecoveryBackoff ?? TimeSpan.FromSeconds(8), nameof(marketRecoveryBackoff));
        _marketQuietTimeout = RequirePositive(
            marketQuietTimeout ?? TimeSpan.FromSeconds(25), nameof(marketQuietTimeout));
        _marketRejectionInterval = RequirePositive(
            marketRejectionInterval ?? TimeSpan.FromSeconds(5), nameof(marketRejectionInterval));
        if (_noProgressTimeout > _purchaseTimeout)
            throw new ArgumentOutOfRangeException(
                nameof(noProgressTimeout),
                "No-progress timeout cannot exceed the overall purchase timeout.");
    }

    public IntegrationStatus GetStatus() => Volatile.Read(ref _status);

    public async Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _unloadCancellation.Token);
        try
        {
            var snapshot = await ReadMarketSnapshotAsync(linked.Token).ConfigureAwait(false);
            return Publish(ToIntegrationStatus(snapshot));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[OmniToolbox] Probe failed; purchase integration is unavailable.");
            return Publish(IntegrationStatus.Unavailable(IntegrationName, $"检测失败：{Describe(ex)}"));
        }
    }

    /// <summary>
    /// Probes the Omni module that will serve <paramref name="source"/>: market board
    /// (VoidMarketBoard) or NPC shop (VoidNPCShop). The plain overload only covers the market.
    /// </summary>
    public async Task<IntegrationStatus> ProbeAsync(
        MaterialSourceType source,
        CancellationToken cancellationToken = default)
    {
        if (source != MaterialSourceType.Vendor)
            return await ProbeAsync(cancellationToken).ConfigureAwait(false);

        ThrowIfDisposed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _unloadCancellation.Token);
        try
        {
            return await ReadIntegrationStatusAsync(source, vendorRoute: null, linked.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[OmniToolbox] NPC shop probe failed; NPC purchases are unavailable.");
            return IntegrationStatus.Unavailable(IntegrationName, $"检测 NPC 商店购买失败：{Describe(ex)}");
        }
    }

    public async Task<ExternalRunResult> ExecutePurchaseAsync(
        uint itemId,
        int quantity,
        MaterialSourceType source,
        bool isHq,
        int maxUnitPrice,
        CancellationToken cancellationToken = default)
    {
        var aimedAt = source == MaterialSourceType.Vendor ? PreferredGilOffer(itemId) : null;
        var result = await ExecutePurchaseCoreAsync(itemId, quantity, source, isHq, maxUnitPrice, cancellationToken).ConfigureAwait(false);
        // A vendor Omni cannot walk to (2026-11-23: 神拳痕 素材商人 on a ledge, AutoPathUnavailable
        // every time) is skipped from now on and the next vendor of the item is tried once, named to
        // Omni so it goes there. Only after a plain rejection: anything that arrived or is unknown
        // must not be bought twice.
        for (var retry = 0; retry < 2
                && result.Disposition == ExternalRunDisposition.Rejected
                && result.Detail?.Contains("AutoPathUnavailable", StringComparison.Ordinal) == true
                && aimedAt is { } failed; retry++)
        {
            lock (UnreachableVendors)
                UnreachableVendors.Add(failed.NpcId);
            if (PreferredGilOffer(itemId) is not { } next)
                break;
            aimedAt = next;
            _log.Warning($"[OmniToolbox] Vendor {failed.NpcName} ({failed.NpcId}) in {failed.TerritoryName} is unreachable; trying {next.NpcName} in {next.TerritoryName}.");
            result = await ExecutePurchaseCoreAsync(itemId, quantity, source, isHq, maxUnitPrice, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>Vendors Omni failed to reach this session (npc ids).</summary>
    private static readonly System.Collections.Generic.HashSet<uint> UnreachableVendors = [];

    /// <summary>A vendor of the item failed before: Omni's own choice may be that one again.</summary>
    private bool HasUnreachableVendor(uint itemId)
    {
        if (_vendorCatalog is null)
            return false;
        lock (UnreachableVendors)
            return _vendorCatalog.GetOffers(itemId).Any(static offer => UnreachableVendors.Contains(offer.NpcId));
    }

    /// <summary>
    /// Whether a vendor's map position belongs to the zone the player is in. Snapshot offers may carry
    /// only the zone name; without id and name nothing is known, and it does not count as the same.
    /// </summary>
    public static bool IsVendorZone(uint offerTerritoryId, string? offerTerritoryName, uint currentTerritoryId, string? currentTerritoryName)
        => offerTerritoryId != 0
            ? offerTerritoryId == currentTerritoryId
            : !string.IsNullOrWhiteSpace(offerTerritoryName)
              && string.Equals(offerTerritoryName.Trim(), currentTerritoryName?.Trim(), StringComparison.Ordinal);

    /// <summary>The best gil vendor of the item that is not known to be unreachable (or any, for the price).</summary>
    private VendorOffer? PreferredGilOffer(uint itemId, bool includeUnreachable = false)
    {
        if (_vendorCatalog is null)
            return null;
        lock (UnreachableVendors)
        {
            return _vendorCatalog.GetOffers(itemId)
                .Where(static offer => offer.Currency == VendorCurrencyKind.Gil && offer.Cost > 0)
                .Where(offer => includeUnreachable || !UnreachableVendors.Contains(offer.NpcId))
                .OrderBy(static offer => offer.RequiresUnlock)
                .ThenBy(static offer => offer.GilUnitPrice)
                .ThenBy(static offer => offer.IsHousingDistrict)
                .ThenByDescending(static offer => offer.HasLocation)
                .FirstOrDefault();
        }
    }

    private async Task<ExternalRunResult> ExecutePurchaseCoreAsync(
        uint itemId,
        int quantity,
        MaterialSourceType source,
        bool isHq,
        int maxUnitPrice,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (itemId == 0 || quantity <= 0)
            return ExternalRunResult.Rejected("购买需要有效的物品和数量。");
        if (source is not (MaterialSourceType.Vendor or MaterialSourceType.MarketBoard))
            return ExternalRunResult.Rejected($"Omni Toolbox 不支持这种来源（{source}）。");
        if (source == MaterialSourceType.Vendor && isHq)
            return ExternalRunResult.Rejected("NPC 商店买不到 HQ 素材。");
        if (source == MaterialSourceType.MarketBoard && maxUnitPrice < 0)
            return ExternalRunResult.Rejected("交易板购买的单价上限不能是负数。");

        var isMarket = source == MaterialSourceType.MarketBoard;
        var effectiveMaxUnitPrice = isMarket && maxUnitPrice == 0 ? int.MaxValue : maxUnitPrice;
        var priceLimitLabel = isMarket && maxUnitPrice == 0
            ? $"最低价（不限价）"
            : effectiveMaxUnitPrice.ToString();

        var acquired = false;
        var providerSettled = false;
        var gateHeld = false;
        var vendorRoute = isMarket ? null : OmniVendorRouteCatalog.Find(itemId);
        CancellationTokenSource? active = null;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _unloadCancellation.Token);
            await _runGate.WaitAsync(linked.Token).ConfigureAwait(false);
            gateHeld = true;

            var status = await ReadIntegrationStatusAsync(source, vendorRoute, linked.Token).ConfigureAwait(false);
            Publish(status);
            if (!status.IsAvailable)
                return ExternalRunResult.Rejected(
                    status.Detail ?? "Omni Toolbox 不可用。", PurchaseFailureKind.ProviderUnavailable);

            // The previous purchase (or a world visit) may still be settling. Wait briefly
            // for the provider to go idle instead of rejecting the next step outright.
            var busyDeadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(10);
            while (status.IsBusy && MonotonicClock.UtcNow < busyDeadline)
            {
                linked.Token.ThrowIfCancellationRequested();
                await Task.Delay(_pollInterval, linked.Token).ConfigureAwait(false);
                status = Publish(await ReadIntegrationStatusAsync(source, vendorRoute, linked.Token)
                    .ConfigureAwait(false));
            }
            if (!status.IsAvailable)
                return ExternalRunResult.Rejected(
                    status.Detail ?? "Omni Toolbox 不可用。", PurchaseFailureKind.ProviderUnavailable);
            if (status.IsBusy)
                return ExternalRunResult.Rejected("Omni Toolbox 仍在忙碌 (busy)，请稍后重试。", PurchaseFailureKind.Busy);

            active = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            lock (_sync)
            {
                if (_disposed)
                    return ExternalRunResult.Rejected("Omni Toolbox 连接已关闭。");
                _activeCancellation = active;
                _activeSource = source;
                _activeProviderCancellationDispatched = false;
                _activeProviderInvoked = false;
                _activeProviderNeedsCleanup = false;
                _activeOperationId = null;
            }

            if (isMarket)
            {
                await WaitForMarketRequestIntervalAsync(active.Token).ConfigureAwait(false);
                if (!await WaitForMarketQuietOrSilenceAsync(active.Token).ConfigureAwait(false))
                    return ExternalRunResult.Rejected(DescribeNoisyMarket(), PurchaseFailureKind.Busy);
                // Availability may change during the cooldown. Do not dispatch into a
                // provider started manually (or unloaded) while we were waiting.
                var ready = await ReadMarketSnapshotAsync(active.Token).ConfigureAwait(false);
                if (!ready.PluginLoaded || !ready.IsCompatible || !ready.IsAvailable || ready.IsBusy)
                    return ExternalRunResult.Rejected(
                        "市场查询间隔等待结束，但 Omni 购买模块尚未就绪；未发送购买请求。",
                        ready.IsBusy ? PurchaseFailureKind.Busy : PurchaseFailureKind.ProviderUnavailable);
            }

            var before = _inventoryProvider.GetSnapshot();
            if (!before.IsAvailable)
                return ExternalRunResult.Rejected(before.UnavailableReason ?? "购买前读不到背包。");

            var baseline = before.GetItemCount(itemId);
            if (vendorRoute != null)
            {
                var requiredCurrency = checked((long)quantity * vendorRoute.UnitCost);
                var availableCurrency = before.GetItemCount(vendorRoute.CostItemId).Total;
                if (availableCurrency < requiredCurrency)
                {
                    return ExternalRunResult.Rejected(
                        $"{vendorRoute.ItemName} x{quantity} 需要 {vendorRoute.CostItemName} "
                        + $"{requiredCurrency}，现在只有 {availableCurrency}。",
                        PurchaseFailureKind.Currency);
                }

                _log.Information(
                    $"[OmniToolbox] Fixed vendor selected: Item={vendorRoute.ItemName} ({itemId}), "
                    + $"Vendor={vendorRoute.TerritoryName} {vendorRoute.VendorName}, "
                    + $"VendorId={vendorRoute.VendorId}, Map=({vendorRoute.MapX:0.0}, {vendorRoute.MapY:0.0}), "
                    + $"Cost={vendorRoute.CostItemName} {requiredCurrency}.");
            }

            if (!isMarket && vendorRoute is null && CheckVendorCurrency(itemId, quantity, before) is { } currencyProblem)
                return currencyProblem;

            // Omni walks to the vendor when it thinks the zone is reachable on foot, which fails
            // from a housing ward (2026-11-22: "AutoPathUnavailable" after a minute of running into
            // a cliff). Teleport to the vendor's zone first when the player is elsewhere.
            var chosenOffer = !isMarket && vendorRoute is null ? PreferredGilOffer(itemId) : null;
            var zoneReached = true;
            if (chosenOffer is { HasLocation: true } && _ensureInTerritory is not null)
            {
                zoneReached = await _ensureInTerritory(
                    chosenOffer.TerritoryId, chosenOffer.TerritoryName, chosenOffer.MapX, chosenOffer.MapY, active.Token).ConfigureAwait(false);
                if (!zoneReached)
                    _log.Warning($"[OmniToolbox] Could not teleport to vendor zone {chosenOffer.TerritoryName} ({chosenOffer.TerritoryId}); letting Omni route.");
            }

            // Omni's own route fails in some zones (2026-11-23, 神拳痕: AutoPathUnavailable with the
            // vendor in view): walk next to the vendor first so Omni only has to talk. Not after a failed
            // teleport; the walk itself checks the zone before it uses the map position.
            if (chosenOffer is not null && zoneReached && _walkToNpc is not null
                && await _walkToNpc(chosenOffer.NpcId, chosenOffer.TerritoryId, chosenOffer.TerritoryName, chosenOffer.MapX, chosenOffer.MapY, active.Token)
                    .ConfigureAwait(false))
            {
                _log.Information($"[OmniToolbox] Walked to vendor {chosenOffer.NpcName} ({chosenOffer.NpcId}) before the purchase.");
            }

            // Omni picks the vendor, unless one of the item's vendors could not be reached: then the next one is named.
            var vendorId = vendorRoute?.VendorId
                ?? (chosenOffer is not null && HasUnreachableVendor(itemId) ? chosenOffer.NpcId : 0u);
            var dispatchLabel = isMarket
                ? $"Market.StartPurchase({itemId}, {(isHq ? "HQ" : "NQ")}, {quantity}, {effectiveMaxUnitPrice})"
                : $"NPCShop.StartPurchase({itemId}, {quantity}, VendorId={vendorId})";
            _log.Information(
                $"[OmniToolbox] Dispatching purchase: Source={source}, ItemId={itemId}, "
                + $"Quality={(isHq ? "HQ" : "NQ")}, Quantity={quantity}, PriceLimit={priceLimitLabel}, "
                + $"BaselineTotal={baseline.Total}, BaselineHq={baseline.Hq}, Dispatch=\"{dispatchLabel}\".");

            var dispatchAttempts = 0;
            var queryRetries = 0;
            MarketAttemptEvidence? marketAttempt = null;
            OmniOperationRequest request;
            OmniMarketPurchaseSnapshot? lastRejectedSnapshot = null;
            if (isMarket)
            {
                var acceptanceDeadline = MonotonicClock.UtcNow + _requestAcceptanceTimeout;
                while (true)
                {
                    dispatchAttempts++;
                    (request, marketAttempt) = await DispatchMarketAsync(
                            itemId, isHq, quantity, effectiveMaxUnitPrice, active)
                        .ConfigureAwait(false);
                    if (request.Accepted)
                        break;

                    lastRejectedSnapshot = await ReadMarketSnapshotAsync(active.Token).ConfigureAwait(false);
                    var transient = IsTransientMarketBoardUnavailable(request.Error)
                                    || IsTransientMarketBoardUnavailable(lastRejectedSnapshot.Value.StatusKey);
                    if (!transient || MonotonicClock.UtcNow >= acceptanceDeadline)
                        break;

                    _log.Information(
                        $"[OmniToolbox] StartPurchase temporarily unavailable after world/state transition; "
                        + $"retrying attempt {dispatchAttempts + 1}. Error={request.Error ?? "-"}, "
                        + $"StatusKey={FormatStatusKey(lastRejectedSnapshot.Value.StatusKey)}.");
                    await Task.Delay(_pollInterval, active.Token).ConfigureAwait(false);
                }
            }
            else
            {
                // Omni rejects a new NPC request while it is still closing the previous shop
                // (seen 2026-11-22: a request sent 1 ms after the last purchase was confirmed came
                // back "request_rejected"). Nothing was sent, so retry for a few seconds.
                var acceptanceDeadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(8);
                while (true)
                {
                    dispatchAttempts++;
                    request = await DispatchAsync(
                            token => _npcBridge.RequestPurchaseAsync(itemId, checked((uint)quantity), vendorId, token),
                            source,
                            active)
                        .ConfigureAwait(false);
                    if (request.Accepted
                        || !string.Equals(request.Error, "request_rejected", StringComparison.OrdinalIgnoreCase)
                        || MonotonicClock.UtcNow >= acceptanceDeadline)
                        break;
                    _log.Information($"[OmniToolbox] NPCShop.StartPurchase rejected (Omni still busy); retrying attempt {dispatchAttempts + 1}.");
                    await Task.Delay(TimeSpan.FromMilliseconds(1000), active.Token).ConfigureAwait(false);
                }
            }

            if (!request.Accepted)
            {
                if (isMarket)
                {
                    var rejected = lastRejectedSnapshot
                        ?? await ReadMarketSnapshotAsync(active.Token).ConfigureAwait(false);
                    return ExternalRunResult.Rejected(
                        $"Omni Toolbox 未受理市场购买请求（尝试 {dispatchAttempts} 次）：{OmniIpcText.Explain(request.Error)}。"
                        + $"StatusKey={FormatStatusKey(rejected.StatusKey)}.");
                }

                return ExternalRunResult.Rejected(
                    $"Omni Toolbox 未受理 NPC 购买请求 {dispatchLabel}：{OmniIpcText.Explain(request.Error)}。");
            }

            var operationId = request.OperationId;
            acquired = true;
            _log.Information(
                $"[OmniToolbox] Purchase accepted: Source={source}, ItemId={itemId}, OperationID={operationId ?? "<none>"}.");
            OperationProgress.Report(
                $"购买：已派发 {(isMarket ? "交易板" : "NPC")} 物品 {itemId} ×{quantity}，等待到账");

            var startedAt = MonotonicClock.UtcNow;
            var deadline = startedAt + _purchaseTimeout;
            var lastProgressAt = startedAt;
            var baselineQualityCount = GetQualityCount(baseline, isHq);
            var lastObservedCount = baselineQualityCount;
            string? lastStateLog = null;
            OmniOperationState? terminalState = null;
            var terminalObservations = 0;
            DateTimeOffset? succeededAt = null;
            var legacyBusyObserved = false;
            while (MonotonicClock.UtcNow < deadline)
            {
                active.Token.ThrowIfCancellationRequested();
                var current = _inventoryProvider.GetSnapshot();
                if (!current.IsAvailable)
                    return ExternalRunResult.Indeterminate(
                        current.UnavailableReason ?? "发出购买后读不到背包。");

                var observedCount = GetQualityCount(current.GetItemCount(itemId), isHq);
                var increase = observedCount - baselineQualityCount;
                if (increase >= quantity)
                {
                    // Inventory can update before Omni has released its UI/navigation.
                    // Do not start the next purchase or return trip while it still owns them.
                    providerSettled = await WaitForProviderIdleAsync(source, operationId, active.Token)
                        .ConfigureAwait(false);
                    if (!providerSettled)
                        return ExternalRunResult.Indeterminate(
                            "物品已到账，但 Omni 购买流程尚未结束或状态不可用；已停止采购，请核对库存后继续。");
                    _log.Information(
                        $"[OmniToolbox] Purchase inventory-confirmed: ItemId={itemId}, "
                        + $"Quality={(isHq ? "HQ" : "NQ")}, Requested={quantity}, Increase={increase}, "
                        + $"PriceLimit={priceLimitLabel}.");
                    return ExternalRunResult.Completed(
                        $"已买到 {increase} 个{(isHq ? " HQ" : string.Empty)}，确认在背包。");
                }

                // Provider state: Omni's per-request lifecycle, plus its module status key
                // (which names the reason, e.g. NoListings or RequestFailed).
                string? statusKey;
                bool runtimeBusy;
                if (isMarket)
                {
                    var runtime = await ReadMarketSnapshotAsync(active.Token).ConfigureAwait(false);
                    if (!runtime.PluginLoaded || !runtime.IsCompatible || !runtime.IsAvailable)
                        return ExternalRunResult.Indeterminate(
                            $"购买请求已发送，但 Omni 市场模块状态不可用；请核对库存后重试。ItemId={itemId}, "
                            + $"StatusKey={FormatStatusKey(runtime.StatusKey)}。{runtime.Detail}");
                    statusKey = runtime.StatusKey;
                    runtimeBusy = runtime.IsBusy;
                }
                else
                {
                    var runtime = await ReadNpcSnapshotAsync(active.Token).ConfigureAwait(false);
                    statusKey = runtime.StatusKey;
                    runtimeBusy = runtime.IsBusy;
                }

                OmniOperationSnapshot? operation;
                if (operationId is not null)
                {
                    operation = await ReadOperationAsync(source, operationId, active.Token).ConfigureAwait(false);
                    if (operation is null)
                    {
                        providerSettled = true; // Nothing left to cancel under this ID.
                        return ExternalRunResult.Indeterminate(
                            $"Omni Toolbox 已不再跟踪购买请求 {operationId}（可能已重载）；请核对库存后重试。"
                            + $"ItemId={itemId}, ObservedIncrease={Math.Max(0, increase)}。");
                    }
                }
                else
                {
                    // Omni accepted without an ID (protocol violation): fall back to status flags.
                    legacyBusyObserved |= runtimeBusy;
                    operation = LegacyOperation(source, runtimeBusy, statusKey, legacyBusyObserved,
                        MonotonicClock.UtcNow - startedAt >= _requestAcceptanceTimeout);
                }

                var stateLog = $"{operation.State}|{statusKey}|{runtimeBusy}";
                if (!string.Equals(lastStateLog, stateLog, StringComparison.Ordinal))
                {
                    lastStateLog = stateLog;
                    _log.Information(
                        $"[OmniToolbox] Purchase state: Source={source}, ItemId={itemId}, "
                        + $"OperationID={operationId ?? "<none>"}, State={operation.State}, "
                        + $"Error={operation.Error ?? "-"}, IsBusy={runtimeBusy}, "
                        + $"StatusKey={FormatStatusKey(statusKey)}, ObservedIncrease={Math.Max(0, increase)}.");
                }

                // Two consecutive terminal readings: inventory can trail Omni by a frame.
                if (operation.IsTerminal && !runtimeBusy)
                {
                    terminalObservations = terminalState == operation.State ? terminalObservations + 1 : 1;
                    terminalState = operation.State;
                }
                else
                {
                    terminalState = null;
                    terminalObservations = 0;
                }

                // Omni finished; give the inventory a short window to catch up before reporting a
                // shortfall (never inferred as success). The market no-progress check still applies.
                var inSucceededGrace = false;
                if (terminalObservations >= 2 && operation.State == OmniOperationState.Succeeded)
                {
                    succeededAt ??= MonotonicClock.UtcNow;
                    inSucceededGrace = MonotonicClock.UtcNow - succeededAt.Value < _providerSettleTimeout;
                }

                if (terminalObservations >= 2 && !inSucceededGrace)
                {
                    var confirmedInventory = _inventoryProvider.GetSnapshot();
                    if (!confirmedInventory.IsAvailable)
                        return ExternalRunResult.Indeterminate("Omni 已报告购买结束，但库存状态不可用，请核对后重试。");
                    increase = GetQualityCount(confirmedInventory.GetItemCount(itemId), isHq) - baselineQualityCount;
                    if (increase >= quantity)
                        continue; // Inventory arrived while reading the terminal state.

                    var reason = FailureReason(statusKey, operation.Error);
                    if (operation.State == OmniOperationState.Succeeded)
                    {
                        providerSettled = true;
                        var shortDetail =
                            $"Omni Toolbox 报告 {dispatchLabel} 已完成，但库存只增加了 {Math.Max(0, increase)}/{quantity}；"
                            + $"请核对库存后重试。ItemId={itemId}, Quality={(isHq ? "HQ" : "NQ")}, "
                            + $"StatusKey={FormatStatusKey(statusKey)}.";
                        _log.Warning($"[OmniToolbox] {shortDetail}");
                        return ExternalRunResult.Indeterminate(shortDetail);
                    }

                    if (isMarket && operation.State == OmniOperationState.Failed && IsMarketQueryFailure(reason))
                    {
                        providerSettled = true;
                        if (queryRetries < MaxMarketQueryRetries && marketAttempt is not null)
                        {
                            var recovered = await TryRecoverMarketQueryAsync(
                                marketAttempt, baseline, itemId, isHq, quantity, effectiveMaxUnitPrice,
                                queryRetries + 1, active, allowLoading: false).ConfigureAwait(false);
                            if (recovered is not null)
                            {
                                providerSettled = false;
                                marketAttempt = recovered;
                                operationId = recovered.OperationId;
                                queryRetries++;
                                terminalState = null;
                                terminalObservations = 0;
                                lastStateLog = null;
                                lastProgressAt = MonotonicClock.UtcNow;
                                continue;
                            }
                            var afterRecovery = _inventoryProvider.GetSnapshot();
                            if (!afterRecovery.IsAvailable)
                                return ExternalRunResult.Indeterminate("查询恢复期间库存不可用；未重发购买，请核对库存。");
                            increase = GetQualityCount(afterRecovery.GetItemCount(itemId), isHq) - baselineQualityCount;
                            if (increase >= quantity) continue;
                        }
                        var queryDetail =
                            $"市场查询失败：Omni 未能取得挂单数据，可能是查询过快或服务器暂时拒绝。"
                            + $"ItemId={itemId}, Quality={(isHq ? "HQ" : "NQ")}, "
                            + $"Requested={quantity}, ObservedIncrease={Math.Max(0, increase)}, "
                            + $"StatusKey={FormatStatusKey(reason)}, QueryRetries={queryRetries}。"
                            + "这不代表无货或超过价格上限；已停止本次采购，请稍后核对库存并重新检查计划。";
                        _log.Warning($"[OmniToolbox] {queryDetail}");
                        // No reliable native proof, partial fill, changed context, or exhausted
                        // retries: never infer non-purchase merely from an inventory delta of zero.
                        return ExternalRunResult.Indeterminate(queryDetail);
                    }

                    providerSettled = true;
                    var detail =
                        $"Omni 购买结束但没买到（{dispatchLabel}，State={operation.State}）；"
                        + $"Reason={FormatStatusKey(reason)}, ItemId={itemId}, "
                        + $"Quality={(isHq ? "HQ" : "NQ")}, Requested={quantity}, "
                        + $"ObservedIncrease={Math.Max(0, increase)}, PriceLimit={priceLimitLabel}"
                        + (isMarket ? "." : $", VendorId={vendorId}.");
                    _log.Warning($"[OmniToolbox] {detail}");
                    if (increase > 0)
                        return ExternalRunResult.Indeterminate(detail + " 部分物品已到账，请核对库存。");
                    return operation.State switch
                    {
                        OmniOperationState.Failed when isMarket && IsNoListings(reason)
                            => ExternalRunResult.Rejected(detail, PurchaseFailureKind.NoListings),
                        OmniOperationState.Failed or OmniOperationState.Cancelled
                            => ExternalRunResult.Rejected(detail, ClassifyFailure(reason)),
                        _ => ExternalRunResult.Indeterminate(detail + " 结果无法确认，请核对库存。"),
                    };
                }

                if (observedCount > lastObservedCount)
                {
                    lastObservedCount = observedCount;
                    lastProgressAt = MonotonicClock.UtcNow;
                    OperationProgress.Report(
                        $"购买：物品 {itemId} 已到账 {Math.Max(0, increase)}/{quantity}");
                }
                // Market-board purchases should produce inventory progress promptly. NPC purchases
                // may legitimately spend minutes teleporting and navigating before the first item
                // arrives, so they are governed by the overall purchase timeout instead.
                else if (isMarket && MonotonicClock.UtcNow - lastProgressAt >= _noProgressTimeout)
                {
                    // Some Omni versions keep polling in Loading after a native query rejection
                    // instead of failing the request. Stop that query before backing off, but only
                    // if native observations prove that no purchase was ever sent.
                    if (queryRetries < MaxMarketQueryRetries && marketAttempt is not null)
                    {
                        var recovered = await TryRecoverMarketQueryAsync(
                            marketAttempt, baseline, itemId, isHq, quantity, effectiveMaxUnitPrice,
                            queryRetries + 1, active, allowLoading: true).ConfigureAwait(false);
                        if (recovered is not null)
                        {
                            marketAttempt = recovered;
                            operationId = recovered.OperationId;
                            queryRetries++;
                            terminalState = null;
                            terminalObservations = 0;
                            lastStateLog = null;
                            lastProgressAt = MonotonicClock.UtcNow;
                            continue;
                        }
                        var afterRecovery = _inventoryProvider.GetSnapshot();
                        if (!afterRecovery.IsAvailable)
                            return ExternalRunResult.Indeterminate("查询恢复期间库存不可用；请核对库存。");
                        increase = GetQualityCount(afterRecovery.GetItemCount(itemId), isHq) - baselineQualityCount;
                        if (increase >= quantity) continue;
                    }
                    var detail =
                        $"发出购买后 {_noProgressTimeout.TotalSeconds:0.#} 秒背包没有增加"
                        + $"（{dispatchLabel}）；ItemId={itemId}, Quality={(isHq ? "HQ" : "NQ")}, "
                        + $"Requested={quantity}, ObservedIncrease={Math.Max(0, increase)}, PriceLimit={priceLimitLabel}. "
                        + $"BaselineTotal={baseline.Total}, BaselineHq={baseline.Hq}. "
                        + $"State={operation.State}, StatusKey={FormatStatusKey(statusKey)}, QueryRetries={queryRetries}. "
                        + "未确认购买结果；请核对 Omni 状态及库存后重试，不能仅凭未到账判断无货或价格超限。";
                    _log.Warning($"[OmniToolbox] {detail}");
                    return ExternalRunResult.Indeterminate(detail);
                }

                await Task.Delay(_pollInterval, active.Token).ConfigureAwait(false);
            }

            var timeoutDetail =
                $"Omni 已受理购买（{dispatchLabel}），但 {_purchaseTimeout.TotalSeconds:0.#} 秒内背包没有增加 {quantity} 个；"
                + $"ItemId={itemId}, "
                + $"Quality={(isHq ? "HQ" : "NQ")}, PriceLimit={priceLimitLabel}.";
            _log.Warning($"[OmniToolbox] {timeoutDetail}");
            return ExternalRunResult.Indeterminate(timeoutDetail);
        }
        catch (OperationCanceledException)
        {
            acquired |= WasProviderInvoked(active);
            return acquired
                ? ExternalRunResult.Indeterminate(
                    "购买可能已被 Omni 受理，请先核对背包再重试。")
                : ExternalRunResult.Cancelled("购买在发出前已取消。");
        }
        catch (Exception ex)
        {
            acquired |= WasProviderInvoked(active);
            _log.Error(ex, "[OmniToolbox] Purchase failed closed.");
            return acquired
                ? ExternalRunResult.Indeterminate($"购买可能已被 Omni 受理：{Describe(ex)}")
                : ExternalRunResult.Rejected($"没有调用 Omni Toolbox：{Describe(ex)}");
        }
        finally
        {
            string? cancelOperation = null;
            lock (_sync)
            {
                if (acquired && !providerSettled && _activeProviderNeedsCleanup
                    && ReferenceEquals(_activeCancellation, active)
                    && !_activeProviderCancellationDispatched)
                {
                    _activeProviderCancellationDispatched = true;
                    cancelOperation = _activeOperationId;
                }
            }
            if (cancelOperation is not null)
                await CancelOperationBestEffortAsync(source, cancelOperation).ConfigureAwait(false);
            lock (_sync)
            {
                if (ReferenceEquals(_activeCancellation, active))
                {
                    if (isMarket && _activeProviderInvoked)
                        _lastMarketOperationEndedAt = Stopwatch.GetTimestamp();
                    _activeCancellation = null;
                    _activeSource = null;
                    _activeProviderCancellationDispatched = false;
                    _activeProviderInvoked = false;
                    _activeProviderNeedsCleanup = false;
                    _activeOperationId = null;
                }
            }
            active?.Dispose();
            if (gateHeld)
                _runGate.Release();
        }
    }

    public async Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
    {
        CancellationTokenSource? active;
        MaterialSourceType? activeSource;
        bool providerInvoked;
        string? operationId;
        lock (_sync)
        {
            active = _activeCancellation;
            activeSource = _activeSource;
            providerInvoked = _activeProviderInvoked && _activeProviderNeedsCleanup;
            operationId = _activeOperationId;
            if (active is not null)
                _activeProviderCancellationDispatched = true;
        }
        if (active is null)
            return ExternalRunResult.Rejected("当前没有进行中的购买。");

        if (!providerInvoked)
        {
            try { active.Cancel(); }
            catch (ObjectDisposedException) { }
            return ExternalRunResult.Cancelled("已取消查询间隔或恢复等待；不会再发送购买请求。");
        }

        // An ID not yet returned is cancelled by the dispatch itself once Omni answers.
        if (operationId is not null && activeSource is { } source)
            await CancelOperationBestEffortAsync(source, operationId).ConfigureAwait(false);

        try { active.Cancel(); }
        catch (ObjectDisposedException) { }
        return ExternalRunResult.Indeterminate(
            activeSource == MaterialSourceType.MarketBoard
                ? "Omni Toolbox 市场购买已请求取消；仍需核对库存。"
                : "Omni Toolbox NPC 购买已请求取消；仍需核对库存。");
    }

    public void Dispose()
    {
        CancellationTokenSource? active;
        MaterialSourceType? activeSource;
        string? operationId;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            active = _activeCancellation;
            activeSource = _activeProviderNeedsCleanup ? _activeSource : null;
            operationId = _activeOperationId;
            if (active is not null)
                _activeProviderCancellationDispatched = true;
        }
        try { _unloadCancellation.Cancel(); }
        catch (AggregateException ex) { _log.Error(ex, "[OmniToolbox] Unload cancellation failed."); }
        try { active?.Cancel(); }
        catch (ObjectDisposedException) { }
        if (operationId is not null && activeSource is { } source)
        {
            // Dispose may run on the framework thread: queue the IPC cancel, never wait on it.
            _ = CancelOperationBestEffortAsync(source, operationId);
        }
        _marketBridge.Dispose();
        _npcBridge.Dispose();
        try { _noiseSilencer.Restore(); }
        catch (Exception ex) { _log.Warning(ex, "[OmniToolbox] Restoring silenced market modules failed."); }
        // The run gate and the unload token source are deliberately not disposed: a run that is
        // still unwinding after unload must be able to Release() the gate and observe the
        // cancelled token (OperationCanceledException), not hit ObjectDisposedException. Neither
        // holds an unmanaged handle here (no AvailableWaitHandle, no CancelAfter timer).
        Publish(IntegrationStatus.Unavailable(IntegrationName, "Omni Toolbox 连接已关闭。"));
    }

    private bool IsBusy
    {
        get
        {
            lock (_sync)
                return _activeCancellation is not null;
        }
    }

    /// <summary>
    /// Fails closed before any trip when the bag cannot pay: gil for gil-shop items, otherwise
    /// the exchange currency of at least one known offer. Items the catalog does not know are
    /// left to Omni (it rejects what no NPC sells, and the inventory check still decides).
    /// </summary>
    private readonly Func<uint, string, float, float, CancellationToken, Task<bool>>? _ensureInTerritory;
    private readonly Func<uint, uint, string, float, float, CancellationToken, Task<bool>>? _walkToNpc;

    private ExternalRunResult? CheckVendorCurrency(uint itemId, int quantity, InventorySnapshot before)
    {
        if (_vendorCatalog is not { IsInitialized: true } catalog)
            return null;
        var offers = catalog.GetOffers(itemId);
        if (offers.Count == 0)
        {
            // Unknown here (e.g. a scrip row the client stores as a currency index): Omni
            // still knows its own shop list, so the request goes out unchecked.
            _log.Information($"[OmniToolbox] No catalogued NPC offer for item {itemId}; Omni picks the vendor.");
            return null;
        }

        // The price is the same question whether or not the vendors could be reached before.
        if ((PreferredGilOffer(itemId) ?? PreferredGilOffer(itemId, includeUnreachable: true)) is { } gil)
        {
            var required = gil.CostFor(quantity);
            var available = before.GetItemCount(VendorOffer.GilItemId).Total;
            _log.Information(
                $"[OmniToolbox] NPC gil offer: Item={itemId}, Npc={gil.NpcName} ({gil.NpcId}) "
                + $"{gil.TerritoryName} ({gil.MapX:0.0}, {gil.MapY:0.0}), Cost={required}, Gil={available}.");
            return available >= required
                ? null
                : ExternalRunResult.Rejected(
                    $"NPC 购买物品 {itemId} ×{quantity} 需要 {required:N0} 金币，背包只有 {available:N0}。",
                    PurchaseFailureKind.Currency);
        }

        var affordable = offers.FirstOrDefault(offer
            => before.GetItemCount(offer.CostItemId).Total >= offer.CostFor(quantity));
        if (affordable is not null)
            return null;
        var cheapest = offers[0];
        return ExternalRunResult.Rejected(
            $"NPC 兑换物品 {itemId} ×{quantity} 需要 {cheapest.CostItemName} {cheapest.CostFor(quantity):N0}，"
            + $"当前只有 {before.GetItemCount(cheapest.CostItemId).Total:N0}。",
            PurchaseFailureKind.Currency);
    }

    private Task<OmniMarketPurchaseSnapshot> ReadMarketSnapshotAsync(CancellationToken cancellationToken)
        => _marketBridge.ProbeAsync(cancellationToken);

    private Task<OmniNpcPurchaseSnapshot> ReadNpcSnapshotAsync(CancellationToken cancellationToken)
        => _npcBridge.ProbeAsync(cancellationToken);

    private Task<OmniOperationSnapshot?> ReadOperationAsync(
        MaterialSourceType source, string operationId, CancellationToken cancellationToken)
        => source == MaterialSourceType.MarketBoard
            ? _marketBridge.GetOperationAsync(operationId, cancellationToken)
            : _npcBridge.GetOperationAsync(operationId, cancellationToken);

    private async Task<IntegrationStatus> ReadIntegrationStatusAsync(
        MaterialSourceType source, OmniVendorRoute? vendorRoute, CancellationToken cancellationToken)
    {
        if (source == MaterialSourceType.MarketBoard)
            return ToIntegrationStatus(await ReadMarketSnapshotAsync(cancellationToken).ConfigureAwait(false));
        var snapshot = await ReadNpcSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (!snapshot.IsAvailable && vendorRoute != null)
            return IntegrationStatus.Unavailable(
                IntegrationName,
                $"{vendorRoute.ItemName} 需要 Omni 的 NPC 商店 IPC 才能指定 {vendorRoute.TerritoryName} 的商人。"
                + snapshot.Detail,
                snapshot.Version);
        return ToIntegrationStatus(snapshot);
    }

    /// <summary>
    /// Sends one Start* request. Invocation is recorded before the IPC call so a Stop, crash
    /// or timeout in flight is treated as possibly accepted; an explicit rejection restores the
    /// previous state. A Stop that arrived while the call was in flight cancels the new ID.
    /// </summary>
    private async Task<OmniOperationRequest> DispatchAsync(
        Func<CancellationToken, Task<OmniOperationRequest>> start,
        MaterialSourceType source,
        CancellationTokenSource active)
    {
        bool previousInvoked;
        bool previousCleanup;
        lock (_sync)
        {
            active.Token.ThrowIfCancellationRequested();
            if (_activeProviderCancellationDispatched)
                throw new OperationCanceledException(active.Token);
            previousInvoked = _activeProviderInvoked;
            previousCleanup = _activeProviderNeedsCleanup;
            _activeProviderInvoked = true;
            _activeProviderNeedsCleanup = true;
            _activeOperationId = null;
        }

        // The wait is not cancellable: once sent, Ruri must learn the ID to own the request.
        var request = await start(CancellationToken.None).ConfigureAwait(false);
        var cancelNow = false;
        lock (_sync)
        {
            if (!request.Accepted)
            {
                _activeProviderInvoked = previousInvoked;
                _activeProviderNeedsCleanup = previousCleanup && previousInvoked;
            }
            else
            {
                _activeOperationId = request.OperationId;
                cancelNow = _activeProviderCancellationDispatched || active.IsCancellationRequested;
                if (_activeProviderCancellationDispatched)
                    _activeProviderNeedsCleanup = false;
            }
        }

        if (cancelNow && request.OperationId is { } operationId)
        {
            await CancelOperationBestEffortAsync(source, operationId).ConfigureAwait(false);
            throw new OperationCanceledException(active.Token);
        }
        return request;
    }

    private async Task<(OmniOperationRequest Request, MarketAttemptEvidence? Evidence)> DispatchMarketAsync(
        uint itemId, bool isHq, int quantity, int maxUnitPrice, CancellationTokenSource active)
    {
        var observation = await ReadObservationAsync(active.Token).ConfigureAwait(false);
        var version = (await ReadMarketSnapshotAsync(active.Token).ConfigureAwait(false)).Version;
        var request = await DispatchAsync(
                token => _marketBridge.RequestPurchaseAsync(itemId, isHq, checked((uint)quantity), maxUnitPrice, token),
                MaterialSourceType.MarketBoard,
                active)
            .ConfigureAwait(false);
        return (request, request.Accepted ? new MarketAttemptEvidence(observation, version, request.OperationId) : null);
    }

    private Task<MarketRequestObservation> ReadObservationAsync(CancellationToken cancellationToken)
        => _marketObserver is null
            ? Task.FromResult<MarketRequestObservation>(default)
            : _framework.Run(() => _marketObserver.Read(), cancellationToken);

    private bool WasProviderInvoked(CancellationTokenSource? active)
    {
        lock (_sync)
            return active is not null && ReferenceEquals(_activeCancellation, active) && _activeProviderInvoked;
    }

    private async Task WaitForMarketRequestIntervalAsync(CancellationToken cancellationToken)
    {
        if (_lastMarketOperationEndedAt is not { } endedAt)
            return;
        var remaining = _marketRequestInterval - Stopwatch.GetElapsedTime(endedAt);
        if (remaining <= TimeSpan.Zero)
            return;
        _log.Information($"[OmniToolbox] 连续市场采购等待查询间隔：{remaining.TotalSeconds:0.0} 秒。");
        await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
    }

    private sealed record MarketAttemptEvidence(
        MarketRequestObservation Observation, string? Version, string? OperationId);

    /// <summary>
    /// Recovery is allowed only for our own request, on the same Omni build, with the
    /// inventory unchanged and native observations proving that only the query was rejected.
    /// </summary>
    private async Task<bool> CanRecoverMarketQueryAsync(
        MarketAttemptEvidence attempt, (int Total, int Hq) baseline, uint itemId,
        bool requireFailureStatus, bool allowLoading, CancellationToken cancellationToken)
    {
        if (_marketObserver is null) return false;
        var runtime = await ReadMarketSnapshotAsync(cancellationToken).ConfigureAwait(false);
        OmniOperationSnapshot? operation = null;
        if (attempt.OperationId is { } operationId)
        {
            operation = await _marketBridge.GetOperationAsync(operationId, cancellationToken).ConfigureAwait(false);
            if (operation is null) return false; // Omni reloaded or evicted the request.
        }

        var failedQuery = operation is not null
            ? operation.State == OmniOperationState.Failed
              && IsMarketQueryFailure(FailureReason(runtime.StatusKey, operation.Error))
            : !runtime.IsBusy && IsMarketQueryFailure(runtime.StatusKey);
        var stuckLoading = allowLoading
                           && string.Equals(runtime.StatusKey, LoadingStatusKey, StringComparison.Ordinal)
                           && operation?.IsTerminal != true;
        var idle = !runtime.IsBusy && operation?.IsTerminal != false;
        if (!runtime.PluginLoaded || !runtime.IsCompatible || !runtime.IsAvailable
            || runtime.Version != attempt.Version
            || !(requireFailureStatus ? failedQuery || stuckLoading : idle))
            return false;

        // Omni's own Failed verdict on our request lets background queries from other plugins
        // share the observer without blocking recovery; otherwise the latest result must be ours.
        var omniConfirmedFailure = operation?.State == OmniOperationState.Failed;
        return await _framework.Run(() =>
        {
            var inventory = _inventoryProvider.GetSnapshot();
            var observation = _marketObserver.Read();
            return inventory.IsAvailable && inventory.GetItemCount(itemId) == baseline
                   && (observation.ProvesQueryOnlyRejectionSince(attempt.Observation, itemId)
                       || omniConfirmedFailure && observation.ProvesNoPurchaseSince(attempt.Observation));
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<MarketAttemptEvidence?> TryRecoverMarketQueryAsync(
        MarketAttemptEvidence attempt, (int Total, int Hq) baseline, uint itemId, bool isHq,
        int quantity, int maxUnitPrice, int retryNumber, CancellationTokenSource active,
        bool allowLoading)
    {
        var cancellationToken = active.Token;
        if (IsCancellationDispatched()
            || !await CanRecoverMarketQueryAsync(attempt, baseline, itemId,
                requireFailureStatus: true, allowLoading, cancellationToken).ConfigureAwait(false))
            return null;

        // A query stuck in Loading is still our running request: stop exactly that ID first.
        if (attempt.OperationId is { } operationId)
        {
            var operation = await _marketBridge.GetOperationAsync(operationId, cancellationToken)
                .ConfigureAwait(false);
            if (operation is null)
                return null;
            if (!operation.IsTerminal)
            {
                if (IsCancellationDispatched())
                    return null;
                await _marketBridge.CancelAsync(operationId, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            return null; // Without an ID the request cannot be stopped safely.
        }

        lock (_sync)
            _activeProviderNeedsCleanup = false; // That request has ended or been cancelled.

        // Cancellation settles on a later frame. Never resend while the old request runs,
        // and recheck native purchase evidence after Omni has actually gone idle.
        if (!await WaitForProviderIdleAsync(MaterialSourceType.MarketBoard, attempt.OperationId, cancellationToken)
                .ConfigureAwait(false)) return null;
        if (IsCancellationDispatched()
            || !await CanRecoverMarketQueryAsync(attempt, baseline, itemId,
                requireFailureStatus: false, allowLoading: false, cancellationToken).ConfigureAwait(false))
            return null;

        var delay = _marketRecoveryBackoff * retryNumber;
        _log.Information(
            $"[OmniToolbox] 已确认查询被拒绝且未发送成交请求：ItemId={itemId}, "
            + $"Error=0x70000003, Retry={retryNumber}/{MaxMarketQueryRetries}；等待 {delay.TotalSeconds:0.#} 秒后恢复。");
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        if (!await WaitForMarketQuietOrSilenceAsync(cancellationToken).ConfigureAwait(false)) return null;

        // Recheck all evidence immediately before resending. A late purchase, partial fill,
        // foreign operation, world change, reload, or Stop invalidates recovery.
        if (IsCancellationDispatched()
            || !await CanRecoverMarketQueryAsync(attempt, baseline, itemId,
                requireFailureStatus: false, allowLoading: false, cancellationToken).ConfigureAwait(false))
            return null;
        var (request, evidence) = await DispatchMarketAsync(itemId, isHq, quantity, maxUnitPrice, active)
            .ConfigureAwait(false);
        return request.Accepted ? evidence : null;
    }

    private bool IsCancellationDispatched()
    {
        lock (_sync)
            return _activeProviderCancellationDispatched;
    }

    /// <summary>
    /// Waits for the board to go quiet. If another source keeps it busy (DailyRoutines'
    /// auto-refresh loop in the field), turns that source off once and waits again.
    /// </summary>
    private async Task<bool> WaitForMarketQuietOrSilenceAsync(CancellationToken cancellationToken)
    {
        if (await WaitForMarketQuietAsync(cancellationToken).ConfigureAwait(false))
            return true;

        // Escalate one module at a time (the auto-refresh loop first, BetterMarketBoard only if
        // the board is still busy), so as little as possible is turned off.
        while (await _framework.Run(() => _noiseSilencer.TrySilence(), cancellationToken)
                   .ConfigureAwait(false) is { } silenced)
        {
            _log.Information($"[OmniToolbox] {silenced}；重新等待交易板恢复。");
            OperationProgress.Report($"购买：{silenced}，等待交易板恢复");
            if (await WaitForMarketQuietAsync(cancellationToken).ConfigureAwait(false))
                return true;
        }

        return false;
    }

    private async Task<bool> WaitForMarketQuietAsync(CancellationToken cancellationToken)
    {
        if (_marketObserver is null) return true;
        var started = Stopwatch.GetTimestamp();
        var logged = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observation = await _framework.Run(() => _marketObserver.Read(), cancellationToken)
                .ConfigureAwait(false);
            if (!observation.IsAvailable) return true; // Legacy fail-closed path; never permits a retry.
            _lastBackgroundQueryItemId = observation.ResultItemId;
            var remaining = observation.QuietTimeRemaining(_marketRequestInterval, _marketRejectionInterval);
            if (remaining <= TimeSpan.Zero) return true;
            if (Stopwatch.GetElapsedTime(started) >= _marketQuietTimeout)
            {
                _log.Warning("[OmniToolbox] 市场查询仍未安静下来；停止等待，不叠加购买请求。");
                return false;
            }
            if (!logged)
            {
                logged = true;
                _log.Information($"[OmniToolbox] 等待市场实际查询/成交活动结束：至少 {remaining.TotalSeconds:0.#} 秒；新活动会延后派发。");
            }
            await Task.Delay(remaining < _pollInterval ? remaining : _pollInterval, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Idle means Omni is not busy and our request (if any) has ended or is gone.</summary>
    private async Task<bool> WaitForProviderIdleAsync(
        MaterialSourceType source, string? operationId, CancellationToken cancellationToken)
    {
        using var settle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        settle.CancelAfter(_providerSettleTimeout);
        try
        {
            while (true)
            {
                bool available;
                bool busy;
                if (source == MaterialSourceType.MarketBoard)
                {
                    var snapshot = await ReadMarketSnapshotAsync(settle.Token).ConfigureAwait(false);
                    available = snapshot.PluginLoaded && snapshot.IsCompatible && snapshot.IsAvailable;
                    busy = snapshot.IsBusy;
                }
                else
                {
                    var snapshot = await ReadNpcSnapshotAsync(settle.Token).ConfigureAwait(false);
                    available = snapshot.PluginLoaded && snapshot.IsCompatible;
                    busy = snapshot.IsBusy;
                }
                if (!available)
                    return false;
                if (!busy && operationId is not null)
                {
                    var operation = await ReadOperationAsync(source, operationId, settle.Token).ConfigureAwait(false);
                    busy = operation is { IsTerminal: false };
                }
                if (!busy)
                    return true;
                await Task.Delay(_pollInterval, settle.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task CancelOperationBestEffortAsync(MaterialSourceType source, string operationId)
    {
        using var bounded = new CancellationTokenSource(ProviderCancellationTimeout);
        try
        {
            var accepted = source == MaterialSourceType.MarketBoard
                ? await _marketBridge.CancelAsync(operationId, bounded.Token).ConfigureAwait(false)
                : await _npcBridge.CancelAsync(operationId, bounded.Token).ConfigureAwait(false);
            _log.Information(
                $"[OmniToolbox] Cancel requested: Source={source}, OperationID={operationId}, Accepted={accepted}.");
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[OmniToolbox] Purchase cancellation failed.");
        }
    }

    private static OmniOperationSnapshot LegacyOperation(
        MaterialSourceType source, bool busy, string? statusKey, bool busyObserved, bool acceptanceElapsed)
    {
        OmniOperationState state;
        if (busy)
            state = OmniOperationState.Running;
        else if (source == MaterialSourceType.MarketBoard)
            state = IsTerminalMarketPurchaseFailure(statusKey) ? OmniOperationState.Failed : OmniOperationState.Running;
        else if (IsTerminalNpcPurchaseFailure(statusKey))
            state = OmniOperationState.Failed;
        else
            state = busyObserved || acceptanceElapsed ? OmniOperationState.Unconfirmed : OmniOperationState.Running;
        return new OmniOperationSnapshot("<none>", state, statusKey);
    }

    private IntegrationStatus ToIntegrationStatus(OmniMarketPurchaseSnapshot snapshot)
    {
        if (!snapshot.PluginLoaded || !snapshot.IsCompatible || !snapshot.IsAvailable)
            return IntegrationStatus.Unavailable(
                IntegrationName,
                DescribeUnavailable("市场购买", snapshot.Detail, snapshot.StatusKey),
                snapshot.Version);
        var busy = IsBusy || snapshot.IsBusy;
        var areaWarning = snapshot.CanPurchaseInCurrentArea
            ? string.Empty
            : " 当前区域标记为不可购买；以 Omni 受理结果为准。";
        return IntegrationStatus.Available(
            IntegrationName,
            busy,
            snapshot.Version,
            busy
                ? $"Omni Toolbox 市场购买忙碌中。StatusKey={FormatStatusKey(snapshot.StatusKey)}.{areaWarning}"
                : $"{snapshot.Detail} StatusKey={FormatStatusKey(snapshot.StatusKey)}.{areaWarning}");
    }

    private IntegrationStatus ToIntegrationStatus(OmniNpcPurchaseSnapshot snapshot)
    {
        if (!snapshot.PluginLoaded || !snapshot.IsCompatible || !snapshot.IsAvailable)
            return IntegrationStatus.Unavailable(
                IntegrationName,
                DescribeUnavailable("NPC 商店购买", snapshot.Detail, snapshot.StatusKey),
                snapshot.Version);
        var busy = IsBusy || snapshot.IsBusy;
        return IntegrationStatus.Available(
            IntegrationName,
            busy,
            snapshot.Version,
            busy
                ? $"Omni Toolbox NPC 购买忙碌中。StatusKey={FormatStatusKey(snapshot.StatusKey)}."
                : $"{snapshot.Detail} StatusKey={FormatStatusKey(snapshot.StatusKey)}.");
    }

    /// <summary>
    /// Names the item another source keeps querying. DailyRoutines' market-board module was the
    /// source in the field (2026-10-19: item 44139 queried ~1/s and rejected with 0x70000003).
    /// </summary>
    private string DescribeNoisyMarket()
    {
        var item = _lastBackgroundQueryItemId == 0 ? "未知物品" : $"ItemId={_lastBackgroundQueryItemId}";
        var dailyRoutines = false;
        try
        {
            dailyRoutines = _pluginInterface.InstalledPlugins.Any(plugin =>
                plugin.IsLoaded && string.Equals(plugin.InternalName, "DailyRoutines", StringComparison.Ordinal));
        }
        catch
        {
            // Diagnostics only.
        }
        return $"交易板正被其他查询持续占用（{item}，不是 ruri 发起），服务器一直以 0x70000003 拒绝；"
               + "未发送购买请求。请关闭正在查询该物品的交易板窗口或插件功能"
               + (dailyRoutines ? "（例如 DailyRoutines 的“更好的市场板”/BetterMarketBoard）" : string.Empty)
               + "，再重试。";
    }

    private static string DescribeUnavailable(string feature, string? detail, string? statusKey)
    {
        var text = $"Omni Toolbox {feature}当前不可用：{detail ?? "-"}";
        return string.IsNullOrWhiteSpace(statusKey) || (detail?.Contains(statusKey, StringComparison.Ordinal) ?? false)
            ? text
            : $"{text} StatusKey={statusKey}.";
    }

    private IntegrationStatus Publish(IntegrationStatus status)
    {
        Volatile.Write(ref _status, status);
        return status;
    }

    private void ThrowIfDisposed()
    {
        lock (_sync)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(OmniToolboxPurchaseAdapter));
        }
    }

    private static int GetQualityCount((int Total, int Hq) count, bool isHq)
        => isHq ? count.Hq : Math.Max(0, count.Total - count.Hq);

    private static string FormatStatusKey(string? statusKey)
        => string.IsNullOrWhiteSpace(statusKey) ? "<empty>" : statusKey;

    /// <summary>The module status key names the reason when it is a known failure; otherwise the request error.</summary>
    private static string? FailureReason(string? statusKey, string? operationError)
        => IsTerminalMarketPurchaseFailure(statusKey) || IsTerminalNpcPurchaseFailure(statusKey)
            ? statusKey
            : string.IsNullOrWhiteSpace(operationError) ? statusKey : operationError;

    private static PurchaseFailureKind ClassifyFailure(string? reason)
    {
        if (reason is null)
            return PurchaseFailureKind.Unknown;
        if (reason.Contains("InsufficientCurrency", StringComparison.OrdinalIgnoreCase))
            return PurchaseFailureKind.Currency;
        if (reason.Contains("Price", StringComparison.OrdinalIgnoreCase))
            return PurchaseFailureKind.PriceCeiling;
        return PurchaseFailureKind.Unknown;
    }

    private static bool IsTransientMarketBoardUnavailable(string? statusKey)
        => statusKey?.EndsWith(".MarketBoardUnavailable", StringComparison.Ordinal) == true;

    private static bool IsNoListings(string? reason)
        => reason?.EndsWith(".NoEligibleListings", StringComparison.Ordinal) == true
           || reason?.EndsWith(".NoListings", StringComparison.Ordinal) == true
           || reason?.EndsWith(".ListingsExhausted", StringComparison.Ordinal) == true;

    private static bool IsTerminalMarketPurchaseFailure(string? statusKey)
        => IsNoListings(statusKey) || IsMarketQueryFailure(statusKey);

    private static bool IsMarketQueryFailure(string? statusKey)
        => statusKey?.EndsWith(".RequestFailed", StringComparison.Ordinal) == true
           && statusKey.Contains("MarketPurchase", StringComparison.Ordinal);

    private static bool IsTerminalNpcPurchaseFailure(string? statusKey)
    {
        if (string.IsNullOrWhiteSpace(statusKey))
            return false;

        return statusKey.EndsWith(".Failed", StringComparison.OrdinalIgnoreCase)
               || statusKey.EndsWith(".Cancelled", StringComparison.OrdinalIgnoreCase)
               || statusKey.EndsWith(".InsufficientCurrency", StringComparison.OrdinalIgnoreCase)
               || statusKey.EndsWith(".VendorUnavailable", StringComparison.OrdinalIgnoreCase)
               || statusKey.EndsWith(".ItemUnavailable", StringComparison.OrdinalIgnoreCase);
    }

    private static string Describe(Exception exception)
        => OmniToolboxIpcClient.Describe(exception);

    private static TimeSpan RequirePositive(TimeSpan value, string parameterName)
        => value > TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(parameterName, "Timeout must be positive.");
}
