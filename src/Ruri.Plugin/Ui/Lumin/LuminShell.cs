using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Ui.Policy;

namespace Ruri.Ui.Lumin;

/// <summary>
/// Application-shell widgets shared by the main window: secondary/danger buttons,
/// status chips, the vertical navigation rail and the transient toast host. All
/// animation state rides LuminDraw's per-id storage so nothing needs manual reset.
/// </summary>
public static class LuminShell
{
    // ---- Buttons -------------------------------------------------------------

    /// <summary>
    /// Secondary button on the widget surface. <paramref name="danger"/> tints it toward
    /// the error tone for destructive actions. Returns true when clicked.
    /// </summary>
    public static bool GhostButton(
        string name,
        Vector2 size,
        bool enabled = true,
        bool danger = false,
        string? tooltip = null)
        => LuminButtons.Button(
            name,
            name,
            null,
            danger ? LuminButtonKind.Danger : LuminButtonKind.Secondary,
            size.X,
            size.Y,
            enabled,
            tooltip,
            tooltip);

    // ---- Status chips ----------------------------------------------------------

    /// <summary>
    /// Pill chip with a status dot (pulse animation optional). Laid out inline like
    /// text: callers use SameLine() between chips.
    /// </summary>
    public static void StatusChip(
        string label,
        Vector4 color,
        bool pulse = false,
        string? tooltip = null)
    {
        var textSize = ImGui.CalcTextSize(label);
        var pad = LuminTheme.S(10, 5);
        var dotR = LuminTheme.S(4f);
        var dotGap = LuminTheme.S(7f);
        var size = new Vector2(pad.X * 2 + dotR * 2 + dotGap + textSize.X, textSize.Y + pad.Y * 2);

        var min = ImGui.GetCursorScreenPos();
        var max = min + size;
        var draw = ImGui.GetWindowDrawList();
        var fill = LuminPalette.Mix(LuminTheme.Widget, color, 0.14f);
        LuminDraw.RectFilled(draw, min, max, LuminTheme.Col(fill), size.Y * 0.5f);
        LuminDraw.Rect(draw, min, max, LuminTheme.Col(color, 0.40f), size.Y * 0.5f, 1f);

        var center = new Vector2(min.X + pad.X + dotR, (min.Y + max.Y) * 0.5f);
        if (pulse)
        {
            var wave = 0.5f + 0.5f * MathF.Sin((float)ImGui.GetTime() * 3.4f);
            LuminDraw.CircleFilled(draw, center, dotR + LuminTheme.S(3f) * wave, LuminTheme.Col(color, 0.30f * (1f - wave)), 24);
        }

        LuminDraw.CircleFilled(draw, center, dotR, LuminTheme.Col(color), 24);
        draw.AddText(new Vector2(min.X + pad.X + dotR * 2 + dotGap, min.Y + pad.Y), LuminTheme.Col(LuminTheme.TextPrimary), label);

        ImGui.Dummy(size);
        if (tooltip != null && ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);
    }

    /// <summary>Width a <see cref="StatusChip"/> with this label occupies.</summary>
    public static float StatusChipWidth(string label)
        => ImGui.CalcTextSize(label).X + LuminTheme.S(10) * 2 + LuminTheme.S(4f) * 2 + LuminTheme.S(7f);

    // ---- Navigation rail ---------------------------------------------------------

    /// <summary>One destination of the navigation rail.</summary>
    public readonly record struct NavItem(
        string Label,
        FontAwesomeIcon Icon,
        Action Draw,
        bool Badge = false,
        string? BadgeTooltip = null,
        LuminTone BadgeTone = LuminTone.Good);

    /// <summary>Rail entries (indexes into the item list) under one small heading.</summary>
    public readonly record struct NavGroup(string? Heading, int[] Items);

