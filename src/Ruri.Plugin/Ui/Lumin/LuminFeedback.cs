using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace Ruri.Ui.Lumin;

/// <summary>
/// Status and feedback components: chips/badges, banners, empty states, progress bars,
/// workflow stepper, KPI tiles and the loading spinner. Every coloured state is paired
/// with text or an icon so colour is never the only signal.
/// </summary>
public static class LuminFeedback
{
    // ---- Chips ------------------------------------------------------------------

    /// <summary>Width a chip will occupy (for right alignment / wrapping decisions).</summary>
    public static float ChipWidth(string text, FontAwesomeIcon? icon = null)
    {
        var iconWidth = icon is { } i ? LuminIcons.Measure(i).X : 0f;
        return ImGui.CalcTextSize(text).X + LuminTheme.S(16) + (iconWidth > 0 ? iconWidth + LuminTheme.S(5) : 0f);
    }

    /// <summary>
    /// Inline rounded badge (laid out like a text item; use SameLine between chips).
    /// <paramref name="alignToFrame"/> centres it on a framed-widget line (buttons/inputs).
    /// </summary>
    public static void Chip(string text, LuminTone tone = LuminTone.Neutral, FontAwesomeIcon? icon = null, string? tooltip = null, bool alignToFrame = false)
    {
        var height = ImGui.GetTextLineHeight() + LuminTheme.S(4);
        var width = ChipWidth(text, icon);
        var min = ImGui.GetCursorScreenPos();
        var slot = alignToFrame ? MathF.Max(height, ImGui.GetFrameHeight()) : height;
        min.Y += (slot - height) * 0.5f;
        ImGui.Dummy(new Vector2(width, slot));
        if (tooltip is not null && ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);
        ChipAt(ImGui.GetWindowDrawList(), min, text, tone, icon, height);
    }

