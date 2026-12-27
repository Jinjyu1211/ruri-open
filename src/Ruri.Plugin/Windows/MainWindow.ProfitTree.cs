using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Models;
using Ruri.Planning.Market;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 收益 · 思维图: an overview of product cards; opening one shows that product as a left-to-right
// mind map (boxes and bracket connectors) down to its raw materials, each box with its quantity,
// route and the gil its branch costs. Clicking a material picks its source through the same
// override path as the table.
public sealed partial class MainWindow
{
    private const int ProfitViewTree = 0;
    private const int ProfitViewTable = 1;
    private static readonly string[] ProfitViewLabels = ["思维图", "列表"];

    private int _profitMaterialView = ProfitViewTree;
    private (uint ItemId, bool Hq)? _profitFocus;
    private readonly HashSet<string> _profitCollapsed = new(StringComparer.Ordinal);
    private bool _profitPanning;

    private void DrawProfitTree(ProfitAnalysis result, bool locked)
    {
        var focused = _profitFocus is { } focus
            ? result.Tree.FirstOrDefault(n => n.ItemId == focus.ItemId && n.Hq == focus.Hq)
            : null;
        if (focused is null)
        {
            _profitFocus = null;
            DrawProfitOverview(result);
            return;
        }

        DrawProfitMindMap(focused, locked);
    }

    // ---- Overview: one card per product ------------------------------------------------

    private void DrawProfitOverview(ProfitAnalysis result)
    {
        LuminWidgets.Caption("点一件成品，查看它从原材料到成品的思维图。");
        LuminLayout.Gap(LuminTheme.SpaceXs);

        var available = ImGui.GetContentRegionAvail().X;
        var gap = LuminTheme.S(10);
        var columns = Math.Max(1, (int)((available + gap) / (LuminTheme.S(250) + gap)));
        var cardWidth = (available - gap * (columns - 1)) / columns;
        var cardHeight = LuminTheme.S(68);
        var drawList = ImGui.GetWindowDrawList();
        for (var i = 0; i < result.Tree.Count; i++)
        {
            if (i % columns != 0)
                ImGui.SameLine(0, gap);
            else if (i > 0)
                ImGui.Dummy(new Vector2(0, gap - ImGui.GetStyle().ItemSpacing.Y));

            var node = result.Tree[i];
            using var id = LuminScope.Id($"card-{i}");
            var min = ImGui.GetCursorScreenPos();
            var max = min + new Vector2(cardWidth, cardHeight);
            if (ImGui.InvisibleButton("##card", new Vector2(cardWidth, cardHeight)))
                _profitFocus = (node.ItemId, node.Hq);
            var hovered = ImGui.IsItemHovered();
            if (hovered)
                ImGui.SetTooltip("查看思维图");

            var rounding = LuminTheme.S(LuminTheme.RadiusMd);
            LuminDraw.RectFilled(drawList, min, max, LuminTheme.Col(hovered ? LuminTheme.WidgetHover : LuminTheme.Widget), rounding);
            LuminDraw.Rect(drawList, min, max, LuminTheme.Col(hovered ? LuminPalette.Tone(LuminTone.Accent) : LuminTheme.Border, hovered ? 0.6f : 1f), rounding, 1f);

            var item = _itemCatalog.Find(node.ItemId);
            var pad = LuminTheme.S(10);
            var iconSize = LuminTheme.S(36);
            DrawItemIconAt(item?.IconId ?? 0, iconSize, new Vector2(min.X + pad, min.Y + (cardHeight - iconSize) * 0.5f), drawList, 1f, node.Hq);

            var chevron = FontAwesomeIcon.ChevronRight;
            var chevronSize = LuminIcons.Measure(chevron);
            LuminIcons.Draw(drawList, new Vector2(max.X - pad - chevronSize.X, min.Y + (cardHeight - chevronSize.Y) * 0.5f), LuminTheme.Col(LuminTheme.TextMuted), chevron);

            var textX = min.X + pad + iconSize + LuminTheme.S(10);
            var textRoom = max.X - pad - chevronSize.X - LuminTheme.S(8) - textX;
            var line = ImGui.GetTextLineHeight();
            var top = min.Y + (cardHeight - line * 2 - LuminTheme.S(6)) * 0.5f;
            var title = $"{item?.Name ?? $"物品 {node.ItemId}"}{(node.Hq ? " HQ" : string.Empty)} ×{node.Quantity:N0}";
            drawList.AddText(new Vector2(textX, top), LuminTheme.Col(LuminTheme.TextPrimary), LuminWidgets.Ellipsize(title, textRoom));
            drawList.AddText(new Vector2(textX, top + line + LuminTheme.S(6)), LuminTheme.Col(ProfitNodeCostColor(node)), LuminWidgets.Ellipsize(ProfitNodeCostText(node), textRoom));
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("同一种材料被几件成品用到时，花费按各自用量分摊；加起来和上面的“材料花费”可能差一点。");
    }

    // ---- Detail: one product as a left-to-right mind map ------------------------------

    private void DrawProfitMindMap(ProfitTreeNode root, bool locked)
    {
        var prefix = $"{root.ItemId}-{root.Hq}:";
        if (LuminButtons.Button("profit-back", "返回", FontAwesomeIcon.ArrowLeft, LuminButtonKind.Secondary))
        {
            _profitFocus = null;
            return;
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("profit-expand", "全部展开", FontAwesomeIcon.Expand, LuminButtonKind.Secondary))
            _profitCollapsed.RemoveWhere(path => path.StartsWith(prefix, StringComparison.Ordinal));
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("profit-collapse", "全部收起", FontAwesomeIcon.Compress, LuminButtonKind.Secondary))
        {
            foreach (var path in MindMapLayout.CollapsiblePaths(root, static n => n.Children))
                _profitCollapsed.Add(prefix + path);
        }

        var boxWidth = LuminTheme.S(236);
        var boxHeight = LuminTheme.S(58);
        var columnGap = LuminTheme.S(48);
        var rowGap = LuminTheme.S(12);
        var layout = MindMapLayout.Layout(
            root,
            static n => n.Children,
            path => _profitCollapsed.Contains(prefix + path),
            boxWidth,
            boxHeight,
            columnGap,
            rowGap);

        LuminLayout.Gap(LuminTheme.SpaceXs);
        var padding = LuminTheme.S(16);
        var style = ImGui.GetStyle();
        var height = Math.Clamp(
            layout.Height + padding * 2 + style.WindowPadding.Y * 2 + style.ItemSpacing.Y + style.ScrollbarSize,
            LuminTheme.S(140),
            LuminTheme.S(640));
        using (LuminScope.Color(ImGuiCol.ChildBg, LuminTheme.Panel))
        {
            if (ImGui.BeginChild("##profit-map", new Vector2(-1, height), true, ImGuiWindowFlags.HorizontalScrollbar))
                DrawProfitMindMapCanvas(layout, prefix, padding, boxWidth, boxHeight, locked);
            ImGui.EndChild();
        }

        LuminWidgets.Caption("点材料改来源，改完自动重新计算；点方框右边的圆点展开 / 收起；按住空白处拖动可以移动画面。");
    }

