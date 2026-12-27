using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Planning.Execution;

public sealed class PurchaseStepExecutor
    : IPlanStepExecutor, IPlanStepBatchExecutor, IPlanStepReadinessProbe, IPlanStepSourceReadinessProbe
{
    private static readonly IReadOnlyCollection<StepType> Supported = [StepType.Purchase];
    private readonly IExternalPurchaseService _service;
    private readonly IInventoryProvider? _inventoryProvider;
    private readonly IProductionHistoryStore? _historyStore;
    private readonly Func<uint, string>? _itemName;
    private readonly IPlanStepExecutor? _gatheringFallbackExecutor;
    private readonly IPlanStepExecutor? _fishingFallbackExecutor;

    public PurchaseStepExecutor(
        IExternalPurchaseService service,
        IInventoryProvider? inventoryProvider = null,
        IProductionHistoryStore? historyStore = null,
        Func<uint, string>? itemName = null,
        IPlanStepExecutor? gatheringFallbackExecutor = null,
        IPlanStepExecutor? fishingFallbackExecutor = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _inventoryProvider = inventoryProvider;
        _historyStore = historyStore;
        _itemName = itemName;
        _gatheringFallbackExecutor = gatheringFallbackExecutor;
        _fishingFallbackExecutor = fishingFallbackExecutor;
    }

    public IReadOnlyCollection<StepType> SupportedStepTypes => Supported;

    public Task<string?> CheckReadinessAsync(CancellationToken cancellationToken = default)
        => CheckReadinessAsync(MaterialSourceType.MarketBoard, cancellationToken);

    public async Task<string?> CheckReadinessAsync(
        MaterialSourceType source,
        CancellationToken cancellationToken = default)
    {
        // Busy is fine for a plan check: execution waits for the provider's own request.
        var status = await ProbeAsync(source, cancellationToken).ConfigureAwait(false);
        return status.IsAvailable
            ? null
            : status.Detail ?? $"{status.IntegrationName} 当前不可用。";
    }

    /// <summary>NPC shop steps must be gated on Omni's NPC shop module, not the market one.</summary>
    private Task<IntegrationStatus> ProbeAsync(MaterialSourceType source, CancellationToken cancellationToken)
        => _service is ISourceAwarePurchaseProbe sourceAware
            ? sourceAware.ProbeAsync(source, cancellationToken)
            : _service.ProbeAsync(cancellationToken);

    public async Task<PlanStepExecutionResult> BeginBatchAsync(
        IReadOnlyList<PlanStep> steps,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if (_service is not IExternalPurchaseBatchService batchService)
            return PlanStepExecutionResult.Completed();

        return ExternalRunResultMapper.Map(
            await batchService.BeginPurchaseBatchAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<PlanStepExecutionResult> CompleteBatchAsync(
        CancellationToken cancellationToken = default)
    {
        if (_service is not IExternalPurchaseBatchService batchService)
            return PlanStepExecutionResult.Completed();

        return ExternalRunResultMapper.Map(
            await batchService.CompletePurchaseBatchAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<PlanStepExecutionResult> ExecuteAsync(
        PlanStep step,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(step);

        var rejection = ExternalRunResultMapper.RejectUnavailableOrBusy(
            await ProbeAsync(step.Source, cancellationToken).ConfigureAwait(false));
        if (rejection is not null)
        {
            return rejection.Value;
        }

        var before = _inventoryProvider?.GetSnapshot();
        var primaryTarget = CreateTarget(
            step.ItemId,
            step.RequireHq,
            step.MarketWorldId,
            step.MarketWorldName);
        var result = await ExecutePurchaseAttemptAsync(
                step,
                step.Quantity,
                step.RequireHq,
                primaryTarget,
                cancellationToken)
            .ConfigureAwait(false);
        var completedAsHq = step.RequireHq;

        if (IsNoListings(result)
            && step.RequireHq
            && step.FallbackPolicy.AllowNqMarketPurchase
            && step.FallbackPolicy.NqQualityProven)
        {
            var remaining = RemainingSinceBaseline(step, before, isHq: false);
            if (remaining > 0)
            {
                result = await ExecutePurchaseAttemptAsync(
                        step,
                        remaining,
                        isHq: false,
                        step.FallbackPolicy.NqMarketTarget,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                result = ExternalRunResult.Completed("NQ 替代品已确认在背包。");
            }
            completedAsHq = false;
        }

        if (IsNoListings(result)
            && step.FallbackPolicy.AllowGather
            && (!step.RequireHq || step.FallbackPolicy.NqQualityProven))
        {
            var fallbackType = step.FallbackPolicy.GatheringKind == GatheringSourceKind.Fisher
                ? StepType.Fisher
                : StepType.Gather;
            var fallbackExecutor = fallbackType == StepType.Fisher
                ? _fishingFallbackExecutor
                : _gatheringFallbackExecutor;
            if (fallbackExecutor is null)
                return ExternalRunResultMapper.Map(result);

            var remaining = RemainingSinceBaseline(step, before, isHq: false);
            if (remaining <= 0)
                return PlanStepExecutionResult.Completed(
                    "NQ 缺口已确认补齐。",
                    inventoryRequireHq: false);

            var fallbackRun = await fallbackExecutor.ExecuteAsync(
                    new PlanStep
                    {
                        Type = fallbackType,
                        ItemId = step.ItemId,
                        Quantity = remaining,
                        OutputQuantity = remaining,
                        RequireHq = false,
                        Collectable = step.Collectable,
                        Source = MaterialSourceType.Gather,
                        GatheringKind = step.FallbackPolicy.GatheringKind,
                        FishingPresetName = step.FishingPresetName,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            return fallbackRun.Disposition == PlanStepExecutionDisposition.Completed
                ? fallbackRun with { InventoryRequireHq = false }
                : fallbackRun;
        }

        if (result.Disposition == ExternalRunDisposition.Completed && before?.IsAvailable == true
            && _inventoryProvider is not null && _historyStore is not null)
        {
            var after = _inventoryProvider.GetSnapshot();
            if (after.IsAvailable)
            {
                var oldCount = before!.GetItemCount(step.ItemId);
                var newCount = after.GetItemCount(step.ItemId);
                var total = Math.Max(0, newCount.Total - oldCount.Total);
                var hq = Math.Max(0, newCount.Hq - oldCount.Hq);
                if (completedAsHq && hq > 0)
                    _historyStore.Append(new ProductionHistoryEntry
                    {
                        EventType = ProductionHistoryEventType.Purchase,
                        ItemId = step.ItemId,
                        ItemName = _itemName?.Invoke(step.ItemId) ?? step.ItemId.ToString(),
                        Quantity = hq,
                        Quality = ProductionHistoryQuality.Hq,
                    });
                else if (!completedAsHq)
                {
                    if (hq > 0)
                        _historyStore.Append(new ProductionHistoryEntry
                        {
                            EventType = ProductionHistoryEventType.Purchase,
                            ItemId = step.ItemId,
                            ItemName = _itemName?.Invoke(step.ItemId) ?? step.ItemId.ToString(),
                            Quantity = hq,
                            Quality = ProductionHistoryQuality.Hq,
                        });
                    var nq = Math.Max(0, total - hq);
                    if (nq > 0)
                        _historyStore.Append(new ProductionHistoryEntry
                        {
                            EventType = ProductionHistoryEventType.Purchase,
                            ItemId = step.ItemId,
                            ItemName = _itemName?.Invoke(step.ItemId) ?? step.ItemId.ToString(),
                            Quantity = nq,
                            Quality = ProductionHistoryQuality.Nq,
                        });
                }
            }
        }
        var mapped = ExternalRunResultMapper.Map(result);
        return mapped.Disposition == PlanStepExecutionDisposition.Completed && !completedAsHq
            ? mapped with { InventoryRequireHq = false }
            : mapped;
    }

    private Task<ExternalRunResult> ExecutePurchaseAttemptAsync(
        PlanStep step,
        int quantity,
        bool isHq,
        MarketPurchaseTarget? target,
        CancellationToken cancellationToken)
        => _service is ITargetedExternalPurchaseService targeted
            ? targeted.ExecutePurchaseAsync(
                step.ItemId,
                quantity,
                step.Source,
                isHq,
                step.MaxUnitPrice,
                target,
                cancellationToken)
            : _service.ExecutePurchaseAsync(
                step.ItemId,
                quantity,
                step.Source,
                isHq,
                step.MaxUnitPrice,
                cancellationToken);

    private int RemainingSinceBaseline(PlanStep step, InventorySnapshot? before, bool isHq)
    {
        if (before?.IsAvailable != true || _inventoryProvider is null)
            return step.Quantity;

        var after = _inventoryProvider.GetSnapshot();
        if (!after.IsAvailable)
            return step.Quantity;
        var oldCount = before.GetItemCount(step.ItemId);
        var newCount = after.GetItemCount(step.ItemId);
        var increase = isHq
            ? Math.Max(0, newCount.Hq - oldCount.Hq)
            : Math.Max(0, (newCount.Total - newCount.Hq) - (oldCount.Total - oldCount.Hq));
        return Math.Max(0, step.Quantity - increase);
    }

    private static bool IsNoListings(ExternalRunResult result)
        => result.Disposition == ExternalRunDisposition.Rejected
           && result.PurchaseFailure == PurchaseFailureKind.NoListings;

    private static MarketPurchaseTarget? CreateTarget(
        uint itemId,
        bool hq,
        uint worldId,
        string? worldName)
        => string.IsNullOrWhiteSpace(worldName)
            ? null
            : new MarketPurchaseTarget
            {
                ItemId = itemId,
                Hq = hq,
                WorldId = worldId,
                WorldName = worldName,
            };
}
