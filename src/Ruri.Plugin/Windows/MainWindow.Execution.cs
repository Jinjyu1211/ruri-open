using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Core.Safety;
using Ruri.Models;
using Ruri.Planning;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using Ruri.Core.Timing;

namespace Ruri.Windows;

// Starting checks / executions and applying their results. The business flow (what is
// prepared, confirmed and executed) is unchanged; operations started from the UI begin
// on the thread pool, and completions that touch UI-owned collections are marshalled
// back to the UI thread.
public sealed partial class MainWindow
{
    /// <summary>
    /// PluginOperationController invokes the operation delegate synchronously, so an
    /// operation started from a button would run its synchronous prefix (import, inventory
    /// snapshot, HQ-fallback preflight, plan build) inside Draw. Starting it on the thread
    /// pool keeps the frame responsive; framework reads already marshal through
    /// FrameworkThreadGate when called off the framework thread.
    /// </summary>
    private static Func<CancellationToken, Task> OffUiThread(Func<CancellationToken, Task> operation)
        => cancellationToken => Task.Run(() => operation(cancellationToken));

    private void StartDryRun()
    {
        ClearManualAcquisitionPopupRequest();
        if (_orders.Count == 0)
        {
            _statusMessage = "请先添加订单。";
            return;
        }

        if (!_host.IsRecipeDataReady)
        {
            _statusMessage = "配方数据尚未初始化完成。";
            return;
        }

        RebuildJson();
        var json = _orderJson;
        _statusMessage = "正在生成并验证计划...";
        if (!_host.TryStartOperation(
                "计划检查",
                PluginOperationKind.PlanCheck,
                OffUiThread(cancellationToken => RunDryRunAsync(json, cancellationToken))))
        {
            _statusMessage = $"无法启动：{_host.ActiveOperationName ?? "插件正在关闭"}。";
        }
        else
        {
            ShowWorkspaceTab(WorkspacePlan);
        }
    }

    private void StartExternalExecution()
    {
        ClearPurchaseConfirmationPopupRequest();
        if (_configuration.OperationMode == OperationMode.Leveling
            && !_host.LevelingAvailable)
        {
            _statusMessage = "任务引擎没有加载，Questionable 也没有启用，做不了任务练级。";
            return;
        }

        if (_configuration.OperationMode == OperationMode.Assist)
        {
            var observed = _host.CraftStateObserver.GetCurrentState();
            if (!observed.HasUsableStep)
            {
                _statusMessage = "Assist 需要玩家先手动开始一场制作。";
                return;
            }
        }
        else if (_configuration.OperationMode is OperationMode.Orders or OperationMode.PerpetualOrders)
        {
            if (_orders.Count == 0)
            {
                _statusMessage = "请先添加订单。";
                return;
            }

            if (!_host.IsRecipeDataReady || !_host.IsItemCatalogReady)
            {
                _statusMessage = "配方和物品数据尚未初始化完成。";
                return;
            }
        }

        if (_configuration.OperationMode is OperationMode.Orders or OperationMode.PerpetualOrders
            && RequestConsumableSetup(StartExternalExecution))
        {
            return;
        }

        if (_configuration.OperationMode is OperationMode.Orders or OperationMode.PerpetualOrders)
            RebuildJson();
        var json = _configuration.OperationMode is OperationMode.Orders or OperationMode.PerpetualOrders
            ? _orderJson
            : "[]";
        _statusMessage = $"正在启动 {UiText.OperationMode(_configuration.OperationMode)}...";
        if (!_host.TryStartOperation(
                "order execution",
                OffUiThread(cancellationToken => RunExecutionAsync(
                    json,
                    cancellationToken,
                    ExecutionEntryPoint.ConfiguredMode))))
        {
            _statusMessage = $"无法启动：{_host.ActiveOperationName ?? "插件正在关闭"}。";
        }
        else
        {
            ShowWorkspaceTab(WorkspaceMonitor);
        }
    }

    private void StartIntegrationProbe()
    {
        _statusMessage = "正在刷新外部插件状态...";
        if (!_host.TryStartOperation("integration probe", ProbeIntegrationsAsync))
            _statusMessage = $"无法刷新：{_host.ActiveOperationName ?? "插件正在关闭"}。";
    }

