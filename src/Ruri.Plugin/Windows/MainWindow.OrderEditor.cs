using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Preview;
using Ruri.Models;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using Ruri.Core.Timing;

namespace Ruri.Windows;

// 工作台 → 订单: search an item, configure source / quantity / quality / recipe, then add it
// to the batch or run it on its own.
public sealed partial class MainWindow
{
    private const float FormLabelWidth = 84f;

    private IReadOnlyList<ItemCatalogEntry> _searchResults = Array.Empty<ItemCatalogEntry>();
    private bool[] _searchSelectable = [];
    private int _searchHighlight = -1;
    private bool _scrollToSearchHighlight;
    private bool _searchWasActive;
    private bool _submitSearchWhenReady;
    private ItemCatalogEntry? _selectedItem;
    private string _itemSearch = string.Empty;
    private DebouncedSearch<ItemCatalogEntry>? _itemSearchQuery;

    /// <summary>Debounced, thread-pool item search shared by the order editor search box.</summary>
    private DebouncedSearch<ItemCatalogEntry> ItemSearchQuery
        => _itemSearchQuery ??= CreateItemSearch(50);

    /// <summary>
    /// The catalog search is a linear scan over every client item (it publishes an immutable
    /// snapshot, so it is safe off the UI thread). All item search boxes go through this.
    /// </summary>
    private DebouncedSearch<ItemCatalogEntry> CreateItemSearch(int limit)
        => new((query, max) => _itemCatalog.Search(query, max), limit);

    private int _newQuantity = 1;
    private bool _newHq;
    private bool _newCollectable;
    private bool _newSkipIfEnough;
    private uint? _newPreferredRecipeId;
    private OrderSourceIntent _newSourceIntent = OrderSourceIntent.Automatic;
    // The built-in fisher plans from fish data. Kept
    // empty so orders and presets keep their (now unused) FishingPresetName field.
    private string _newFishingPresetName = string.Empty;
    private readonly Dictionary<uint, MaterialSourceType> _newMaterialSourceOverrides = [];
    private bool _newUseBagMaterials = true;
    private int _newMaxUnitPrice;

    private string? _lastAddedMessage;
    private double _lastAddedAt;

    private const string DirectPurchasePopupId = "确认购买##direct-purchase";

    /// <summary>Snapshot of what "仅购买此物品" will buy, captured when the confirmation opens.</summary>
    private readonly record struct PendingDirectPurchase(ItemCatalogEntry Item, int Quantity, bool Hq, int MaxUnitPrice);

    private PendingDirectPurchase? _pendingDirectPurchase;

    private sealed class SearchResultRowState
    {
        public float HoverAlpha;
    }

    private void DrawOrderEditor()
    {
        var running = _host.IsOperationRunning;
        var emergency = _emergencyStop.IsTriggered;
        var editorDisabled = running || emergency;
        if (editorDisabled)
        {
            var text = emergency
                ? "紧急停止已触发：订单编辑已锁定，请先在顶部确认并复位。"
                : IsPlanCheckRunning
                    ? "计划检查中：订单编辑已锁定。"
                    : "任务执行中：订单编辑已锁定。";
            if (LuminFeedback.Banner("editor-locked", emergency ? LuminTone.Bad : LuminTone.Warn, text, running ? "查看运行状态" : null, actionIcon: FontAwesomeIcon.ChartBar))
                ShowWorkspaceTab(WorkspaceMonitor);
            LuminLayout.Gap(LuminTheme.SpaceXs);
        }

        using (LuminScope.Disabled(editorDisabled))
            DrawOrderEditorBody();
    }

