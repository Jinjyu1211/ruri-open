using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Planning.Execution;

/// <summary>Gather executors that can say how long a step would wait for its node.</summary>
public interface IGatherAvailabilityProbe
{
    Task<TimeSpan?> TimeUntilAvailableAsync(PlanStep step, CancellationToken cancellationToken = default);

    async Task<GatherAvailability?> PreviewAsync(PlanStep step, CancellationToken cancellationToken = default)
        => await TimeUntilAvailableAsync(step, cancellationToken).ConfigureAwait(false) is { } wait
            ? new GatherAvailability(wait, false, false)
            : null;
}

public sealed class GatherStepExecutor : IPlanStepExecutor, IGatherAvailabilityProbe
{
    private static readonly IReadOnlyCollection<StepType> Supported = [StepType.Gather];
    private readonly Func<IExternalGatheringService> _serviceFactory;
    private readonly IInventoryProvider? _inventoryProvider;
    private readonly IProductionHistoryStore? _historyStore;
    private readonly Func<uint, string>? _itemName;

    public GatherStepExecutor(IExternalGatheringService service,
        IInventoryProvider? inventoryProvider = null,
        IProductionHistoryStore? historyStore = null,
        Func<uint, string>? itemName = null)
        : this(() => service, inventoryProvider, historyStore, itemName)
    {
        ArgumentNullException.ThrowIfNull(service);
    }

    public GatherStepExecutor(Func<IExternalGatheringService> serviceFactory,
        IInventoryProvider? inventoryProvider = null,
        IProductionHistoryStore? historyStore = null,
        Func<uint, string>? itemName = null)
    {
        _serviceFactory = serviceFactory ?? throw new ArgumentNullException(nameof(serviceFactory));
        _inventoryProvider = inventoryProvider;
        _historyStore = historyStore;
        _itemName = itemName;
    }

    public IReadOnlyCollection<StepType> SupportedStepTypes => Supported;

    public async Task<GatherAvailability?> PreviewAsync(PlanStep step, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(step);
        return _serviceFactory() is IGatheringAvailability availability
            ? await availability.PreviewGatherAsync(step.ItemId, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public async Task<TimeSpan?> TimeUntilAvailableAsync(PlanStep step, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(step);
        return _serviceFactory() is IGatheringAvailability availability
            ? await availability.TimeUntilGatherableAsync(step.ItemId, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public async Task<PlanStepExecutionResult> ExecuteAsync(
        PlanStep step,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(step);

        var service = _serviceFactory()
            ?? throw new InvalidOperationException("采集服务创建失败。");
        var rejection = ExternalRunResultMapper.RejectUnavailableOrBusy(
            await service.ProbeAsync(cancellationToken).ConfigureAwait(false));
        if (rejection is not null)
        {
            return rejection.Value;
        }

        var started = Ruri.Core.Timing.MonotonicClock.UtcNow;
        var before = _inventoryProvider?.GetSnapshot();
        // A step that was interrupted for a timed node only asks for what is still missing.
        var result = await service.ExecuteGatherAsync(
            new GatherExecutionRequest(step.ItemId, Math.Max(1, step.Quantity - step.AlreadyGathered))
            {
                Collectable = step.Collectable,
                MinimumCollectability = step.MinimumCollectability,
                GatheringKind = step.GatheringKind,
                ReturnWhenDone = !step.MoreGatheringFollows,
                MayDefer = step.MayDefer,
                OtherGatherReadyAt = step.OtherGatherReadyAt,
                Schedule = step.GatherSchedule,
            },
            cancellationToken).ConfigureAwait(false);
        if ((result.Disposition == ExternalRunDisposition.Completed || result.Deferred) && before?.IsAvailable == true
            && _inventoryProvider is not null && _historyStore is not null)
        {
            var after = _inventoryProvider.GetSnapshot();
            if (after.IsAvailable)
            {
                var oldCount = before!.GetItemCount(step.ItemId);
                var newCount = after.GetItemCount(step.ItemId);
                var total = Math.Max(0, newCount.Total - oldCount.Total);
                var hq = Math.Max(0, newCount.Hq - oldCount.Hq);
                RecordGather(step, total, hq, Ruri.Core.Timing.MonotonicClock.UtcNow - started);
            }
        }
        return ExternalRunResultMapper.Map(result);
    }

    private void RecordGather(PlanStep step, int total, int hq, TimeSpan elapsed)
    {
        if (total <= 0)
            return;
        var name = _itemName?.Invoke(step.ItemId) ?? step.ItemId.ToString();
        // The step's whole duration goes on its first entry so merged rows do not double it.
        double? duration = elapsed > TimeSpan.Zero ? elapsed.TotalSeconds : null;
        ProductionHistoryEntry Entry(int quantity, ProductionHistoryQuality quality)
        {
            var entry = new ProductionHistoryEntry
            {
                EventType = ProductionHistoryEventType.Gather, ItemId = step.ItemId,
                ItemName = name, Quantity = quantity, Quality = quality, DurationSeconds = duration,
                Operations = duration is null ? 0 : total,
            };
            duration = null;
            return entry;
        }

        if (step.Collectable)
        {
            _historyStore!.Append(Entry(total, ProductionHistoryQuality.Collectable));
            return;
        }
        if (hq > 0)
            _historyStore!.Append(Entry(hq, ProductionHistoryQuality.Hq));
        var nq = Math.Max(0, total - hq);
        if (nq > 0)
            _historyStore!.Append(Entry(nq, ProductionHistoryQuality.Nq));
    }
}
