using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Models;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 记录: production / purchase / gather history, merged per order.
public sealed partial class MainWindow
{
    private const string ClearHistoryPopupId = "确认清空生产记录##clear-history";
    private static readonly string[] HistoryFilterLabels = ["全部", "购买", "生产", "上架", "交易", "采集"];

    private ProductionHistoryEventType? _historyFilter;
    private IReadOnlyList<ProductionHistoryEntry> _historyEntries = Array.Empty<ProductionHistoryEntry>();
    private long _historyKnownCost;
    private double _historyNextRefresh;
    private string _historySearch = string.Empty;
    private int _historyTotalCount;

    private void DrawProductionHistory()
    {
        if (_historyStore is null)
        {
            LuminFeedback.Banner("history-unavailable", LuminTone.Bad, "生产记录服务不可用。");
            return;
        }

        var current = _historyFilter.HasValue ? (int)_historyFilter.Value + 1 : 0;
        var selected = LuminWidgets.ChoicePills("##historyFilter", HistoryFilterLabels, current, width: MathF.Min(ImGui.GetContentRegionAvail().X, LuminTheme.S(480)));
        if (selected.HasValue)
        {
            _historyFilter = selected.Value == 0 ? null : (ProductionHistoryEventType)(selected.Value - 1);
            _historyNextRefresh = 0;
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        var clearWidth = LuminButtons.Width("清空记录", FontAwesomeIcon.TrashAlt);
        if (LuminInputs.Filter("historySearch", "按物品、交易对象或服务器筛选", ref _historySearch, 64, MathF.Min(LuminTheme.S(320), ImGui.GetContentRegionAvail().X - clearWidth - LuminTheme.S(8))))
            _historyNextRefresh = 0;

        // The durable store can contain thousands of events. Avoid regrouping, sorting and
        // filtering on every game frame; filter/search changes still refresh immediately.
        if (ImGui.GetTime() >= _historyNextRefresh)
        {
            var query = new ProductionHistoryQuery(_historyFilter);
            var categoryEntries = ProductionHistoryDisplay.Aggregate(_historyStore.Query(query));
            _historyEntries = HistoryFilterPolicy.Filter(categoryEntries, _historySearch);
            _historyKnownCost = _historyStore.TotalKnownGilCost(query);
            // Unfiltered count (same merged rows as the table): "清空记录" deletes everything,
            // whatever the current filter shows.
            _historyTotalCount = _historyFilter.HasValue
                ? ProductionHistoryDisplay.Aggregate(_historyStore.Query(new ProductionHistoryQuery(null))).Count
                : categoryEntries.Count;
            _historyNextRefresh = ImGui.GetTime() + 0.5;
        }

        var entries = _historyEntries;
        LuminLayout.SameLineRight(clearWidth);
        if (LuminButtons.Button(
                "history-clear",
                "清空记录",
                FontAwesomeIcon.TrashAlt,
                LuminButtonKind.Danger,
                clearWidth,
                ImGui.GetFrameHeight(),
                enabled: _historyTotalCount > 0,
                tooltip: "永久删除全部生产记录（不受当前筛选影响），删除前会再次确认。",
                disabledReason: "还没有可清空的记录。"))
        {
            ImGui.OpenPopup(ClearHistoryPopupId);
        }

        var filtered = _historyFilter.HasValue || !string.IsNullOrWhiteSpace(_historySearch);
        if (LuminPopups.Confirm(
                ClearHistoryPopupId,
                "清空全部生产记录？",
                filtered
                    ? $"将永久删除全部 {_historyTotalCount:N0} 条记录（包括当前筛选之外的记录），且无法恢复。"
                    : $"将永久删除全部 {_historyTotalCount:N0} 条记录，且无法恢复。",
                "清空") == LuminConfirmResult.Confirmed)
        {
            _historyStore.Clear();
            entries = _historyEntries = Array.Empty<ProductionHistoryEntry>();
            _historyKnownCost = 0;
            _historyTotalCount = 0;
            _historyNextRefresh = 0;
            LuminShell.ToastShow("已清空生产记录", LuminShell.ToastKind.Success);
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminFeedback.StatTiles("history-stats",
        [
            new LuminStat("记录", $"{entries.Count:N0} 条"),
            new LuminStat("已知金币消耗", UiFormat.Gil(_historyKnownCost), _historyKnownCost > 0 ? LuminTone.Warn : LuminTone.Neutral, "只统计有确切成交价的购买。"),
        ], 160f);
        LuminLayout.Gap(LuminTheme.SpaceS);

        if (entries.Count == 0)
        {
            if (LuminFeedback.EmptyState(
                    filtered ? "没有符合条件的记录" : "尚无完成记录",
                    filtered
                        ? "换一个类型或关键词，或清除筛选查看全部记录。"
                        : "购买、制作、采集或雇员上架确认成功后，会显示在这里。",
                    FontAwesomeIcon.History,
                    filtered ? "清除筛选" : null,
                    "history-empty",
                    FontAwesomeIcon.Times))
            {
                _historyFilter = null;
                _historySearch = string.Empty;
                _historyNextRefresh = 0;
            }

            return;
        }

        var compact = LuminTheme.ToDesign(ImGui.GetContentRegionAvail().X) < 760;
        var rowHeight = LuminTheme.S(28) + LuminTheme.S(12);
        var columns = compact
            ? new[]
            {
                LuminColumn.Fixed("类型", 64),
                LuminColumn.Fill("物品", 2f),
                LuminColumn.Fixed("数量", 70, true),
                LuminColumn.Fixed("耗时", 78, true),
                LuminColumn.Fixed("时间", 92, true),
            }
            : new[]
            {
                LuminColumn.Fixed("类型", 64),
                LuminColumn.Fill("物品", 2f),
                LuminColumn.Fixed("数量", 70, true),
                LuminColumn.Fixed("品质", 64),
                LuminColumn.Fixed("实际耗时", 90, true),
                LuminColumn.Fixed("金币", 100, true),
                LuminColumn.Fill("来源 / 对象", 1.2f),
                LuminColumn.Fixed("时间", 128, true),
            };

        if (!LuminTable.Begin(compact ? "##productionHistoryCompact" : "##productionHistory", columns, MathF.Max(LuminTheme.S(160), ImGui.GetContentRegionAvail().Y)))
            return;

        // Only the visible rows are submitted, so thousands of records cost nothing per frame.
        LuminTable.ClippedRows(entries.Count, rowHeight, index => DrawHistoryRow(entries[index], rowHeight, compact));
        LuminTable.End();
    }

    private void DrawHistoryRow(ProductionHistoryEntry entry, float rowHeight, bool compact)
    {
        LuminTable.PlainRow(rowHeight);
        var tone = entry.EventType switch
        {
            ProductionHistoryEventType.Purchase => LuminTone.Warn,
            ProductionHistoryEventType.Craft => LuminTone.Info,
            ProductionHistoryEventType.Gather => LuminTone.Good,
            ProductionHistoryEventType.Sale => LuminTone.Accent,
            _ => LuminTone.Neutral,
        };
        var centerOffset = (LuminTheme.S(28) - ImGui.GetTextLineHeight()) * 0.5f;

        ImGui.TableNextColumn();
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + centerOffset - LuminTheme.S(2));
        LuminFeedback.Chip(UiText.HistoryEvent(entry.EventType), tone);

        ImGui.TableNextColumn();
        var item = _itemCatalog.Find(entry.ItemId);
        DrawItemIcon(item?.IconId ?? 0, LuminTheme.S(28f), entry.Quality == ProductionHistoryQuality.Hq);
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + centerOffset);
        var quality = compact && entry.Quality != ProductionHistoryQuality.Nq ? $"  {UiText.HistoryQuality(entry.Quality)}" : string.Empty;
        LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, entry.ItemName + quality);
        if (compact && ImGui.IsItemHovered() && (entry.TradePartner ?? entry.WorldName) is { } where)
            ImGui.SetTooltip($"{entry.ItemName}\n{where}");

