using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Models;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using Ruri.Core.Timing;

namespace Ruri.Windows;

// 发货: trade a preset's items to a nearby player, or list them on retainers.
public sealed partial class MainWindow
{
    private enum DeliveryMode
    {
        PlayerTrade,
        RetainerListing,
    }

    private static readonly string[] DeliveryModeLabels = ["玩家交易", "雇员上架"];

    // ProbeReadiness reflects over DailyRoutines and enumerates loaded assemblies; poll it
    // sparingly, and only while this page is drawn ("重新检查" still probes immediately).
    private static readonly TimeSpan RetainerReadinessInterval = TimeSpan.FromSeconds(5);

    private DeliveryMode _deliveryMode;
    private int? _deliveryPresetIndex;
    private NearbyPlayer? _deliveryTarget;
    private IReadOnlyList<NearbyPlayer> _deliveryPlayers = Array.Empty<NearbyPlayer>();
    private DateTime _nextDeliveryPlayerRefreshUtc;
    private string _deliveryPlayerSearch = string.Empty;
    private string _deliveryUiMessage = string.Empty;
    private DateTime _nextRetainerReadinessRefreshUtc;
    private RetainerListingStatusSnapshot _retainerListingStatus = RetainerListingStatusSnapshot.Idle;

    private bool HasDeliveryPreset
        => _deliveryPresetIndex is { } index && index >= 0 && index < _host.Presets.Count;

    private void DrawDelivery()
    {
        var changedMode = LuminWidgets.ChoicePills(
            "##delivery-mode",
            DeliveryModeLabels,
            (int)_deliveryMode,
            tooltips: ["选择方案和附近玩家，按清单发起交易。", "把方案物品上架到有空位的雇员，由 DailyRoutines 改价。"],
            width: MathF.Min(ImGui.GetContentRegionAvail().X, LuminTheme.S(300)));
        if (changedMode is { } mode)
        {
            _deliveryMode = (DeliveryMode)mode;
            _deliveryUiMessage = string.Empty;
        }

        LuminWidgets.Caption(_deliveryMode == DeliveryMode.PlayerTrade
            ? "发货前会重新校验目标、品质和背包数量。"
            : "插件会回到所属服务器并寻找传唤铃，DailyRoutines 负责实时最低价改价。");

        if (_deliveryMode == DeliveryMode.RetainerListing)
            RefreshRetainerReadiness();

        LuminLayout.Gap(LuminTheme.SpaceXs);
        using (LuminLayout.Card("delivery-steps", fill: LuminTheme.Panel))
            LuminFeedback.Stepper("delivery-steps", DeliverySteps());
        LuminLayout.Gap(LuminTheme.SpaceS);

        if (_deliveryMode == DeliveryMode.RetainerListing)
        {
            DrawRetainerListingFlow();
            return;
        }

        using (LuminLayout.Card("delivery-preset"))
        {
            LuminLayout.CardTitle("1 · 选择方案", FontAwesomeIcon.BookOpen);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            DrawDeliveryPresetSelector();
        }

        if (!HasDeliveryPreset)
        {
            LuminLayout.Gap(LuminTheme.SpaceS);
            LuminFeedback.EmptyState(
                "等待选择方案",
                _host.Presets.Count == 0 ? "还没有本地方案：先在“方案”页创建或下载一个方案。" : "选择一个本地方案后，才能继续选择发货目标。",
                FontAwesomeIcon.BoxOpen);
            return;
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        if (_deliveryMode == DeliveryMode.PlayerTrade)
        {
            // The plan's items are visible as soon as a plan is picked; once a player is chosen
            // the same list (with live trade status) moves to step 3.
            if (_deliveryTarget is null)
            {
                using (LuminLayout.Card("delivery-items"))
                {
                    LuminLayout.CardTitle("方案物品", FontAwesomeIcon.ListUl, "选择目标玩家后，在第 3 步核对最终发货清单");
                    LuminLayout.Gap(LuminTheme.SpaceXs);
                    DrawDeliveryPreview(withStatus: false);
                }

                LuminLayout.Gap(LuminTheme.SpaceS);
            }

            using (LuminLayout.Card("delivery-target"))
            {
                LuminLayout.CardTitle("2 · 选择目标玩家", FontAwesomeIcon.Users);
                LuminLayout.Gap(LuminTheme.SpaceXs);
                DrawDeliveryTargetSelector();
            }

            if (_deliveryTarget is null)
                return;

            LuminLayout.Gap(LuminTheme.SpaceS);
            using (LuminLayout.Card("delivery-lines"))
            {
                LuminLayout.CardTitle("3 · 检查发货清单", FontAwesomeIcon.ListUl);
                LuminLayout.Gap(LuminTheme.SpaceXs);
                DrawDeliveryPreview(withStatus: true);
            }

            LuminLayout.Gap(LuminTheme.SpaceS);
            using (LuminLayout.Card("delivery-controls"))
            {
                LuminLayout.CardTitle("4 · 开始发货", FontAwesomeIcon.Truck);
                LuminLayout.Gap(LuminTheme.SpaceXs);
                DrawDeliveryControls();
            }
        }
    }

    private void DrawRetainerListingFlow()
    {
        using (LuminLayout.Card("retainer-source"))
        {
            LuminLayout.CardTitle("1 · 选择上架物品", FontAwesomeIcon.BoxOpen);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            DrawRetainerListingSource();
        }

        var lines = CurrentListingLines(out var error, out var notes);
        if (lines.Count == 0)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.Caption(error ?? "还没有选择要上架的物品。");
            return;
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("retainer-readiness"))
        {
            LuminLayout.CardTitle("2 · 检查自动上架环境", FontAwesomeIcon.Plug);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            DrawRetainerReadiness();
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("retainer-lines"))
        {
            LuminLayout.CardTitle("3 · 检查上架清单", FontAwesomeIcon.ListUl);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            foreach (var note in notes)
                LuminFeedback.Banner("listing-note-" + note.GetHashCode(), LuminTone.Warn, note);
            foreach (var warning in RetainerListingSelectionPolicy.CapacityWarnings(lines, _listingView))
                LuminFeedback.Banner("listing-capacity-" + warning.GetHashCode(), LuminTone.Warn, warning);
            DrawRetainerListingPreview(lines);
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("retainer-controls"))
        {
            LuminLayout.CardTitle("4 · 开始上架", FontAwesomeIcon.Store);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            DrawRetainerListingControls(lines);
        }
    }

