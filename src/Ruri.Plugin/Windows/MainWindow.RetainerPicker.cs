using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Models;
using Ruri.Core.Timing;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 发货 → 雇员上架: pick items from the player's bags and the retainers' own inventories (icon grid,
// search, source filter, per-row quantity), or list a plan as before.
public sealed partial class MainWindow
{
    private const int ListingFromPicker = 0;
    private const int ListingFromPlan = 1;

    private static readonly string[] ListingSourceModeLabels = ["选择物品", "按方案"];
    private static readonly string[] ListingSourceFilterLabels = ["全部", "背包", "雇员"];
    private static readonly TimeSpan ListingInventoryRefresh = TimeSpan.FromSeconds(1);

    private int _listingSourceMode = ListingFromPicker;
    private ListingSourceFilter _listingSourceFilter = ListingSourceFilter.All;
    private string _listingSearch = string.Empty;
    private bool _listingMarketableOnly = true;
    private readonly Dictionary<string, int> _listingSelection = new(StringComparer.Ordinal);
    private ListingInventoryView _listingView = ListingInventoryView.Empty;
    private IReadOnlyList<ListingCandidate> _listingCandidates = Array.Empty<ListingCandidate>();
    private DateTime _nextListingInventoryRefresh;

    private bool ListingFromPickerMode => _listingSourceMode == ListingFromPicker;

    private bool HasListingSelection => _listingSelection.Values.Any(static quantity => quantity > 0);

    private void RefreshListingInventory(bool force = false)
    {
        var now = MonotonicClock.UtcNow;
        if (!force && now < _nextListingInventoryRefresh)
            return;
        _nextListingInventoryRefresh = now + ListingInventoryRefresh;
        _listingView = _host.RetainerListingService.ReadListingInventory();
        _listingCandidates = RetainerListingSelectionPolicy.BuildCandidates(_listingView, DescribeItem);
    }

    private (string Name, uint IconId) DescribeItem(uint itemId)
    {
        var item = _itemCatalog.Find(itemId);
        return item is null ? ($"物品 {itemId}", 0u) : (item.Name, item.IconId);
    }

    /// <summary>Lines the retainer-listing steps work with, from the picker or from the chosen plan.</summary>
    private IReadOnlyList<RetainerListingLine> CurrentListingLines(out string? error, out IReadOnlyList<string> notes)
    {
        notes = Array.Empty<string>();
        if (ListingFromPickerMode)
        {
            var lines = RetainerListingSelectionPolicy.BuildLines(_listingCandidates, _listingSelection, out notes);
            error = lines.Count == 0 ? "还没有选择要上架的物品。" : null;
            return lines;
        }

        if (!HasDeliveryPreset)
        {
            error = "请先选择上架方案。";
            return Array.Empty<RetainerListingLine>();
        }

        return RetainerListingPlanBuilder.TryBuild(_host.Presets[_deliveryPresetIndex!.Value], out var planLines, out error)
            ? planLines
            : Array.Empty<RetainerListingLine>();
    }

    private void DrawRetainerListingSource()
    {
        var picked = LuminWidgets.ChoicePills(
            "##listing-source-mode",
            ListingSourceModeLabels,
            _listingSourceMode,
            tooltips: ["从背包和雇员背包里挑选物品与数量。", "按本地方案里的物品和数量上架（物品需在背包里）。"],
            width: MathF.Min(ImGui.GetContentRegionAvail().X, LuminTheme.S(260)));
        if (picked is { } mode)
            _listingSourceMode = mode;
        LuminLayout.Gap(LuminTheme.SpaceXs);

        if (!ListingFromPickerMode)
        {
            DrawDeliveryPresetSelector();
            return;
        }

        RefreshListingInventory();
        DrawListingPickerToolbar();
        LuminLayout.Gap(LuminTheme.SpaceXs);
        DrawListingGrid();
        LuminLayout.Gap(LuminTheme.SpaceXs);
        DrawListingRetainerCaches();
        if (HasListingSelection)
        {
            LuminLayout.Gap(LuminTheme.SpaceS);
            DrawListingSelection();
        }
    }

    private void DrawListingPickerToolbar()
    {
        var available = ImGui.GetContentRegionAvail().X;
        var filterWidth = LuminTheme.S(180);
        LuminInputs.Filter("listingSearch", "搜索物品、雇员或 ItemId", ref _listingSearch, 64, MathF.Max(LuminTheme.S(160), MathF.Min(LuminTheme.S(260), available - filterWidth - LuminTheme.S(160))));
        ImGui.SameLine(0, LuminTheme.S(8));
        var source = LuminWidgets.ChoicePills("##listing-filter", ListingSourceFilterLabels, (int)_listingSourceFilter, width: filterWidth);
        if (source is { } filter)
            _listingSourceFilter = (ListingSourceFilter)filter;
        ImGui.SameLine(0, LuminTheme.S(10));
        ImGui.AlignTextToFramePadding();
        ImGui.Checkbox("只显示可出售##listingMarketable", ref _listingMarketableOnly);
    }

    private void DrawListingGrid()
    {
        if (!_listingView.PlayerAvailable && _listingView.RetainerInventories.Count == 0)
        {
            LuminWidgets.Caption(_listingView.PlayerUnavailableReason ?? "暂时读不到背包。");
            return;
        }

        var visible = RetainerListingSelectionPolicy.Filter(_listingCandidates, _listingSearch, _listingSourceFilter, _listingMarketableOnly);
        if (visible.Count == 0)
        {
            LuminWidgets.Caption(_listingCandidates.Count == 0 ? "背包和已记录的雇员背包里没有物品。" : "没有符合条件的物品。");
            return;
        }

        var gap = LuminTheme.S(6);
        var tileWidth = LuminTheme.S(168);
        var tileHeight = LuminTheme.S(54);
        var width = ImGui.GetContentRegionAvail().X;
        var columns = Math.Max(1, (int)((width - LuminTheme.S(12) + gap) / (tileWidth + gap)));
        tileWidth = (width - LuminTheme.S(12) - gap * (columns - 1)) / columns;
        var rows = (visible.Count + columns - 1) / columns;
        var height = MathF.Min(LuminTheme.S(300), rows * (tileHeight + gap) + LuminTheme.S(4));

        if (ImGui.BeginChild("##listingGrid", new Vector2(-1, height), false))
        {
            var draw = ImGui.GetWindowDrawList();
            for (var i = 0; i < visible.Count; i++)
            {
                if (i % columns != 0)
                    ImGui.SameLine(0, gap);
                DrawListingTile(visible[i], new Vector2(tileWidth, tileHeight), draw);
            }
        }

        ImGui.EndChild();
        LuminWidgets.Caption($"共 {visible.Count} 项；点击选择或取消，已选 {_listingSelection.Count(static p => p.Value > 0)} 项。");
    }

    private void DrawListingTile(ListingCandidate candidate, Vector2 size, ImDrawListPtr draw)
    {
        using var id = LuminScope.Id(candidate.Key);
        var pos = ImGui.GetCursorScreenPos();
        var selected = _listingSelection.TryGetValue(candidate.Key, out var quantity) && quantity > 0;
        var clicked = ImGui.InvisibleButton("##tile", size);
        var hovered = ImGui.IsItemHovered();
        if (clicked && candidate.Marketable)
        {
            if (selected)
                _listingSelection.Remove(candidate.Key);
            else
                _listingSelection[candidate.Key] = candidate.Available;
            selected = !selected;
        }

        if (hovered)
        {
            ImGui.SetTooltip(candidate.Marketable
                ? $"{candidate.Name}（{(candidate.Hq ? "HQ" : "NQ")}）\n{candidate.SourceName}：{candidate.Available:N0} 个\n{(selected ? "点击取消选择" : "点击选择，默认全部数量")}"
                : $"{candidate.Name}\n不能在市场出售");
        }

        var max = pos + size;
        var rounding = LuminTheme.S(LuminTheme.RadiusMd);
        var fill = selected
            ? LuminPalette.Soft(LuminTone.Accent, 0.22f, LuminTheme.Card)
            : hovered ? LuminTheme.WidgetHover : LuminTheme.Widget;
        LuminDraw.RectFilled(draw, pos, max, LuminTheme.Col(fill), rounding);
        if (selected)
            LuminDraw.Rect(draw, pos, max, LuminTheme.Col(LuminTheme.Accent), rounding, LuminTheme.S(1.5f));

        var opacity = candidate.Marketable ? 1f : 0.4f;
        var iconSize = LuminTheme.S(36);
        var pad = LuminTheme.S(8);
        var iconMin = new Vector2(pos.X + pad, pos.Y + (size.Y - iconSize) * 0.5f);
        DrawItemIconAt(candidate.IconId, iconSize, iconMin, draw, opacity, candidate.Hq);

        var textLeft = iconMin.X + iconSize + LuminTheme.S(8);
        var line = ImGui.GetTextLineHeight();
        var top = pos.Y + (size.Y - line * 2f - LuminTheme.S(2)) * 0.5f;
        var nameColor = candidate.Marketable ? LuminTheme.TextPrimary : LuminTheme.TextDisabled;
        LuminDraw.TextClipped(
            draw,
            new Vector2(textLeft, top),
            new Vector2(max.X - pad, top + line),
            LuminTheme.Col(nameColor),
            candidate.Hq ? $"{candidate.Name} HQ" : candidate.Name,
            new Vector2(0f, 0.5f));
        LuminDraw.TextClipped(
            draw,
            new Vector2(textLeft, top + line + LuminTheme.S(2)),
            new Vector2(max.X - pad, top + line * 2f + LuminTheme.S(2)),
            LuminTheme.Col(candidate.Marketable ? LuminTheme.TextMuted : LuminTheme.TextDisabled),
            $"{candidate.SourceName} · ×{candidate.Available:N0}",
            new Vector2(0f, 0.5f));
    }

    private void DrawListingRetainerCaches()
    {
        if (!_listingView.RetainersKnown && _listingView.RetainerInventories.Count == 0)
        {
            LuminWidgets.Caption("雇员背包：打开一次传唤铃并进入雇员后会自动记录，之后这里就能选择雇员持有的物品。");
            return;
        }

        var parts = new List<string>();
        if (_listingView.RetainersKnown)
        {
            foreach (var retainer in _listingView.Retainers)
            {
                var cache = _listingView.RetainerInventories.FirstOrDefault(c => c.RetainerId == retainer.RetainerId);
                parts.Add(cache is null
                    ? $"{retainer.Name}：未记录"
                    : $"{retainer.Name}：{FormatAge(cache.CapturedAtUtc)}");
            }
        }
        else
        {
            foreach (var cache in _listingView.RetainerInventories)
                parts.Add($"{cache.RetainerName}：{FormatAge(cache.CapturedAtUtc)}");
        }

        LuminWidgets.Caption("雇员背包记录（进入雇员时自动更新）：" + string.Join("，", parts));
    }

    private static string FormatAge(DateTimeOffset capturedAt)
    {
        var age = DateTimeOffset.UtcNow - capturedAt;
        return age < TimeSpan.FromMinutes(1) ? "刚刚"
            : age < TimeSpan.FromHours(1) ? $"{(int)age.TotalMinutes} 分钟前"
            : age < TimeSpan.FromDays(1) ? $"{(int)age.TotalHours} 小时前"
            : $"{(int)age.TotalDays} 天前";
    }

    private void DrawListingSelection()
    {
        LuminLayout.CardTitle("已选物品", FontAwesomeIcon.CheckSquare);
        var clearWidth = LuminButtons.Width("全部清除", FontAwesomeIcon.Times);
        LuminLayout.SameLineRight(clearWidth);
        if (LuminButtons.Button("listing-clear", "全部清除", FontAwesomeIcon.Times, LuminButtonKind.Ghost, clearWidth, LuminTheme.SmallButtonHeight))
        {
            _listingSelection.Clear();
            return;
        }

        var byKey = _listingCandidates.ToDictionary(static c => c.Key, StringComparer.Ordinal);
        var columns = new[]
        {
            LuminColumn.Fill("物品", 2f),
            LuminColumn.Fixed("来源", 110),
            LuminColumn.Fixed("持有", 70, true),
            LuminColumn.Fixed("上架数量", 130, true),
            LuminColumn.Fixed("", 40),
        };
        if (!LuminTable.Begin("##listingSelection", columns))
            return;

        string? remove = null;
        foreach (var (key, quantity) in _listingSelection.ToArray())
        {
            if (!byKey.TryGetValue(key, out var candidate))
            {
                remove = key;
                continue;
            }

            using var id = LuminScope.Id(key);
            LuminTable.PlainRow();
            ImGui.TableNextColumn();
            DrawItemIcon(candidate.IconId, LuminTheme.S(24), candidate.Hq);
            ImGui.SameLine(0, LuminTheme.S(8));
            ImGui.TextColored(LuminTheme.TextPrimary, candidate.Hq ? $"{candidate.Name} HQ" : candidate.Name);
            ImGui.TableNextColumn();
            ImGui.TextColored(LuminTheme.TextSecondary, candidate.SourceName);
            ImGui.TableNextColumn();
            LuminTable.NumberCell($"{candidate.Available:N0}", LuminTheme.TextSecondary);
            ImGui.TableNextColumn();
            var value = Math.Min(quantity, candidate.Available);
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputInt("##qty", ref value, 1, 10))
                _listingSelection[key] = Math.Clamp(value, 1, Math.Max(1, candidate.Available));
            ImGui.TableNextColumn();
            if (LuminButtons.Button("remove", string.Empty, FontAwesomeIcon.Times, LuminButtonKind.Ghost, LuminTheme.S(28), LuminTheme.SmallButtonHeight, tooltip: "移出已选"))
                remove = key;
        }

        LuminTable.End();
        if (remove is not null)
            _listingSelection.Remove(remove);
    }
}
