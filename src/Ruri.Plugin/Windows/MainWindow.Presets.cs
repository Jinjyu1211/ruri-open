using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Core.Preview;
using Ruri.Models;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using Ruri.Core.Timing;

namespace Ruri.Windows;

// 方案: the local preset library and the preset editor.
public sealed partial class MainWindow
{
    private const int PresetCardPreviewLimit = 6;
    private const int PresetGridMaximumColumns = 6;
    private const float PresetMinimumCardWidth = 252f;
    private const string PresetLoadPopupId = "载入方案##preset-load";
    private const string PresetGridHint = "单击卡片选中方案，双击查看全部物品。";

    private static readonly string[] PresetViewLabels = ["本地方案", "方案编辑器"];
    private static readonly string[] PresetSourceLabels = ["制作", "交易板"];
    private static readonly string[] PresetQualityLabels = ["NQ", "HQ", "收藏品"];
    private static readonly string[] PresetEditModeLabels = ["浏览", "编辑"];

    private enum PresetLibraryView
    {
        Local,
        Editor,
    }

    private PresetLibraryView _presetLibraryView;
    private bool _creatingPreset;
    private bool _presetBrowseOnly = true; // editor opens in browse mode; flip to edit
    private bool _inPageBrowse;
    private int _presetAddSource;
    private int _presetGridColumnCount = 3;
    private int _presetAddPrice;
    private string _presetSearch = string.Empty;
    private string _newPresetName = string.Empty;
    private string _newPresetTag = string.Empty;
    private string _newPresetDescription = string.Empty;
    private int? _selectedPresetIndex;
    private string _presetStatus = string.Empty;
    private string? _presetErrorStatus; // status text that came from a failure
    private string? _presetPlanLinkStatus; // status text that offers "查看计划 →"
    private string _presetItemSearch = string.Empty;
    private IReadOnlyList<ItemCatalogEntry> _presetItemResults = Array.Empty<ItemCatalogEntry>();
    private int _presetItemQty = 1;
    private DebouncedSearch<ItemCatalogEntry>? _presetItemSearchQuery;
    private ItemCatalogEntry? _presetPickedItem;
    private bool _presetPickFirstWhenReady;
    private CraftRecipe? _presetPickedRecipe;
    private PresetItemQuality _presetAddQuality;

    // Loading a preset into a non-empty batch asks first (it used to replace silently).
    private int _pendingPresetLoadIndex = -1;
    private bool _pendingPresetLoadThenStart;
    private bool _openPresetLoadPopup;

    private void DrawPresetLibrary()
    {
        var enabled = new[] { true, _selectedPresetIndex.HasValue || _creatingPreset };
        var next = LuminWidgets.ChoicePills(
            "##presetViews",
            PresetViewLabels,
            (int)_presetLibraryView,
            enabled,
            [null, enabled[1] ? null : "先在本地方案中打开一个方案，或新建方案。"],
            MathF.Min(ImGui.GetContentRegionAvail().X, LuminTheme.S(300)));
        if (next.HasValue)
        {
            _presetLibraryView = (PresetLibraryView)next.Value;
            ResetPresetBrowseState();
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        switch (_presetLibraryView)
        {
            case PresetLibraryView.Local:
                DrawLocalPresetGrid();
                break;
            case PresetLibraryView.Editor:
                DrawPresetEditor();
                break;
        }

        DrawPresetLoadPopup();
    }

    private void DrawPresetStatusLine(string? idleHint = null)
    {
        if (string.IsNullOrEmpty(_presetStatus))
        {
            if (idleHint is not null)
                LuminWidgets.Caption(idleHint);
            return;
        }

        var isError = _presetErrorStatus is not null && string.Equals(_presetStatus, _presetErrorStatus, StringComparison.Ordinal);
        LuminIcons.Inline(
            isError ? FontAwesomeIcon.ExclamationTriangle : FontAwesomeIcon.InfoCircle,
            isError ? LuminTheme.StatusBad : LuminTheme.TextMuted);
        ImGui.SameLine(0, LuminTheme.S(6));
        var planLink = _presetPlanLinkStatus is not null && string.Equals(_presetStatus, _presetPlanLinkStatus, StringComparison.Ordinal);
        var linkWidth = planLink ? LuminButtons.Width("查看计划", FontAwesomeIcon.ArrowRight) : 0f;
        LuminWidgets.TextEllipsis(
            isError ? LuminPalette.ToneText(LuminTone.Bad) : LuminTheme.TextSecondary,
            _presetStatus,
            planLink ? MathF.Max(LuminTheme.S(60), ImGui.GetContentRegionAvail().X - linkWidth) : null);
        if (planLink)
        {
            // Loading a preset is usually followed by checking the plan: one click away.
            ImGui.SameLine(0, LuminTheme.S(10));
            if (LuminButtons.Link("preset-goto-plan", "查看计划", FontAwesomeIcon.ArrowRight))
                ShowWorkspaceTab(WorkspacePlan);
        }
    }

    private void DrawLocalPresetGrid()
    {
        var newWidth = LuminButtons.Width("新建方案", FontAwesomeIcon.Plus);
        var searchWidth = ImGui.GetContentRegionAvail().X - newWidth - LuminTheme.S(8);
        LuminInputs.Filter("presetCardSearch", "搜索方案名称、标签或物品", ref _presetSearch, 64, searchWidth);
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("preset-new", "新建方案", FontAwesomeIcon.Plus, LuminButtonKind.Secondary, newWidth, ImGui.GetFrameHeight(), tooltip: "创建一个方案并在方案编辑器里添加物品。"))
        {
            StartNewPresetDraft();
            _presetLibraryView = PresetLibraryView.Editor;
        }

        DrawPresetStatusLine(PresetGridHint);
        LuminLayout.Gap(LuminTheme.SpaceXs);

        if (_inPageBrowse
            && _selectedPresetIndex is { } browseIndex
            && browseIndex >= 0
            && browseIndex < _host.Presets.Count)
        {
            DrawInPageBrowse(_host.Presets[browseIndex], browseIndex);
            return;
        }

        if (_host.Presets.Count == 0)
        {
            if (LuminFeedback.EmptyState(
                    "还没有本地方案",
                    "把常用的一批订单保存为方案，之后可以一键放入计划。",
                    FontAwesomeIcon.BookOpen,
                    "新建方案",
                    "presets-empty",
                    FontAwesomeIcon.Plus))
            {
                StartNewPresetDraft();
                _presetLibraryView = PresetLibraryView.Editor;
            }

            return;
        }

        var query = _presetSearch.Trim();
        var gap = LuminTheme.S(10);
        var cardWidth = PresetGridCardWidth(gap, ImGui.GetContentRegionAvail().X);
        var cardHeight = PresetCardHeight();
        var visible = 0;
        for (var i = 0; i < _host.Presets.Count; i++)
        {
            var preset = _host.Presets[i];
            if (!MatchesPresetQuery(preset, query))
                continue;
            BeginPresetGridItem(visible, gap);
            DrawPresetCard(preset, i, cardWidth, cardHeight);
            visible++;
        }

        if (visible == 0
            && LuminFeedback.EmptyState("没有匹配的方案", "换一个关键词，或清空搜索。", FontAwesomeIcon.Search, "清空搜索", "presets-no-match", FontAwesomeIcon.Times))
        {
            _presetSearch = string.Empty;
        }
    }

