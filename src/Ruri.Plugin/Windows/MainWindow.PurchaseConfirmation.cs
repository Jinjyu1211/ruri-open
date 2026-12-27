using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// Purchase confirmation: nothing is bought until the player confirms this list, and
// confirming re-validates the order list (edits made meanwhile regenerate the list).
public sealed partial class MainWindow
{
    private const string PurchaseConfirmationPopupId = "确认采购清单##purchase-confirmation-popup";
    private readonly object _purchaseConfirmationGate = new();
    private PendingPurchaseExecution? _pendingPurchaseConfirmation;
    private PendingPurchaseExecution? _displayedPurchaseConfirmation;
    private bool _purchaseConfirmationPopupRequested;

    private bool HasPurchaseConfirmation
    {
        get
        {
            lock (_purchaseConfirmationGate)
                return _purchaseConfirmationPopupRequested || _displayedPurchaseConfirmation is not null;
        }
    }

    private void ClearPurchaseConfirmationPopupRequest()
    {
        lock (_purchaseConfirmationGate)
        {
            _pendingPurchaseConfirmation = null;
            _purchaseConfirmationPopupRequested = false;
        }
    }

    private void QueuePurchaseConfirmation(PendingPurchaseExecution pending)
    {
        ArgumentNullException.ThrowIfNull(pending);
        lock (_purchaseConfirmationGate)
        {
            _pendingPurchaseConfirmation = pending;
            _purchaseConfirmationPopupRequested = true;
        }
    }