    private IReadOnlyList<LuminStep> DeliverySteps()
    {
        var retainerMode = _deliveryMode == DeliveryMode.RetainerListing;
        var hasPreset = retainerMode && ListingFromPickerMode ? HasListingSelection : HasDeliveryPreset;
        var hasTarget = retainerMode ? _retainerListingStatus.DailyRoutinesReady : _deliveryTarget is not null;
        var isRunning = string.Equals(
            _host.ActiveOperationName,
            retainerMode ? "retainer listing" : "player delivery",
            StringComparison.OrdinalIgnoreCase);

        static LuminStepState State(bool done, bool current) => done ? LuminStepState.Done : current ? LuminStepState.Current : LuminStepState.Pending;
        return
        [
            new LuminStep(retainerMode ? "选择物品" : "选择方案", State(hasPreset, !hasPreset)),
            new LuminStep(retainerMode ? "检查环境" : "选择玩家", State(hasPreset && hasTarget, hasPreset && !hasTarget)),
            new LuminStep("检查清单", State(isRunning, hasPreset && hasTarget && !isRunning)),
            new LuminStep(isRunning ? (retainerMode ? "上架中" : "发货中") : (retainerMode ? "开始上架" : "开始发货"), State(false, isRunning)),
        ];
    }

    private void DrawDeliveryPresetSelector()
    {
        var preview = HasDeliveryPreset
            ? _host.Presets[_deliveryPresetIndex!.Value].Name
            : "请选择方案";

        ImGui.SetNextItemWidth(MathF.Min(ImGui.GetContentRegionAvail().X, LuminTheme.S(360)));
        if (!ImGui.BeginCombo("##deliveryPreset", preview))
            return;

        for (var i = 0; i < _host.Presets.Count; i++)
        {
            var preset = _host.Presets[i];
            var selected = _deliveryPresetIndex == i;
            if (ImGui.Selectable($"{preset.Name} · {preset.Orders.Count} 项##delivery-preset-{preset.Id}", selected))
            {
                _deliveryPresetIndex = i;
                _deliveryTarget = null;
                _deliveryUiMessage = string.Empty;
            }

            if (selected)
                ImGui.SetItemDefaultFocus();
        }

        if (_host.Presets.Count == 0)
            ImGui.TextColored(LuminTheme.TextMuted, "暂无本地方案，请先在方案栏目下载或创建方案。");
        ImGui.EndCombo();
    }