    /// <summary>
    /// Grouped navigation rail with an animated selection indicator and optional status badges:
    /// icon + label rows, or icons only in short windows (the label stays in the tooltip). Draws
    /// the selected item's content into the remaining space, and an optional
    /// <paramref name="footer"/> (licence state, version) at the bottom of the rail.
    /// </summary>
    public static void NavRail(
        string name,
        ref int selected,
        IReadOnlyList<NavItem> items,
        IReadOnlyList<NavGroup> groups,
        Action? footer = null,
        float footerHeight = 0f)
    {
        if (items.Count == 0)
            return;

        selected = Math.Clamp(selected, 0, items.Count - 1);
        var state = LuminDraw.Anim<NavRailState>(ImGui.GetID(name));
        var regionAvail = ImGui.GetContentRegionAvail();
        if (regionAvail.Y <= 0)
            return;

        var footerSpace = footer is null ? 0f : MathF.Min(footerHeight, regionAvail.Y * 0.4f);
        var listHeight = MathF.Max(LuminTheme.S(60), regionAvail.Y - footerSpace);
        state.Sizes.Clear();
        foreach (var group in groups)
            state.Sizes.Add(group.Items.Length);
        var layout = NavRailPolicy.Compute(LuminTheme.ToDesign(listHeight), state.Sizes);
        var railWidth = LuminTheme.S(layout.Width);

        // Rail surface painted behind both the scrolling item list and the footer.
        var railMin = ImGui.GetCursorScreenPos();
        var railMax = railMin + new Vector2(railWidth, regionAvail.Y);
        var windowDraw = ImGui.GetWindowDrawList();
        LuminDraw.RectFilled(windowDraw, railMin, railMax, LuminTheme.Col(LuminTheme.Panel), LuminTheme.S(LuminTheme.RadiusLg));
        LuminDraw.Rect(windowDraw, railMin, railMax, LuminTheme.Col(LuminTheme.Border), LuminTheme.S(LuminTheme.RadiusLg), 1f);

        ImGui.BeginGroup();
        using (LuminScope.Var(ImGuiStyleVar.WindowPadding, LuminTheme.S(5, NavRailPolicy.PaddingY))
                   .Var(ImGuiStyleVar.ItemSpacing, Vector2.Zero)
                   .Var(ImGuiStyleVar.ScrollbarSize, LuminTheme.S(4)))
        {
            // Only a window too short even for the icon grid scrolls.
            var fits = LuminTheme.S(layout.ContentHeight + NavRailPolicy.PaddingY * 2f) <= listHeight + LuminTheme.S(2);
            var flags = ImGuiWindowFlags.AlwaysUseWindowPadding
                        | (fits ? ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse : ImGuiWindowFlags.None);
            if (ImGui.BeginChild(ImGui.GetID(name + "/rail"), new Vector2(railWidth, listHeight), false, flags))
                DrawRail(items, groups, layout, ref selected, state);
            ImGui.EndChild();

            if (footer is not null && footerSpace > 0)
            {
                if (ImGui.BeginChild(ImGui.GetID(name + "/footer"), new Vector2(railWidth, footerSpace), false, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse))
                    footer();
                ImGui.EndChild();
            }
        }

        ImGui.EndGroup();
        ImGui.SameLine(0, LuminTheme.S(12));

        // One child per page, so a page opened by a jump does not start at the scroll of the last one.
        using (LuminScope.Id(selected))
        {
            if (ImGui.BeginChild(ImGui.GetID(name + "/content"), new Vector2(-1, 0), false))
                items[selected].Draw();
            ImGui.EndChild();
        }
    }

