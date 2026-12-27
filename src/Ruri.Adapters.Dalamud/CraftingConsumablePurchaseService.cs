using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Ruri.Core.Crafting;
using Ruri.Core.Execution;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// A food or medicine item that a known NPC vendor sells for gil, used to restock
/// crafting consumables when the main bags have none.
/// </summary>
public sealed record ConsumableVendorRoute(
    uint ItemId,
    string ItemName,
    CraftingConsumableKind Kind,
    uint VendorId,
    string VendorName,
    string TerritoryName,
    int UnitGilCost);

internal static class ConsumableVendorCatalog
{
    // Common production consumables sold by NPC vendors for gil. The gil sellers in each
    // major city (e.g. Maisenta in Radz-at-Han / Sylphie in Old Gridania) carry the
    // standard tier of crafting food and medicine.
    private static readonly ConsumableVendorRoute[] Routes =
    [
        new(43857, "斯卡拉贻贝", CraftingConsumableKind.Food, 1027892, "食材商", "拉札罕", 6),
        new(46253, "椒麻鳗鱼", CraftingConsumableKind.Food, 1027892, "食材商", "拉札罕", 3200),
        new(44169, "魔匠药液", CraftingConsumableKind.Medicine, 1027892, "药剂商", "拉札罕", 2980),
        new(43948, "番茄炖汤", CraftingConsumableKind.Food, 1027892, "食材商", "拉札罕", 3200),
    ];

    public static ConsumableVendorRoute? Find(uint itemId)
        => Routes.FirstOrDefault(route => route.ItemId == itemId);

    public static IReadOnlyList<ConsumableVendorRoute> ForKind(CraftingConsumableKind kind)
        => Routes.Where(route => route.Kind == kind).ToArray();
}

/// <summary>
/// Restocks crafting consumables through Omni Toolbox's NPC shop IPC when the consumable
/// preparation finds none in the main bags. Purchases are gil-only vendors (no scrip/currency
/// gating) and are retried a bounded number of times.
///
/// Completion is accepted only from an inventory increase. Omni's per-request state decides when
/// the trip has ended, and a request that is still running when Ruri gives up is cancelled by its
/// operation ID so Omni cannot keep moving the character while the craft continues.
/// </summary>
public sealed class CraftingConsumablePurchaseService : IDisposable
{
    private const int DefaultPurchaseQuantity = 5;

    /// <summary>
    /// An NPC restock is a teleport plus loading screen, a walk to the vendor and the shop
    /// dialog; two minutes covers that trip. Consumables are optional, so a timeout only skips
    /// the buff (after cancelling the Omni route).
    /// </summary>
    private static readonly TimeSpan DefaultPurchaseTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Only used if Omni accepts without an operation ID: Omni must report busy within this
    /// window after accepting the request.
    /// </summary>
    private static readonly TimeSpan DefaultAcceptanceTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ProviderSettleTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProviderCancelTimeout = TimeSpan.FromSeconds(5);