    private void DrawDeliveryTargetSelector()
    {
        if (MonotonicClock.UtcNow >= _nextDeliveryPlayerRefreshUtc && !_host.IsOperationRunning)
        {
            _deliveryPlayers = _host.PlayerDeliveryService.GetNearbyPlayers();
            _nextDeliveryPlayerRefreshUtc = MonotonicClock.UtcNow.AddSeconds(1);
        }

        var refreshWidth = LuminButtons.Width("刷新", FontAwesomeIcon.Sync);
        LuminInputs.Filter("deliveryPlayerSearch", "搜索姓名或世界", ref _deliveryPlayerSearch, 64, MathF.Min(LuminTheme.S(260), ImGui.GetContentRegionAvail().X - refreshWidth - LuminTheme.S(8)));
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("delivery-refresh", "刷新", FontAwesomeIcon.Sync, LuminButtonKind.Secondary, refreshWidth, ImGui.GetFrameHeight(), tooltip: "立即重新读取附近玩家（每秒自动刷新）"))
        {
            _deliveryPlayers = _host.PlayerDeliveryService.GetNearbyPlayers();
            _nextDeliveryPlayerRefreshUtc = MonotonicClock.UtcNow.AddSeconds(1);
        }

        var query = _deliveryPlayerSearch.Trim();
        var visiblePlayers = _deliveryPlayers
            .Where(player => string.IsNullOrEmpty(query)
                || player.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || player.World.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (visiblePlayers.Length == 0)
        {
            LuminWidgets.Caption(_deliveryPlayers.Count == 0
                ? "没有发现可选择的真实玩家。请让对方靠近并刷新列表。"
                : "没有匹配的玩家。");
            return;
        }

        var columns = new[]
        {
            LuminColumn.Fill("玩家", 1.4f),
            LuminColumn.Fill("世界"),
            LuminColumn.Fixed("距离", 80, true),
        };
        var rowHeight = ImGui.GetTextLineHeight() + LuminTheme.S(14);
        var height = MathF.Min(LuminTheme.S(220), ImGui.GetTextLineHeight() + LuminTheme.S(20) + rowHeight * visiblePlayers.Length);
        if (!LuminTable.Begin("##deliveryPlayers", columns, height))
            return;

        foreach (var player in visiblePlayers)
        {
            var selected = _deliveryTarget?.GameObjectId == player.GameObjectId;
            if (LuminTable.Row($"player-{player.GameObjectId}", rowHeight, selected))
            {
                _deliveryTarget = player;
                _deliveryUiMessage = $"已选择 {player.Name}（{player.World}）。开始前会再次验证目标。";
            }

            ImGui.TextColored(selected ? LuminPalette.ToneText(LuminTone.Accent) : LuminTheme.TextPrimary, player.Name);
            ImGui.TableNextColumn();
            ImGui.TextColored(LuminTheme.TextSecondary, player.World);
            ImGui.TableNextColumn();
            LuminTable.NumberCell($"{player.Distance:0} 米", LuminTheme.TextSecondary);
        }

        LuminTable.End();
    }