    private static void DrawRail(IReadOnlyList<NavItem> items, IReadOnlyList<NavGroup> groups, in NavRailLayout layout, ref int selected, NavRailState state)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var draw = ImGui.GetWindowDrawList();
        var itemHeight = LuminTheme.S(layout.ItemHeight);
        for (var g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            if (g > 0)
            {
                var min = ImGui.GetCursorScreenPos();
                var gap = LuminTheme.S(layout.GroupGap);
                if (layout.Mode == NavRailMode.Rows && group.Heading is { } heading)
                {
                    LuminDraw.TextClipped(
                        draw,
                        min + LuminTheme.S(8, 2),
                        min + new Vector2(width, gap),
                        LuminTheme.Col(LuminTheme.TextMuted),
                        heading,
                        new Vector2(0f, 1f));
                }
                else
                {
                    var y = MathF.Floor(min.Y + gap * 0.5f) + 0.5f;
                    draw.AddLine(new Vector2(min.X + LuminTheme.S(8), y), new Vector2(min.X + width - LuminTheme.S(8), y), LuminTheme.Col(LuminTheme.Border), 1f);
                }

                ImGui.Dummy(new Vector2(width, gap));
            }

            if (layout.Mode != NavRailMode.Grid)
            {
                foreach (var index in group.Items)
                    DrawRailItem(items[index], index, new Vector2(width, itemHeight), true, ref selected, state);
                continue;
            }

            var cell = new Vector2(MathF.Floor(width * 0.5f), itemHeight);
            for (var i = 0; i < group.Items.Length; i++)
            {
                if (i % 2 == 1)
                    ImGui.SameLine(0, 0);
                // A last odd entry takes the whole row.
                var alone = i % 2 == 0 && i == group.Items.Length - 1;
                DrawRailItem(items[group.Items[i]], group.Items[i], alone ? new Vector2(width, itemHeight) : cell, false, ref selected, state);
            }
        }
    }

    private static void DrawRailItem(in NavItem item, int index, Vector2 size, bool labelled, ref int selected, NavRailState state)
    {
        var draw = ImGui.GetWindowDrawList();
        var min = ImGui.GetCursorScreenPos();
        var max = min + size;
        bool clicked;
        using (LuminScope.Style()
                   .Color(ImGuiCol.Button, LuminTheme.Transparent)
                   .Color(ImGuiCol.ButtonHovered, LuminTheme.Transparent)
                   .Color(ImGuiCol.ButtonActive, LuminTheme.Transparent))
        {
            clicked = ImGui.Button("##nav" + index, size);
        }

        var hovered = ImGui.IsItemHovered();
        var focused = ImGui.IsItemFocused();
        var active = index == selected;
        var fill = state.EnsureFill(index);
        var fillTarget = active
            ? LuminPalette.Soft(LuminTone.Accent, 0.18f, LuminTheme.Panel)
            : hovered
                ? LuminTheme.Widget
                : LuminPalette.WithAlpha(LuminTheme.Widget, 0f);
        LuminDraw.Ease(ref fill.Value, fillTarget, 22f);
        var inset = LuminTheme.S(1, 1);
        var rounding = LuminTheme.S(LuminTheme.RadiusSm);
        LuminDraw.RectFilled(draw, min + inset, max - inset, LuminTheme.Col(fill.Value), rounding);

        if (active)
        {
            var margin = MathF.Min(LuminTheme.S(8), size.Y * 0.25f);
            LuminDraw.RectFilled(
                draw,
                new Vector2(min.X + inset.X, min.Y + margin),
                new Vector2(min.X + inset.X + LuminTheme.S(3), max.Y - margin),
                LuminTheme.Col(LuminTheme.Accent),
                LuminTheme.S(1.5f));
        }

        var iconColor = LuminTheme.Col(active ? LuminTheme.Accent : hovered ? LuminTheme.TextPrimary : LuminTheme.TextMuted);
        var iconLeft = labelled ? min.X + LuminTheme.S(7) : min.X;
        var iconRight = labelled ? iconLeft + LuminTheme.S(20) : max.X;
        LuminDraw.IconClipped(draw, new Vector2(iconLeft, min.Y), new Vector2(iconRight, max.Y), iconColor, item.Icon, new Vector2(0.5f, 0.5f));
        if (labelled)
        {
            LuminDraw.TextClipped(
                draw,
                new Vector2(iconRight + LuminTheme.S(6), min.Y),
                new Vector2(max.X, max.Y),
                LuminTheme.Col(active || hovered ? LuminTheme.TextPrimary : LuminTheme.TextSecondary),
                item.Label,
                new Vector2(0f, 0.5f));
        }

        if (item.Badge)
        {
            var pulse = 0.5f + 0.5f * MathF.Sin((float)ImGui.GetTime() * 4f);
            var badge = labelled
                ? new Vector2(iconRight, min.Y + size.Y * 0.5f - LuminTheme.S(7))
                : new Vector2((min.X + max.X) * 0.5f + LuminTheme.S(10), min.Y + size.Y * 0.5f - LuminTheme.S(7));
            var tone = LuminPalette.Tone(item.BadgeTone);
            LuminDraw.CircleFilled(draw, badge, LuminTheme.S(5.5f) * (0.8f + 0.2f * pulse), LuminTheme.Col(tone, 0.22f * pulse), 24);
            LuminDraw.CircleFilled(draw, badge, LuminTheme.S(3.5f), LuminTheme.Col(tone), 24);
        }

        if (hovered && (!labelled || (item.Badge && item.BadgeTooltip is not null)))
            ImGui.SetTooltip(item.BadgeTooltip is { } tip && item.Badge ? $"{item.Label} · {tip}" : item.Label);

        if (focused)
            LuminDraw.Rect(draw, min + inset, max - inset, LuminTheme.Col(LuminTheme.Accent, 0.7f), rounding, 1f);

        if (clicked && !active)
            selected = index;
    }

    /// <summary>One entry of a <see cref="SideList"/>; <paramref name="Tone"/> adds a status dot.</summary>
    public readonly record struct SideItem(string Label, FontAwesomeIcon Icon, LuminTone? Tone = null, string? Tooltip = null);

    /// <summary>
    /// Vertical list of sub-pages (icon + label, accent bar on the selected entry) used for the
    /// settings sections. Fills the current region's width; returns the newly chosen index.
    /// </summary>
    public static int? SideList(string name, IReadOnlyList<SideItem> items, int selected)
    {
        var state = LuminDraw.Anim<NavRailState>(ImGui.GetID(name));
        var width = ImGui.GetContentRegionAvail().X;
        var itemHeight = LuminTheme.SlotHeight(34f);
        var draw = ImGui.GetWindowDrawList();
        int? chosen = null;
        using var id = LuminScope.Id(name);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var min = ImGui.GetCursorScreenPos();
            var max = min + new Vector2(width, itemHeight);
            var clicked = ImGui.InvisibleButton("##side" + i, new Vector2(width, itemHeight));
            var hovered = ImGui.IsItemHovered();
            if (hovered && item.Tooltip is { } tip)
                ImGui.SetTooltip(tip);
            if (clicked && i != selected)
                chosen = i;

            var active = i == selected;
            var fill = state.EnsureFill(i);
            var fillTarget = active
                ? LuminPalette.Soft(LuminTone.Accent, 0.18f, LuminTheme.Panel)
                : hovered
                    ? LuminTheme.Widget
                    : LuminPalette.WithAlpha(LuminTheme.Widget, 0f);
            LuminDraw.Ease(ref fill.Value, fillTarget, 22f);
            LuminDraw.RectFilled(draw, min, max, LuminTheme.Col(fill.Value), LuminTheme.S(LuminTheme.RadiusMd));
            if (active)
            {
                LuminDraw.RectFilled(
                    draw,
                    new Vector2(min.X, min.Y + LuminTheme.S(8)),
                    new Vector2(min.X + LuminTheme.S(3), max.Y - LuminTheme.S(8)),
                    LuminTheme.Col(LuminTheme.Accent),
                    LuminTheme.S(1.5f));
            }

            var iconColor = active ? LuminTheme.Accent : hovered ? LuminTheme.TextPrimary : LuminTheme.TextMuted;
            var labelColor = active || hovered ? LuminTheme.TextPrimary : LuminTheme.TextSecondary;
            var iconBox = LuminTheme.S(18f);
            var left = min.X + LuminTheme.S(10);
            LuminDraw.IconClipped(
                draw,
                new Vector2(left, min.Y),
                new Vector2(left + iconBox, max.Y),
                LuminTheme.Col(iconColor),
                item.Icon,
                new Vector2(0.5f, 0.5f));
            var dotSpace = item.Tone is null ? 0f : LuminTheme.S(14);
            LuminDraw.TextClipped(
                draw,
                new Vector2(left + iconBox + LuminTheme.S(8), min.Y),
                new Vector2(max.X - LuminTheme.S(6) - dotSpace, max.Y),
                LuminTheme.Col(labelColor),
                item.Label,
                new Vector2(0f, 0.5f));
            if (item.Tone is { } tone)
                LuminFeedback.DotAt(draw, new Vector2(max.X - LuminTheme.S(10), min.Y + itemHeight * 0.5f), tone);
        }

        return chosen;
    }

    private sealed class NavRailState
    {
        public Dictionary<int, Vector4Ease> Fills = [];
        public List<int> Sizes = [];

        public Vector4Ease EnsureFill(int key)
        {
            if (!Fills.TryGetValue(key, out var fill))
            {
                fill = new Vector4Ease();
                Fills[key] = fill;
            }

            return fill;
        }
    }

    /// <summary>Box the ease helpers need (they take ref arguments).</summary>
    public sealed class Vector4Ease
    {
        public Vector4 Value = new(0, 0, 0, 0);
    }

    /// <summary>Box the ease helpers need (they take ref arguments).</summary>
    public sealed class FloatEase
    {
        public float Value;
    }

    // ---- Toasts ---------------------------------------------------------------

    public enum ToastKind
    {
        Info,
        Success,
        Warning,
        Error,
    }

    private sealed class Toast
    {
        public string Text = string.Empty;
        public ToastKind Kind;
        public double BornAt;
        public float Slide = 1f;
        public float Alpha;
    }

    private static readonly List<Toast> Toasts = [];

    /// <summary>Queue a transient notification. Duplicate live toasts refresh instead of stacking.</summary>
    public static void ToastShow(string text, ToastKind kind = ToastKind.Info)
    {
        foreach (var existing in Toasts)
        {
            if (existing.Text == text && existing.Alpha > 0.5f)
            {
                existing.BornAt = ImGui.GetTime();
                return;
            }
        }

        Toasts.Add(new Toast
        {
            Text = text,
            Kind = kind,
            BornAt = ImGui.GetTime(),
            Slide = 1f,
        });
        if (Toasts.Count > 4)
            Toasts.RemoveRange(0, Toasts.Count - 4);
    }

    /// <summary>
    /// Renders queued toasts in the window's bottom-right corner (away from the status
    /// header and its stop buttons). Call once per frame at the end of the window body.
    /// </summary>
    public static void ToastDraw()
    {
        if (Toasts.Count == 0)
            return;

        // Foreground list of this window's viewport: above child windows and popups,
        // and still correct when the window is dragged into its own OS viewport.
        var draw = ImGui.GetForegroundDrawList(ImGui.GetWindowViewport());
        var t = ImGui.GetTime();
        const double lifetime = 3.6;
        const double fade = 0.45;
        var windowPos = ImGui.GetWindowPos();
        var windowSize = ImGui.GetWindowSize();
        var right = windowPos.X + windowSize.X - LuminTheme.S(16);
        var y = windowPos.Y + windowSize.Y - LuminTheme.S(16);

        for (var i = Toasts.Count - 1; i >= 0; i--)
        {
            var toast = Toasts[i];
            var age = t - toast.BornAt;
            if (age > lifetime + fade)
            {
                Toasts.RemoveAt(i);
                continue;
            }

            var appear = Math.Clamp((float)(age / 0.18), 0f, 1f);
            var disappear = age > lifetime ? Math.Clamp(1f - (float)((age - lifetime) / fade), 0f, 1f) : 1f;
            LuminDraw.Ease(ref toast.Slide, 1f - appear, 30f);
            LuminDraw.Ease(ref toast.Alpha, appear * disappear, 40f);

            var (tone, icon) = toast.Kind switch
            {
                ToastKind.Success => (LuminTone.Good, FontAwesomeIcon.CheckCircle),
                ToastKind.Warning => (LuminTone.Warn, FontAwesomeIcon.ExclamationTriangle),
                ToastKind.Error => (LuminTone.Bad, FontAwesomeIcon.TimesCircle),
                _ => (LuminTone.Info, FontAwesomeIcon.InfoCircle),
            };
            var color = LuminPalette.Tone(tone);
            var iconSize = LuminIcons.Measure(icon);
            var maxTextWidth = MathF.Max(LuminTheme.S(160), windowSize.X * 0.55f);
            var textSize = ImGui.CalcTextSize(toast.Text, false, maxTextWidth);
            var pad = LuminTheme.S(12, 9);
            var iconSpace = iconSize.X > 0 ? iconSize.X + LuminTheme.S(8) : 0f;
            var size = new Vector2(textSize.X + pad.X * 2 + iconSpace, MathF.Max(textSize.Y, iconSize.Y) + pad.Y * 2);
            y -= size.Y;
            var min = new Vector2(right - size.X + toast.Slide * LuminTheme.S(40), y);
            var max = min + size;
            var rounding = LuminTheme.S(LuminTheme.RadiusMd + 2);

            LuminDraw.ShadowRect(draw, min, max, LuminTheme.Col(LuminPalette.Shadow, toast.Alpha), LuminTheme.S(10), Vector2.Zero, ImDrawFlags.RoundCornersAll, rounding);
            LuminDraw.RectFilled(draw, min, max, LuminTheme.Col(LuminTheme.Panel, 0.98f * toast.Alpha), rounding);
            LuminDraw.Rect(draw, min, max, LuminTheme.Col(color, 0.45f * toast.Alpha), rounding, 1f);
            if (iconSize.X > 0)
                LuminIcons.Draw(draw, min + new Vector2(pad.X, pad.Y + (textSize.Y - iconSize.Y) * 0.5f), LuminTheme.Col(color, toast.Alpha), icon);
            draw.AddText(ImGui.GetFont(), ImGui.GetFontSize(), min + new Vector2(pad.X + iconSpace, pad.Y), LuminTheme.Col(LuminTheme.TextPrimary, toast.Alpha), toast.Text, maxTextWidth);

            y -= LuminTheme.S(8);
        }
    }
}