    private void DrawProfitMindMapCanvas(MindMapLayoutResult<ProfitTreeNode> layout, string prefix, float padding, float boxWidth, float boxHeight, bool locked)
    {
        var origin = ImGui.GetCursorScreenPos() + new Vector2(padding, padding);
        var drawList = ImGui.GetWindowDrawList();
        var lineColor = LuminTheme.Col(LuminTheme.BorderStrong);
        var thickness = MathF.Max(1.5f, LuminTheme.S(2) * 0.75f);
        var knobRadius = LuminTheme.S(9);
        var byPath = layout.Boxes.ToDictionary(static b => b.Path, StringComparer.Ordinal);

        // Connectors: parent's right edge → fork column → bracket → each child's left edge.
        foreach (var group in layout.Boxes.Where(static b => b.ParentPath is not null).GroupBy(static b => b.ParentPath!))
        {
            var parent = byPath[group.Key];
            if (parent.Collapsed)
                continue;
            // Starts under the knob (drawn later on top) and forks halfway across the column gap.
            var start = origin + new Vector2(parent.X + boxWidth, parent.Y + boxHeight * 0.5f);
            var forkX = origin.X + parent.X + boxWidth + (group.First().X - parent.X - boxWidth) * 0.5f + knobRadius;
            var top = float.MaxValue;
            var bottom = float.MinValue;
            LuminDraw.Line(drawList, start, new Vector2(forkX, start.Y), lineColor, thickness);
            foreach (var child in group)
            {
                var y = origin.Y + child.Y + boxHeight * 0.5f;
                top = MathF.Min(top, y);
                bottom = MathF.Max(bottom, y);
                LuminDraw.Line(drawList, new Vector2(forkX, y), new Vector2(origin.X + child.X, y), lineColor, thickness);
            }

            LuminDraw.Line(drawList, new Vector2(forkX, MathF.Min(top, start.Y)), new Vector2(forkX, MathF.Max(bottom, start.Y)), lineColor, thickness);
        }

        foreach (var box in layout.Boxes)
            DrawProfitMindMapBox(box, prefix, origin, boxWidth, boxHeight, knobRadius, locked);

        // Content size for the scrollbars, then drag-to-pan on empty space.
        ImGui.SetCursorScreenPos(origin - new Vector2(padding, padding));
        ImGui.Dummy(new Vector2(layout.Width + padding * 2 + knobRadius * 2, layout.Height + padding * 2));
        if (ImGui.IsWindowHovered() && !ImGui.IsAnyItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            _profitPanning = true;
        if (_profitPanning)
        {
            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                _profitPanning = false;
            }
            else
            {
                var delta = ImGui.GetIO().MouseDelta;
                ImGui.SetScrollX(ImGui.GetScrollX() - delta.X);
                ImGui.SetScrollY(ImGui.GetScrollY() - delta.Y);
                ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeAll);
            }
        }
    }

    private void DrawProfitMindMapBox(MindMapBox<ProfitTreeNode> box, string prefix, Vector2 origin, float boxWidth, float boxHeight, float knobRadius, bool locked)
    {
        var node = box.Node;
        using var id = LuminScope.Id(box.Path);
        var drawList = ImGui.GetWindowDrawList();
        var min = origin + new Vector2(box.X, box.Y);
        var max = min + new Vector2(boxWidth, boxHeight);

        var options = ChoosableSources(node.ItemId, node.Options);
        var choosable = !node.IsProduct && (options.Craft || options.Gather || options.Vendor);
        ImGui.SetCursorScreenPos(min);
        var clicked = ImGui.InvisibleButton("##box", new Vector2(boxWidth, boxHeight));
        var hovered = ImGui.IsItemHovered();
        if (clicked && choosable && !locked)
            ImGui.OpenPopup("##profit-node-source");

        var item = _itemCatalog.Find(node.ItemId);
        var name = item?.Name ?? $"物品 {node.ItemId}";
        if (hovered)
            ImGui.SetTooltip(ProfitNodeTooltip(node, name, choosable, locked));

        var buyCheaper = ProfitBuyIsCheaper(node);
        var fill = node.IsProduct
            ? LuminPalette.Soft(LuminTone.Accent, 0.18f, LuminTheme.Card)
            : hovered && choosable && !locked ? LuminTheme.WidgetHover : LuminTheme.Card;
        var border = node.IsProduct ? LuminPalette.Tone(LuminTone.Accent)
            : buyCheaper ? LuminPalette.Tone(LuminTone.Warn)
            : hovered && choosable && !locked ? LuminPalette.Tone(LuminTone.Accent)
            : LuminTheme.BorderStrong;
        var rounding = LuminTheme.S(LuminTheme.RadiusMd);
        LuminDraw.RectFilled(drawList, min, max, LuminTheme.Col(fill), rounding);
        LuminDraw.Rect(drawList, min, max, LuminTheme.Col(border, node.IsProduct || buyCheaper ? 0.7f : 1f), rounding, node.IsProduct ? 1.5f : 1f);

        // Line 1: icon + name. Line 2: route chip, quantity, cost on the right.
        var pad = LuminTheme.S(8);
        var line = ImGui.GetTextLineHeight();
        var iconSize = LuminTheme.S(26);
        DrawItemIconAt(item?.IconId ?? 0, iconSize, new Vector2(min.X + pad, min.Y + (boxHeight - iconSize) * 0.5f), drawList, 1f, node.Hq);
        var textX = min.X + pad + iconSize + LuminTheme.S(8);
        var textRoom = max.X - pad - textX;
        var top = min.Y + (boxHeight - line * 2 - LuminTheme.S(6)) * 0.5f;
        var title = node.Hq ? $"{name} HQ" : name;
        drawList.AddText(new Vector2(textX, top), LuminTheme.Col(LuminTheme.TextPrimary), LuminWidgets.Ellipsize(title, textRoom));

        var secondY = top + line + LuminTheme.S(6);
        var chipHeight = line + LuminTheme.S(2);
        var x = textX;
        if (!node.IsProduct)
        {
            var (chipText, chipTone) = ProfitNodeChip(node);
            var chipIcon = node.Overridden ? FontAwesomeIcon.Thumbtack : (FontAwesomeIcon?)null;
            x += LuminFeedback.ChipAt(drawList, new Vector2(x, secondY + (line - chipHeight) * 0.5f), chipText, chipTone, chipIcon, chipHeight) + LuminTheme.S(6);
        }

        var quantity = node.Crafts > 0 ? $"×{node.Quantity:N0} 做{node.Crafts:N0}次" : $"×{node.Quantity:N0}";
        var cost = node.IsProduct ? ProfitNodeProfitText(node) : ProfitNodeCostText(node);
        var costWidth = ImGui.CalcTextSize(cost).X;
        var costX = max.X - pad - costWidth;
        drawList.AddText(new Vector2(costX, secondY), LuminTheme.Col(ProfitNodeCostColor(node)), cost);
        var quantityRoom = costX - LuminTheme.S(6) - x;
        if (quantityRoom > LuminTheme.S(16))
            drawList.AddText(new Vector2(x, secondY), LuminTheme.Col(LuminTheme.TextMuted), LuminWidgets.Ellipsize(quantity, quantityRoom));

        if (buyCheaper)
        {
            const string hint = "买更省";
            var hintHeight = line + LuminTheme.S(2);
            var hintWidth = LuminFeedback.ChipWidth(hint);
            LuminFeedback.ChipAt(drawList, new Vector2(max.X - hintWidth - pad, min.Y - hintHeight * 0.5f), hint, LuminTone.Warn, null, hintHeight);
        }

        // Expand / collapse knob on the right edge, where the connector starts.
        if (box.HasChildren && box.Depth > 0)
        {
            var center = new Vector2(max.X + knobRadius, min.Y + boxHeight * 0.5f);
            ImGui.SetCursorScreenPos(center - new Vector2(knobRadius, knobRadius));
            if (ImGui.InvisibleButton("##knob", new Vector2(knobRadius * 2, knobRadius * 2)))
            {
                if (!_profitCollapsed.Remove(prefix + box.Path))
                    _profitCollapsed.Add(prefix + box.Path);
            }

            var knobHovered = ImGui.IsItemHovered();
            if (knobHovered)
                ImGui.SetTooltip(box.Collapsed ? $"展开（{node.Children.Count} 项）" : "收起");
            LuminDraw.CircleFilled(drawList, center, knobRadius, LuminTheme.Col(knobHovered ? LuminTheme.WidgetHover : LuminTheme.Widget));
            LuminDraw.Circle(drawList, center, knobRadius, LuminTheme.Col(LuminTheme.BorderStrong), 1f);
            var knobMin = center - new Vector2(knobRadius, knobRadius);
            var knobMax = center + new Vector2(knobRadius, knobRadius);
            if (box.Collapsed)
                LuminDraw.TextClipped(drawList, knobMin, knobMax, LuminTheme.Col(LuminTheme.TextSecondary), $"{node.Children.Count}", new Vector2(0.5f, 0.5f));
            else
                LuminIcons.DrawCentered(drawList, knobMin, knobMax, LuminTheme.Col(LuminTheme.TextSecondary), FontAwesomeIcon.Minus);
        }
        else if (box.HasChildren)
        {
            // The root is always open; its connector starts from a plain dot.
            LuminDraw.CircleFilled(drawList, new Vector2(max.X + knobRadius, min.Y + boxHeight * 0.5f), LuminTheme.S(3), LuminTheme.Col(LuminTheme.BorderStrong));
        }

        DrawProfitNodeSourcePopup(node, name, options);
    }

    private void DrawProfitNodeSourcePopup(ProfitTreeNode node, string name, MaterialSourceOptions options)
    {
        if (!ImGui.BeginPopup("##profit-node-source"))
            return;

        ImGui.TextColored(LuminTheme.TextPrimary, $"{name} 从哪来");
        ImGui.Separator();
        if (ImGui.Selectable("自动", !node.Overridden))
            SetMaterialSource(node.ItemId, null);
        if (options.Vendor && ImGui.Selectable(VendorChoiceLabel(node.ItemId), node.Pinned == MaterialSourceType.Vendor))
            SetMaterialSource(node.ItemId, MaterialSourceType.Vendor);
        if (options.Market && ImGui.Selectable("购买", node.Pinned == MaterialSourceType.MarketBoard))
            SetMaterialSource(node.ItemId, MaterialSourceType.MarketBoard);
        if (options.Craft && ImGui.Selectable(MaterialSourceChoice(MaterialSourceType.Craft), node.Pinned == MaterialSourceType.Craft))
            SetMaterialSource(node.ItemId, MaterialSourceType.Craft);
        if (options.Craft && ImGui.Selectable(MaterialSourceChoice(MaterialSourceType.GatherThenCraft), node.Pinned == MaterialSourceType.GatherThenCraft))
            SetMaterialSource(node.ItemId, MaterialSourceType.GatherThenCraft);
        if (options.Gather && ImGui.Selectable("采集", node.Pinned == MaterialSourceType.Gather))
            SetMaterialSource(node.ItemId, MaterialSourceType.Gather);
        if (node.BuyValue is { } buy)
        {
            ImGui.Separator();
            ImGui.TextColored(LuminTheme.TextMuted, $"全部从交易板买约 {buy:N0}");
        }

        ImGui.EndPopup();
    }

    /// <summary>Sources the picker offers: crystals are never gathered (the importer drops that pin).</summary>
    private static MaterialSourceOptions ChoosableSources(uint itemId, MaterialSourceOptions options)
        => IsCrystal(itemId) ? options with { Gather = false } : options;

    private static bool IsCrystal(uint itemId) => itemId is >= 2 and <= 19;

    private static (string Text, LuminTone Tone) ProfitNodeChip(ProfitTreeNode node)
    {
        if (node.IsProduct)
            return ("成品", LuminTone.Accent);
        if (node.Source == MaterialSourceType.Craft && node.Pinned == MaterialSourceType.GatherThenCraft)
            return ("采集后制作", LuminTone.Accent);
        return node.Source switch
        {
            MaterialSourceType.MarketBoard => ("购买", LuminTone.Info),
            MaterialSourceType.Vendor => ("NPC", LuminTone.Info),
            MaterialSourceType.Gather => ("采集", LuminTone.Good),
            MaterialSourceType.Craft => ("制作", LuminTone.Accent),
            _ => ("背包已有", LuminTone.Neutral),
        };
    }

    private static string ProfitCostAmount(ProfitTreeNode node)
        => node.Cost == 0 && !node.CostIncomplete ? "不花钱" : $"{node.Cost:N0}{(node.CostIncomplete ? "+" : string.Empty)}";

    /// <summary>Overview card line: sale, cost and profit of a product.</summary>
    private static string ProfitNodeCostText(ProfitTreeNode node)
    {
        if (!node.IsProduct || node.RevenueAfterTax is not { } revenue)
            return ProfitCostAmount(node);
        return $"卖 {revenue:N0} · 花 {ProfitCostAmount(node)} · 赚 {revenue - node.Cost:N0}";
    }

    /// <summary>Mind-map root line: just the profit (sale and cost are in the tooltip).</summary>
    private static string ProfitNodeProfitText(ProfitTreeNode node)
        => node.RevenueAfterTax is { } revenue ? $"赚 {revenue - node.Cost:N0}" : $"花 {ProfitCostAmount(node)}";

    private static Vector4 ProfitNodeCostColor(ProfitTreeNode node)
    {
        if (node.IsProduct && node.RevenueAfterTax is { } revenue)
        {
            var profit = revenue - node.Cost;
            return LuminPalette.ToneText(profit > 0 ? LuminTone.Good : profit < 0 ? LuminTone.Bad : LuminTone.Neutral);
        }

        return node.Cost == 0 && !node.CostIncomplete ? LuminTheme.TextMuted : LuminTheme.TextPrimary;
    }

    /// <summary>A crafted (or gathered-and-crafted) branch costs more than buying the item outright.</summary>
    private static bool ProfitBuyIsCheaper(ProfitTreeNode node)
        => !node.IsProduct
            && node.Source == MaterialSourceType.Craft
            && node.Options.Market
            && node.BuyValue is { } buy
            && buy < node.Cost;

    private static string ProfitNodeTooltip(ProfitTreeNode node, string name, bool choosable, bool locked)
    {
        var lines = new List<string> { $"{name}{(node.Hq ? "（HQ）" : string.Empty)} ×{node.Quantity:N0}" };
        if (node.Crafts > 0)
            lines.Add($"制作 {node.Crafts:N0} 次");
        lines.Add(node.Cost == 0 && !node.CostIncomplete ? "这一支不用花钱" : $"这一支要花 {node.Cost:N0}");
        if (node.CostIncomplete)
            lines.Add("有材料在交易板上没有挂单，实际会更多。");
        if (node.BuyValue is { } buy && !node.IsProduct)
            lines.Add($"全部从交易板买约 {buy:N0}");
        if (node.IsProduct && node.RevenueAfterTax is { } revenue)
            lines.Add($"税后售价 {revenue:N0}，赚 {revenue - node.Cost:N0}");
        if (node.IsProduct)
            lines.Add("成品按订单制作。");
        else if (locked)
            lines.Add("正在运行，暂时不能改来源。");
        else if (choosable)
            lines.Add("点一下改来源。");
        else
            lines.Add("只能购买。");
        return string.Join('\n', lines);
    }
}