    private void DrawDeliveryPreview(bool withStatus)
    {
        if (!HasDeliveryPreset)
            return;

        var preset = _host.Presets[_deliveryPresetIndex!.Value];
        if (!DeliveryPlanBuilder.TryBuild(preset, out var lines, out var error))
        {
            LuminFeedback.Banner("delivery-invalid", LuminTone.Bad, error ?? "方案无法发货。");
            return;
        }

        EnsureInventorySnapshot();
        var inventory = _inventorySnapshot is { IsAvailable: true } snapshot ? snapshot : null;
        var shortLines = 0;
        foreach (var line in lines)
        {
            if (inventory is not null && BagCount(inventory, line) < line.Quantity)
                shortLines++;
        }

        if (inventory is null)
            LuminWidgets.Caption("暂时读不到背包，背包数量会在读到后显示。");
        else if (shortLines > 0)
            LuminFeedback.Banner("delivery-short", LuminTone.Warn, $"有 {shortLines} 种物品背包里不够；不够时不会开始发货，请先补齐。");
        if (inventory is null || shortLines > 0)
            LuminLayout.Gap(LuminTheme.SpaceXs);

        var columns = withStatus
            ? new[]
            {
                LuminColumn.Fill("物品", 2f),
                LuminColumn.Fixed("品质", 56),
                LuminColumn.Fixed("数量", 72, true),
                LuminColumn.Fixed("背包", 96, true),
                LuminColumn.Fill("状态"),
            }
            : new[]
            {
                LuminColumn.Fill("物品", 2f),
                LuminColumn.Fixed("品质", 56),
                LuminColumn.Fixed("数量", 72, true),
                LuminColumn.Fixed("背包", 96, true),
            };
        if (!LuminTable.Begin(withStatus ? "##deliveryLines" : "##deliveryPresetLines", columns))
            return;
        var status = _host.PlayerDeliveryService.GetStatus();
        foreach (var line in lines)
        {
            var lineStatus = status.Lines.FirstOrDefault(item => item.Line.ItemId == line.ItemId && item.Line.Hq == line.Hq);
            var item = _itemCatalog.Find(line.ItemId);
            LuminTable.PlainRow();
            ImGui.TableNextColumn();
            DrawItemIcon(item?.IconId ?? 0, LuminTheme.S(24), line.Hq);
            ImGui.SameLine(0, LuminTheme.S(8));
            ImGui.TextColored(LuminTheme.TextPrimary, line.Name);
            ImGui.TableNextColumn();
            ImGui.TextColored(line.Hq ? LuminPalette.ToneText(LuminTone.Accent) : LuminTheme.TextMuted, line.Hq ? "HQ" : "NQ");
            ImGui.TableNextColumn();
            LuminTable.NumberCell($"×{line.Quantity:N0}");
            ImGui.TableNextColumn();
            if (inventory is null)
            {
                LuminTable.NumberCell("—", LuminTheme.TextMuted);
            }
            else
            {
                var have = BagCount(inventory, line);
                var missing = line.Quantity - have;
                LuminTable.NumberCell(
                    missing > 0 ? $"{have:N0}（缺 {missing:N0}）" : $"{have:N0}",
                    missing > 0 ? LuminPalette.ToneText(LuminTone.Warn) : LuminPalette.ToneText(LuminTone.Good));
            }

            if (withStatus)
            {
                ImGui.TableNextColumn();
                ImGui.TextColored(LuminTheme.TextSecondary, lineStatus?.State ?? "待发货");
            }
        }

        LuminTable.End();
    }

    /// <summary>Bag count of the line's quality (HQ lines count HQ only, NQ lines count NQ only).</summary>
    private static int BagCount(InventorySnapshot inventory, DeliveryLine line)
    {
        var (total, hq) = inventory.GetItemCount(line.ItemId);
        return line.Hq ? hq : Math.Max(0, total - hq);
    }

