using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Models;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using Ruri.Core.Timing;

namespace Ruri.Windows;

// 计划 → 批量订单: inline editing (wide) or a row editor card (narrow), reordering and
// delete / clear with a short undo window.
public sealed partial class MainWindow
{
    private readonly UndoBuffer<OrderDraft> _orderUndo = new();
    private int _editingOrderIndex = -1;

    private static readonly string[] QualityLabels = ["普通", "HQ", "收藏品"];

    private void DrawOrderListCard(bool planLocked)
    {
        using var card = LuminLayout.Card("plan-orders");
        LuminLayout.CardTitle("批量订单", FontAwesomeIcon.ClipboardList, _orders.Count > 0 ? $"{_orders.Count} 项" : null);

        var now = MonotonicClock.UtcNowOffset;
        var canUndo = _orderUndo.CanUndo(now) && !planLocked;
        var clearWidth = LuminButtons.Width("清空", FontAwesomeIcon.TrashAlt);
        var undoWidth = canUndo ? LuminButtons.Width("撤销", FontAwesomeIcon.Undo) : 0f;
        if (_orders.Count > 0 || canUndo)
        {
            var toolbar = clearWidth + (canUndo ? undoWidth + LuminTheme.S(8) : 0f);
            LuminLayout.SameLineRight(toolbar);
            if (canUndo)
            {
                if (LuminButtons.Button("orders-undo", "撤销", FontAwesomeIcon.Undo, LuminButtonKind.Secondary, undoWidth, LuminTheme.SmallButtonHeight, tooltip: _orderUndo.Description))
                    UndoOrderEdit();
                ImGui.SameLine(0, LuminTheme.S(8));
            }

            if (LuminButtons.Button(
                    "orders-clear",
                    "清空",
                    FontAwesomeIcon.TrashAlt,
                    LuminButtonKind.Danger,
                    clearWidth,
                    LuminTheme.SmallButtonHeight,
                    enabled: _orders.Count > 0 && !planLocked,
                    tooltip: "清空全部批量订单（可在 12 秒内撤销）",
                    disabledReason: planLocked ? "任务运行或紧急停止期间不能修改计划。" : "计划已经是空的。"))
            {
                ClearOrders();
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (_orders.Count == 0)
        {
            if (LuminFeedback.EmptyState(
                    "计划为空",
                    "在“订单”页搜索物品，设置数量和来源后点击“添加到批量订单”。",
                    FontAwesomeIcon.ClipboardList,
                    "去添加订单",
                    "plan-empty",
                    FontAwesomeIcon.Plus))
            {
                ShowWorkspaceTab(WorkspaceOrders);
            }

            return;
        }

        using (LuminScope.Disabled(planLocked))
        {
            var wide = LuminTheme.ToDesign(ImGui.GetContentRegionAvail().X) >= 760f;
            if (wide)
                DrawOrderTableWide();
            else
                DrawOrderTableNarrow();
        }
    }

    private void DrawOrderTableWide()
    {
        var changed = false;
        var deleteIndex = -1;
        var moveFrom = -1;
        var moveTo = -1;
        var rowHeight = ImGui.GetFrameHeight() + LuminTheme.S(12);
        var columns = new[]
        {
            LuminColumn.Fill("物品", 2.2f),
            LuminColumn.Fixed("来源", 118),
            LuminColumn.Fixed("数量", 132),
            LuminColumn.Fixed("品质", 92),
            LuminColumn.Fixed("补到库存", 66),
            LuminColumn.Fixed("配方", 176),
            LuminColumn.Fixed("##actions", 96),
        };
        if (!LuminTable.Begin("##orderTable", columns))
            return;

        for (var index = 0; index < _orders.Count; index++)
        {
            var order = _orders[index];
            var item = _itemCatalog.Find(order.ItemId);
            using var id = LuminScope.Id(index);
            LuminTable.PlainRow(rowHeight);

            ImGui.TableSetColumnIndex(0);
            DrawOrderNameCell(order, item, ref changed);

            ImGui.TableNextColumn();
            if (item == null)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(LuminPalette.ToneText(LuminTone.Bad), "未知物品");
            }
            else
            {
                var source = order.SourceIntent;
                ImGui.SetNextItemWidth(-1);
                if (DrawSourceCombo("##source", ref source, item, shortPreview: true))
                {
                    order.SourceIntent = source;
                    NormalizeSourceSettings(order, source, item);
                    changed = true;
                }
            }

            ImGui.TableNextColumn();
            var quantity = order.Quantity;
            if (LuminInputs.QuantityStepper("qty", ref quantity, QuantityPolicy.OrderMinimum, QuantityPolicy.OrderMaximum, 52f))
            {
                order.Quantity = quantity;
                changed = true;
            }

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(-1);
            if (DrawOrderQualityCombo(order, item))
                changed = true;

            ImGui.TableNextColumn();
            if (DrawOrderRestockCheckbox(order, centered: true))
                changed = true;

            ImGui.TableNextColumn();
            if (DrawOrderRecipeSelector(order))
                changed = true;

            ImGui.TableNextColumn();
            DrawOrderRowActions(index, ref deleteIndex, ref moveFrom, ref moveTo, false);
        }

        LuminTable.End();
        ApplyOrderTableEdits(changed, deleteIndex, moveFrom, moveTo);
    }

    private void DrawOrderTableNarrow()
    {
        var changed = false;
        var deleteIndex = -1;
        var moveFrom = -1;
        var moveTo = -1;
        var rowHeight = ImGui.GetFrameHeight() + LuminTheme.S(12);
        var columns = new[]
        {
            LuminColumn.Fill("物品"),
            LuminColumn.Fixed("数量", 120),
            LuminColumn.Fixed("##actions", 124),
        };
        if (_editingOrderIndex >= _orders.Count)
            _editingOrderIndex = -1;

        if (LuminTable.Begin("##orderTableCompact", columns))
        {
            for (var index = 0; index < _orders.Count; index++)
            {
                var order = _orders[index];
                var item = _itemCatalog.Find(order.ItemId);
                using var id = LuminScope.Id(index);
                if (LuminTable.Row("order", rowHeight, index == _editingOrderIndex))
                    _editingOrderIndex = index == _editingOrderIndex ? -1 : index;

                DrawOrderNameCell(order, item, ref changed, summary: true);

                ImGui.TableNextColumn();
                var quantity = order.Quantity;
                if (LuminInputs.QuantityStepper("qty", ref quantity, QuantityPolicy.OrderMinimum, QuantityPolicy.OrderMaximum, 44f))
                {
                    order.Quantity = quantity;
                    changed = true;
                }

                ImGui.TableNextColumn();
                DrawOrderRowActions(index, ref deleteIndex, ref moveFrom, ref moveTo, true);
            }

            LuminTable.End();
        }

        if (_editingOrderIndex >= 0 && _editingOrderIndex < _orders.Count)
        {
            var order = _orders[_editingOrderIndex];
            var item = _itemCatalog.Find(order.ItemId);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            using (LuminLayout.Card("order-row-editor", fill: LuminPalette.Mix(LuminTheme.Card, LuminTheme.Widget, 0.45f), border: LuminPalette.WithAlpha(LuminTheme.Accent, 0.35f)))
            using (LuminScope.Id(_editingOrderIndex))
            {
                LuminLayout.CardTitle($"编辑：{order.Name}", FontAwesomeIcon.Pen);
                if (item != null)
                {
                    LuminLayout.FormRow("来源", FormLabelWidth);
                    var source = order.SourceIntent;
                    ImGui.SetNextItemWidth(MathF.Min(LuminTheme.S(260), ImGui.GetContentRegionAvail().X));
                    if (DrawSourceCombo("##source", ref source, item))
                    {
                        order.SourceIntent = source;
                        NormalizeSourceSettings(order, source, item);
                        changed = true;
                    }
                }

                LuminLayout.FormRow("品质", FormLabelWidth);
                ImGui.SetNextItemWidth(LuminTheme.S(140));
                if (DrawOrderQualityCombo(order, item))
                    changed = true;

                LuminLayout.FormRow("补到库存", FormLabelWidth, "勾选后数量表示目标库存总数，只补足差额。");
                if (DrawOrderRestockCheckbox(order))
                    changed = true;

                LuminLayout.FormRow("配方", FormLabelWidth);
                ImGui.SetNextItemWidth(MathF.Min(LuminTheme.S(300), ImGui.GetContentRegionAvail().X));
                if (DrawOrderRecipeSelector(order))
                    changed = true;
            }
        }

        ApplyOrderTableEdits(changed, deleteIndex, moveFrom, moveTo);
    }

    private void DrawOrderNameCell(OrderDraft order, ItemCatalogEntry? item, ref bool changed, bool summary = false)
    {
        var iconSize = LuminTheme.S(24);
        var top = ImGui.GetCursorPosY();
        ImGui.SetCursorPosY(top + (ImGui.GetFrameHeight() - iconSize) * 0.5f);
        DrawItemIcon(item?.IconId ?? 0, iconSize, order.Hq);
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.SetCursorPosY(top);
        ImGui.AlignTextToFramePadding();
        var name = string.IsNullOrWhiteSpace(order.Name) ? item?.Name ?? $"物品 #{order.ItemId}" : order.Name;
        var chips = summary ? SummaryChipsWidth(order) : 0f;
        LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, name, MathF.Max(LuminTheme.S(40), ImGui.GetContentRegionAvail().X - chips));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"{name}\nItemId {order.ItemId}");

