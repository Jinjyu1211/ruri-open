using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;

namespace Ruri.Planning.Execution;

public sealed class QuickSynthStepExecutor : IPlanStepExecutor
{
    private const int MaximumBatchSize = 99;
    private static readonly IReadOnlyCollection<StepType> Supported = [StepType.QuickSynth];

    private readonly IRecipeProvider _recipeProvider;
    private readonly IInventoryProvider _inventoryProvider;
    private readonly IQuickSynthesisService _service;
    private readonly Func<int, CancellationToken, Task<bool>>? _prepareCraftingLocation;
    private readonly IProductionHistoryStore? _historyStore;
    private readonly Func<uint, string>? _itemName;
    private readonly Action<uint, int, bool>? _onCraftOutput;
    private readonly TimeSpan _inventoryConfirmationTimeout;
    private readonly TimeSpan _inventoryPollInterval;

    public QuickSynthStepExecutor(
        IRecipeProvider recipeProvider,
        IInventoryProvider inventoryProvider,
        IQuickSynthesisService service,
        Func<int, CancellationToken, Task<bool>>? prepareCraftingLocation = null,
        IProductionHistoryStore? historyStore = null,
        Func<uint, string>? itemName = null,
        Action<uint, int, bool>? onCraftOutput = null,
        TimeSpan? inventoryConfirmationTimeout = null,
        TimeSpan? inventoryPollInterval = null)
    {
        _recipeProvider = recipeProvider ?? throw new ArgumentNullException(nameof(recipeProvider));
        _inventoryProvider = inventoryProvider ?? throw new ArgumentNullException(nameof(inventoryProvider));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _prepareCraftingLocation = prepareCraftingLocation;
        _historyStore = historyStore;
        _itemName = itemName;
        _onCraftOutput = onCraftOutput;
        _inventoryConfirmationTimeout = inventoryConfirmationTimeout ?? TimeSpan.FromSeconds(8);
        _inventoryPollInterval = inventoryPollInterval ?? TimeSpan.FromMilliseconds(100);
        if (_inventoryConfirmationTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(inventoryConfirmationTimeout));
        if (_inventoryPollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(inventoryPollInterval));
    }

    public IReadOnlyCollection<StepType> SupportedStepTypes => Supported;

    public async Task<PlanStepExecutionResult> ExecuteAsync(
        PlanStep step,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.Type != StepType.QuickSynth)
            return PlanStepExecutionResult.Rejected($"简易制作不能执行{step.Type}步骤。");
        if (step.Quantity <= 0 || step.RecipeId == 0 || step.ItemId == 0)
            return PlanStepExecutionResult.Rejected("简易制作需要配方、物品和大于 0 的数量。");
        if (step.RequireHq || step.Collectable)
            return PlanStepExecutionResult.Rejected("简易制作保证不了 HQ 或收藏品。");

        var started = MonotonicClock.UtcNow;
        var recipe = _recipeProvider.GetRecipe(step.RecipeId);
        if (recipe is null || recipe.ItemResultId != step.ItemId || recipe.AmountResult <= 0)
            return PlanStepExecutionResult.Rejected($"简易制作配方 {step.RecipeId} 不可用或对不上。");
        if (!recipe.CanQuickSynth)
            return PlanStepExecutionResult.Rejected($"配方 {step.RecipeId} 不能简易制作。");

        if (_prepareCraftingLocation is not null
            && !await _prepareCraftingLocation(step.Quantity, cancellationToken).ConfigureAwait(false))
        {
            return PlanStepExecutionResult.Rejected("没能到达设置的制作地点。");
        }

        var providerRejection = ExternalRunResultMapper.RejectUnavailableOrBusy(
            await _service.ProbeAsync(cancellationToken).ConfigureAwait(false));
        if (providerRejection is not null)
            return providerRejection.Value;

        var baseline = _inventoryProvider.GetSnapshot();
        if (!baseline.IsAvailable)
            return PlanStepExecutionResult.Rejected(
                baseline.UnavailableReason ?? "简易制作前读不到背包。");
        var baselineTotal = baseline.GetItemCount(step.ItemId).Total;
        var completedCrafts = 0;