    private void RefreshRetainerReadiness()
    {
        var running = string.Equals(
            _host.ActiveOperationName,
            "retainer listing",
            StringComparison.OrdinalIgnoreCase);
        if (running)
        {
            _retainerListingStatus = _host.RetainerListingService.GetStatus();
            return;
        }

        if (MonotonicClock.UtcNow < _nextRetainerReadinessRefreshUtc)
            return;
        _retainerListingStatus = _host.RetainerListingService.ProbeReadiness();
        _nextRetainerReadinessRefreshUtc = MonotonicClock.UtcNow.Add(RetainerReadinessInterval);
    }

    private void DrawRetainerReadiness()
    {
        RefreshRetainerReadiness();
        if (_retainerListingStatus.DailyRoutinesReady)
            LuminFeedback.Chip("DailyRoutines 已就绪", LuminTone.Good, FontAwesomeIcon.CheckCircle);
        else
            LuminFeedback.Chip("DailyRoutines 不可用", LuminTone.Bad, FontAwesomeIcon.TimesCircle);
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.TextColored(LuminTheme.TextSecondary, _retainerListingStatus.DailyRoutinesDetail);
        LuminWidgets.Caption("执行时会先返回角色所属服务器，再优先使用附近传唤铃；找不到时自动前往主城传唤铃。");
        LuminWidgets.Caption("需要在 DailyRoutines 中启用“自动雇员作业”和“上架时自动修改价格”。");
        if (LuminButtons.Button("retainer-recheck", "重新检查", FontAwesomeIcon.Sync, LuminButtonKind.Secondary, height: LuminTheme.SmallButtonHeight))
        {
            _nextRetainerReadinessRefreshUtc = DateTime.MinValue;
            RefreshRetainerReadiness();
        }
    }

    private void DrawRetainerListingPreview(IReadOnlyList<RetainerListingLine> lines)
    {
        var status = _host.RetainerListingService.GetStatus();
        if (status.State is not RetainerListingState.Idle)
            _retainerListingStatus = status;
        var columns = new[]
        {
            LuminColumn.Fill("物品", 2f),
            LuminColumn.Fixed("品质", 60),
            LuminColumn.Fixed("来源", 100),
            LuminColumn.Fixed("进度", 80, true),
            LuminColumn.Fixed("单价", 100, true),
            LuminColumn.Fill("状态"),
        };
        if (!LuminTable.Begin("##retainer-listing-lines", columns))
            return;
        foreach (var line in lines)
        {
            var lineStatus = status.Lines.FirstOrDefault(candidate =>
                candidate.Line.ItemId == line.ItemId && candidate.Line.Hq == line.Hq && candidate.Line.RetainerId == line.RetainerId);
            var item = _itemCatalog.Find(line.ItemId);
            LuminTable.PlainRow();
            ImGui.TableNextColumn();
            DrawItemIcon(item?.IconId ?? 0, LuminTheme.S(24), line.Hq);
            ImGui.SameLine(0, LuminTheme.S(8));
            ImGui.TextColored(LuminTheme.TextPrimary, line.Name);
            ImGui.TableNextColumn();
            ImGui.TextColored(line.Hq ? LuminPalette.ToneText(LuminTone.Accent) : LuminTheme.TextMuted, line.Hq ? "HQ" : "NQ");
            ImGui.TableNextColumn();
            ImGui.TextColored(LuminTheme.TextSecondary, ListingSourceName(line.RetainerId));
            ImGui.TableNextColumn();
            LuminTable.NumberCell($"{lineStatus?.Listed ?? 0}/{line.Quantity}");
            ImGui.TableNextColumn();
            LuminTable.NumberCell(
                lineStatus?.UnitPrice > 0 ? $"{lineStatus.UnitPrice:N0}" : "待确认",
                lineStatus?.UnitPrice > 0 ? LuminPalette.ToneText(LuminTone.Good) : LuminTheme.TextMuted);
            ImGui.TableNextColumn();
            ImGui.TextColored(LuminTheme.TextSecondary, lineStatus?.State ?? "待上架");
        }

        LuminTable.End();
    }

