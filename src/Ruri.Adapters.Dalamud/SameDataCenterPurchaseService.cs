using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Market;
using Ruri.Core.Models;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Coordinates one same-data-center world visit around Omni Toolbox. It never requests a
/// data-center transfer and delegates server visits to the native AgentWorldTravel path.
/// </summary>
public sealed class SameDataCenterPurchaseService : IExternalPurchaseBatchService, ISourceAwarePurchaseProbe
{
    /// <summary>
    /// Bound for the return trip after a targeted cross-world purchase. A same-DC visit needs a
    /// crystal teleport, the visit dialog, a possible queue and a loading screen; the previous
    /// 30 s cancelled healthy trips mid-transfer and reported the purchase as indeterminate.
    /// Five minutes stays below the navigator's own 10-minute ceiling, and a user stop still
    /// cancels immediately because the token is linked to the order token.
    /// </summary>
    private static readonly TimeSpan ReconciliationTimeout = TimeSpan.FromMinutes(5);
    private readonly IExternalPurchaseService _purchase;
    private readonly LifestreamIpcNavigator _lifestream;
    private readonly Func<CancellationToken, Task<string?>> _currentWorld;
    private readonly Func<CancellationToken, Task<string?>>? _homeWorld;
    private readonly Func<MarketPurchaseScope> _purchaseScope;
    private readonly Func<Task>? _afterBatch;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private bool _batchActive;
    private string? _batchOriginalWorld;
    private bool _disposed;

    // The CN server answers market queries sent right after a world visit with 0x70000003
    // (observed 2026-10-19: the first query ~8 s after arrival was rejected both times).
    private static readonly TimeSpan DefaultArrivalSettleDelay = TimeSpan.FromSeconds(5);
    private readonly TimeSpan _arrivalSettleDelay;

    public SameDataCenterPurchaseService(
        IExternalPurchaseService purchase,
        LifestreamIpcNavigator lifestream,
        Func<CancellationToken, Task<string?>> currentWorld,
        ILogger logger,
        Func<MarketPurchaseScope>? purchaseScope = null,
        Func<CancellationToken, Task<string?>>? homeWorld = null,
        TimeSpan? arrivalSettleDelay = null,
        Func<Task>? afterBatch = null)
    {
        _afterBatch = afterBatch;
        _arrivalSettleDelay = arrivalSettleDelay is { } delay && delay >= TimeSpan.Zero
            ? delay
            : DefaultArrivalSettleDelay;
        _purchase = purchase ?? throw new ArgumentNullException(nameof(purchase));
        _lifestream = lifestream ?? throw new ArgumentNullException(nameof(lifestream));
        _currentWorld = currentWorld ?? throw new ArgumentNullException(nameof(currentWorld));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _purchaseScope = purchaseScope ?? (() => MarketPurchaseScope.SameDataCenter);
        _homeWorld = homeWorld;
    }

    public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
        => _purchase.ProbeAsync(cancellationToken);

    public Task<IntegrationStatus> ProbeAsync(
        MaterialSourceType source,
        CancellationToken cancellationToken = default)
        => _purchase is ISourceAwarePurchaseProbe sourceAware
            ? sourceAware.ProbeAsync(source, cancellationToken)
            : _purchase.ProbeAsync(cancellationToken);

    public IntegrationStatus GetStatus() => _purchase.GetStatus();