    private void DrawPurchaseConfirmationPopup()
    {
        PendingPurchaseExecution? pending = null;
        lock (_purchaseConfirmationGate)
        {
            if (_purchaseConfirmationPopupRequested)
            {
                pending = _pendingPurchaseConfirmation;
                _pendingPurchaseConfirmation = null;
                _purchaseConfirmationPopupRequested = false;
            }
        }

        if (pending is not null)
        {
            _displayedPurchaseConfirmation = pending;
            ImGui.OpenPopup(PurchaseConfirmationPopupId);
        }
        else if (_displayedPurchaseConfirmation is not null && !ImGui.IsPopupOpen(PurchaseConfirmationPopupId))
        {
            // The modal vanished without a decision (window closed / hidden while it was
            // open). Treat it as "返回修改" so the header does not stay stuck on 等待采购确认.
            _displayedPurchaseConfirmation = null;
            _statusMessage = "采购确认已关闭，未执行任何购买。";
        }

        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        var popupWidth = MathF.Min(LuminTheme.S(680), viewport.WorkSize.X - LuminTheme.S(32));
        ImGui.SetNextWindowSizeConstraints(
            new Vector2(popupWidth, 0),
            new Vector2(popupWidth, viewport.WorkSize.Y - LuminTheme.S(32)));
        using var padding = LuminScope.Var(ImGuiStyleVar.WindowPadding, LuminTheme.S(18, 16));
        if (!ImGui.BeginPopupModal(PurchaseConfirmationPopupId, ImGuiWindowFlags.AlwaysAutoResize))
            return;

        var execution = _displayedPurchaseConfirmation;
        if (execution is null)
        {
            ImGui.CloseCurrentPopup();
            ImGui.EndPopup();
            return;
        }

        var items = execution.Prepared.PurchaseConfirmation.Items;
        var totals = PurchaseSummaryPolicy.Summarize(items);
        LuminLayout.CardTitle($"共 {items.Count} 项待采购", FontAwesomeIcon.ShoppingCart, $"{UiText.OperationMode(execution.Mode)} · 确认后开始采购并继续订单");
        LuminWidgets.Caption("同一服务器的材料会集中购买；实际购买仍按游戏内挂单和单价上限校验。市场挂单只能整组买，最便宜的一组可能比需要的多（多出的留在背包）。");
        LuminLayout.Gap(LuminTheme.SpaceXs);

        LuminFeedback.StatTiles("purchase-totals",
        [
            new LuminStat("物品", $"{totals.ItemCount} 项 · {totals.Units:N0} 个"),
            new LuminStat("最多花费", totals.UnboundedCount == totals.ItemCount ? "不限价" : UiFormat.Gil(totals.BudgetUpperBound, totals.UnboundedCount > 0),
                totals.UnboundedCount > 0 ? LuminTone.Warn : LuminTone.Neutral,
                totals.UnboundedCount > 0 ? $"{totals.UnboundedCount} 项未设单价上限（按当前最低价购买），未计入此合计。" : "按每项数量 × 单价上限计算的上限。"),
            new LuminStat("要求 HQ", $"{totals.HqCount} 项", totals.HqCount > 0 ? LuminTone.Info : LuminTone.Neutral),
        ], 120f);
        LuminLayout.Gap(LuminTheme.SpaceXs);

        // Rows hold two text lines (source + price limit) next to a 28px icon.
        var rowHeight = MathF.Max(LuminTheme.S(28), ImGui.GetTextLineHeight() * 2f + ImGui.GetStyle().ItemSpacing.Y) + LuminTheme.S(12);
        var listHeight = MathF.Min(
            MathF.Min(LuminTheme.S(360), MathF.Max(LuminTheme.S(110), viewport.WorkSize.Y - LuminTheme.S(330))),
            ImGui.GetTextLineHeight() + LuminTheme.S(20) + rowHeight * items.Count);
        var columns = new[]
        {
            LuminColumn.Fill("物品", 2.4f),
            LuminColumn.Fixed("数量", 72, true),
            LuminColumn.Fixed("品质", 64),
            LuminColumn.Fill("来源 / 单价上限", 1.8f),
        };
        if (LuminTable.Begin("##purchase-confirmation-table", columns, listHeight))
        {
            foreach (var item in items)
            {
                var entry = _itemCatalog.Find(item.ItemId);
                var itemName = entry?.Name ?? $"物品 #{item.ItemId}";
                using var id = LuminScope.Id((int)item.ItemId);
                LuminTable.PlainRow(rowHeight);
                ImGui.TableNextColumn();
                DrawItemIcon(entry?.IconId ?? 0, LuminTheme.S(28), item.RequireHq);
                ImGui.SameLine(0, LuminTheme.S(8));
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (LuminTheme.S(28) - ImGui.GetTextLineHeight()) * 0.5f);
                LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, itemName);

                ImGui.TableNextColumn();
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (LuminTheme.S(28) - ImGui.GetTextLineHeight()) * 0.5f);
                LuminTable.NumberCell($"×{item.Quantity:N0}");