    private void DrawOrderEditorBody()
    {
        var dataState = _host.DataInitializationState;
        var dataFailed = dataState is PluginDataInitializationState.Failed or PluginDataInitializationState.Cancelled;
        if (dataFailed)
        {
            var reason = _host.DataInitializationError ?? "未知错误";
            var text = dataState == PluginDataInitializationState.Cancelled
                ? $"游戏物品/配方数据加载已取消：{reason}"
                : $"游戏物品/配方数据加载失败：{reason}";
            if (LuminFeedback.Banner("data-failed", LuminTone.Bad, text, "重试加载数据", actionIcon: FontAwesomeIcon.Redo))
            {
                _statusMessage = _host.TryRetryDataInitialization()
                    ? "正在重新加载游戏数据..."
                    : $"无法重试：{_host.ActiveOperationName ?? "插件正在关闭"}。";
            }

            LuminLayout.Gap(LuminTheme.SpaceXs);
        }

        if (!_itemCatalog.IsInitialized)
        {
            if (!dataFailed)
            {
                using (LuminLayout.Card("data-loading"))
                    LuminFeedback.Loading("正在读取当前国服客户端物品与配方…");
            }

            return;
        }

        EnsureInventorySnapshot();

        var designWidth = OrderLayoutPlanner.ToDesignWidth(ImGui.GetContentRegionAvail().X, ImGui.GetFontSize());
        if (OrderLayoutPlanner.UseTwoColumns(designWidth))
        {
            var height = ImGui.GetContentRegionAvail().Y;
            bool open;
            using (LuminScope.Var(ImGuiStyleVar.CellPadding, LuminTheme.S(5, 0)))
                open = ImGui.BeginTable("##orderEditorWide", 2, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX);
            if (open)
            {
                ImGui.TableSetupColumn("search", ImGuiTableColumnFlags.WidthStretch, 0.38f);
                ImGui.TableSetupColumn("detail", ImGuiTableColumnFlags.WidthStretch, 0.62f);
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                // Each column scrolls on its own so the search stays visible while
                // scrolling through a long material list.
                if (ImGui.BeginChild("##editorSearchColumn", new Vector2(0, height), false))
                    DrawSearchPanel(true);
                ImGui.EndChild();
                ImGui.TableSetColumnIndex(1);
                if (ImGui.BeginChild("##editorDetailColumn", new Vector2(0, height), false))
                    DrawItemDetailPanel();
                ImGui.EndChild();
                ImGui.EndTable();
            }
        }
        else
        {
            DrawSearchPanel(false);
            LuminLayout.Gap(LuminTheme.SpaceS);
            DrawItemDetailPanel();
        }
    }