    /// <summary>Inline chip in an arbitrary colour (e.g. crafting condition orbs).</summary>
    public static void ChipColored(string text, Vector4 color, string? tooltip = null)
    {
        var height = ImGui.GetTextLineHeight() + LuminTheme.S(4);
        var width = ChipWidth(text);
        var min = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, height));
        if (tooltip is not null && ImGui.IsItemHovered())
            ImGui.SetTooltip(tooltip);
        var drawList = ImGui.GetWindowDrawList();
        var max = min + new Vector2(width, height);
        var rounding = height * 0.5f;
        var fill = LuminPalette.Mix(LuminTheme.Card, color, 0.20f);
        LuminDraw.RectFilled(drawList, min, max, LuminTheme.Col(fill), rounding);
        LuminDraw.Rect(drawList, min, max, LuminTheme.Col(color, 0.45f), rounding, 1f);
        LuminDraw.TextClipped(drawList, min, max, LuminTheme.Col(LuminPalette.Readable(color, fill)), text, new Vector2(0.5f, 0.5f));
    }

    /// <summary>Draws a chip at an absolute position; returns its width.</summary>
    public static float ChipAt(ImDrawListPtr drawList, Vector2 min, string text, LuminTone tone, FontAwesomeIcon? icon = null, float? height = null, float alpha = 1f)
    {
        var h = height ?? ImGui.GetTextLineHeight() + LuminTheme.S(4);
        var width = ChipWidth(text, icon);
        var max = min + new Vector2(width, h);
        var fill = tone == LuminTone.Neutral
            ? LuminTheme.Widget
            : LuminPalette.Soft(tone, 0.18f, LuminTheme.Card);
        var foreground = LuminPalette.ToneText(tone);
        var rounding = h * 0.5f;
        LuminDraw.RectFilled(drawList, min, max, LuminTheme.Col(fill, alpha), rounding);
        if (tone != LuminTone.Neutral)
            LuminDraw.Rect(drawList, min, max, LuminTheme.Col(LuminPalette.Tone(tone), 0.30f * alpha), rounding, 1f);
        var x = min.X + LuminTheme.S(8);
        var textHeight = ImGui.GetTextLineHeight();
        if (icon is { } glyph)
        {
            var iconSize = LuminIcons.Measure(glyph);
            if (iconSize.X > 0)
            {
                LuminIcons.Draw(drawList, new Vector2(x, min.Y + (h - iconSize.Y) * 0.5f), LuminTheme.Col(foreground, alpha), glyph);
                x += iconSize.X + LuminTheme.S(5);
            }
        }

        drawList.AddText(new Vector2(x, MathF.Round(min.Y + (h - textHeight) * 0.5f)), LuminTheme.Col(foreground, alpha), text);
        return width;
    }

    /// <summary>Small status dot, optionally pulsing (running states).</summary>
    public static void DotAt(ImDrawListPtr drawList, Vector2 center, LuminTone tone, bool pulse = false)
    {
        var color = LuminPalette.Tone(tone);
        var radius = LuminTheme.S(4f);
        if (pulse)
        {
            var t = (float)ImGui.GetTime();
            var wave = 0.5f + 0.5f * MathF.Sin(t * 3.4f);
            LuminDraw.CircleFilled(drawList, center, radius + LuminTheme.S(3f) * wave, LuminTheme.Col(color, 0.22f * (1f - wave) + 0.08f), 24);
        }

        LuminDraw.CircleFilled(drawList, center, radius, LuminTheme.Col(color), 24);
    }

    // ---- Banners --------------------------------------------------------------------

    private static FontAwesomeIcon DefaultIcon(LuminTone tone) => tone switch
    {
        LuminTone.Good => FontAwesomeIcon.CheckCircle,
        LuminTone.Warn => FontAwesomeIcon.ExclamationTriangle,
        LuminTone.Bad => FontAwesomeIcon.TimesCircle,
        _ => FontAwesomeIcon.InfoCircle,
    };

    /// <summary>
    /// Full-width message strip with a tone bar, icon and wrapped text. When
    /// <paramref name="actionLabel"/> is given a button is placed on the right and the
    /// method returns true when it is pressed.
    /// </summary>
    public static bool Banner(
        string id,
        LuminTone tone,
        string text,
        string? actionLabel = null,
        FontAwesomeIcon? icon = null,
        LuminButtonKind actionKind = LuminButtonKind.Secondary,
        FontAwesomeIcon? actionIcon = null)
    {
        var drawList = ImGui.GetWindowDrawList();
        var pos = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var padX = LuminTheme.S(12);
        var padY = LuminTheme.S(8);
        var glyph = icon ?? DefaultIcon(tone);
        var iconSize = LuminIcons.Measure(glyph);
        var iconSpace = iconSize.X > 0 ? iconSize.X + LuminTheme.S(9) : 0f;
        var actionWidth = actionLabel is null ? 0f : LuminButtons.Width(actionLabel, actionIcon);
        var actionHeight = LuminTheme.SmallButtonHeight;
        var textLeft = pos.X + padX + LuminTheme.S(3) + iconSpace;
        var textRight = pos.X + width - padX - (actionWidth > 0 ? actionWidth + LuminTheme.S(10) : 0f);
        var wrapWidth = MathF.Max(LuminTheme.S(60), textRight - textLeft);
        var textSize = ImGui.CalcTextSize(text, false, wrapWidth);
        var height = MathF.Max(textSize.Y, actionWidth > 0 ? actionHeight : 0f) + padY * 2f;
        var max = pos + new Vector2(width, height);
        var toneColor = LuminPalette.Tone(tone);
        var rounding = LuminTheme.S(LuminTheme.RadiusMd);

        LuminDraw.RectFilled(drawList, pos, max, LuminTheme.Col(LuminPalette.Soft(tone, 0.14f, LuminTheme.Card)), rounding);
        LuminDraw.Rect(drawList, pos, max, LuminTheme.Col(toneColor, 0.28f), rounding, 1f);
        LuminDraw.RectFilled(
            drawList,
            pos + new Vector2(LuminTheme.S(1), LuminTheme.S(1)),
            new Vector2(pos.X + LuminTheme.S(4), max.Y - LuminTheme.S(1)),
            LuminTheme.Col(toneColor),
            rounding,
            ImDrawFlags.RoundCornersLeft);

        var lineHeight = ImGui.GetTextLineHeight();
        var contentTop = pos.Y + (height - textSize.Y) * 0.5f;
        if (iconSize.X > 0)
            LuminIcons.Draw(drawList, new Vector2(pos.X + padX + LuminTheme.S(3), contentTop + (lineHeight - iconSize.Y) * 0.5f), LuminTheme.Col(toneColor), glyph);
        drawList.AddText(ImGui.GetFont(), ImGui.GetFontSize(), new Vector2(textLeft, MathF.Round(contentTop)), LuminTheme.Col(LuminTheme.TextPrimary), text, wrapWidth);

        var pressed = false;
        if (actionLabel is not null)
        {
            ImGui.SetCursorScreenPos(new Vector2(max.X - padX - actionWidth, pos.Y + (height - actionHeight) * 0.5f));
            pressed = LuminButtons.Button("banner-" + id, actionLabel, actionIcon, actionKind, actionWidth, actionHeight);
        }

        ImGui.SetCursorScreenPos(pos);
        ImGui.Dummy(new Vector2(width, height));
        return pressed;
    }

    // ---- Empty / loading states -----------------------------------------------------

    /// <summary>
    /// Centred empty state with an icon, a title, a detail line and an optional next-step
    /// action. Returns true when the action is pressed.
    /// </summary>
    public static bool EmptyState(string title, string detail, FontAwesomeIcon? icon = null, string? actionLabel = null, string id = "empty", FontAwesomeIcon? actionIcon = null)
    {
        var drawList = ImGui.GetWindowDrawList();
        var pos = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var lineHeight = ImGui.GetTextLineHeight();
        var padding = LuminTheme.S(14);
        var wrapWidth = MathF.Max(LuminTheme.S(80), width - padding * 2f);
        var detailSize = ImGui.CalcTextSize(detail, false, wrapWidth);
        var iconSize = icon is { } i ? LuminIcons.Measure(i) : Vector2.Zero;
        var actionHeight = actionLabel is null ? 0f : LuminTheme.ButtonHeight + LuminTheme.S(10);
        var contentHeight = (iconSize.Y > 0 ? iconSize.Y + LuminTheme.S(8) : 0f) + lineHeight + LuminTheme.S(4) + detailSize.Y + actionHeight;
        var height = MathF.Max(LuminTheme.S(104), contentHeight + padding * 2f);
        var max = pos + new Vector2(width, height);
        var rounding = LuminTheme.S(LuminTheme.RadiusLg);

        LuminDraw.RectFilled(drawList, pos, max, LuminTheme.Col(LuminTheme.Card), rounding);
        LuminDraw.Rect(drawList, pos, max, LuminTheme.Col(LuminTheme.Border), rounding, 1f);

        var y = pos.Y + (height - contentHeight) * 0.5f;
        if (icon is { } glyph && iconSize.Y > 0)
        {
            LuminIcons.Draw(drawList, new Vector2(pos.X + (width - iconSize.X) * 0.5f, y), LuminTheme.Col(LuminTheme.Accent, 0.85f), glyph);
            y += iconSize.Y + LuminTheme.S(8);
        }

        var titleWidth = ImGui.CalcTextSize(title).X;
        drawList.AddText(new Vector2(MathF.Round(pos.X + (width - titleWidth) * 0.5f), MathF.Round(y)), LuminTheme.Col(LuminTheme.TextPrimary), title);
        y += lineHeight + LuminTheme.S(4);
        var detailX = detailSize.X < wrapWidth ? pos.X + (width - detailSize.X) * 0.5f : pos.X + padding;
        drawList.AddText(ImGui.GetFont(), ImGui.GetFontSize(), new Vector2(MathF.Round(detailX), MathF.Round(y)), LuminTheme.Col(LuminTheme.TextSecondary), detail, wrapWidth);
        y += detailSize.Y + LuminTheme.S(10);

        var pressed = false;
        if (actionLabel is not null)
        {
            var buttonWidth = LuminButtons.Width(actionLabel, actionIcon);
            ImGui.SetCursorScreenPos(new Vector2(pos.X + (width - buttonWidth) * 0.5f, y));
            pressed = LuminButtons.Button("empty-" + id, actionLabel, actionIcon, LuminButtonKind.Secondary, buttonWidth);
        }

        ImGui.SetCursorScreenPos(pos);
        ImGui.Dummy(new Vector2(width, height));
        return pressed;
    }

    /// <summary>Rotating arc spinner sized to the text line.</summary>
    public static void Spinner(Vector4? color = null)
    {
        var size = ImGui.GetTextLineHeight();
        var pos = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(size, size));
        var drawList = ImGui.GetWindowDrawList();
        var center = pos + new Vector2(size * 0.5f, size * 0.5f);
        var radius = size * 0.36f;
        var t = (float)ImGui.GetTime() * 5.5f;
        const int segments = 18;
        drawList.PathClear();
        for (var i = 0; i <= segments; i++)
        {
            var a = t + i / (float)segments * MathF.PI * 1.45f;
            drawList.PathLineTo(center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * radius);
        }

        drawList.PathStroke(LuminTheme.Col(color ?? LuminTheme.Accent), ImDrawFlags.None, MathF.Max(1.5f, LuminTheme.S(2)));
    }

    /// <summary>Spinner followed by a muted loading message.</summary>
    public static void Loading(string text)
    {
        Spinner();
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.TextColored(LuminTheme.TextSecondary, text);
    }

    // ---- Progress ---------------------------------------------------------------------

    /// <summary>Rounded progress track; <paramref name="label"/> (if any) is drawn centred.</summary>
    public static void ProgressBar(float fraction, Vector4 color, float? height = null, string? label = null)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var h = height ?? LuminTheme.S(8);
        var pos = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, h));
        var drawList = ImGui.GetWindowDrawList();
        var max = pos + new Vector2(width, h);
        var rounding = h * 0.5f;
        LuminDraw.RectFilled(drawList, pos, max, LuminTheme.Col(LuminTheme.Widget), rounding);
        var clamped = Math.Clamp(float.IsFinite(fraction) ? fraction : 0f, 0f, 1f);
        if (clamped > 0f)
        {
            var fillMax = new Vector2(pos.X + MathF.Max(h, width * clamped), max.Y);
            LuminDraw.RectFilled(drawList, pos, fillMax, LuminTheme.Col(color), rounding);
        }

        if (!string.IsNullOrEmpty(label))
            LuminDraw.TextClipped(drawList, pos, max, LuminTheme.Col(LuminTheme.TextPrimary), label, new Vector2(0.5f, 0.5f));
    }

    /// <summary>Labelled meter: "label ...... value" line above a progress track.</summary>
    public static void Meter(string label, int current, int max, Vector4 color)
    {
        var fraction = max <= 0 ? 0f : Math.Clamp((float)current / max, 0f, 1f);
        var value = $"{current:N0} / {max:N0}";
        ImGui.TextColored(LuminTheme.TextSecondary, label);
        var valueWidth = ImGui.CalcTextSize(value).X;
        ImGui.SameLine(0, LuminTheme.S(8));
        var available = ImGui.GetContentRegionAvail().X;
        if (available > valueWidth)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + available - valueWidth);
        ImGui.TextColored(LuminTheme.TextPrimary, value);
        ProgressBar(fraction, color, LuminTheme.S(7));
        ImGui.Dummy(new Vector2(0, LuminTheme.S(2)));
    }

    // ---- Stepper ----------------------------------------------------------------------

    /// <summary>
    /// Horizontal workflow indicator (numbered circles joined by lines). On narrow widths
    /// only the current step keeps its label so the row never wraps or clips.
    /// </summary>
    public static void Stepper(string id, IReadOnlyList<LuminStep> steps)
    {
        if (steps.Count == 0)
            return;

        var drawList = ImGui.GetWindowDrawList();
        var pos = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var lineHeight = ImGui.GetTextLineHeight();
        var radius = MathF.Round(lineHeight * 0.62f);
        var height = radius * 2f + LuminTheme.S(2);
        var gap = LuminTheme.S(10);

        var full = 0f;
        for (var i = 0; i < steps.Count; i++)
            full += radius * 2f + LuminTheme.S(6) + ImGui.CalcTextSize(steps[i].Label).X;
        full += gap * 2f * (steps.Count - 1) + LuminTheme.S(18) * (steps.Count - 1);
        var compact = full > width;

        var x = pos.X;
        var centerY = pos.Y + height * 0.5f;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            var (tone, fill) = step.State switch
            {
                LuminStepState.Done => (LuminTheme.StatusGood, true),
                LuminStepState.Current => (LuminTheme.Accent, true),
                LuminStepState.Blocked => (LuminTheme.StatusBad, true),
                _ => (LuminTheme.TextMuted, false),
            };
            var center = new Vector2(x + radius, centerY);
            if (fill)
                LuminDraw.CircleFilled(drawList, center, radius, LuminTheme.Col(LuminPalette.Mix(LuminTheme.Card, tone, step.State == LuminStepState.Current ? 1f : 0.24f)), 32);
            LuminDraw.Circle(drawList, center, radius, LuminTheme.Col(tone, step.State == LuminStepState.Pending ? 0.6f : 1f), 1.5f, 32);

            var glyphColor = step.State == LuminStepState.Current ? LuminTheme.OnAccent : tone;
            var number = (i + 1).ToString();
            var showIcon = (step.State is LuminStepState.Done or LuminStepState.Blocked)
                && LuminFonts.TryGetIconFont(out _);
            if (showIcon)
            {
                LuminIcons.DrawCentered(
                    drawList,
                    center - new Vector2(radius, radius),
                    center + new Vector2(radius, radius),
                    LuminTheme.Col(glyphColor),
                    step.State == LuminStepState.Done ? FontAwesomeIcon.Check : FontAwesomeIcon.Times);
            }
            else
            {
                var numberSize = ImGui.CalcTextSize(number);
                drawList.AddText(center - numberSize * 0.5f, LuminTheme.Col(glyphColor), number);
            }

            x += radius * 2f + LuminTheme.S(6);
            var showLabel = !compact || step.State == LuminStepState.Current;
            if (showLabel)
            {
                var labelColor = step.State switch
                {
                    LuminStepState.Current => LuminTheme.TextPrimary,
                    LuminStepState.Done => LuminTheme.TextSecondary,
                    LuminStepState.Blocked => LuminPalette.ToneText(LuminTone.Bad),
                    _ => LuminTheme.TextMuted,
                };
                drawList.AddText(new Vector2(x, MathF.Round(centerY - lineHeight * 0.5f)), LuminTheme.Col(labelColor), step.Label);
                x += ImGui.CalcTextSize(step.Label).X;
            }

            if (i < steps.Count - 1)
            {
                var lineLength = compact ? LuminTheme.S(14) : LuminTheme.S(18);
                var lineColor = step.State == LuminStepState.Done ? LuminTheme.StatusGood : LuminTheme.BorderStrong;
                drawList.AddLine(new Vector2(x + gap, centerY), new Vector2(x + gap + lineLength, centerY), LuminTheme.Col(lineColor, 0.8f), 1.5f);
                x += gap * 2f + lineLength;
            }
        }

        ImGui.Dummy(new Vector2(width, height));
        if (ImGui.IsItemHovered())
        {
            for (var i = 0; i < steps.Count; i++)
            {
                if (steps[i].State == LuminStepState.Current && steps[i].Hint is { } hint)
                {
                    ImGui.SetTooltip(hint);
                    break;
                }
            }
        }
    }

    // ---- KPI tiles ----------------------------------------------------------------------

    /// <summary>
    /// Responsive row of small stat tiles (label above a coloured value). Tiles wrap to
    /// a second row when the width cannot hold them at their minimum width.
    /// </summary>
    public static void StatTiles(string id, IReadOnlyList<LuminStat> stats, float minTileWidth = 132f)
    {
        if (stats.Count == 0)
            return;

        var width = ImGui.GetContentRegionAvail().X;
        var gap = LuminTheme.S(8);
        var minWidth = LuminTheme.S(minTileWidth);
        var perRow = Math.Clamp((int)((width + gap) / (minWidth + gap)), 1, stats.Count);
        var tileWidth = (width - gap * (perRow - 1)) / perRow;
        var lineHeight = ImGui.GetTextLineHeight();
        var tileHeight = lineHeight * 2f + LuminTheme.S(18);
        var drawList = ImGui.GetWindowDrawList();
        var rounding = LuminTheme.S(LuminTheme.RadiusMd);

        for (var i = 0; i < stats.Count; i++)
        {
            if (i % perRow != 0)
                ImGui.SameLine(0, gap);
            var stat = stats[i];
            var pos = ImGui.GetCursorScreenPos();
            ImGui.Dummy(new Vector2(tileWidth, tileHeight));
            if (stat.Tooltip is not null && ImGui.IsItemHovered())
                ImGui.SetTooltip(stat.Tooltip);
            var max = pos + new Vector2(tileWidth, tileHeight);
            LuminDraw.RectFilled(drawList, pos, max, LuminTheme.Col(LuminPalette.Mix(LuminTheme.Card, LuminTheme.Widget, 0.55f)), rounding);
            var inner = pos + LuminTheme.S(10, 8);
            LuminDraw.TextClipped(drawList, inner, new Vector2(max.X - LuminTheme.S(10), inner.Y + lineHeight), LuminTheme.Col(LuminTheme.TextMuted), stat.Label, Vector2.Zero);
            var valueColor = stat.Tone == LuminTone.Neutral ? LuminTheme.TextPrimary : LuminPalette.ToneText(stat.Tone);
            LuminDraw.TextClipped(
                drawList,
                new Vector2(inner.X, inner.Y + lineHeight + LuminTheme.S(2)),
                new Vector2(max.X - LuminTheme.S(10), inner.Y + lineHeight * 2f + LuminTheme.S(2)),
                LuminTheme.Col(valueColor),
                stat.Value,
                Vector2.Zero);
        }
    }
}
