using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace Ruri.Ui.Lumin;

/// <summary>
/// Command buttons built on native ImGui buttons (mouse, keyboard navigation and focus
/// keep working) with an icon + label overlay. A disabled button always explains why
/// on hover through <c>disabledReason</c>.
/// </summary>
public static class LuminButtons
{
    private static float PaddingX => LuminTheme.S(12f);
    private static float IconGap => LuminTheme.S(7f);

    /// <summary>Natural width of a button with this label/icon at the current font.</summary>
    public static float Width(string label, FontAwesomeIcon? icon = null)
    {
        var text = string.IsNullOrEmpty(label) ? 0f : ImGui.CalcTextSize(label).X;
        var iconWidth = icon is { } i ? LuminIcons.Measure(i).X : 0f;
        var gap = text > 0 && iconWidth > 0 ? IconGap : 0f;
        return MathF.Ceiling(text + iconWidth + gap + PaddingX * 2f);
    }

    public static bool Button(
        string id,
        string label,
        FontAwesomeIcon? icon = null,
        LuminButtonKind kind = LuminButtonKind.Secondary,
        float? width = null,
        float? height = null,
        bool enabled = true,
        string? tooltip = null,
        string? disabledReason = null)
    {
        var size = new Vector2(
            width is > 0 ? width.Value : Width(label, icon),
            height is > 0 ? height.Value : LuminTheme.ButtonHeight);
        var palette = enabled ? LuminPalette.Current.Button(kind) : LuminPalette.Current.DisabledButton(kind);

        bool pressed;
        bool hovered;
        using (LuminScope.Style()
                   .Color(ImGuiCol.Button, palette.Fill)
                   .Color(ImGuiCol.ButtonHovered, palette.Hover)
                   .Color(ImGuiCol.ButtonActive, palette.Active)
                   .Color(ImGuiCol.Border, palette.Border)
                   .Var(ImGuiStyleVar.FrameBorderSize, palette.Border.W > 0 ? 1f : 0f))
        using (LuminScope.Disabled(!enabled))
        {
            pressed = ImGui.Button("##" + id, size) && enabled;
            hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        }

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var textColor = enabled ? palette.Text : LuminTheme.TextDisabled;
        DrawContent(ImGui.GetWindowDrawList(), min, max, label, icon, LuminTheme.Col(textColor));

        if (hovered)
        {
            var hint = !enabled && !string.IsNullOrWhiteSpace(disabledReason) ? disabledReason : tooltip;
            if (!string.IsNullOrWhiteSpace(hint))
                ImGui.SetTooltip(hint);
        }

        return pressed;
    }

    /// <summary>Square icon-only button; the tooltip is mandatory because there is no label.</summary>
    public static bool IconButton(
        string id,
        FontAwesomeIcon icon,
        string tooltip,
        LuminButtonKind kind = LuminButtonKind.Ghost,
        bool enabled = true,
        float? size = null,
        string? disabledReason = null)
    {
        var side = size is > 0 ? size.Value : ImGui.GetFrameHeight();
        if (!LuminFonts.TryGetIconFont(out _))
        {
            // Without the icon font fall back to a short text button so the action
            // stays reachable (offline harness without icons, font rebuild frame).
            return Button(id, tooltip.Length > 2 ? tooltip[..2] : tooltip, null, kind, null, side, enabled, tooltip, disabledReason);
        }

        return Button(id, string.Empty, icon, kind, side, side, enabled, tooltip, disabledReason);
    }

    /// <summary>Text-styled action (accent label, underline on hover) for inline "查看计划"-type links.</summary>
    public static bool Link(string id, string label, FontAwesomeIcon? icon = null)
    {
        var size = new Vector2(Width(label, icon) - PaddingX * 2f, ImGui.GetTextLineHeight());
        bool pressed;
        using (LuminScope.Style()
                   .Color(ImGuiCol.Button, LuminTheme.Transparent)
                   .Color(ImGuiCol.ButtonHovered, LuminTheme.Transparent)
                   .Color(ImGuiCol.ButtonActive, LuminTheme.Transparent)
                   .Var(ImGuiStyleVar.FramePadding, Vector2.Zero))
        {
            pressed = ImGui.Button("##" + id, size);
        }

        var hovered = ImGui.IsItemHovered();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var color = LuminTheme.Col(hovered ? LuminTheme.AccentHover : LuminTheme.Accent);
        var x = min.X;
        if (icon is { } i)
        {
            var iconSize = LuminIcons.Measure(i);
            LuminIcons.Draw(drawList, new Vector2(x, min.Y + (max.Y - min.Y - iconSize.Y) * 0.5f), color, i);
            x += iconSize.X + (iconSize.X > 0 ? IconGap : 0f);
        }

        drawList.AddText(new Vector2(x, min.Y), color, label);
        if (hovered)
        {
            var y = MathF.Floor(max.Y) - 0.5f;
            drawList.AddLine(new Vector2(x, y), new Vector2(max.X, y), color, 1f);
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        return pressed;
    }

    private static void DrawContent(
        ImDrawListPtr drawList, Vector2 min, Vector2 max, string label, FontAwesomeIcon? icon, uint color)
    {
        var textSize = string.IsNullOrEmpty(label) ? Vector2.Zero : ImGui.CalcTextSize(label);
        var iconSize = icon is { } i ? LuminIcons.Measure(i) : Vector2.Zero;
        var gap = textSize.X > 0 && iconSize.X > 0 ? IconGap : 0f;
        var contentWidth = textSize.X + iconSize.X + gap;
        var available = max.X - min.X;

        // Clip to the button so a label wider than a constrained button never bleeds out.
        drawList.PushClipRect(min, max, true);
        var x = contentWidth <= available - PaddingX * 2f
            ? MathF.Round(min.X + (available - contentWidth) * 0.5f)
            : min.X + MathF.Min(PaddingX, MathF.Max(0f, (available - contentWidth) * 0.5f));
        if (icon is { } glyph && iconSize.X > 0)
        {
            LuminIcons.Draw(drawList, new Vector2(x, min.Y + (max.Y - min.Y - iconSize.Y) * 0.5f), color, glyph);
            x += iconSize.X + gap;
        }

        if (textSize.X > 0)
            drawList.AddText(new Vector2(x, MathF.Round(min.Y + (max.Y - min.Y - textSize.Y) * 0.5f)), color, label);
        drawList.PopClipRect();
    }
}