    private string ListingSourceName(ulong retainerId)
    {
        if (retainerId == RetainerListingSource.PlayerBags)
            return RetainerListingSelectionPolicy.PlayerSourceName;
        return _listingView.Retainers.FirstOrDefault(r => r.RetainerId == retainerId)?.Name
            ?? _listingView.RetainerInventories.FirstOrDefault(c => c.RetainerId == retainerId)?.RetainerName
            ?? "雇员";
    }

    private void DrawRetainerListingControls(IReadOnlyList<RetainerListingLine> lines)
    {
        var status = _host.RetainerListingService.GetStatus();
        _retainerListingStatus = status;
        var running = string.Equals(
            _host.ActiveOperationName,
            "retainer listing",
            StringComparison.OrdinalIgnoreCase);
        if (status.State is not RetainerListingState.Idle)
        {
            var tone = status.State is RetainerListingState.Failed or RetainerListingState.Cancelled
                ? LuminTone.Bad
                : status.State == RetainerListingState.Completed ? LuminTone.Good : LuminTone.Info;
            LuminFeedback.Chip(UiText.RetainerListingState(status.State), tone);
            ImGui.SameLine(0, LuminTheme.S(8));
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, string.IsNullOrWhiteSpace(status.RetainerName) ? status.Message : $"{status.Message} · 雇员：{status.RetainerName}");
            if (status.TotalRequested > 0)
                LuminFeedback.ProgressBar((float)status.Progress, LuminTheme.Accent, LuminTheme.S(18), $"{status.TotalListed}/{status.TotalRequested}");
            LuminLayout.Gap(LuminTheme.SpaceXs);
        }