    private readonly IOmniNpcPurchaseBridge _npcBridge;
    private readonly IInventoryProvider _inventoryProvider;
    private readonly ILogger _logger;
    private readonly TimeSpan _purchaseTimeout;
    private readonly TimeSpan _acceptanceTimeout;
    private readonly TimeSpan _pollInterval;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public CraftingConsumablePurchaseService(
        IOmniNpcPurchaseBridge npcBridge,
        IInventoryProvider inventoryProvider,
        ILogger logger,
        TimeSpan? purchaseTimeout = null,
        TimeSpan? acceptanceTimeout = null,
        TimeSpan? pollInterval = null)
    {
        _npcBridge = npcBridge ?? throw new ArgumentNullException(nameof(npcBridge));
        _inventoryProvider = inventoryProvider ?? throw new ArgumentNullException(nameof(inventoryProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _purchaseTimeout = Positive(purchaseTimeout, DefaultPurchaseTimeout);
        _acceptanceTimeout = Positive(acceptanceTimeout, DefaultAcceptanceTimeout);
        _pollInterval = Positive(pollInterval, DefaultPollInterval);
    }

    /// <summary>
    /// Attempts to restock the given consumable kind. Returns a human-readable result;
    /// a failed or unavailable purchase is reported but never throws so the craft flow
    /// can decide whether to continue without the buff.
    /// </summary>
    public Task<ConsumablePurchaseOutcome> TryRestockAsync(
        CraftingConsumableKind kind,
        CancellationToken cancellationToken = default)
        => TryRestockAsync(kind, itemId: 0, cancellationToken);

    /// <summary>
    /// Restocks one kind; a non-zero <paramref name="itemId"/> restricts the purchase to that
    /// item (the player's chosen food/medicine) instead of the curated default route.
    /// </summary>
    public async Task<ConsumablePurchaseOutcome> TryRestockAsync(
        CraftingConsumableKind kind,
        uint itemId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var routes = ConsumableVendorCatalog.ForKind(kind);
        if (itemId != 0)
            routes = routes.Where(route => route.ItemId == itemId).ToArray();
        if (routes.Count == 0)
            return ConsumablePurchaseOutcome.NoRoute(
                itemId != 0
                    ? $"所选{KindLabel(kind)}没有已知的 NPC 出售，请手动补充。"
                    : $"没有已知的 NPC 出售{KindLabel(kind)}，请手动补充。");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var providerSettled = false;
        string? operationId = null;
        try
        {
            var snapshot = await _npcBridge.ProbeAsync(cancellationToken).ConfigureAwait(false);
            if (!snapshot.IsAvailable)
                return ConsumablePurchaseOutcome.Unavailable(
                    $"Omni Toolbox NPC 购买不可用：{snapshot.Detail}");
            if (snapshot.IsBusy)
                return ConsumablePurchaseOutcome.Unavailable("Omni Toolbox 正在忙碌，未能购买消耗品。");

            // Prefer the first route (catalog order = curated preference).
            var route = routes[0];
            var before = _inventoryProvider.GetSnapshot();
            if (!before.IsAvailable)
                return ConsumablePurchaseOutcome.Unavailable(
                    $"背包不可读，未购买{KindLabel(kind)}：{before.UnavailableReason ?? "未知原因"}");
            var beforeCount = before.GetItemCount(route.ItemId).Total;

            cancellationToken.ThrowIfCancellationRequested();
            // Not cancellable once sent: Ruri must learn the ID to be able to stop the trip.
            var request = await _npcBridge
                .RequestPurchaseAsync(route.ItemId, DefaultPurchaseQuantity, route.VendorId, CancellationToken.None)
                .ConfigureAwait(false);
            if (!request.Accepted)
            {
                return ConsumablePurchaseOutcome.Failed(
                    $"Omni Toolbox 拒绝了 {route.ItemName} 的购买请求：{request.Error ?? "-"}");
            }
            operationId = request.OperationId;

            _logger.Information(
                $"[Consumables] Purchase dispatched: {route.ItemName} x{DefaultPurchaseQuantity} "
                + $"from {route.VendorName} ({route.TerritoryName}), OperationID={operationId ?? "<none>"}.");
            OperationProgress.Report($"消耗品：从 {route.VendorName} 购买 {route.ItemName}");

            // Wait for the inventory to increase; the inventory delta is the authoritative
            // business outcome as everywhere else, Omni's request state only ends the wait.
            var startedAt = Stopwatch.GetTimestamp();
            var busyObserved = false;
            var idleObservations = 0;
            while (Stopwatch.GetElapsedTime(startedAt) < _purchaseTimeout)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryReadGain(route, beforeCount, out var gained))
                {
                    providerSettled = await WaitForProviderIdleAsync(operationId, cancellationToken)
                        .ConfigureAwait(false);
                    _logger.Information(
                        $"[Consumables] Purchase inventory-confirmed: {route.ItemName} +{gained}.");
                    return ConsumablePurchaseOutcome.Purchased(
                        $"已购买 {route.ItemName} x{gained}（{route.VendorName}）。",
                        route);
                }

                bool ended;
                string endedDetail;
                if (operationId is not null)
                {
                    var operation = await _npcBridge.GetOperationAsync(operationId, cancellationToken)
                        .ConfigureAwait(false);
                    ended = operation is not { IsTerminal: false };
                    providerSettled = ended;
                    endedDetail = operation is null
                        ? $"Omni Toolbox 已不再跟踪 {route.ItemName} 的购买请求；请核对背包。"
                        : $"Omni Toolbox 结束了 {route.ItemName} 的购买（{operation.State}"
                          + (string.IsNullOrWhiteSpace(operation.Error) ? "" : $"：{operation.Error}")
                          + "），但库存未增加。";
                }
                else
                {
                    var now = await _npcBridge.ProbeAsync(cancellationToken).ConfigureAwait(false);
                    if (now.IsBusy)
                    {
                        busyObserved = true;
                        idleObservations = 0;
                    }
                    else if (busyObserved)
                    {
                        idleObservations++;
                    }

                    var providerFinished = busyObserved && idleObservations >= 2;
                    var neverStarted = !busyObserved
                        && Stopwatch.GetElapsedTime(startedAt) >= _acceptanceTimeout;
                    ended = providerFinished || neverStarted;
                    // Without an ID a request that never started cannot be cancelled.
                    providerSettled = providerFinished;
                    endedDetail = neverStarted
                        ? $"Omni Toolbox 接受了 {route.ItemName} 的购买请求但未开始执行。"
                        : $"Omni Toolbox 已结束但 {route.ItemName} 库存未增加；购买可能失败。";
                }

                if (ended)
                {
                    // Give the inventory one more update before concluding.
                    await Task.Delay(_pollInterval + _pollInterval, cancellationToken).ConfigureAwait(false);
                    if (TryReadGain(route, beforeCount, out var lateGain))
                    {
                        return ConsumablePurchaseOutcome.Purchased(
                            $"已购买 {route.ItemName} x{lateGain}（{route.VendorName}）。",
                            route);
                    }

                    return ConsumablePurchaseOutcome.Failed(endedDetail);
                }

                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
            }

            return ConsumablePurchaseOutcome.Failed(
                $"等待 {route.ItemName} 购买结果超时；已停止 Omni 购买，请核对背包后重试。");
        }
        finally
        {
            if (operationId is not null && !providerSettled)
                await CancelProviderBestEffortAsync(operationId).ConfigureAwait(false);
            _gate.Release();
        }
    }