    private float PresetCardHeight()
    {
        var line = ImGui.GetTextLineHeightWithSpacing();
        var row = LuminTheme.S(24) + LuminTheme.S(6);
        return LuminTheme.S(12) * 2f
            + line * 3f
            + LuminTheme.S(6)
            + row * PresetCardPreviewLimit
            + line
            + LuminTheme.SmallButtonHeight;
    }

    private void DrawPresetCard(PresetDocument preset, int index, float cardWidth, float cardHeight)
    {
        var selected = _selectedPresetIndex == index;
        using var style = LuminScope.Style()
            .Color(ImGuiCol.ChildBg, selected ? LuminPalette.Soft(LuminTone.Accent, 0.10f) : LuminTheme.Card)
            .Color(ImGuiCol.Border, selected ? LuminTheme.Accent : LuminTheme.Border)
            .Var(ImGuiStyleVar.ChildRounding, LuminTheme.S(LuminTheme.RadiusLg))
            .Var(ImGuiStyleVar.WindowPadding, new Vector2(LuminTheme.S(12)));
        if (ImGui.BeginChild($"##preset-card-{preset.Id}", new Vector2(cardWidth, cardHeight), true,
                ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
        {
            var cardClicked = ImGui.IsWindowHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
            var cardDoubleClicked = ImGui.IsWindowHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
            var actionClicked = false;

            LuminWidgets.TextEllipsis(selected ? LuminPalette.ToneText(LuminTone.Accent) : LuminTheme.TextPrimary, preset.Name, ImGui.GetContentRegionAvail().X);

            ImGui.TextColored(LuminTheme.TextMuted, string.IsNullOrEmpty(preset.Tag) ? $"{preset.Orders.Count} 项" : $"{preset.Orders.Count} 项 · #{preset.Tag}");
            LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, string.IsNullOrEmpty(preset.Description) ? "（无描述）" : preset.Description);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            DrawPresetOrderPreview(preset.Id, preset.Orders, preset.Orders.Count);

            // Actions pinned to the bottom of the card.
            ImGui.SetCursorPosY(cardHeight - LuminTheme.S(12) - LuminTheme.SmallButtonHeight);
            var h = LuminTheme.SmallButtonHeight;
            if (LuminButtons.Button("edit", "编辑", FontAwesomeIcon.Pen, LuminButtonKind.Secondary, height: h, tooltip: "在方案编辑器中增删改物品"))
            {
                actionClicked = true;
                _selectedPresetIndex = index;
                _creatingPreset = false;
                _presetBrowseOnly = false; // straight to edit mode
                _presetLibraryView = PresetLibraryView.Editor;
            }

            ImGui.SameLine(0, LuminTheme.S(6));
            if (LuminButtons.Button("toOrders", "放入订单", FontAwesomeIcon.ClipboardList, LuminButtonKind.Secondary, height: h, tooltip: "把方案中的物品放入工作台的批量订单"))
            {
                actionClicked = true;
                RequestPresetLoad(index, startAfter: false);
            }

            ImGui.SameLine(0, LuminTheme.S(6));
            var deletePopupId = $"确认删除方案##{preset.Id}";
            if (LuminButtons.IconButton("delete", FontAwesomeIcon.TrashAlt, "删除方案", LuminButtonKind.Ghost, size: h))
            {
                actionClicked = true;
                ImGui.OpenPopup(deletePopupId);
            }

            if (LuminPopups.Confirm(
                    deletePopupId,
                    $"删除方案「{preset.Name}」？",
                    $"包含 {preset.Orders.Count} 个物品，删除后不可恢复。",
                    "删除") == LuminConfirmResult.Confirmed)
            {
                _host.Presets = _host.Presets
                    .Where((_, i) => i != index)
                    .ToList();
                _selectedPresetIndex = null;
                _presetStatus = $"已删除方案「{preset.Name}」";
            }

            if (cardClicked && !actionClicked && !ImGui.IsAnyItemHovered())
            {
                if (PresetCardInteraction.Resolve(cardDoubleClicked) == PresetCardAction.OpenDetails)
                    OpenLocalPresetBrowse(index);
                else
                    SelectLocalPreset(index);
            }

        }

        ImGui.EndChild();
    }

    private float PresetGridCardWidth(float gap, float availableWidth)
    {
        availableWidth = MathF.Max(1f, availableWidth);
        var minimumCardWidth = LuminTheme.S(PresetMinimumCardWidth);
        // Keep cards uniform within a page, but add columns when there is room.
        var columns = (int)MathF.Floor((availableWidth + gap) / MathF.Max(1f, minimumCardWidth + gap));
        columns = Math.Clamp(columns, 1, PresetGridMaximumColumns);
        _presetGridColumnCount = columns;
        return MathF.Max(1f, (availableWidth - gap * (columns - 1)) / columns);
    }

    private void BeginPresetGridItem(int visibleIndex, float gap)
    {
        if (visibleIndex % _presetGridColumnCount != 0)
            ImGui.SameLine(0, gap);
        else if (visibleIndex > 0)
            ImGui.Dummy(new Vector2(0, gap - ImGui.GetStyle().ItemSpacing.Y));
    }

    private void OpenLocalPresetBrowse(int index)
    {
        if (index < 0 || index >= _host.Presets.Count)
            return;

        _selectedPresetIndex = index;
        _inPageBrowse = true;
        _presetBrowseOnly = true;
    }

    private void SelectLocalPreset(int index)
    {
        if (index < 0 || index >= _host.Presets.Count)
            return;

        _selectedPresetIndex = index;
        ResetPresetBrowseState();
        _presetBrowseOnly = true;
    }

    private void ResetPresetBrowseState() => _inPageBrowse = false;

    private void DrawInPageBrowse(PresetDocument preset, int localIndex)
    {
        if (LuminButtons.Button("browse-back", "返回方案列表", FontAwesomeIcon.ArrowLeft, LuminButtonKind.Ghost))
        {
            ResetPresetBrowseState();
            return;
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        using var card = LuminLayout.Card("preset-browse");
        LuminLayout.CardTitle(preset.Name, FontAwesomeIcon.BookOpen, $"{preset.Orders.Count} 项");
        LuminWidgets.TextWrapped(LuminTheme.TextSecondary, string.IsNullOrWhiteSpace(preset.Description) ? "（无描述）" : preset.Description);
        LuminLayout.Gap(LuminTheme.SpaceXs);

        DrawPresetOrderDetails(preset.Id, preset.Orders, preset.Orders.Count);
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (LuminButtons.Button("browse-to-orders", "放入订单", FontAwesomeIcon.ClipboardList, LuminButtonKind.Primary, tooltip: "把方案中的物品放入工作台的批量订单"))
            RequestPresetLoad(localIndex, startAfter: false);
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("browse-edit", "编辑方案", FontAwesomeIcon.Pen, LuminButtonKind.Secondary))
        {
            _presetBrowseOnly = false;
            _presetLibraryView = PresetLibraryView.Editor;
        }
    }

    private void DrawPresetOrderPreview(string presetId, IReadOnlyList<OrderImport> orders, int totalCount)
    {
        var previewCount = Math.Min(PresetCardPreviewLimit, orders.Count);
        for (var i = 0; i < previewCount; i++)
            DrawPresetOrderLine($"preset-card-order-{presetId}-{i}", orders[i], LuminTheme.S(24f));

        if (totalCount > previewCount)
            ImGui.TextColored(LuminTheme.TextMuted, $"还有 {totalCount - previewCount} 项…");
        else if (totalCount == 0)
            ImGui.TextColored(LuminTheme.TextMuted, "（空方案）");
    }

    private void DrawPresetOrderDetails(string presetId, IReadOnlyList<OrderImport> orders, int totalCount)
    {
        for (var i = 0; i < orders.Count; i++)
            DrawPresetOrderLine($"preset-detail-order-{presetId}-{i}", orders[i], LuminTheme.S(28f));

        if (orders.Count < totalCount)
            ImGui.TextColored(LuminTheme.TextMuted, $"当前已加载 {orders.Count}/{totalCount} 项…");
        else if (orders.Count == 0)
            ImGui.TextColored(LuminTheme.TextMuted, "（空方案）");
    }

    private void DrawPresetOrderLine(string id, OrderImport order, float iconSize)
    {
        var item = _itemCatalog.Find(order.ItemId);
        using var scope = LuminScope.Id(id);
        DrawItemIcon(item?.IconId ?? 0, iconSize, order.Hq);
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (iconSize - ImGui.GetTextLineHeight()) * 0.5f);
        var name = string.IsNullOrWhiteSpace(order.Name) ? item?.Name ?? $"物品 #{order.ItemId}" : order.Name;
        var quality = UiText.Quality(order.Hq, order.Collectable);
        var suffix = $"×{order.Quantity:N0}  {quality}";
        var suffixWidth = ImGui.CalcTextSize(suffix).X + LuminTheme.S(8);
        LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, name, MathF.Max(LuminTheme.S(40), ImGui.GetContentRegionAvail().X - suffixWidth));
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.TextColored(order.Hq || order.Collectable ? LuminPalette.ToneText(LuminTone.Accent) : LuminTheme.TextMuted, suffix);
    }

    private bool MatchesPresetQuery(PresetDocument preset, string query)
    {
        if (string.IsNullOrEmpty(query))
            return true;

        if (string.Join(' ', preset.Name, preset.Tag, preset.Description)
            .Contains(query, StringComparison.OrdinalIgnoreCase))
            return true;

        return preset.Orders.Any(order =>
        {
            var item = _itemCatalog.Find(order.ItemId);
            return (item?.Name ?? order.Name ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase)
                || order.ItemId.ToString().Contains(query, StringComparison.OrdinalIgnoreCase);
        });
    }

    private void DrawPresetEditor()
    {
        if (_selectedPresetIndex.HasValue && !_creatingPreset)
        {
            if (LuminButtons.Button("editor-back", "返回方案列表", FontAwesomeIcon.ArrowLeft, LuminButtonKind.Ghost))
            {
                _presetBrowseOnly = true;
                _selectedPresetIndex = null;
                _inPageBrowse = false;
                _presetLibraryView = PresetLibraryView.Local;
                return;
            }

            ImGui.SameLine(0, LuminTheme.S(8));
        }

        if (LuminButtons.Button("editor-new", "新建方案", FontAwesomeIcon.Plus, LuminButtonKind.Ghost))
            StartNewPresetDraft();
        LuminLayout.Gap(LuminTheme.SpaceXs);

        if (_selectedPresetIndex is not { } selected
            || selected < 0
            || selected >= _host.Presets.Count)
        {
            if (_creatingPreset)
                DrawCreatePresetControls();
            else
                LuminFeedback.EmptyState("方案编辑器", "在本地方案里打开一个方案，或点击“新建方案”。", FontAwesomeIcon.Pen);
            return;
        }

        var preset = _host.Presets[selected];
        using (LuminLayout.Card("preset-editor-header"))
        {
            DrawPresetHeader(preset);
            var modeWidth = LuminTheme.S(180);
            LuminLayout.SameLineRight(modeWidth);
            var mode = LuminWidgets.ChoicePills("##presetEditMode", PresetEditModeLabels, _presetBrowseOnly ? 0 : 1, width: modeWidth);
            if (mode is { } m)
                _presetBrowseOnly = m == 0;
            DrawPresetStatusLine();
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        if (_presetBrowseOnly)
        {
            DrawPresetBrowseView(preset, selected);
            return;
        }

        using (LuminLayout.Card("preset-editor-add"))
            DrawPresetAddItem(preset);

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("preset-editor-orders"))
            DrawPresetOrders(preset);

        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawPresetActions(preset, selected);
    }

    private void DrawPresetBrowseView(PresetDocument preset, int index)
    {
        using var card = LuminLayout.Card("preset-editor-browse");
        LuminLayout.CardTitle($"物品列表（{preset.Orders.Count} 项）", FontAwesomeIcon.ListUl);
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (preset.Orders.Count == 0)
        {
            LuminWidgets.Caption("空方案：切换到“编辑”添加物品。");
            return;
        }

        DrawPresetOrderDetails(preset.Id, preset.Orders, preset.Orders.Count);
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (LuminButtons.Button("browse-view-to-orders", "放入订单", FontAwesomeIcon.ClipboardList, LuminButtonKind.Primary))
            RequestPresetLoad(index, startAfter: false);
    }

    private void DrawCreatePresetControls()
    {
        using var card = LuminLayout.Card("preset-create");
        LuminLayout.CardTitle("新建本地方案", FontAwesomeIcon.Plus, "用当前批量订单生成，没有订单时创建空方案");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        var width = LuminLayout.FormRow("名称", 72f);
        LuminInputs.Text("newPresetNameV2", "必填", ref _newPresetName, 64, width);
        width = LuminLayout.FormRow("标签", 72f);
        LuminInputs.Text("newPresetTagV2", "可选", ref _newPresetTag, 32, width);
        width = LuminLayout.FormRow("说明", 72f);
        LuminInputs.Text("newPresetDescV2", "可选", ref _newPresetDescription, 128, width);
        LuminLayout.Gap(LuminTheme.SpaceXs);
        var canCreate = !string.IsNullOrWhiteSpace(_newPresetName);
        if (LuminButtons.Button(
                "preset-create-confirm",
                _orders.Count > 0 ? $"用当前 {_orders.Count} 项订单创建" : "创建空方案",
                FontAwesomeIcon.Save,
                LuminButtonKind.Primary,
                enabled: canCreate,
                disabledReason: "请先填写方案名称。"))
        {
            CreatePresetFromCurrentOrders();
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("preset-create-cancel", "取消", null, LuminButtonKind.Ghost))
            _creatingPreset = false;
    }

    private void StartNewPresetDraft()
    {
        _selectedPresetIndex = null;
        _creatingPreset = true;
        _newPresetName = string.Empty;
        _newPresetTag = string.Empty;
        _newPresetDescription = string.Empty;
        _presetStatus = string.Empty;
    }

    private void CreatePresetFromCurrentOrders()
    {
        var name = _newPresetName.Trim();
        if (string.IsNullOrEmpty(name))
        {
            _presetStatus = "方案名不能为空。";
            return;
        }

        var snapshot = _orders.Select(static order => order.ToImport()).ToList();
        var ts = DateTime.UtcNow;
        _host.Presets = new List<LocalPreset>(_host.Presets)
        {
            new()
            {
                Id = "preset-" + Guid.NewGuid().ToString("N")[..12],
                Name = name,
                Tag = _newPresetTag.Trim(),
                Description = _newPresetDescription.Trim(),
                CreatedAtUtc = ts,
                UpdatedAtUtc = ts,
                Orders = snapshot,
            },
        };

        _newPresetName = string.Empty;
        _newPresetTag = string.Empty;
        _newPresetDescription = string.Empty;
        _selectedPresetIndex = _host.Presets.Count - 1;
        _creatingPreset = false;
        _presetBrowseOnly = false;
        _presetStatus = $"已创建方案 {name}（{snapshot.Count} 项），可以继续添加物品。";
    }

    private void DrawPresetHeader(PresetDocument preset)
    {
        LuminLayout.CardTitle(preset.Name, FontAwesomeIcon.BookOpen, string.IsNullOrEmpty(preset.Tag) ? null : $"#{preset.Tag}");
        if (!string.IsNullOrWhiteSpace(preset.Description))
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, preset.Description);
    }

    private void DrawPresetAddItem(PresetDocument preset)
    {
        LuminLayout.CardTitle("添加物品", FontAwesomeIcon.Plus);
        LuminLayout.Gap(LuminTheme.SpaceXs);
        var now = MonotonicClock.UtcNowOffset;
        var search = LuminWidgets.SearchField("##presetItemSearchV2", "搜索物品名称或 ItemId", ref _presetItemSearch, 128);
        if (search.Changed)
        {
            _presetPickFirstWhenReady = false;
            if (_presetPickedItem is { } stale && !string.Equals(stale.Name, _presetItemSearch.Trim(), StringComparison.Ordinal))
            {
                _presetPickedItem = null;
                _presetPickedRecipe = null;
            }

            PresetItemSearchQuery.Request(_presetItemSearch, now);
            if (string.IsNullOrWhiteSpace(_presetItemSearch))
                _presetItemResults = Array.Empty<ItemCatalogEntry>();
        }

        if (search.Submitted)
        {
            if (!PresetItemSearchQuery.IsSearching && _presetItemResults.Count > 0)
                PickPresetSearchResult(_presetItemResults[0]);
            else
            {
                _presetPickFirstWhenReady = true;
                PresetItemSearchQuery.Flush(now);
            }
        }

        if (PresetItemSearchQuery.Poll(now))
        {
            _presetItemResults = PresetItemSearchQuery.Results;
            if (_presetPickFirstWhenReady && _presetItemResults.Count > 0)
                PickPresetSearchResult(_presetItemResults[0]);
            _presetPickFirstWhenReady = false;
        }

        if (PresetItemSearchQuery.IsSearching && _presetItemResults.Count == 0)
            LuminFeedback.Loading("正在搜索…");

        if (_presetItemResults.Count > 0)
        {
            var rows = Math.Min(4, _presetItemResults.Count);
            var rowHeight = LuminTheme.S(LuminTheme.RowIconSize) + ImGui.GetStyle().ItemSpacing.Y;
            if (ImGui.BeginChild("##presetItemResultsV2", new Vector2(0, rowHeight * rows + LuminTheme.S(10)), true))
            {
                foreach (var item in _presetItemResults)
                {
                    using var id = LuminScope.Id($"preset-result-{item.ItemId}");
                    var exact = string.Equals(_presetItemSearch, item.Name, StringComparison.Ordinal);
                    DrawItemIcon(item.IconId, LuminTheme.S(LuminTheme.RowIconSize));
                    ImGui.SameLine(0, LuminTheme.S(8));
                    ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (LuminTheme.S(LuminTheme.RowIconSize) - ImGui.GetTextLineHeight()) * 0.5f);
                    if (ImGui.Selectable($"{item.Name}  #{item.ItemId}", exact))
                        PickPresetSearchResult(item);
                }
            }

            ImGui.EndChild();
        }

        // Quantity, source and quality are chosen for the picked item before it is added, using
        // the same fields the order table below edits afterwards.
        if (_presetPickedItem is not { } picked)
        {
            LuminWidgets.DisabledHint("搜索并点选一个物品后，再设置数量、来源和品质。");
            return;
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        var pickedHq = _presetAddSource == 0 && _presetAddQuality == PresetItemQuality.Hq;
        DrawItemIcon(picked.IconId, LuminTheme.S(LuminTheme.RowIconSize), pickedHq);
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.AlignTextToFramePadding();
        LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, $"已选：{picked.Name}  #{picked.ItemId}");

        LuminLayout.FormRow("数量", 84f);
        LuminInputs.QuantityStepper("presetAddQty", ref _presetItemQty, QuantityPolicy.OrderMinimum, QuantityPolicy.OrderMaximum, quickPicks: QuantityPolicy.OrderQuickPicks);
        var width = LuminLayout.FormRow("来源", 84f);
        var source = LuminWidgets.ChoicePills("##presetAddSourceV2", PresetSourceLabels, _presetAddSource, width: MathF.Min(width, LuminTheme.S(220)));
        if (source.HasValue)
            _presetAddSource = source.Value;

        if (_presetAddSource == 1)
        {
            LuminLayout.FormRow("单价上限", 84f);
            LuminInputs.QuantityStepper("presetAddPrice", ref _presetAddPrice, 0, int.MaxValue, 110f, 100, 1000);
            LuminLayout.FormHint("0 = 最低价且不设上限。交易板购买按 NQ 物品处理。", 84f);
        }
        else if (_presetPickedRecipe is { } recipe)
        {
            width = LuminLayout.FormRow("品质", 84f);
            var canHq = PresetAddItemPolicy.CanHq(recipe);
            var canCollect = PresetAddItemPolicy.CanCollect(recipe);
            var quality = LuminWidgets.ChoicePills(
                "##presetAddQuality",
                ["普通", "HQ", "收藏品"],
                (int)_presetAddQuality,
                tooltips:
                [
                    "不要求品质。",
                    canHq ? "请求 HQ 品质成品。" : "该配方的成品不能是 HQ。",
                    canCollect ? "请求收藏品品质。" : "该配方的成品不能做成收藏品。",
                ],
                width: MathF.Min(width, LuminTheme.S(300)));
            if (quality is { } q)
                _presetAddQuality = PresetAddItemPolicy.Coerce((PresetItemQuality)q, recipe);
        }
        else
        {
            LuminLayout.FormHint("该物品没有制作配方，只能从交易板购买。", 84f);
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        var addSource = _presetAddSource == 1 ? OrderSourceIntent.Purchase : OrderSourceIntent.Craft;
        var blocked = PresetAddItemPolicy.Validate(addSource, _presetPickedRecipe, _presetAddQuality);
        if (LuminButtons.Button("preset-add-item", "加入方案", FontAwesomeIcon.Plus, LuminButtonKind.Primary, enabled: blocked is null, disabledReason: blocked))
            AddItemToPreset(preset);
        if (blocked is not null)
            LuminWidgets.DisabledHint(blocked);
    }

    private void DrawPresetOrders(PresetDocument preset)
    {
        LuminLayout.CardTitle($"订单（{preset.Orders.Count}）", FontAwesomeIcon.ListUl, "修改会自动保存到本地");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (preset.Orders.Count == 0)
        {
            LuminWidgets.Caption("方案为空，请在上方搜索物品后添加。");
            return;
        }

        var changes = new Dictionary<int, OrderImport>();
        int? deleteIndex = null;
        var rowHeight = ImGui.GetFrameHeight() + LuminTheme.S(12);
        var columns = new[]
        {
            LuminColumn.Fill("物品", 2f),
            LuminColumn.Fixed("来源", 110),
            LuminColumn.Fixed("品质 / 单价上限", 150),
            LuminColumn.Fixed("数量", 130),
            LuminColumn.Fixed("##delete", 36),
        };
        if (LuminTable.Begin("##presetOrders", columns))
        {
            for (var i = 0; i < preset.Orders.Count; i++)
            {
                var order = preset.Orders[i];
                var item = _itemCatalog.Find(order.ItemId);
                using var id = LuminScope.Id($"preset-order-{i}");
                LuminTable.PlainRow(rowHeight);

                ImGui.TableNextColumn();
                DrawItemIcon(item?.IconId ?? 0, LuminTheme.S(24), order.Hq);
                ImGui.SameLine(0, LuminTheme.S(8));
                ImGui.AlignTextToFramePadding();
                LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, string.IsNullOrWhiteSpace(order.Name) ? item?.Name ?? $"物品 #{order.ItemId}" : order.Name);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"ItemId {order.ItemId}");

                ImGui.TableNextColumn();
                var source = order.SourceIntent == OrderSourceIntent.Purchase ? 1 : 0;
                ImGui.SetNextItemWidth(-1);
                if (ImGui.BeginCombo("##orderSource", PresetSourceLabels[source]))
                {
                    for (var s = 0; s < PresetSourceLabels.Length; s++)
                    {
                        if (ImGui.Selectable(PresetSourceLabels[s], s == source))
                            source = s;
                    }

                    ImGui.EndCombo();
                }

                var nextSource = source == 1 ? OrderSourceIntent.Purchase : OrderSourceIntent.Craft;
                var nextHq = order.Hq;
                var nextCollectable = order.Collectable;
                var nextPrice = order.MaxUnitPrice;

                ImGui.TableNextColumn();
                if (nextSource == OrderSourceIntent.Purchase)
                {
                    nextHq = false;
                    nextCollectable = false;
                    var price = order.MaxUnitPrice;
                    ImGui.SetNextItemWidth(-1);
                    if (ImGui.InputInt("##price", ref price, 0, 0))
                        nextPrice = Math.Max(0, price);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("单价上限（金币）；0 = 最低价且不设上限。交易板购买按 NQ 物品处理。");
                }
                else
                {
                    var quality = order.Hq ? 1 : order.Collectable ? 2 : 0;
                    ImGui.SetNextItemWidth(-1);
                    if (ImGui.BeginCombo("##orderQuality", PresetQualityLabels[quality]))
                    {
                        for (var q = 0; q < PresetQualityLabels.Length; q++)
                        {
                            if (ImGui.Selectable(PresetQualityLabels[q], q == quality))
                            {
                                nextHq = q == 1;
                                nextCollectable = q == 2;
                            }
                        }

                        ImGui.EndCombo();
                    }

                    nextPrice = 0;
                }

                ImGui.TableNextColumn();
                var quantity = order.Quantity;
                LuminInputs.QuantityStepper("qty", ref quantity, QuantityPolicy.OrderMinimum, QuantityPolicy.OrderMaximum, 50f);

                ImGui.TableNextColumn();
                if (LuminButtons.IconButton("delete", FontAwesomeIcon.TrashAlt, "从方案中删除", LuminButtonKind.Ghost))
                    deleteIndex = i;

                if (quantity != order.Quantity || nextSource != order.SourceIntent
                    || nextHq != order.Hq || nextCollectable != order.Collectable
                    || nextPrice != order.MaxUnitPrice)
                {
                    changes[i] = order with
                    {
                        Quantity = quantity,
                        SourceIntent = nextSource,
                        Hq = nextHq,
                        Collectable = nextCollectable,
                        MaxUnitPrice = nextPrice,
                        MaterialSourceOverrides = new(order.MaterialSourceOverrides),
                    };
                }
            }

            LuminTable.End();
        }

        // Defer the edit; committing inside the loop would replace the Orders list while it
        // is still being iterated and destabilise the ImGui ID stack.
        if (deleteIndex is { } deleted)
        {
            preset.Orders = preset.Orders.Where((_, index) => index != deleted).ToList();
            SavePresetEdit(preset);
        }
        else if (changes.Count > 0)
        {
            preset.Orders = preset.Orders
                .Select((order, index) => changes.TryGetValue(index, out var changed) ? changed : order)
                .ToList();
            SavePresetEdit(preset);
        }
    }

    private void DrawPresetActions(PresetDocument preset, int index)
    {
        var running = _host.IsOperationRunning;
        var orderMode = _configuration.OperationMode is OperationMode.Orders or OperationMode.PerpetualOrders;
        var canProduce = !running && !_emergencyStop.IsTriggered && !HasPurchaseConfirmation && orderMode && preset.Orders.Count > 0;
        var produceReason = running ? "已有任务在运行。"
            : _emergencyStop.IsTriggered ? "紧急停止已触发，请先确认并复位。"
            : HasPurchaseConfirmation ? "正在等待采购确认。"
            : !orderMode ? $"当前运行模式为“{UiText.OperationMode(_configuration.OperationMode)}”，一键生产只在订单 / 永续订单模式可用。"
            : "方案为空。";

        if (LuminButtons.Button("preset-produce", "一键生产", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: canProduce,
                tooltip: "放入订单并直接开始执行（跳过检查计划；需要采购时仍会先确认清单）", disabledReason: produceReason))
        {
            RequestPresetLoad(index, startAfter: true);
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("preset-to-orders", "放入订单", FontAwesomeIcon.ClipboardList, LuminButtonKind.Secondary,
                enabled: preset.Orders.Count > 0, disabledReason: "方案为空。"))
            RequestPresetLoad(index, startAfter: false);
    }

    /// <summary>
    /// Puts a preset's orders into the batch. Into an empty batch it loads directly; over
    /// existing orders it asks 替换 / 追加 / 取消 first (it used to replace silently).
    /// </summary>
    private void RequestPresetLoad(int index, bool startAfter)
    {
        if (index < 0 || index >= _host.Presets.Count)
            return;
        if (_host.Presets[index].Orders.Count == 0)
        {
            // Loading an empty preset used to wipe the batch orders and report "（0 项）".
            _presetStatus = $"方案「{_host.Presets[index].Name}」还没有物品，先在编辑器里添加物品。";
            _presetErrorStatus = _presetStatus;
            LuminShell.ToastShow(_presetStatus, LuminShell.ToastKind.Warning);
            return;
        }

        if (!PresetLoadPolicy.NeedsConfirmation(_orders.Count))
        {
            LoadPresetOrders(index, PresetLoadMode.Replace);
            if (startAfter)
                StartPresetProduction();
            return;
        }

        _pendingPresetLoadIndex = index;
        _pendingPresetLoadThenStart = startAfter;
        _openPresetLoadPopup = true;
    }

    private void DrawPresetLoadPopup()
    {
        if (_openPresetLoadPopup)
        {
            ImGui.OpenPopup(PresetLoadPopupId);
            _openPresetLoadPopup = false;
        }

        var index = _pendingPresetLoadIndex;
        var name = index >= 0 && index < _host.Presets.Count ? _host.Presets[index].Name : "方案";
        var result = LuminPopups.Confirm(
            PresetLoadPopupId,
            $"载入方案「{name}」",
            $"批量订单中已有 {_orders.Count} 项。替换会清空现有订单（可在计划页撤销），追加会把方案物品加在后面。"
            + (_pendingPresetLoadThenStart ? "\n载入后将直接开始执行。" : string.Empty),
            _pendingPresetLoadThenStart ? "替换并开始" : "替换",
            LuminButtonKind.Primary,
            alternateLabel: _pendingPresetLoadThenStart ? "追加并开始" : "追加",
            icon: FontAwesomeIcon.ClipboardList);
        if (result is LuminConfirmResult.None)
            return;

        var startAfter = _pendingPresetLoadThenStart;
        _pendingPresetLoadIndex = -1;
        _pendingPresetLoadThenStart = false;
        if (result is LuminConfirmResult.Cancelled || index < 0 || index >= _host.Presets.Count)
            return;

        LoadPresetOrders(index, result == LuminConfirmResult.Alternate ? PresetLoadMode.Append : PresetLoadMode.Replace);
        if (startAfter)
            StartPresetProduction();
    }

    private void LoadPresetOrders(int index, PresetLoadMode mode)
    {
        var preset = _host.Presets[index];
        if (mode == PresetLoadMode.Replace && _orders.Count > 0)
            _orderUndo.Capture(_orders, $"恢复载入方案前的 {_orders.Count} 项订单", MonotonicClock.UtcNowOffset);
        else
            _orderUndo.Invalidate();
        if (mode == PresetLoadMode.Replace)
            _orders.Clear();
        _editingOrderIndex = -1;

        foreach (var order in preset.Orders)
        {
            var draft = OrderDraft.FromImport(order);
            if (string.IsNullOrWhiteSpace(draft.Name))
            {
                draft = new OrderDraft
                {
                    ItemId = draft.ItemId,
                    Name = _itemCatalog.Find(order.ItemId)?.Name ?? $"Item {order.ItemId}",
                    Quantity = draft.Quantity,
                    Hq = draft.Hq,
                    Collectable = draft.Collectable,
                    QuickSynth = draft.QuickSynth,
                    SkipIfEnough = draft.SkipIfEnough,
                    PreferredRecipeId = draft.PreferredRecipeId,
                    SourceIntent = draft.SourceIntent,
                    FishingPresetName = draft.FishingPresetName,
                    PreferredClassJobId = draft.PreferredClassJobId,
                    MaterialSourceOverrides = new(draft.MaterialSourceOverrides),
                    MaxUnitPrice = draft.MaxUnitPrice,
                    FreshMaterials = draft.FreshMaterials,
                };
            }

            _orders.Add(draft);
        }

        RebuildJson();
        _presetStatus = mode == PresetLoadMode.Append
            ? $"已把方案「{preset.Name}」追加到批量订单（共 {_orders.Count} 项）。"
            : $"已把方案「{preset.Name}」装入批量订单（{_orders.Count} 项）。";
        _presetPlanLinkStatus = _presetStatus;
        LuminShell.ToastShow(_presetStatus, LuminShell.ToastKind.Success);
    }

    private void StartPresetProduction()
    {
        _statusMessage = "正在启动方案生产…";
        StartExternalExecution();
    }

    private DebouncedSearch<ItemCatalogEntry> PresetItemSearchQuery
        => _presetItemSearchQuery ??= CreateItemSearch(30);

    private void PickPresetSearchResult(ItemCatalogEntry item)
    {
        _presetItemSearch = item.Name;
        _presetItemResults = [item];
        _presetPickedItem = item;
        PresetItemSearchQuery.Clear();

        var currentJob = GetUiGameState().CurrentClassJobId;
        _presetPickedRecipe = _recipeProvider.FindRecipes(item.ItemId)
            .OrderBy(recipe => recipe.ClassJobId == currentJob ? 0 : 1)
            .ThenBy(recipe => recipe.RecipeId)
            .FirstOrDefault();
        // Keep the player's last source unless the item cannot be crafted at all.
        if (_presetPickedRecipe is null)
            _presetAddSource = 1;
        _presetAddQuality = PresetAddItemPolicy.Coerce(_presetAddQuality, _presetPickedRecipe);
    }

    private void AddItemToPreset(PresetDocument preset)
    {
        if (_presetPickedItem is not { } match)
        {
            _presetStatus = "请先搜索并选择一个物品。";
            return;
        }

        var source = _presetAddSource == 1 ? OrderSourceIntent.Purchase : OrderSourceIntent.Craft;
        var error = PresetAddItemPolicy.Validate(source, _presetPickedRecipe, _presetAddQuality);
        if (error is not null)
        {
            _presetStatus = error;
            return;
        }

        var added = PresetAddItemPolicy.Build(match, _presetItemQty, source, _presetPickedRecipe, _presetAddQuality, _presetAddPrice);
        var (orders, index, merged) = PresetAddItemPolicy.Merge(preset.Orders, added);
        preset.Orders = orders;
        SavePresetEdit(preset);
        var qualityText = added.Hq ? " HQ" : added.Collectable ? " 收藏品" : string.Empty;
        _presetStatus = merged
            ? $"已把 {match.Name}{qualityText} ×{added.Quantity} 合并到已有的一行（共 {orders[index].Quantity}）。"
            : $"已加入 {match.Name}{qualityText} ×{added.Quantity}。";
        _presetItemSearch = string.Empty;
        _presetItemResults = Array.Empty<ItemCatalogEntry>();
        _presetPickedItem = null;
        _presetPickedRecipe = null;
        PresetItemSearchQuery.Clear();
    }

    private void SavePresetEdit(PresetDocument preset)
    {
        preset.UpdatedAtUtc = DateTime.UtcNow;
        _host.SavePresets();
    }
}