    public async Task<ExternalRunResult> BeginPurchaseBatchAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_batchActive)
                return ExternalRunResult.Rejected("采购批次已经开始。");

            var currentWorld = await _currentWorld(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(currentWorld))
                return ExternalRunResult.Rejected("无法读取当前服务器，未开始采购批次。");

            // The batch's return anchor is the HOME world, not wherever the player happens
            // to be standing when the batch starts. Without this, starting a batch while
            // visiting another world strands the character there after the last purchase.
            var homeWorld = _homeWorld is null
                ? null
                : await _homeWorld(cancellationToken).ConfigureAwait(false);
            _batchOriginalWorld = string.IsNullOrWhiteSpace(homeWorld) ? currentWorld : homeWorld;
            _batchActive = true;
            return ExternalRunResult.Completed($"采购批次已从 {currentWorld} 开始。");
        }
        catch (OperationCanceledException)
        {
            return ExternalRunResult.Cancelled("采购批次启动已取消。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[MarketTravel] Failed to start purchase batch.");
            return ExternalRunResult.Indeterminate(
                $"采购批次启动状态无法确认：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _runGate.Release();
        }
    }

    public async Task<ExternalRunResult> CompletePurchaseBatchAsync(
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (cancellationToken.IsCancellationRequested)
        {
            _batchActive = false;
            _batchOriginalWorld = null;
            await RunAfterBatchAsync().ConfigureAwait(false);
            return ExternalRunResult.Cancelled("采购批次结束已取消，已跳过返回原服务器。");
        }

        var gateHeld = false;
        try
        {
            await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            gateHeld = true;

            if (!_batchActive)
                return ExternalRunResult.Completed("没有需要结束的采购批次。");

            var originalWorld = _batchOriginalWorld;
            if (string.IsNullOrWhiteSpace(originalWorld))
                return ExternalRunResult.Indeterminate("采购批次缺少原服务器记录。");

            var currentWorld = await _currentWorld(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(currentWorld))
                return ExternalRunResult.Indeterminate("采购批次结束时无法读取当前服务器。");

            if (string.Equals(currentWorld, originalWorld, StringComparison.OrdinalIgnoreCase))
                return ExternalRunResult.Completed($"采购批次已在 {originalWorld} 完成。");

            var returned = await _lifestream.ChangeWorldAsync(originalWorld, cancellationToken)
                .ConfigureAwait(false);
            return returned.Success
                ? ExternalRunResult.Completed($"采购批次完成，已返回 {originalWorld}。")
                : ExternalRunResult.Indeterminate(
                    $"采购批次已结束，但返回原服务器 {originalWorld} 失败：{returned.Detail}");
        }
        catch (OperationCanceledException)
        {
            return ExternalRunResult.Cancelled("采购批次结束已取消。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[MarketTravel] Failed to complete purchase batch.");
            return ExternalRunResult.Indeterminate(
                $"采购批次结束状态无法确认：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _batchActive = false;
            _batchOriginalWorld = null;
            if (gateHeld)
                _runGate.Release();
            await RunAfterBatchAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Turns back on what the purchases switched off (DailyRoutines market modules) as soon as buying ends.</summary>
    private async Task RunAfterBatchAsync()
    {
        if (_afterBatch is null)
            return;
        try
        {
            await _afterBatch().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning($"[MarketTravel] Post-batch restore failed: {ex.Message}");
        }
    }

    public Task<ExternalRunResult> ExecutePurchaseAsync(
        uint itemId,
        int quantity,
        MaterialSourceType source,
        bool isHq,
        int maxUnitPrice,
        CancellationToken cancellationToken = default)
        => ExecutePurchaseAsync(
            itemId, quantity, source, isHq, maxUnitPrice, target: null, cancellationToken);

    public async Task<ExternalRunResult> ExecutePurchaseAsync(
        uint itemId,
        int quantity,
        MaterialSourceType source,
        bool isHq,
        int maxUnitPrice,
        MarketPurchaseTarget? target,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (source != MaterialSourceType.MarketBoard)
        {
            return await _purchase.ExecutePurchaseAsync(
                    itemId, quantity, source, isHq, maxUnitPrice, cancellationToken)
                .ConfigureAwait(false);
        }
        if (target is null)
        {
            if (_purchaseScope() == MarketPurchaseScope.CurrentWorld)
                return ExternalRunResult.Rejected("当前服务器购买缺少目标服务器，已拒绝购买。");

            return await _purchase.ExecutePurchaseAsync(
                    itemId, quantity, source, isHq, maxUnitPrice, cancellationToken)
                .ConfigureAwait(false);
        }
        if (target.ItemId != itemId || target.Hq != isHq || string.IsNullOrWhiteSpace(target.WorldName))
            return ExternalRunResult.Rejected("市场目标服务器与购买物品/品质不一致。");

        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var purchaseInvoked = false;
        try
        {
            var originalWorld = await _currentWorld(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(originalWorld))
                return ExternalRunResult.Rejected("无法读取当前服务器，未开始跨服购买。");

            var returnWorld = _batchActive ? _batchOriginalWorld : originalWorld;
            if (string.IsNullOrWhiteSpace(returnWorld))
                return ExternalRunResult.Rejected("采购批次缺少原服务器记录，未开始跨服购买。");

            var targetPolicyError = MarketPurchasePolicy.ValidateTarget(
                _purchaseScope(),
                originalWorld,
                target);
            if (targetPolicyError is not null)
                return ExternalRunResult.Rejected(targetPolicyError);

            var changedWorld = !string.Equals(
                originalWorld, target.WorldName, StringComparison.OrdinalIgnoreCase);
            if (changedWorld)
            {
                _logger.Information(
                    $"[MarketTravel] Going from {originalWorld} to {target.WorldName} for item {itemId}.");
                var outward = await _lifestream.ChangeWorldAsync(target.WorldName, cancellationToken)
                    .ConfigureAwait(false);
                if (!outward.Success)
                    return ExternalRunResult.Rejected($"前往最低价服务器失败：{outward.Detail}");
            }

            var arrivedWorld = await _currentWorld(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(arrivedWorld, target.WorldName, StringComparison.OrdinalIgnoreCase))
                return ExternalRunResult.Rejected(
                    $"服务器切换已结束，但当前服务器为 {arrivedWorld ?? "未知"}，并非目标 {target.WorldName}。");

            if (changedWorld && _arrivalSettleDelay > TimeSpan.Zero)
            {
                _logger.Information(
                    $"[MarketTravel] Arrived at {target.WorldName}; waiting {_arrivalSettleDelay.TotalSeconds:0.#} s before querying the market board.");
                await Task.Delay(_arrivalSettleDelay, cancellationToken).ConfigureAwait(false);
            }

            ExternalRunResult purchaseResult;
            try
            {
                purchaseInvoked = true;
                purchaseResult = await _purchase.ExecutePurchaseAsync(
                        itemId, quantity, source, isHq, maxUnitPrice, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                purchaseResult = ExternalRunResult.Indeterminate("购买已中止，请核对已到账物品后再重试。");
            }

            if (cancellationToken.IsCancellationRequested)
                return ExternalRunResult.Indeterminate("购买已中止，已跳过返程传送，请核对库存后再重试。");

            // If the target world had no eligible listings (stale Universalis data — the
            // listing was bought out between the price check and arrival), fall back to a
            // purchase on the original world without a target. OmniToolbox will search the
            // current world's board; this recovers the common case where the original world
            // has valid listings even though the cheapest candidate did not.
            if (purchaseResult.Disposition == ExternalRunDisposition.Rejected
                && changedWorld
                && (purchaseResult.PurchaseFailure == PurchaseFailureKind.NoListings
                    || purchaseResult.Detail?.Contains("NoListings", StringComparison.Ordinal) == true
                    || purchaseResult.Detail?.Contains("NoEligibleListings", StringComparison.Ordinal) == true
                    || purchaseResult.Detail?.Contains("NoEligible", StringComparison.OrdinalIgnoreCase) == true))
            {
                _logger.Warning(
                    $"[MarketTravel] {target.WorldName} had no eligible listings for item {itemId}; "
                    + $"returning to {returnWorld} and retrying there.");
                var returnedEarly = await _lifestream.ChangeWorldAsync(returnWorld, cancellationToken)
                    .ConfigureAwait(false);
                if (returnedEarly.Success)
                {
                    try
                    {
                        purchaseResult = await _purchase.ExecutePurchaseAsync(
                                itemId, quantity, source, isHq, maxUnitPrice, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        purchaseResult = ExternalRunResult.Cancelled("回原服重试购买已取消。");
                    }

                    if (purchaseResult.Disposition == ExternalRunDisposition.Completed)
                    {
                        return purchaseResult with
                        {
                            Detail = $"在 {target.WorldName} 无挂单，回到 {returnWorld} 重试成功。"
                                + (string.IsNullOrWhiteSpace(purchaseResult.Detail) ? "" : $" {purchaseResult.Detail}"),
                        };
                    }
                }
            }

            if (!changedWorld)
                return purchaseResult;

            if (_batchActive)
            {
                return purchaseResult with
                {
                    Detail = string.IsNullOrWhiteSpace(purchaseResult.Detail)
                        ? $"已在 {target.WorldName} 完成购买。"
                        : purchaseResult.Detail,
                };
            }

            // Stop must also stop the return trip, without starting another travel chain.
            using var reconciliationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            reconciliationCancellation.CancelAfter(ReconciliationTimeout);
            var returned = await _lifestream.ChangeWorldAsync(originalWorld, reconciliationCancellation.Token)
                .ConfigureAwait(false);
            if (!returned.Success)
            {
                var detail = $"购买结果为 {purchaseResult.Disposition}，但返回原服务器 {originalWorld} 失败：{returned.Detail}";
                _logger.Warning($"[MarketTravel] {detail}");
                return purchaseResult.Disposition == ExternalRunDisposition.Rejected
                    ? ExternalRunResult.Rejected(detail)
                    : ExternalRunResult.Indeterminate(detail);
            }

            return purchaseResult with
            {
                Detail = string.IsNullOrWhiteSpace(purchaseResult.Detail)
                    ? $"已在 {target.WorldName} 完成购买并返回 {originalWorld}。"
                    : $"{purchaseResult.Detail} 已返回 {originalWorld}。",
            };
        }
        catch (OperationCanceledException)
        {
            return purchaseInvoked
                ? ExternalRunResult.Indeterminate("跨服购买已中止，请核对库存；未继续派发返程或购买动作。")
                : ExternalRunResult.Cancelled("跨服购买在派发购买前已取消。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[MarketTravel] Same-DC purchase failed closed.");
            return ExternalRunResult.Indeterminate(
                $"跨服购买状态无法确认：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _runGate.Release();
        }
    }

    public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
        => _purchase.StopAsync(cancellationToken);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        // The run gate is deliberately not disposed: a call still unwinding after unload must be
        // able to Release() it instead of hitting ObjectDisposedException. It holds no unmanaged
        // handle (AvailableWaitHandle is never used).
    }
}