        if (!string.IsNullOrEmpty(_deliveryUiMessage))
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, _deliveryUiMessage);

        var canStart = !_host.IsOperationRunning
            && !_emergencyStop.IsTriggered
            && status.DailyRoutinesReady
            && lines.Count > 0;
        var reason = lines.Count == 0
            ? "还没有选择要上架的物品。"
            : !status.DailyRoutinesReady
                ? status.DailyRoutinesDetail
                : _emergencyStop.IsTriggered
                    ? "紧急停止已触发，请先在顶部确认并复位。"
                    : _host.IsOperationRunning
                        ? $"当前正在执行“{UiText.OperationName(_host.ActiveOperationName)}”，上架按钮已锁定。"
                        : "当前条件尚未满足上架要求。";
        if (LuminButtons.Button("retainer-start", "开始雇员上架", FontAwesomeIcon.Store, LuminButtonKind.Primary, enabled: canStart, disabledReason: reason))
        {
            _deliveryUiMessage = !_host.TryStartRetainerListing(lines, out var error)
                ? error ?? "无法开始雇员上架。"
                : "已开始自动寻找传唤铃并上架。";
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("retainer-stop", "停止上架", FontAwesomeIcon.Stop, LuminButtonKind.Secondary, enabled: running, disabledReason: "当前没有进行中的上架。"))
        {
            _host.RetainerListingService.Cancel();
            _host.CancelActiveOperation();
            _deliveryUiMessage = "正在停止雇员上架…";
        }

        if (!canStart && !running)
            LuminWidgets.DisabledHint(reason);
    }

    private void DrawDeliveryControls()
    {
        var status = _host.PlayerDeliveryService.GetStatus();
        var deliveryRunning = string.Equals(
            _host.ActiveOperationName,
            "player delivery",
            StringComparison.OrdinalIgnoreCase);
        if (status.State is not DeliveryState.Idle)
        {
            var tone = status.State is DeliveryState.Failed or DeliveryState.Cancelled
                ? LuminTone.Bad
                : status.State == DeliveryState.Completed ? LuminTone.Good : LuminTone.Info;
            LuminFeedback.Chip(UiText.DeliveryState(status.State), tone);
            ImGui.SameLine(0, LuminTheme.S(8));
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, string.IsNullOrWhiteSpace(status.TargetName) ? status.Message : $"{status.Message} · 目标：{status.TargetName}");
            LuminLayout.Gap(LuminTheme.SpaceXs);
        }

        if (!string.IsNullOrEmpty(_deliveryUiMessage))
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, _deliveryUiMessage);

        var autoConfirm = _host.AutoTradeConfirmEnabled;
        if (LuminWidgets.Switch("自动点击确认", "交易对方锁定后自动点击“提出条件”确认交易。", ref autoConfirm))
            _host.AutoTradeConfirmEnabled = autoConfirm;

        LuminLayout.Gap(LuminTheme.SpaceXs);
        var canStart = !_host.IsOperationRunning
            && !_emergencyStop.IsTriggered
            && HasDeliveryPreset
            && _deliveryTarget is not null;
        var reason = !HasDeliveryPreset
            ? "请先选择发货方案。"
            : _deliveryTarget is null
                ? "请先选择附近玩家。"
                : _emergencyStop.IsTriggered
                    ? "紧急停止已触发，请先在顶部确认并复位。"
                    : _host.IsOperationRunning
                        ? $"当前正在执行“{UiText.OperationName(_host.ActiveOperationName)}”，发货按钮已锁定。"
                        : "当前条件尚未满足发货要求。";
        if (LuminButtons.Button("delivery-start", "开始发货", FontAwesomeIcon.Truck, LuminButtonKind.Primary, enabled: canStart, tooltip: "向选中的玩家交易方案中的物品；开始前会再确认一次。", disabledReason: reason)
            && _deliveryTarget is { } target
            && _deliveryPresetIndex is { } presetIndex)
        {
            // Handing items to another player cannot be undone: confirm target and contents.
            _pendingDeliveryTarget = target;
            _pendingDeliveryPresetIndex = presetIndex;
            ImGui.OpenPopup(DeliveryConfirmPopupId);
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("delivery-stop", "停止发货", FontAwesomeIcon.Stop, LuminButtonKind.Secondary, enabled: deliveryRunning, disabledReason: "当前没有进行中的发货。"))
        {
            _host.PlayerDeliveryService.Cancel();
            _host.CancelActiveOperation();
            _deliveryUiMessage = "正在停止发货…";
        }

        if (!canStart && !deliveryRunning)
            LuminWidgets.DisabledHint(reason);

        DrawDeliveryConfirmation();
    }

    private const string DeliveryConfirmPopupId = "确认发货##delivery-confirm";
    private NearbyPlayer? _pendingDeliveryTarget;
    private int _pendingDeliveryPresetIndex = -1;

    private void DrawDeliveryConfirmation()
    {
        if (_pendingDeliveryTarget is not { } target)
            return;

        var presetIndex = _pendingDeliveryPresetIndex;
        var preset = presetIndex >= 0 && presetIndex < _host.Presets.Count ? _host.Presets[presetIndex] : null;
        var itemCount = preset?.Orders.Count ?? 0;
        var result = LuminPopups.Confirm(
            DeliveryConfirmPopupId,
            $"向 {target.Name} 发货？",
            $"方案：{preset?.Name ?? "（已删除）"}，共 {itemCount} 种物品。\n"
            + (_host.AutoTradeConfirmEnabled
                ? "已开启“自动点击确认”：对方锁定后会自动确认交易。"
                : "交易窗口中仍需你手动确认。")
            + "\n物品交给对方后无法撤回。",
            "开始发货",
            LuminButtonKind.Primary,
            icon: FontAwesomeIcon.Truck);
        if (result == LuminConfirmResult.None)
        {
            if (!ImGui.IsPopupOpen(DeliveryConfirmPopupId))
                _pendingDeliveryTarget = null;
            return;
        }

        _pendingDeliveryTarget = null;
        if (result != LuminConfirmResult.Confirmed)
            return;
        if (preset is null || _host.IsOperationRunning || _emergencyStop.IsTriggered)
        {
            _deliveryUiMessage = "状态已变化（任务运行、紧急停止或方案被删除），本次未发货。";
            return;
        }

        _deliveryUiMessage = !_host.TryStartDelivery(preset, target, out var error)
            ? error ?? "无法开始发货。"
            : $"已开始向 {target.Name} 发货。";
    }
}