        if (summary)
        {
            ImGui.SameLine(0, LuminTheme.S(6));
            var drawList = ImGui.GetWindowDrawList();
            var pos = ImGui.GetCursorScreenPos();
            var chipHeight = ImGui.GetTextLineHeight() + LuminTheme.S(2);
            var y = pos.Y + (ImGui.GetFrameHeight() - chipHeight) * 0.5f;
            var x = pos.X;
            x += LuminFeedback.ChipAt(drawList, new Vector2(x, y), UiText.SourceIntentShort(order.SourceIntent), LuminTone.Neutral, null, chipHeight) + LuminTheme.S(4);
            if (order.Hq || order.Collectable)
                x += LuminFeedback.ChipAt(drawList, new Vector2(x, y), order.Hq ? "HQ" : "收藏品", LuminTone.Accent, null, chipHeight) + LuminTheme.S(4);
            if (order.SkipIfEnough)
                x += LuminFeedback.ChipAt(drawList, new Vector2(x, y), "补库存", LuminTone.Info, null, chipHeight) + LuminTheme.S(4);
            ImGui.Dummy(new Vector2(MathF.Max(0, x - pos.X), ImGui.GetFrameHeight()));
        }

        if (order.QuickSynth)
        {
            // Legacy orders may carry QuickSynth; there is no executor, so offer to turn it off.
            LuminFeedback.Chip("简易制作（暂不支持）", LuminTone.Warn, FontAwesomeIcon.ExclamationTriangle, "简易制作没有执行器，执行时会被拒绝。");
            ImGui.SameLine(0, LuminTheme.S(6));
            if (LuminButtons.Link("quick-off", "关闭"))
            {
                order.QuickSynth = false;
                changed = true;
            }
        }
    }

    private static float SummaryChipsWidth(OrderDraft order)
    {
        var width = LuminFeedback.ChipWidth(UiText.SourceIntentShort(order.SourceIntent)) + LuminTheme.S(10);
        if (order.Hq || order.Collectable)
            width += LuminFeedback.ChipWidth(order.Hq ? "HQ" : "收藏品") + LuminTheme.S(4);
        if (order.SkipIfEnough)
            width += LuminFeedback.ChipWidth("补库存") + LuminTheme.S(4);
        return width;
    }

    /// <summary>
    /// NQ / HQ / 收藏品 as one combo with the same exclusivity rules the separate checkboxes
    /// enforced: HQ clears 收藏品; 收藏品 clears HQ and 补到库存; collectable gathering is
    /// forced on by item data and cannot be switched off.
    /// </summary>
    private bool DrawOrderQualityCombo(OrderDraft order, ItemCatalogEntry? item)
    {
        var changed = false;
        var forceCollectableGather = order.SourceIntent == OrderSourceIntent.Gather
            && item?.IsGatherable == true
            && item.IsFish == false
            && item.IsCollectable;
        if (forceCollectableGather && !order.Collectable)
        {
            order.Collectable = true;
            order.SkipIfEnough = false;
            changed = true;
        }

        var canHq = CanRequestCraftQuality(order) || order.Hq;
        var canCollectable = !forceCollectableGather && (CanRequestCollectable(order) || order.Collectable);
        var current = order.Hq ? 1 : order.Collectable ? 2 : 0;
        using (LuminScope.Disabled(forceCollectableGather))
        {
            if (ImGui.BeginCombo("##quality", QualityLabels[current]))
            {
                for (var q = 0; q < QualityLabels.Length; q++)
                {
                    var allowed = q switch
                    {
                        1 => canHq,
                        2 => canCollectable,
                        _ => true,
                    };
                    using (LuminScope.Disabled(!allowed))
                    {
                        if (ImGui.Selectable(QualityLabels[q], q == current) && allowed && q != current)
                        {
                            switch (q)
                            {
                                case 1:
                                    order.Hq = true;
                                    order.Collectable = false;
                                    order.QuickSynth = false;
                                    break;
                                case 2:
                                    order.Collectable = true;
                                    order.Hq = false;
                                    order.QuickSynth = false;
                                    order.SkipIfEnough = false;
                                    break;
                                default:
                                    order.Hq = false;
                                    order.Collectable = false;
                                    break;
                            }

                            changed = true;
                        }
                    }

                    if (!allowed && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                        ImGui.SetTooltip(q == 1 ? "当前来源或物品不支持 HQ；请切换到可制作来源后再启用。" : "当前来源或物品不支持收藏品。");
                }

                ImGui.EndCombo();
            }
        }

        if (forceCollectableGather && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("该物品由游戏数据标记为收藏品采集，不能关闭此选项。");
        return changed;
    }

    private static bool DrawOrderRestockCheckbox(OrderDraft order, bool centered = false)
    {
        var skip = order.SkipIfEnough;
        var disableSkip = order.Collectable && !skip;
        var changed = false;
        if (centered)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0, (ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight()) * 0.5f));
        using (LuminScope.Disabled(disableSkip))
        {
            if (ImGui.Checkbox("##skip", ref skip))
            {
                order.SkipIfEnough = skip;
                changed = true;
            }
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(disableSkip
                ? "收藏品不使用库存抵扣，不能补到库存。"
                : "勾选后数量表示目标库存总数，只补足差额；不勾选则本次新增。");
        return changed;
    }

    private void DrawOrderRowActions(int index, ref int deleteIndex, ref int moveFrom, ref int moveTo, bool withEdit)
    {
        var side = ImGui.GetFrameHeight();
        if (withEdit)
        {
            if (LuminButtons.IconButton("edit", FontAwesomeIcon.Pen, index == _editingOrderIndex ? "收起编辑" : "编辑来源、品质和配方", LuminButtonKind.Ghost, size: side))
                _editingOrderIndex = index == _editingOrderIndex ? -1 : index;
            ImGui.SameLine(0, LuminTheme.S(2));
        }

        if (LuminButtons.IconButton("up", FontAwesomeIcon.ArrowUp, "上移", LuminButtonKind.Ghost, ListReorderPolicy.CanMoveUp(index, _orders.Count), side, "已经是第一项"))
        {
            moveFrom = index;
            moveTo = index - 1;
        }

        ImGui.SameLine(0, LuminTheme.S(2));
        if (LuminButtons.IconButton("down", FontAwesomeIcon.ArrowDown, "下移", LuminButtonKind.Ghost, ListReorderPolicy.CanMoveDown(index, _orders.Count), side, "已经是最后一项"))
        {
            moveFrom = index;
            moveTo = index + 1;
        }

        ImGui.SameLine(0, LuminTheme.S(2));
        if (LuminButtons.IconButton("delete", FontAwesomeIcon.TrashAlt, "删除（可撤销）", LuminButtonKind.Ghost, size: side))
            deleteIndex = index;
    }

    private void ApplyOrderTableEdits(bool changed, int deleteIndex, int moveFrom, int moveTo)
    {
        if (deleteIndex >= 0 && deleteIndex < _orders.Count)
        {
            var removed = _orders[deleteIndex];
            _orderUndo.Capture(_orders, $"恢复「{removed.Name}」", MonotonicClock.UtcNowOffset);
            _orders.RemoveAt(deleteIndex);
            if (_editingOrderIndex == deleteIndex)
                _editingOrderIndex = -1;
            else if (_editingOrderIndex > deleteIndex)
                _editingOrderIndex--;
            RebuildJson();
            SyncQuickDraftFromOrders();
            LuminShell.ToastShow($"已删除「{removed.Name}」，可点“撤销”恢复", LuminShell.ToastKind.Info);
            return;
        }

        if (moveFrom >= 0 && ListReorderPolicy.Move(_orders, moveFrom, moveTo))
        {
            if (_editingOrderIndex == moveFrom)
                _editingOrderIndex = moveTo;
            else if (_editingOrderIndex == moveTo)
                _editingOrderIndex = moveFrom;
            changed = true;
        }

        if (changed)
        {
            _orderUndo.Invalidate();
            RebuildJson();
            SyncQuickDraftFromOrders();
        }
    }

    private void ClearOrders()
    {
        _orderUndo.Capture(_orders, $"恢复清空前的 {_orders.Count} 项订单", MonotonicClock.UtcNowOffset);
        _orders.Clear();
        _editingOrderIndex = -1;
        _lastResult = null;
        RebuildJson();
        LuminShell.ToastShow("已清空批量订单，可点“撤销”恢复", LuminShell.ToastKind.Info);
    }

    private void UndoOrderEdit()
    {
        if (!_orderUndo.TryUndo(_orders, MonotonicClock.UtcNowOffset))
            return;
        _editingOrderIndex = -1;
        RebuildJson();
        SyncQuickDraftFromOrders();
        _statusMessage = "已撤销对批量订单的修改。";
        LuminShell.ToastShow("已恢复", LuminShell.ToastKind.Success);
    }

    private bool DrawOrderRecipeSelector(OrderDraft order)
    {
        if (order.SourceIntent is OrderSourceIntent.Gather or OrderSourceIntent.Fisher or OrderSourceIntent.Purchase)
        {
            if (!order.PreferredRecipeId.HasValue)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(LuminTheme.TextMuted, order.SourceIntent switch
                {
                    OrderSourceIntent.Fisher => "钓鱼/刺鱼",
                    OrderSourceIntent.Gather => "采集",
                    _ => "购买/交换",
                });
                return false;
            }

            return DrawInvalidRecipe(order, "##invalidGatherRecipe");
        }

        var selection = GetRecipeSelection(order);
        var candidates = selection.Candidates;
        if (candidates.Count == 0)
        {
            if (!order.PreferredRecipeId.HasValue)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextColored(LuminTheme.TextMuted, order.PreferredClassJobId.HasValue
                    ? $"{UiText.CraftJob(order.PreferredClassJobId.Value)}无配方"
                    : "采集");
                return false;
            }

            return DrawInvalidRecipe(order, "##invalidRecipe");
        }

        var selected = selection.Selected;
        var preview = selection.Preview;
        var changed = false;
        ImGui.SetNextItemWidth(-1);
        if (ImGui.BeginCombo("##orderRecipe", preview))
        {
            var automatic = !order.PreferredRecipeId.HasValue;
            if (ImGui.Selectable("自动选择", automatic))
            {
                order.PreferredRecipeId = null;
                changed = true;
            }

            if (automatic)
                ImGui.SetItemDefaultFocus();

            foreach (var recipe in candidates)
            {
                var isSelected = recipe.RecipeId == order.PreferredRecipeId;
                if (ImGui.Selectable($"{FormatRecipe(recipe)}##orderRecipe{recipe.RecipeId}", isSelected))
                {
                    order.PreferredRecipeId = recipe.RecipeId;
                    changed = true;
                }

                if (isSelected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        if (selected != null && ImGui.IsItemHovered())
            ImGui.SetTooltip(FormatRecipe(selected));
        return changed;
    }

    private sealed record RecipeSelection(List<CraftRecipe> Candidates, CraftRecipe? Selected, string Preview);

    // Per-row recipe candidates and combo preview, keyed on the inputs that decide them. Recipe
    // data never changes once loaded; entries are not kept while it is still loading.
    private readonly Dictionary<(uint ItemId, uint? ClassJobId, uint? RecipeId), RecipeSelection> _recipeSelectionCache = new();

    private RecipeSelection GetRecipeSelection(OrderDraft order)
    {
        var key = (order.ItemId, order.PreferredClassJobId, order.PreferredRecipeId);
        var ready = _host.IsRecipeDataReady;
        if (!ready)
            _recipeSelectionCache.Clear();
        else if (_recipeSelectionCache.TryGetValue(key, out var cached))
            return cached;

        var candidates = _recipeProvider.FindRecipes(order.ItemId)
            .Where(recipe => !order.PreferredClassJobId.HasValue
                || recipe.ClassJobId == order.PreferredClassJobId.Value)
            .ToList();
        var selected = candidates.FirstOrDefault(recipe => recipe.RecipeId == order.PreferredRecipeId);
        var preview = selected != null
            ? FormatRecipe(selected)
            : order.PreferredRecipeId.HasValue
                ? $"无效配方 #{order.PreferredRecipeId.Value}"
                : "自动选择";
        var selection = new RecipeSelection(candidates, selected, preview);
        if (ready)
        {
            if (_recipeSelectionCache.Count >= 512)
                _recipeSelectionCache.Clear();
            _recipeSelectionCache[key] = selection;
        }

        return selection;
    }

    private static bool DrawInvalidRecipe(OrderDraft order, string resetId)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(LuminPalette.ToneText(LuminTone.Bad), $"无效配方 #{order.PreferredRecipeId!.Value}");
        ImGui.SameLine(0, LuminTheme.S(6));
        if (!LuminButtons.Link(resetId, "重置"))
            return false;
        order.PreferredRecipeId = null;
        return true;
    }
}