                ImGui.TableNextColumn();
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (LuminTheme.S(28) - ImGui.GetTextLineHeight() - LuminTheme.S(4)) * 0.5f);
                if (item.RequireHq)
                    LuminFeedback.Chip("HQ", LuminTone.Accent, tooltip: "要求 HQ");
                else
                    ImGui.TextColored(LuminTheme.TextMuted, "不限");

                ImGui.TableNextColumn();
                var source = item.Source == MaterialSourceType.MarketBoard
                    ? string.IsNullOrWhiteSpace(item.MarketWorldName) ? "交易板" : $"交易板 · {item.MarketWorldName}"
                    : "商店";
                ImGui.TextColored(LuminTheme.TextSecondary, source);
                ImGui.TextColored(
                    item.MaxUnitPrice > 0 || item.Source != MaterialSourceType.MarketBoard ? LuminTheme.TextMuted : LuminPalette.ToneText(LuminTone.Warn),
                    item.MaxUnitPrice > 0 ? $"每个最多 {item.MaxUnitPrice:N0} 金币"
                        : item.Source == MaterialSourceType.MarketBoard ? "单价不限（最低价）" : "按商店价格");
            }

            LuminTable.End();
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        var canConfirm = !_emergencyStop.IsTriggered && !_host.IsOperationRunning;
        var blockedReason = _emergencyStop.IsTriggered ? "紧急停止已触发，请先返回并确认复位。"
            : "已有任务在运行，请等它结束后再确认。";
        if (!canConfirm)
        {
            LuminFeedback.Banner("purchase-blocked", LuminTone.Warn, blockedReason);
            LuminLayout.Gap(LuminTheme.SpaceXs);
        }

        var confirmWidth = LuminButtons.Width("确认采购并开始", FontAwesomeIcon.Check);
        var backWidth = LuminButtons.Width("返回修改", FontAwesomeIcon.ArrowLeft);
        var total = confirmWidth + backWidth + LuminTheme.S(8);
        var room = ImGui.GetContentRegionAvail().X;
        if (room > total)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + room - total);
        var back = LuminButtons.Button("purchase-back", "返回修改", FontAwesomeIcon.ArrowLeft, LuminButtonKind.Secondary, backWidth, tooltip: "不购买任何物品，回到计划修改订单（Esc）");
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button(
                "purchase-confirm",
                "确认采购并开始",
                FontAwesomeIcon.Check,
                LuminButtonKind.Primary,
                confirmWidth,
                enabled: canConfirm,
                tooltip: "确认后才会开始采购；订单在此期间有改动时会重新生成清单。",
                disabledReason: blockedReason))
        {
            _displayedPurchaseConfirmation = null;
            ImGui.CloseCurrentPopup();
            StartConfirmedPurchaseExecution(execution);
        }
        else if (back || ImGui.IsKeyPressed(ImGuiKey.Escape, false))
        {
            _displayedPurchaseConfirmation = null;
            _statusMessage = "已取消订单，未执行任何购买。";
            ImGui.CloseCurrentPopup();
            ShowWorkspaceTab(execution.EntryPoint == ExecutionEntryPoint.ConfiguredMode ? WorkspacePlan : WorkspaceOrders);
        }

        ImGui.EndPopup();
    }

    private void StartConfirmedPurchaseExecution(PendingPurchaseExecution execution)
    {
        // The order list is editable while the confirmation popup is open. Resuming the
        // snapshot captured at check time would execute stale quantities (the reported
        // "edited 1 -> 10 but only one craft ran" bug). Rebuild the json and, when it
        // differs, re-run preparation from the current orders — the refreshed purchase
        // list pops again so the user confirms what will actually be bought.
        if (execution.EntryPoint == ExecutionEntryPoint.ConfiguredMode
            && _configuration.OperationMode is OperationMode.Orders or OperationMode.PerpetualOrders)
        {
            RebuildJson();
            var currentJson = _orderJson;
            if (!string.Equals(currentJson, execution.Json, StringComparison.Ordinal))
            {
                _statusMessage = "订单在确认前有修改，已按最新订单重新生成采购清单。";
                if (!_host.TryStartOperation(
                        "order execution",
                        OffUiThread(cancellationToken => RunExecutionAsync(
                            currentJson,
                            cancellationToken,
                            execution.EntryPoint))))
                {
                    _statusMessage = $"无法启动：{_host.ActiveOperationName ?? "插件正在关闭"}。";
                }

                return;
            }
        }

        _statusMessage = $"正在启动 {UiText.OperationMode(execution.Mode)}...";
        if (!_host.TryStartOperation(
                "order execution",
                OffUiThread(cancellationToken => RunExecutionAsync(
                    execution.Json,
                    cancellationToken,
                    execution.EntryPoint,
                    execution))))
        {
            _statusMessage = $"无法启动：{_host.ActiveOperationName ?? "插件正在关闭"}。";
        }
        else
        {
            ShowWorkspaceTab(WorkspaceMonitor);
        }
    }

    private sealed record PendingPurchaseExecution(
        OperationMode Mode,
        ExecutionEntryPoint EntryPoint,
        string Json,
        global::Ruri.PreparedOrderStrategy Prepared);
}