        ImGui.TableNextColumn();
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + centerOffset);
        LuminTable.NumberCell($"×{entry.Quantity:N0}");

        if (!compact)
        {
            ImGui.TableNextColumn();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + centerOffset);
            ImGui.TextColored(entry.Quality == ProductionHistoryQuality.Nq ? LuminTheme.TextMuted : LuminPalette.ToneText(LuminTone.Accent), UiText.HistoryQuality(entry.Quality));
        }

        ImGui.TableNextColumn();
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + centerOffset);
        LuminTable.NumberCell(
            entry.DurationSeconds is > 0 and var seconds ? UiFormat.Duration(TimeSpan.FromSeconds(seconds)) : "—",
            entry.DurationSeconds is > 0 ? LuminTheme.TextPrimary : LuminTheme.TextMuted);
        if (entry.DurationSeconds is > 0 && entry.Quantity > 0 && ImGui.IsItemHovered())
            ImGui.SetTooltip($"实际耗时，平均每个 {UiFormat.Duration(TimeSpan.FromSeconds(entry.DurationSeconds.Value / entry.Quantity))}");

        if (!compact)
        {
            ImGui.TableNextColumn();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + centerOffset);
            LuminTable.NumberCell(entry.GilCost is { } gil ? gil.ToString("N0") : "—", entry.GilCost is null ? LuminTheme.TextMuted : LuminTheme.TextPrimary);
        }

        if (!compact)
        {
            ImGui.TableNextColumn();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + centerOffset);
            LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, entry.TradePartner ?? entry.WorldName ?? "—");
        }

        ImGui.TableNextColumn();
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + centerOffset);
        var local = entry.OccurredAtUtc.ToLocalTime();
        LuminTable.NumberCell(compact ? local.ToString("MM-dd HH:mm") : local.ToString("MM-dd HH:mm:ss"), LuminTheme.TextSecondary);
    }
}