    private bool TryReadGain(ConsumableVendorRoute route, int beforeCount, out int gained)
    {
        var current = _inventoryProvider.GetSnapshot();
        gained = current.IsAvailable ? current.GetItemCount(route.ItemId).Total - beforeCount : 0;
        return gained > 0;
    }

    private async Task<bool> WaitForProviderIdleAsync(string? operationId, CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(startedAt) < ProviderSettleTimeout)
        {
            bool idle;
            if (operationId is not null)
            {
                var operation = await _npcBridge.GetOperationAsync(operationId, cancellationToken)
                    .ConfigureAwait(false);
                idle = operation is not { IsTerminal: false };
            }
            else
            {
                var snapshot = await _npcBridge.ProbeAsync(cancellationToken).ConfigureAwait(false);
                idle = !snapshot.IsAvailable || !snapshot.IsBusy;
            }
            if (idle)
                return true;
            await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private async Task CancelProviderBestEffortAsync(string operationId)
    {
        using var bounded = new CancellationTokenSource(ProviderCancelTimeout);
        try
        {
            await _npcBridge.CancelAsync(operationId, bounded.Token).WaitAsync(bounded.Token).ConfigureAwait(false);
            _logger.Warning("[Consumables] Cancelled the unfinished Omni NPC purchase before continuing.");
        }
        catch (Exception ex)
        {
            _logger.Warning($"[Consumables] Could not cancel the unfinished Omni NPC purchase: {ex.Message}");
        }
    }

    private static TimeSpan Positive(TimeSpan? value, TimeSpan fallback)
        => value is { } candidate && candidate > TimeSpan.Zero ? candidate : fallback;

    private static string KindLabel(CraftingConsumableKind kind)
        => kind == CraftingConsumableKind.Food ? "生产食物" : "生产药剂";

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
    }
}

public readonly record struct ConsumablePurchaseOutcome(
    ConsumablePurchaseStatus Status,
    string Detail,
    ConsumableVendorRoute? Route = null)
{
    public static ConsumablePurchaseOutcome Purchased(string detail, ConsumableVendorRoute route)
        => new(ConsumablePurchaseStatus.Purchased, detail, route);

    public static ConsumablePurchaseOutcome NoRoute(string detail)
        => new(ConsumablePurchaseStatus.NoRoute, detail);

    public static ConsumablePurchaseOutcome Unavailable(string detail)
        => new(ConsumablePurchaseStatus.Unavailable, detail);

    public static ConsumablePurchaseOutcome Failed(string detail)
        => new(ConsumablePurchaseStatus.Failed, detail);
}

public enum ConsumablePurchaseStatus
{
    Purchased,
    NoRoute,
    Unavailable,
    Failed,
}