        try
        {
            while (completedCrafts < step.Quantity)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var batch = Math.Min(MaximumBatchSize, step.Quantity - completedCrafts);
                OperationProgress.Report(
                    $"简易制作：物品 {step.ItemId} 已完成 {completedCrafts}/{step.Quantity}，本批 {batch}");
                var result = await _service.ExecuteBatchAsync(
                        step.RecipeId,
                        recipe.ClassJobId,
                        batch,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (result.Disposition != ExternalRunDisposition.Completed)
                {
                    await StopFailClosedAsync().ConfigureAwait(false);
                    return ExternalRunResultMapper.Map(result);
                }

                completedCrafts += batch;
                var expectedIncrease = checked(completedCrafts * recipe.AmountResult);
                var confirmation = await WaitForInventoryIncreaseAsync(
                        step.ItemId,
                        baselineTotal,
                        expectedIncrease,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!confirmation.SnapshotAvailable)
                {
                    await StopFailClosedAsync().ConfigureAwait(false);
                    return PlanStepExecutionResult.Indeterminate(
                        confirmation.Detail ?? "简易制作后读不到背包。");
                }

                if (!confirmation.Confirmed)
                {
                    await StopFailClosedAsync().ConfigureAwait(false);
                    return PlanStepExecutionResult.Indeterminate(
                        $"简易制作显示完成 {completedCrafts} 次，但背包只增加了 {confirmation.ActualIncrease}/{expectedIncrease} 个。");
                }
            }
        }
        catch (OperationCanceledException)
        {
            await StopFailClosedAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            await StopFailClosedAsync().ConfigureAwait(false);
            return PlanStepExecutionResult.Indeterminate(
                $"简易制作状态无法确认：{ex.GetType().Name}: {ex.Message}");
        }

        var finalSnapshot = _inventoryProvider.GetSnapshot();
        var produced = finalSnapshot.IsAvailable
            ? Math.Max(0, finalSnapshot.GetItemCount(step.ItemId).Total - baselineTotal)
            : checked(step.Quantity * recipe.AmountResult);
        if (produced > 0)
        {
            _historyStore?.Append(new ProductionHistoryEntry
            {
                EventType = ProductionHistoryEventType.Craft,
                ItemId = step.ItemId,
                ItemName = _itemName?.Invoke(step.ItemId) ?? step.ItemId.ToString(),
                Quantity = produced,
                Quality = ProductionHistoryQuality.Nq,
                RecipeId = step.RecipeId,
                Operations = step.Quantity,
                QuickSynth = true,
                DurationSeconds = (MonotonicClock.UtcNow - started).TotalSeconds,
            });
            _onCraftOutput?.Invoke(step.ItemId, produced, false);
        }

        return PlanStepExecutionResult.Completed(
            $"简易制作完成 {step.Quantity} 次，得到 {produced} 个 NQ。");
    }

    private async Task StopFailClosedAsync()
    {
        try
        {
            await _service.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // The original indeterminate/failure result remains authoritative.
        }
    }

    private async Task<InventoryConfirmation> WaitForInventoryIncreaseAsync(
        uint itemId,
        int baselineTotal,
        int expectedIncrease,
        CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + _inventoryConfirmationTimeout;
        var actualIncrease = 0;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = _inventoryProvider.GetSnapshot();
            if (!snapshot.IsAvailable)
            {
                return new InventoryConfirmation(
                    false,
                    false,
                    actualIncrease,
                    snapshot.UnavailableReason);
            }

            actualIncrease = Math.Max(
                0,
                snapshot.GetItemCount(itemId).Total - baselineTotal);
            if (actualIncrease >= expectedIncrease)
                return new InventoryConfirmation(true, true, actualIncrease, null);

            await Task.Delay(_inventoryPollInterval, cancellationToken).ConfigureAwait(false);
        }
        while (MonotonicClock.UtcNow < deadline);

        return new InventoryConfirmation(true, false, actualIncrease, null);
    }

    private readonly record struct InventoryConfirmation(
        bool SnapshotAvailable,
        bool Confirmed,
        int ActualIncrease,
        string? Detail);
}