    private void DrawSearchPanel(bool tallList)
    {
        using var card = LuminLayout.Card("search");
        LuminLayout.CardTitle("搜索物品", FontAwesomeIcon.Search, _searchResults.Count > 0 ? $"{_searchResults.Count} 个结果" : null);
        LuminLayout.Gap(LuminTheme.SpaceXs);

        var now = MonotonicClock.UtcNowOffset;
        var search = LuminWidgets.SearchField("##itemSearch", "输入国服物品名称或 ItemId", ref _itemSearch, 128);
        if (search.Changed)
        {
            _selectedItem = null;
            _newPreferredRecipeId = null;
            _preview = null;
            _submitSearchWhenReady = false;
            ItemSearchQuery.Request(_itemSearch, now);
            if (string.IsNullOrWhiteSpace(_itemSearch))
                SetSearchResults(Array.Empty<ItemCatalogEntry>());
        }
        else if (search.Active && !_searchWasActive && _searchResults.Count == 0 && !string.IsNullOrWhiteSpace(_itemSearch))
        {
            // Re-focusing the field after picking an item shows the matches again so a
            // neighbouring item can be chosen without retyping (the selection is kept).
            ItemSearchQuery.Request(_itemSearch, now);
            ItemSearchQuery.Flush(now);
        }

        _searchWasActive = search.Active;
        if (search.Move != 0)
        {
            _searchHighlight = SearchNavigationPolicy.Move(_searchHighlight, search.Move, _searchSelectable);
            _scrollToSearchHighlight = true;
        }

        var resultsCurrent = string.Equals(ItemSearchQuery.ResultsQuery, _itemSearch.Trim(), StringComparison.Ordinal);
        if (search.Submitted)
        {
            if (resultsCurrent && !ItemSearchQuery.IsSearching)
                SubmitSearchHighlight();
            else
            {
                // Enter before the debounced search finished: pick as soon as results land.
                _submitSearchWhenReady = true;
                ItemSearchQuery.Flush(now);
            }
        }

        // Stale requests are dropped by the generation guard (SelectItem clears it), so a
        // published result always belongs to the current query.
        if (ItemSearchQuery.Poll(now))
        {
            SetSearchResults(ItemSearchQuery.Results);
            if (_submitSearchWhenReady)
            {
                _submitSearchWhenReady = false;
                SubmitSearchHighlight();
            }
        }

        if (_searchResults.Count > 0)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            var rowHeight = LuminTheme.SlotHeight(LuminTheme.ResultRowHeight);
            var listHeight = tallList
                ? MathF.Max(LuminTheme.S(180), ImGui.GetContentRegionAvail().Y - LuminTheme.S(40))
                : LuminTheme.S(230);
            if (ImGui.BeginChild("##itemSearchResults", new Vector2(0, listHeight), false))
            {
                var drawList = ImGui.GetWindowDrawList();
                var width = ImGui.GetContentRegionAvail().X;
                for (var i = 0; i < _searchResults.Count; i++)
                    DrawSearchResultRow(i, _searchResults[i], rowHeight, width, drawList);
            }

            ImGui.EndChild();
            _scrollToSearchHighlight = false;
            LuminWidgets.Caption("↑↓ 选择 · Enter 确认 · Esc 清空");
        }
        else if (!string.IsNullOrWhiteSpace(_itemSearch) && _selectedItem == null && ItemSearchQuery.IsSearching)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Loading("正在搜索…");
        }
        else if (!string.IsNullOrWhiteSpace(_itemSearch) && _selectedItem == null)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.EmptyState(
                "没有找到可自动制作或采集的物品",
                "试试国服物品中文名或精确 ItemId。",
                FontAwesomeIcon.Search);
        }
        else if (_selectedItem == null)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.Caption("输入名称或 ItemId 开始搜索；↑↓ 选择结果，Enter 确认，Esc 清空。");
        }
    }

    private void SubmitSearchHighlight()
    {
        var pick = SearchNavigationPolicy.Pick(_searchHighlight, _searchSelectable);
        if (pick >= 0 && pick < _searchResults.Count)
            SelectItem(_searchResults[pick]);
    }

    private void SetSearchResults(IReadOnlyList<ItemCatalogEntry> results)
    {
        _searchResults = results;
        _searchSelectable = new bool[results.Count];
        for (var i = 0; i < results.Count; i++)
            _searchSelectable[i] = CanAutomateItem(results[i]);
        _searchHighlight = SearchNavigationPolicy.Pick(-1, _searchSelectable);
    }

    private void DrawSearchResultRow(int index, ItemCatalogEntry item, float rowHeight, float width, ImDrawListPtr drawList)
    {
        var supported = index < _searchSelectable.Length && _searchSelectable[index];
        var highlighted = index == _searchHighlight;
        var state = LuminDraw.Anim<SearchResultRowState>(ImGui.GetID($"##result{item.ItemId}"));

        var pos = ImGui.GetCursorScreenPos();
        bool pressed;
        bool hovered;
        using (LuminScope.Disabled(!supported))
        {
            pressed = ImGui.InvisibleButton($"##result{item.ItemId}", new Vector2(width, rowHeight)) && supported;
            hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        }

        if (highlighted && _scrollToSearchHighlight && !ImGui.IsItemVisible())
            ImGui.SetScrollHereY(0.5f);

        LuminDraw.Ease(ref state.HoverAlpha, hovered ? 1f : 0f, 18f);
        var rowMin = pos;
        var rowMax = pos + new Vector2(width, rowHeight);
        var rounding = LuminTheme.S(LuminTheme.RadiusMd);
        if (highlighted && supported)
        {
            LuminDraw.RectFilled(drawList, rowMin, rowMax, LuminTheme.Col(LuminPalette.Soft(LuminTone.Accent, 0.16f)), rounding);
            LuminDraw.RectFilled(
                drawList,
                new Vector2(rowMin.X, rowMin.Y + LuminTheme.S(8)),
                new Vector2(rowMin.X + LuminTheme.S(3), rowMax.Y - LuminTheme.S(8)),
                LuminTheme.Col(LuminTheme.Accent),
                LuminTheme.S(1.5f));
        }
        else if (state.HoverAlpha > 0.01f)
        {
            LuminDraw.RectFilled(drawList, rowMin, rowMax, LuminTheme.Col(LuminTheme.WidgetHover, 0.6f * state.HoverAlpha * (supported ? 1f : 0.5f)), rounding);
        }

        var opacity = supported ? 1f : 0.5f;
        var iconSize = LuminTheme.S(LuminTheme.RowIconSize);
        var iconMin = new Vector2(rowMin.X + LuminTheme.S(8), rowMin.Y + (rowHeight - iconSize) * 0.5f);
        DrawItemIconAt(item.IconId, iconSize, iconMin, drawList, opacity);

        var textLeft = iconMin.X + iconSize + LuminTheme.S(8);
        var tagWidth = DrawSourceTag(drawList, item, rowMin.Y, rowHeight, rowMax.X - LuminTheme.S(8), opacity);
        var textRight = rowMax.X - LuminTheme.S(8) - tagWidth - LuminTheme.S(8);
        var idText = $"#{item.ItemId}";
        var idWidth = ImGui.CalcTextSize(idText).X;
        var showId = textRight - textLeft > idWidth + LuminTheme.S(60);
        var nameRight = showId ? textRight - idWidth - LuminTheme.S(6) : textRight;
        LuminDraw.TextClipped(drawList, new Vector2(textLeft, rowMin.Y), new Vector2(nameRight, rowMax.Y), LuminTheme.Col(LuminTheme.TextPrimary, opacity), item.Name, new Vector2(0f, 0.5f));
        if (showId)
            LuminDraw.TextClipped(drawList, new Vector2(nameRight + LuminTheme.S(6), rowMin.Y), new Vector2(textRight, rowMax.Y), LuminTheme.Col(LuminTheme.TextMuted, opacity), idText, new Vector2(0f, 0.5f));

        if (hovered)
        {
            if (!supported)
                ImGui.SetTooltip($"{item.Name} #{item.ItemId}\n该物品没有可自动执行的制作或采集来源。");
            else if (ImGui.CalcTextSize(item.Name).X > nameRight - textLeft)
                ImGui.SetTooltip($"{item.Name} #{item.ItemId}");
        }

        if (pressed)
            SelectItem(item);
    }

    private void DrawItemDetailPanel()
    {
        var selected = _selectedItem;
        if (selected == null)
        {
            LuminFeedback.EmptyState(
                "选择物品查看详情",
                "搜索并选择物品后，在这里设置数量、品质与来源，再加入批量订单。",
                FontAwesomeIcon.BoxOpen);
            return;
        }

        using (LuminLayout.Card("item-detail"))
        {
            DrawItemHeader(selected);
            LuminLayout.Divider();
            DrawProductionSettings(selected);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            DrawAddToPlanActions(selected);
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        var usesCrafting = _newSourceIntent is OrderSourceIntent.Automatic or OrderSourceIntent.Craft;
        using (LuminLayout.Card("item-recipe"))
        {
            LuminLayout.CardTitle(usesCrafting ? "制作配方" : "材料来源", usesCrafting ? FontAwesomeIcon.Hammer : FontAwesomeIcon.Route);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            if (usesCrafting)
                DrawNewRecipeSelector(selected);
            else
                DrawSelectedSourceSummary(selected);
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("item-materials"))
        {
            LuminLayout.CardTitle("材料预览", FontAwesomeIcon.Cubes);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            EnsurePreview();
            DrawMaterialPreview();
        }
    }

    private void DrawItemHeader(ItemCatalogEntry selected)
    {
        var drawList = ImGui.GetWindowDrawList();
        var pos = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var iconSize = LuminTheme.S(LuminTheme.DetailIconSize);
        DrawItemIconAt(selected.IconId, iconSize, pos, drawList, 1f, _newHq);

        var line = ImGui.GetTextLineHeight();
        var textLeft = pos.X + iconSize + LuminTheme.S(12);
        var inventory = _inventorySnapshot is { IsAvailable: true } snapshot ? snapshot.GetItemCount(selected.ItemId) : ((int Total, int Hq)?)null;
        var stockText = inventory is { } count
            ? count.Hq > 0 ? $"库存 {count.Total:N0} · HQ {count.Hq:N0}" : $"库存 {count.Total:N0}"
            : "库存未读取";
        var stockWidth = LuminFeedback.ChipWidth(stockText, FontAwesomeIcon.Box);
        var nameRight = pos.X + width - stockWidth - LuminTheme.S(10);
        var top = pos.Y + (iconSize - line * 2f - LuminTheme.S(6)) * 0.5f;
        LuminDraw.TextClipped(drawList, new Vector2(textLeft, top), new Vector2(nameRight, top + line), LuminTheme.Col(LuminTheme.TextPrimary), selected.Name, new Vector2(0f, 0.5f));
        LuminFeedback.ChipAt(drawList, new Vector2(pos.X + width - stockWidth, top - LuminTheme.S(2)), stockText, LuminTone.Neutral, FontAwesomeIcon.Box);

        var chipY = top + line + LuminTheme.S(6);
        var x = textLeft;
        drawList.AddText(new Vector2(x, chipY + LuminTheme.S(2)), LuminTheme.Col(LuminTheme.TextMuted), $"#{selected.ItemId}");
        x += ImGui.CalcTextSize($"#{selected.ItemId}").X + LuminTheme.S(8);
        var (sourceTone, sourceLabel) = SourceTone(selected);
        x += LuminFeedback.ChipAt(drawList, new Vector2(x, chipY), sourceLabel, sourceTone) + LuminTheme.S(6);
        if (selected.IsCollectable)
            LuminFeedback.ChipAt(drawList, new Vector2(x, chipY), "收藏品", LuminTone.Accent);

        ImGui.Dummy(new Vector2(width, iconSize));
        if (ImGui.IsItemHovered() && ImGui.CalcTextSize(selected.Name).X > nameRight - textLeft)
            ImGui.SetTooltip(selected.Name);
    }

    private void DrawProductionSettings(ItemCatalogEntry selected)
    {
        LuminLayout.FormRow("来源", FormLabelWidth, "自动会按配方与可用采集来源选择；手动来源会固定计划路线。购买由 Omni Toolbox 执行。");
        DrawNewSourceSelector(selected);

        LuminLayout.FormRow("数量", FormLabelWidth);
        LuminInputs.QuantityStepper("newQuantity", ref _newQuantity, QuantityPolicy.OrderMinimum, QuantityPolicy.OrderMaximum, quickPicks: QuantityPolicy.OrderQuickPicks);

        var restock = _newSkipIfEnough && !_newCollectable;
        var modeIndex = restock ? 1 : 0;
        var controlWidth = LuminLayout.FormRow("数量含义", FormLabelWidth);
        var modeChanged = LuminWidgets.ChoicePills(
            "##productionMode",
            ["本次新增", "补到库存总量"],
            modeIndex,
            [true, !_newCollectable],
            [
                "在库存现有数量之外，再生产上面填写的数量。",
                _newCollectable ? "收藏品不使用库存抵扣，只能按本次新增计算。" : "上面的数量是目标总数：扣除库存中已有的成品，只补足差额。",
            ],
            MathF.Min(controlWidth, LuminTheme.S(300)));
        if (modeChanged.HasValue)
        {
            _newSkipIfEnough = modeChanged.Value == 1;
            if (modeChanged.Value == 1)
                _newCollectable = false;
        }

        var owned = 0;
        if (!_newCollectable && _inventorySnapshot is { IsAvailable: true } snapshot)
        {
            var count = snapshot.GetItemCount(selected.ItemId);
            owned = _newHq ? count.Hq : count.Total;
        }

        var explanation = QuantityIntentPolicy.Explain(_newSkipIfEnough && !_newCollectable, _newQuantity, owned);
        LuminLayout.FormHint(explanation.Text, FormLabelWidth, explanation.AlreadySatisfied ? LuminPalette.ToneText(LuminTone.Good) : null);

        DrawQualitySetting(selected);

        if (_newSourceIntent == OrderSourceIntent.Purchase)
        {
            LuminLayout.FormRow("最高单价", FormLabelWidth);
            LuminInputs.QuantityStepper("newMaxPrice", ref _newMaxUnitPrice, 0, int.MaxValue, 110f, 100, 1000);
            LuminLayout.FormHint("0 表示不设上限，购买当前最低价。", FormLabelWidth);
        }
    }

    private void DrawQualitySetting(ItemCatalogEntry selected)
    {
        var usesCrafting = _newSourceIntent is OrderSourceIntent.Automatic or OrderSourceIntent.Craft;
        var usesLandGathering = _newSourceIntent == OrderSourceIntent.Gather
            || _newSourceIntent == OrderSourceIntent.Automatic
               && !selected.IsCraftable
               && selected.IsGatherable
               && !selected.IsFish;
        var width = LuminLayout.FormRow("品质", FormLabelWidth);
        if (usesCrafting && selected.IsCraftable)
        {
            var quality = _newHq ? 1 : _newCollectable ? 2 : 0;
            var chosen = LuminWidgets.ChoicePills(
                "##newQuality",
                ["普通", "HQ", "收藏品"],
                quality,
                tooltips:
                [
                    "不要求品质。",
                    "请求 HQ 品质成品；选择后不能同时请求收藏品。",
                    "请求收藏品品质；选择后不能使用“补到库存总量”。",
                ],
                width: MathF.Min(width, LuminTheme.S(300)));
            if (chosen is { } q)
            {
                _newHq = q == 1;
                _newCollectable = q == 2;
                if (_newCollectable)
                    _newSkipIfEnough = false;
            }
        }
        else if (usesLandGathering && selected.IsCollectable)
        {
            _newHq = false;
            _newCollectable = true;
            _newSkipIfEnough = false;
            LuminFeedback.Chip("收藏品采集（自动识别）", LuminTone.Accent, FontAwesomeIcon.Leaf, "该物品由游戏数据标记为收藏品，采集引擎会自动使用收藏品采集轮转。", alignToFrame: true);
            LuminLayout.FormHint("数量按本次新增计算。", FormLabelWidth);
        }
        else
        {
            _newHq = false;
            _newCollectable = false;
            ImGui.AlignTextToFramePadding();
            LuminWidgets.TextWrapped(
                LuminTheme.TextMuted,
                _newSourceIntent == OrderSourceIntent.Fisher
                    ? "钓鱼/刺鱼当前只支持普通物品数量，不承诺 HQ/收藏品。"
                    : _newSourceIntent == OrderSourceIntent.Gather
                        ? "按普通采集处理；收藏品物品会由游戏数据自动识别。"
                        : "当前来源不支持 HQ/收藏品。");
        }
    }

    private void DrawAddToPlanActions(ItemCatalogEntry selected)
    {
        var running = _host.IsOperationRunning;
        var emergency = _emergencyStop.IsTriggered;
        var isPurchase = _newSourceIntent == OrderSourceIntent.Purchase;
        var automatable = isPurchase || CanAutomateItem(selected);
        var canAddToPlan = automatable && !running && _host.IsRecipeDataReady && !emergency;
        var addReason = running ? "任务运行中，订单编辑已锁定。"
            : emergency ? "紧急停止已触发，请先确认并复位。"
            : !automatable ? "该物品没有可用的制作或采集来源。"
            : !_host.IsRecipeDataReady ? "配方数据尚未就绪。"
            : null;

        var addWidth = LuminButtons.Width("添加到批量订单", FontAwesomeIcon.Plus);
        if (LuminButtons.Button(
                "add-to-plan",
                "添加到批量订单",
                FontAwesomeIcon.Plus,
                LuminButtonKind.Primary,
                addWidth,
                enabled: canAddToPlan,
                tooltip: "加入当前批量计划，稍后可在“计划”页统一检查和执行。",
                disabledReason: addReason))
        {
            AddSelectedOrder(selected);
        }

        var canStart = !running
            && !emergency
            && (isPurchase || CanAutomateItem(selected) && _host.IsRecipeDataReady)
            && !HasPurchaseConfirmation;
        var directLabel = isPurchase ? "仅购买此物品" : "仅执行此物品";
        var directIcon = isPurchase ? FontAwesomeIcon.ShoppingCart : FontAwesomeIcon.Play;
        var directWidth = LuminButtons.Width(directLabel, directIcon);
        var quantity = Math.Clamp(_newQuantity, 1, 999_999);
        var directReason = running ? "已有任务在运行。"
            : emergency ? "紧急停止已触发，请先确认并复位。"
            : HasPurchaseConfirmation ? "正在等待采购确认。"
            : !automatable ? "该物品没有可用的制作或采集来源。"
            : "配方数据尚未就绪。";
        LuminWidgets.SameLineIfFits(directWidth);
        if (LuminButtons.Button(
                "direct-run",
                directLabel,
                directIcon,
                LuminButtonKind.Secondary,
                directWidth,
                enabled: canStart,
                tooltip: $"{selected.Name} ×{quantity}\n"
                         + (isPurchase ? "直接购买会绕过批量计划，适合临时补购。" : "立即执行会绕过批量计划，适合临时任务。"),
                disabledReason: directReason))
        {
            if (isPurchase)
            {
                // Buying spends gil immediately and bypasses the batch purchase list, so it
                // is confirmed first (same rule as the batch purchase confirmation).
                _pendingDirectPurchase = new PendingDirectPurchase(selected, quantity, _newHq, Math.Max(0, _newMaxUnitPrice));
                ImGui.OpenPopup(DirectPurchasePopupId);
            }
            else
            {
                StartDirectExecution(selected);
            }
        }

        DrawDirectPurchaseConfirmation(canStart);

        // Inline confirmation of the last add, with a shortcut to the plan.
        if (_lastAddedMessage is { } added && ImGui.GetTime() - _lastAddedAt < 8.0)
        {
            LuminIcons.Inline(FontAwesomeIcon.CheckCircle, LuminTheme.StatusGood);
            ImGui.SameLine(0, LuminTheme.S(6));
            ImGui.TextColored(LuminPalette.ToneText(LuminTone.Good), added);
            ImGui.SameLine(0, LuminTheme.S(10));
            if (LuminButtons.Link("goto-plan", "查看计划", FontAwesomeIcon.ArrowRight))
                ShowWorkspaceTab(WorkspacePlan);
        }
        else
        {
            var existing = 0;
            var existingQuantity = 0;
            foreach (var order in _orders)
            {
                if (order.ItemId != selected.ItemId)
                    continue;
                existing++;
                existingQuantity += order.Quantity;
            }

            if (existing > 0)
                LuminWidgets.Caption(existing == 1
                    ? $"计划中已有此物品 ×{existingQuantity:N0}；再次添加会新增一行。"
                    : $"计划中已有 {existing} 行此物品（共 ×{existingQuantity:N0}）。");
        }

        if (!CanAutomateItem(selected) && !isPurchase)
            LuminWidgets.TextWrapped(LuminPalette.ToneText(LuminTone.Bad), "该物品没有可用的制作或采集来源。");
        else if (_newSourceIntent is OrderSourceIntent.Gather or OrderSourceIntent.Fisher)
            LuminWidgets.TextWrapped(LuminTheme.TextMuted, "已选择采集来源；可加入批量订单，或仅执行此物品。");
        else if (isPurchase)
        {
            LuminWidgets.TextWrapped(
                _host.OmniToolboxStatus.IsAvailable ? LuminTheme.TextMuted : LuminPalette.ToneText(LuminTone.Warn),
                _host.OmniToolboxStatus.IsAvailable
                    ? "仅购买此物品会直接启动临时采购。"
                    : "启动采购时会重新探测 Omni Toolbox；不可用时会显示具体原因。");
        }
        else if (!_host.IsRecipeDataReady)
            LuminWidgets.TextWrapped(LuminPalette.ToneText(LuminTone.Warn), "配方数据尚未就绪。");
    }

    private void DrawDirectPurchaseConfirmation(bool canStart)
    {
        if (_pendingDirectPurchase is not { } pending)
            return;

        var quality = pending.Hq ? "HQ" : "NQ";
        var price = pending.MaxUnitPrice > 0
            ? $"单价上限 {pending.MaxUnitPrice:N0} 金币，最多花费 {(long)pending.MaxUnitPrice * pending.Quantity:N0} 金币。"
            : "未设单价上限：将按当前最低挂单价购买，花费以实际成交为准。";
        var result = LuminPopups.Confirm(
            DirectPurchasePopupId,
            "确认购买？",
            $"{pending.Item.Name} ×{pending.Quantity:N0}（{quality}）\n{price}\n由 Omni Toolbox 立即在市场板购买，不经过批量计划与采购清单。",
            "确认购买",
            LuminButtonKind.Primary,
            "返回修改",
            icon: FontAwesomeIcon.ShoppingCart);
        if (result == LuminConfirmResult.None)
        {
            if (!ImGui.IsPopupOpen(DirectPurchasePopupId))
                _pendingDirectPurchase = null;
            return;
        }

        _pendingDirectPurchase = null;
        if (result != LuminConfirmResult.Confirmed)
            return;
        if (!canStart)
        {
            _statusMessage = "状态已变化（任务运行、紧急停止或采购确认中），本次未购买。";
            LuminShell.ToastShow("未购买：当前不能启动", LuminShell.ToastKind.Warning);
            return;
        }

        StartDirectPurchase(pending.Item, pending.Quantity, pending.Hq, pending.MaxUnitPrice);
    }

    private void SelectItem(ItemCatalogEntry item)
    {
        _selectedItem = item;
        _itemSearch = item.Name;
        ItemSearchQuery.Clear();
        _submitSearchWhenReady = false;
        SetSearchResults(Array.Empty<ItemCatalogEntry>());
        _newHq = false;
        _newCollectable = item.IsCollectable
            && item.IsGatherable
            && !item.IsFish
            && !item.IsCraftable;
        _newSourceIntent = QuickSourceSelectionPolicy.GetDefault(item);
        _newMaterialSourceOverrides.Clear();
        _newUseBagMaterials = true;
        _newMaxUnitPrice = 0;
        _preview = null;
        ResetRecursiveTree();
        _lastAddedMessage = null;

        var currentJob = GetUiGameState().CurrentClassJobId;
        _newPreferredRecipeId = _recipeProvider.FindRecipes(item.ItemId)
            .OrderBy(recipe => recipe.ClassJobId == currentJob ? 0 : 1)
            .ThenBy(recipe => recipe.RecipeId)
            .Select(recipe => (uint?)recipe.RecipeId)
            .FirstOrDefault();
    }

    /// <summary>
    /// Mirrors the matching order row's settings into the quick-production draft. Called
    /// when the order table is edited (so the panel reflects the latest deliberate change)
    /// and right before quick production starts (so the plan page's HQ/收藏品/来源 toggles
    /// actually govern the run).
    /// </summary>
    private void SyncQuickDraftFromOrders(uint? itemId = null)
    {
        var target = itemId ?? _selectedItem?.ItemId;
        if (target is not { } id)
            return;

        var order = _orders.FirstOrDefault(o => o.ItemId == id);
        if (order == null)
            return;

        // The order row is the single source of truth once it exists: quantity follows
        // it too, otherwise a stale panel number silently over/under-produces.
        _newQuantity = Math.Clamp(order.Quantity, 1, 999_999);
        _newHq = order.Hq;
        _newCollectable = order.Collectable;
        _newSkipIfEnough = order.SkipIfEnough;
        _newPreferredRecipeId = order.PreferredRecipeId;
        _newSourceIntent = order.SourceIntent;
        _newMaterialSourceOverrides.Clear();
        foreach (var kv in order.MaterialSourceOverrides)
            _newMaterialSourceOverrides[kv.Key] = kv.Value;
        _newMaxUnitPrice = order.MaxUnitPrice;
        _newUseBagMaterials = !order.FreshMaterials;
    }

    private void DrawNewSourceSelector(ItemCatalogEntry item)
    {
        ImGui.SetNextItemWidth(MathF.Min(LuminTheme.S(280), ImGui.GetContentRegionAvail().X));
        if (DrawSourceCombo("##newSource", ref _newSourceIntent, item))
        {
            NormalizeSourceSettings(
                ref _newHq,
                ref _newCollectable,
                ref _newSkipIfEnough,
                ref _newPreferredRecipeId,
                _newSourceIntent);
            if (_newSourceIntent == OrderSourceIntent.Gather && item.IsCollectable && !item.IsFish)
            {
                _newCollectable = true;
                _newSkipIfEnough = false;
            }

            _preview = null;
        }
    }

    private void DrawSelectedSourceSummary(ItemCatalogEntry item)
    {
        var detail = _newSourceIntent switch
        {
            OrderSourceIntent.Gather => "由采集引擎规划采集路线。",
            OrderSourceIntent.Fisher => "由钓鱼规划钓场、鱼饵与以小钓大；刺鱼自动找鱼影。",
            OrderSourceIntent.Purchase => "由 Omni Toolbox 执行；最高单价 0 表示不设上限并购买最低价。",
            _ => "当前来源由计划器自动决定。",
        };
        var tone = _newSourceIntent == OrderSourceIntent.Purchase ? LuminTone.Warn : LuminTone.Info;
        LuminFeedback.Chip(UiText.SourceIntent(_newSourceIntent), tone);
        LuminWidgets.TextWrapped(LuminTheme.TextSecondary, detail);
        if (_newSourceIntent is OrderSourceIntent.Gather or OrderSourceIntent.Fisher or OrderSourceIntent.Purchase)
        {
            LuminWidgets.Caption(_newSourceIntent == OrderSourceIntent.Gather && item.IsCollectable
                ? "该来源不使用制作配方；收藏品模式由游戏物品数据自动启用。"
                : "该来源不使用制作配方，HQ/收藏品选项已关闭。");
        }
    }

    private bool DrawSourceCombo(string id, ref OrderSourceIntent source, ItemCatalogEntry item, bool shortPreview = false)
    {
        if (!CanUseSource(source, item))
            source = OrderSourceIntent.Automatic;

        var changed = false;
        var preview = shortPreview ? UiText.SourceIntentShort(source) : UiText.SourceIntent(source);
        if (ImGui.BeginCombo(id, preview))
        {
            foreach (var candidate in SourceCandidates)
            {
                var available = CanUseSource(candidate, item);
                var selected = source == candidate;
                using (LuminScope.Disabled(!available))
                {
                    if (ImGui.Selectable(UiText.SourceIntent(candidate), selected) && available)
                    {
                        source = candidate;
                        changed = true;
                    }
                }

                if (!available && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(candidate switch
                    {
                        OrderSourceIntent.Craft => "该物品没有制作配方。",
                        OrderSourceIntent.Gather => "该物品不能采集。",
                        OrderSourceIntent.Fisher => "该物品不是鱼类。",
                        _ => "当前物品不支持此来源。",
                    });
                if (selected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        return changed;
    }

    private static readonly OrderSourceIntent[] SourceCandidates =
    [
        OrderSourceIntent.Automatic,
        OrderSourceIntent.Craft,
        OrderSourceIntent.Gather,
        OrderSourceIntent.Fisher,
        OrderSourceIntent.Purchase,
    ];

    private static void NormalizeSourceSettings(
        ref bool hq,
        ref bool collectable,
        ref bool skipIfEnough,
        ref uint? preferredRecipeId,
        OrderSourceIntent source)
    {
        if (source is OrderSourceIntent.Gather or OrderSourceIntent.Fisher or OrderSourceIntent.Purchase)
        {
            hq = false;
            collectable = false;
            skipIfEnough = false;
            preferredRecipeId = null;
        }
    }

    private static void NormalizeSourceSettings(
        OrderDraft order,
        OrderSourceIntent source,
        ItemCatalogEntry item)
    {
        if (source is OrderSourceIntent.Gather or OrderSourceIntent.Fisher or OrderSourceIntent.Purchase)
        {
            order.Hq = false;
            order.Collectable = source == OrderSourceIntent.Gather
                && item.IsGatherable
                && !item.IsFish
                && item.IsCollectable;
            order.SkipIfEnough = false;
            order.PreferredRecipeId = null;
            order.PreferredClassJobId = null;
        }
    }

    private static bool CanUseSource(OrderSourceIntent source, ItemCatalogEntry item)
        => QuickSourceSelectionPolicy.CanUse(source, item);

    private void DrawNewRecipeSelector(ItemCatalogEntry item)
    {
        var candidates = _recipeProvider.FindRecipes(item.ItemId);
        if (candidates.Count == 0)
        {
            LuminWidgets.TextWrapped(
                LuminTheme.TextSecondary,
                item.IsFish ? "来源：钓鱼/刺鱼" : "来源：采集");
            return;
        }

        var selected = candidates.FirstOrDefault(recipe => recipe.RecipeId == _newPreferredRecipeId)
            ?? candidates[0];
        _newPreferredRecipeId = selected.RecipeId;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##newRecipe", FormatRecipe(selected)))
        {
            foreach (var recipe in candidates)
            {
                var isSelected = recipe.RecipeId == _newPreferredRecipeId;
                if (ImGui.Selectable($"{FormatRecipe(recipe)}##newRecipe{recipe.RecipeId}", isSelected))
                    _newPreferredRecipeId = recipe.RecipeId;
                if (isSelected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        if (candidates.Count > 1)
            LuminWidgets.Caption($"共 {candidates.Count} 个配方；默认优先当前职业。");
        if (item.IsGatherable)
            LuminWidgets.TextWrapped(LuminPalette.ToneText(LuminTone.Warn), "该物品也可采集；当前自动路线优先使用上方制作配方。");
    }

    private static string FormatRecipe(CraftRecipe recipe)
        => $"{UiText.CraftJob(recipe.ClassJobId)} Lv.{recipe.CraftLevel}  #{recipe.RecipeId}  每次 {recipe.AmountResult}";
}