    private async Task ProbeIntegrationsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _host.ProbeExternalIntegrationsAsync(cancellationToken).ConfigureAwait(false);
            var (available, total) = IntegrationOverviewPolicy.Count(BuildIntegrationEntries());
            InvalidateIntegrations();
            _statusMessage = $"外部插件状态已刷新：{available}/{total} 可用。";
        }
        catch (OperationCanceledException)
        {
            _statusMessage = "集成状态刷新已取消。";
        }
        catch (Exception ex)
        {
            _statusMessage = $"集成状态刷新失败：{ex.Message}";
            _logger.Error(ex, "Integration probe error");
        }
    }

    private async Task RunExecutionAsync(
        string json,
        CancellationToken cancellationToken,
        ExecutionEntryPoint entryPoint,
        PendingPurchaseExecution? confirmedPurchase = null)
    {
        try
        {
            _emergencyStop.ThrowIfTriggered();
            var operationMode = confirmedPurchase?.Mode
                ?? ExecutionModeRouting.Resolve(entryPoint, _configuration.OperationMode);
            _logger.Information(
                $"[ExecutionRoute] EntryPoint={entryPoint}, ConfiguredMode={_configuration.OperationMode}, "
                + $"ResolvedMode={operationMode}.");
            OperationModeResult result;
            if (operationMode == OperationMode.Orders)
            {
                var prepared = confirmedPurchase?.Prepared
                    ?? await _host.PrepareOrderStrategyAsync(
                            json,
                            cancellationToken: cancellationToken,
                            forceMarketRefresh: true,
                            allowStaleQuotes: false)
                        .ConfigureAwait(false);
                _strategyResult = prepared.Result;
                _strategyError = prepared.Result.Success ? null : prepared.Result.ErrorMessage;
                if (confirmedPurchase is null && prepared.PurchaseConfirmation.IsRequired)
                {
                    QueuePurchaseConfirmation(new PendingPurchaseExecution(
                        operationMode,
                        entryPoint,
                        json,
                        prepared));
                    _statusMessage = $"采购清单已生成：{prepared.PurchaseConfirmation.Items.Count} 项，等待确认。";
                    return;
                }

                result = await _host.ExecutePreparedOrderStrategyAsync(prepared, cancellationToken)
                    .ConfigureAwait(false);
                if (result.Success)
                {
                    // The order list is UI-owned: remove fulfilled rows on the UI thread.
                    RunOnUiThread(() => RemoveFulfilledOrders(json));
                }
            }
            else if (operationMode == OperationMode.PerpetualOrders)
            {
                var prepared = confirmedPurchase?.Prepared
                    ?? await _host.PrepareOrderStrategyAsync(
                            json,
                            cancellationToken: cancellationToken,
                            forceMarketRefresh: true,
                            allowStaleQuotes: false)
                        .ConfigureAwait(false);
                _strategyResult = prepared.Result;
                _strategyError = prepared.Result.Success ? null : prepared.Result.ErrorMessage;
                if (!prepared.Result.Success)
                {
                    result = OperationModeResult.Failed(
                        prepared.Result.ErrorMessage ?? "材料方案生成失败。");
                }
                else if (confirmedPurchase is null && prepared.PurchaseConfirmation.IsRequired)
                {
                    QueuePurchaseConfirmation(new PendingPurchaseExecution(
                        operationMode,
                        entryPoint,
                        json,
                        prepared));
                    _statusMessage = $"采购清单已生成：{prepared.PurchaseConfirmation.Items.Count} 项，等待确认。";
                    return;
                }
                else
                {
                    result = await _host.ExecutePerpetualOrderModeAsync(json, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                result = await _host.OperationModeRunners.RunAsync(
                        operationMode,
                        new OperationModeRequest(json),
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            _lastResult = _host.LastOrderResult;
            _statusMessage = result.Success
                ? result.Detail ?? $"{UiText.OperationMode(operationMode)} 已完成。"
                : result.Detail ?? $"{UiText.OperationMode(operationMode)} 执行失败。";
            var detail = _statusMessage;
            var success = result.Success;
            RunOnUiThread(() => LuminShell.ToastShow(
                success ? "任务已完成" : FormatItemNames(detail) ?? detail,
                success ? LuminShell.ToastKind.Success : LuminShell.ToastKind.Error));
        }
        catch (EmergencyStopException)
        {
            _statusMessage = "订单执行已被紧急停止。";
        }
        catch (OperationCanceledException)
        {
            _statusMessage = _emergencyStop.IsTriggered ? "任务已被紧急停止。" : "订单执行已取消。";
        }
        catch (Exception ex)
        {
            _statusMessage = $"订单执行错误：{ex.Message}";
            _logger.Error(ex, "Order execution error");
        }
    }

    /// <summary>
    /// Removes the orders that were part of a fully successful batch run. Matching is by
    /// the executed import (item/quantity/HQ), so quantity edits made after the run keep
    /// their row. Perpetual restock mode never calls this — its loop reuses the list.
    /// Must run on the UI thread (see <see cref="RunOnUiThread"/>).
    /// </summary>
    private int RemoveFulfilledOrders(string executedJson)
    {
        try
        {
            var imports = JsonSerializer.Deserialize<OrderImport[]>(executedJson, JsonOptions);
            if (imports is not { Length: > 0 })
                return 0;

            var removed = 0;
            for (var index = _orders.Count - 1; index >= 0; index--)
            {
                var order = _orders[index];
                var fulfilled = imports.Any(import =>
                    import.Enabled
                    && import.ItemId == order.ItemId
                    && import.Quantity == order.Quantity
                    && import.Hq == order.Hq);
                if (!fulfilled)
                    continue;
                _orders.RemoveAt(index);
                removed++;
            }

            if (removed > 0)
            {
                _orderUndo.Invalidate();
                _editingOrderIndex = -1;
                RebuildJson();
                _statusMessage = $"{_statusMessage} 已移除 {removed} 个已完成订单。".Trim();
                _logger.Information($"[Orders] 已移除 {removed} 个已完成订单。");
                LuminShell.ToastShow($"已移除 {removed} 个已完成订单", LuminShell.ToastKind.Success);
            }

            return removed;
        }
        catch (Exception ex)
        {
            _logger.Warning($"[Orders] 移除已完成订单失败：{ex.Message}");
            return 0;
        }
    }

    private async Task RunDryRunAsync(string json, CancellationToken cancellationToken)
    {
        try
        {
            _emergencyStop.ThrowIfTriggered();
            var prepared = await _host.PrepareOrderStrategyAsync(
                    json,
                    cancellationToken: cancellationToken,
                    forceMarketRefresh: MarketPlanningUiPolicy.ShouldForceMarketRefresh(
                        userInitiatedPlanCheck: true))
                .ConfigureAwait(false);
            _strategyResult = prepared.Result;
            _strategyError = prepared.Result.Success ? null : prepared.Result.ErrorMessage;
            if (!prepared.Result.Success || string.IsNullOrWhiteSpace(prepared.Json))
            {
                if (!prepared.Result.Success)
                    QueueManualAcquisitionPopup(prepared.Result);
                _statusMessage = prepared.Result.ErrorMessage ?? "无法生成材料策略。";
                return;
            }

            await _host.RefreshGearsetCrafterStatsAsync(cancellationToken).ConfigureAwait(false);
            var result = await _orchestrator.ProcessDryRunAsync(prepared.Json, _host.StepExecutors, cancellationToken)
                .ConfigureAwait(false);
            _lastResult = result;
            _statusMessage = result.Success
                ? $"计划检查完成：{result.Plan.Steps.Count} 个步骤。"
                : result.ErrorMessage ?? "计划检查失败，请查看计划页。";
            foreach (var entry in result.Timeline)
                _logger.Information($"[DryRun] [{entry.Phase}] {entry.Success}: {entry.Detail}");
            var success = result.Success;
            RunOnUiThread(() => LuminShell.ToastShow(
                success ? "计划检查通过" : "计划检查未通过，请查看原因",
                success ? LuminShell.ToastKind.Success : LuminShell.ToastKind.Warning));
        }
        catch (EmergencyStopException)
        {
            _statusMessage = "计划检查已被紧急停止。";
        }
        catch (OperationCanceledException)
        {
            _statusMessage = _emergencyStop.IsTriggered ? "任务已被紧急停止。" : "计划检查已取消。";
        }
        catch (Exception ex)
        {
            _statusMessage = $"错误：{ex.Message}";
            _logger.Error(ex, "Dry run error");
        }
    }

    private void StartDirectExecution(ItemCatalogEntry item)
    {
        if (RequestConsumableSetup(() => StartDirectExecution(item)))
            return;

        // The orders list is the source of truth once an order exists for this item:
        // adopt its quality/source settings so edits made on the plan page take
        // effect on the next quick production instead of the stale panel draft
        // (SelectItem resets _newHq on every re-selection).
        SyncQuickDraftFromOrders(item.ItemId);

        _statusMessage = $"正在启动 {item.Name} x{Math.Clamp(_newQuantity, 1, 999_999)}...";
        var overrides = new Dictionary<uint, MaterialSourceType>(_newMaterialSourceOverrides);
        var maxUnitPrice = _newMaxUnitPrice;
        var freshMaterials = !_newUseBagMaterials;
        var start = _host.TryStartQuickProduction(
            item,
            Math.Clamp(_newQuantity, 1, 999_999),
            _newSkipIfEnough,
            _newHq,
            _newCollectable,
            _newPreferredRecipeId,
            (request, cancellationToken) =>
            {
                var enriched = request with
                {
                    MaterialSourceOverrides = overrides,
                    MaxUnitPrice = maxUnitPrice,
                    FreshMaterials = freshMaterials,
                };
                var json = JsonSerializer.Serialize(new[] { enriched }, JsonOptions);
                return Task.Run(() => RunExecutionAsync(
                    json,
                    cancellationToken,
                    ExecutionEntryPoint.QuickOrder));
            },
            _newSourceIntent,
            string.IsNullOrWhiteSpace(_newFishingPresetName) ? null : _newFishingPresetName.Trim());

        if (!start.Started)
            _statusMessage = start.ErrorMessage ?? "无法启动生产。";
        else
            ShowWorkspaceTab(WorkspaceMonitor);
    }

    private void StartDirectPurchase(ItemCatalogEntry item, int requestedQuantity, bool hq, int requestedMaxUnitPrice)
    {
        var quantity = Math.Clamp(requestedQuantity, 1, 999_999);
        var maxUnitPrice = Math.Max(0, requestedMaxUnitPrice);
        var priceLabel = maxUnitPrice == 0
            ? "最低价（不设上限）"
            : $"最高单价 {maxUnitPrice:N0}";
        _statusMessage =
            $"正在调用 Omni Toolbox：{item.Name} x{quantity}，{priceLabel}...";

        var start = _host.TryStartDirectPurchase(
            item,
            quantity,
            hq,
            maxUnitPrice,
            result =>
            {
                var disposition = result.Disposition switch
                {
                    ExternalRunDisposition.Completed => "成功",
                    ExternalRunDisposition.Rejected => "拒绝",
                    ExternalRunDisposition.Cancelled => "已取消",
                    ExternalRunDisposition.Indeterminate => "结果不确定",
                    _ => result.Disposition.ToString(),
                };
                _statusMessage = string.IsNullOrWhiteSpace(result.Detail)
                    ? $"购买{disposition}。"
                    : $"购买{disposition}：{result.Detail}";
                _logger.Information(
                    $"[DirectPurchase] ItemId={item.ItemId}, Quantity={quantity}, "
                    + $"HQ={hq}, MaxUnitPrice={maxUnitPrice}, "
                    + $"Disposition={result.Disposition}, Detail={result.Detail ?? "-"}");
            });

        if (!start.Started)
            _statusMessage = start.ErrorMessage ?? "无法启动购买。";
        else
            ShowWorkspaceTab(WorkspaceMonitor);
    }

    private void AddSelectedOrder(ItemCatalogEntry item)
    {
        _orders.Add(new OrderDraft
        {
            ItemId = item.ItemId,
            Name = item.Name,
            Quantity = Math.Clamp(_newQuantity, 1, 999_999),
            Hq = _newHq,
            Collectable = _newCollectable,
            QuickSynth = false,
            SkipIfEnough = _newSkipIfEnough,
            PreferredRecipeId = _newPreferredRecipeId,
            SourceIntent = _newSourceIntent,
            FishingPresetName = string.IsNullOrWhiteSpace(_newFishingPresetName) ? null : _newFishingPresetName.Trim(),
            MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>(_newMaterialSourceOverrides),
            MaxUnitPrice = _newMaxUnitPrice,
            FreshMaterials = !_newUseBagMaterials,
        });
        _orderUndo.Invalidate();
        RebuildJson();
        _statusMessage = $"已添加 {item.Name} x{_newQuantity}。";
        _lastAddedMessage = $"已加入 {item.Name} ×{_newQuantity:N0}，计划共 {_orders.Count} 项";
        _lastAddedAt = Dalamud.Bindings.ImGui.ImGui.GetTime();
    }

    private void ImportJson()
    {
        var imported = new OrderImporter(_configuration.DefaultAmountMode).ImportFromJson(_orderJson);
        if (!imported.Success)
        {
            _statusMessage = $"JSON 导入失败：{imported.ErrorMessage}";
            LuminShell.ToastShow("JSON 导入失败，请查看顶部状态", LuminShell.ToastKind.Error);
            return;
        }

        if (_orders.Count > 0)
            _orderUndo.Capture(_orders, $"恢复导入前的 {_orders.Count} 项订单", MonotonicClock.UtcNowOffset);
        _orders.Clear();
        _editingOrderIndex = -1;
        foreach (var order in imported.Orders)
        {
            var item = _itemCatalog.Find(order.ItemId);
            _orders.Add(new OrderDraft
            {
                ItemId = order.ItemId,
                Name = string.IsNullOrWhiteSpace(order.Name)
                    ? item?.Name ?? $"Item {order.ItemId}"
                    : order.Name,
                Quantity = order.Quantity,
                Hq = order.Hq,
                Collectable = order.Collectable,
                QuickSynth = order.QuickSynth,
                SkipIfEnough = order.SkipIfEnough,
                PreferredRecipeId = order.PreferredRecipeId,
                SourceIntent = order.SourceIntent,
                FishingPresetName = order.FishingPresetName,
                PreferredClassJobId = order.PreferredClassJobId,
                MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>(order.MaterialSourceOverrides),
                MaxUnitPrice = order.MaxUnitPrice,
                FreshMaterials = order.FreshMaterials,
            });
        }

        RebuildJson();
        _statusMessage = imported.SkippedDisabledCount == 0
            ? $"已导入 {_orders.Count} 个订单。"
            : $"已导入 {_orders.Count} 个订单，并明确移除 {imported.SkippedDisabledCount} 个 Enabled=false 订单。";
        LuminShell.ToastShow($"已导入 {_orders.Count} 个订单" + (_orderUndo.CanUndo(MonotonicClock.UtcNowOffset) ? "，可在计划页撤销" : string.Empty), LuminShell.ToastKind.Success);
    }

    private void RebuildJson()
    {
        // Any order mutation invalidates the previous dry-run result. Keeping a stale
        // successful result would incorrectly re-enable execution after edits.
        _lastResult = null;
        _ordersRevision++;
        var imports = _orders.Select(order => new OrderImport
        {
            Name = order.Name,
            ItemId = order.ItemId,
            Quantity = order.Quantity,
            Hq = order.Hq,
            Collectable = order.Collectable,
            QuickSynth = order.QuickSynth,
            SkipIfEnough = order.SkipIfEnough,
            PreferredRecipeId = order.PreferredRecipeId,
            SourceIntent = order.SourceIntent,
            FishingPresetName = order.FishingPresetName,
            PreferredClassJobId = order.PreferredClassJobId,
            MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>(order.MaterialSourceOverrides),
            MaxUnitPrice = order.MaxUnitPrice,
            MaterialMaxUnitPrices = new Dictionary<uint, int>(order.MaterialMaxUnitPrices),
            FreshMaterials = order.FreshMaterials,
        }).ToArray();
        _orderJson = JsonSerializer.Serialize(imports, JsonOptions);
    }
}
