using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Planning.Execution;

public sealed class FishingStepExecutor : IPlanStepExecutor
{
    private static readonly IReadOnlyCollection<StepType> Supported = [StepType.Fisher];
    private readonly IFishingAutomationService _service;
    private readonly IInventoryProvider? _inventoryProvider;
    private readonly IProductionHistoryStore? _historyStore;
    private readonly Func<uint, string>? _itemName;

    public FishingStepExecutor(
        IFishingAutomationService service,
        IInventoryProvider? inventoryProvider = null,
        IProductionHistoryStore? historyStore = null,
        Func<uint, string>? itemName = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _inventoryProvider = inventoryProvider;
        _historyStore = historyStore;
        _itemName = itemName;
    }

    public IReadOnlyCollection<StepType> SupportedStepTypes => Supported;

    public async Task<PlanStepExecutionResult> ExecuteAsync(
        PlanStep step,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(step);

        var rejection = ExternalRunResultMapper.RejectUnavailableOrBusy(
            await _service.ProbeAsync(cancellationToken).ConfigureAwait(false));
        if (rejection is not null)
        {
            return rejection.Value;
        }

        var started = Ruri.Core.Timing.MonotonicClock.UtcNow;
        var before = _inventoryProvider?.GetSnapshot();
        var result = await _service.ExecuteFishingOrderAsync(
            step.ItemId,
            step.Quantity,
            new FishingExecutionOptions { PresetName = step.FishingPresetName },
            cancellationToken).ConfigureAwait(false);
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
                var elapsed = Ruri.Core.Timing.MonotonicClock.UtcNow - started;
                double? duration = elapsed > TimeSpan.Zero ? elapsed.TotalSeconds : null;
                if (hq > 0)
                {
                    _historyStore.Append(new ProductionHistoryEntry
                    {
                        EventType = ProductionHistoryEventType.Gather, ItemId = step.ItemId,
                        ItemName = _itemName?.Invoke(step.ItemId) ?? step.ItemId.ToString(),
                        Quantity = hq, Quality = ProductionHistoryQuality.Hq, DurationSeconds = duration,
                        Operations = total,
                    });
                    duration = null;
                }
                var nq = Math.Max(0, total - hq);
                if (nq > 0)
                    _historyStore.Append(new ProductionHistoryEntry
                    {
                        EventType = ProductionHistoryEventType.Gather, ItemId = step.ItemId,
                        ItemName = _itemName?.Invoke(step.ItemId) ?? step.ItemId.ToString(),
                        Quantity = nq, Quality = ProductionHistoryQuality.Nq, DurationSeconds = duration,
                        Operations = duration is null ? 0 : total,
                    });
            }
        }
        return ExternalRunResultMapper.Map(result);
    }
}
