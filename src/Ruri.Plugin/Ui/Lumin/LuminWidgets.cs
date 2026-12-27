using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace Ruri.Ui.Lumin;

/// <summary>Outcome of one <see cref="LuminWidgets.SearchField"/> frame.</summary>
public readonly record struct SearchFieldResult(bool Changed, bool Submitted, int Move, bool Active, bool Cleared);

/// <summary>
/// Port of the Lumin widgets (widgets/widgets.cpp + text_field.cpp search field): switch,
/// search field, segmented choice pills, headings, tags and text helpers. Layout maths
/// follow the Lumin design; every measurement goes through <see cref="LuminTheme.S(float)"/>
/// so the widgets scale with the active font size.
/// </summary>
public static class LuminWidgets
{
    private static readonly ImGui.ImGuiInputTextCallbackDelegate ClaimArrowKeys = static (ref ImGuiInputTextCallbackData _) => 0;

    /// <summary>Accent action with native mouse, keyboard and focus behavior.</summary>
    public static bool PrimaryButton(
        string name,
        string? tooltip = null,
        float? width = null,
        bool enabled = true,
        Vector4? backgroundOverride = null,
        Vector4? textOverride = null)
        => LuminButtons.Button(name, name, null, LuminButtonKind.Primary, width ?? ImGui.GetContentRegionAvail().X, null, enabled, tooltip, tooltip);

    /// <summary>Continue the preceding row only when the next control fits.</summary>
    public static void SameLineIfFits(float nextWidth, bool alignRight = false)
    {
        var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        var next = ImGui.GetItemRectMax().X + LuminTheme.S(8);
        if (next + nextWidth <= right)
        {
            ImGui.SameLine(0, LuminTheme.S(8));
            if (alignRight)
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - nextWidth);
        }
    }

    public static void TextWrapped(Vector4 color, string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
    }

    /// <summary>Muted caption text (hints under controls, secondary metadata).</summary>
    public static void Caption(string text) => TextWrapped(LuminTheme.TextMuted, text);

    /// <summary>
    /// Visible "why is this disabled" line placed under a form's main action, so the reason
    /// is readable without hovering (the button tooltip still says the same). Draws nothing
    /// for an empty reason.
    /// </summary>
    public static void DisabledHint(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return;
        LuminIcons.Inline(FontAwesomeIcon.InfoCircle, LuminTheme.TextMuted);
        ImGui.SameLine(0, LuminTheme.S(6));
        TextWrapped(LuminTheme.TextMuted, reason);
    }

    /// <summary>One status line; the full text remains available on hover.</summary>
    public static void TextEllipsis(Vector4 color, string text, float? maxWidth = null)
    {
        var width = maxWidth ?? ImGui.GetContentRegionAvail().X;
        var normalized = text.Replace('\r', ' ').Replace('\n', ' ');
        var fullWidth = ImGui.CalcTextSize(normalized).X;
        var display = fullWidth <= width ? normalized : EllipsizeCached(normalized, width, fullWidth);
        ImGui.TextColored(color, display);
        if (!string.Equals(display, text, StringComparison.Ordinal) && ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }

    private readonly record struct EllipsisKey(string Text, float Width, float FontSize, float FullWidth);

    // Status lines are redrawn every frame with the same text and width; the binary search
    // measures and allocates log(n) substrings, so its result is memoized. The font size and
    // the measured full width pin the result to the current font.
    private static readonly Dictionary<EllipsisKey, string> EllipsisCache = new();

    private static string EllipsizeCached(string text, float width, float fullWidth)
    {
        var key = new EllipsisKey(text, width, ImGui.GetFontSize(), fullWidth);
        if (EllipsisCache.TryGetValue(key, out var cached))
            return cached;

        if (EllipsisCache.Count >= 256)
            EllipsisCache.Clear();
        var result = Ellipsize(text, width);
        EllipsisCache[key] = result;
        return result;
    }

    /// <summary>Shortens <paramref name="text"/> with "…" so it fits <paramref name="width"/> pixels.</summary>
    public static string Ellipsize(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width)
            return text;
        const string suffix = "…";
        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (ImGui.CalcTextSize(text[..mid] + suffix).X <= width)
                low = mid;
            else
                high = mid - 1;
        }

        if (low > 0 && char.IsHighSurrogate(text[low - 1]))
            low--;
        return text[..low] + suffix;
    }

    // ---- Switch -------------------------------------------------------------------------

    public sealed class SwitchState
    {
        public float Pos;
        public float HoverAlpha;
        public Vector4 Background;
        public Vector4 Circle;
    }

    /// <summary>
    /// c_widgets::checkbox — animated switch row with the label on the left and the
    /// switch on the right edge. The description is shown as a hover tooltip.
    /// Toggles on click release or keyboard activation, matching ImGui.Checkbox.
    /// </summary>
    public static bool Switch(string name, string? description, ref bool value)
    {
        var id = ImGui.GetID(name);
        var state = LuminDraw.Anim<SwitchState>(id);

        var pos = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var height = LuminTheme.SlotHeight(36f);
        var switchSize = LuminTheme.S(34f, 19f);
        var centerY = pos.Y + height * 0.5f;
        var buttonMax = new Vector2(pos.X + width - LuminTheme.S(2), centerY + switchSize.Y * 0.5f);
        var buttonMin = new Vector2(buttonMax.X - switchSize.X, centerY - switchSize.Y * 0.5f);

        var pressed = ImGui.InvisibleButton(name, new Vector2(width, height));
        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
        var held = ImGui.IsItemActive();
        if (pressed)
            value = !value;

        LuminDraw.Ease(ref state.Pos, value ? 1f : 0f, 20f);
        LuminDraw.Ease(ref state.HoverAlpha, hovered || held ? 1f : 0f, 14f);
        LuminDraw.Ease(ref state.Background, value ? LuminTheme.OnTrack : LuminTheme.OffTrack, 18f);
        LuminDraw.Ease(ref state.Circle, value ? LuminTheme.OnKnob : LuminTheme.OffKnob, 18f);

        var drawList = ImGui.GetWindowDrawList();
        if (state.HoverAlpha > 0.01f)
        {
            LuminDraw.RectFilled(
                drawList,
                pos - new Vector2(LuminTheme.S(6), 0),
                pos + new Vector2(width, height),
                LuminTheme.Col(LuminTheme.WidgetHover, 0.35f * state.HoverAlpha),
                LuminTheme.S(LuminTheme.RadiusSm));
        }

        var labelMax = new Vector2(buttonMin.X - LuminTheme.S(12), pos.Y + height);
        var disabled = ImGui.GetStyle().Alpha < 0.99f;
        var labelColor = disabled ? LuminTheme.TextDisabled : value ? LuminTheme.TextPrimary : LuminTheme.TextSecondary;
        LuminDraw.TextClipped(drawList, pos, labelMax, LuminTheme.Col(labelColor), name, new Vector2(0f, 0.5f));

        if (hovered)
        {
            var truncated = ImGui.CalcTextSize(name).X > labelMax.X - pos.X;
            if (!string.IsNullOrEmpty(description))
                ImGui.SetTooltip(truncated ? $"{name}\n\n{description}" : description);
            else if (truncated)
                ImGui.SetTooltip(name);
        }

        var rounding = switchSize.Y * 0.5f;
        var knobRadius = switchSize.Y * 0.5f - LuminTheme.S(3f);
        var knobCenter = new Vector2(
            MathF.Round(buttonMin.X + rounding + (switchSize.X - rounding * 2f) * state.Pos),
            centerY);
        LuminDraw.RectFilled(drawList, buttonMin, buttonMax, LuminTheme.Col(state.Background), rounding);
        LuminDraw.Rect(drawList, buttonMin, buttonMax, LuminTheme.Col(value ? LuminTheme.Accent : LuminTheme.BorderStrong, value ? 0.55f : 0.8f), rounding, 1f);
        LuminDraw.CircleFilled(drawList, knobCenter, knobRadius, LuminTheme.Col(state.Circle), 32);

        return pressed;
    }

    // ---- Search field -----------------------------------------------------------------

    public sealed class SearchFieldState
    {
        public bool Active;
        public float HoverAlpha;
        public float FocusAlpha;
        public float HintAlpha;
        public Vector4 Icon;
    }

    /// <summary>
    /// c_widgets::search_field — rounded search plate with a drawn magnifier, a clear
    /// button and a fading hint. The editable layer is a transparent native InputText so
    /// Chinese IME input, selection and clipboard behave exactly like ImGui. While the
    /// field is active: Up/Down report <see cref="SearchFieldResult.Move"/>, Enter reports
    /// <see cref="SearchFieldResult.Submitted"/> and Esc clears the query.
    /// </summary>
    public static SearchFieldResult SearchField(string name, string hint, ref string text, int maxLength = 128)
    {
        var id = ImGui.GetID(name);
        var state = LuminDraw.Anim<SearchFieldState>(id);

        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, LuminTheme.SlotHeight(LuminTheme.SearchFieldHeight));
        var rectMin = pos;
        var rectMax = pos + size;
        var clearSize = size.Y;
        var hasText = text.Length > 0;
        var clearMin = new Vector2(rectMax.X - clearSize, rectMin.Y);

        // The clear button is submitted before the plate: overlapping items give hover to
        // the first submission, so a later clear button would never be clickable.
        var cleared = false;
        var clearHovered = false;
        if (hasText)
        {
            ImGui.SetCursorScreenPos(clearMin);
            cleared = ImGui.InvisibleButton($"{name}##clear", new Vector2(clearSize, clearSize));
            clearHovered = ImGui.IsItemHovered();
            if (clearHovered)
                ImGui.SetTooltip("清空搜索（Esc）");
            ImGui.SetCursorScreenPos(pos);
        }

        var plateClicked = ImGui.InvisibleButton($"{name}##plate", size);
        var afterPlate = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        var hovered = ImGui.IsItemHovered() || clearHovered;
        var focused = state.Active;

        LuminDraw.Ease(ref state.HoverAlpha, hovered ? 1f : 0f, 18f);
        LuminDraw.Ease(ref state.FocusAlpha, focused ? 1f : 0f, 22f);
        LuminDraw.Ease(ref state.Icon, focused ? LuminTheme.Accent : (hovered ? LuminTheme.TextPrimary : LuminTheme.TextMuted), 22f);
        LuminDraw.Ease(ref state.HintAlpha, hasText ? 0f : 1f, 24f);

        var rounding = LuminTheme.S(LuminTheme.RadiusMd + 1);
        LuminDraw.RectFilled(drawList, rectMin, rectMax, LuminTheme.Col(LuminPalette.Mix(LuminTheme.Widget, LuminTheme.WidgetHover, state.HoverAlpha * 0.5f)), rounding);
        LuminDraw.Rect(
            drawList,
            rectMin,
            rectMax,
            LuminTheme.Col(LuminPalette.Mix(LuminTheme.Border, LuminTheme.Accent, state.FocusAlpha * 0.75f)),
            rounding,
            1f);

        // Magnifier glyph drawn as vector geometry (circle + handle).
        var iconCenter = new Vector2(rectMin.X + LuminTheme.S(17f), rectMin.Y + size.Y * 0.5f);
        var iconColor = LuminTheme.Col(state.Icon);
        var iconThickness = LuminTheme.S(1.6f);
        LuminDraw.Circle(drawList, iconCenter + LuminTheme.S(-1.5f, -1.5f), LuminTheme.S(5.2f), iconColor, iconThickness, 28);
        LuminDraw.Line(drawList, iconCenter + LuminTheme.S(2.7f, 2.7f), iconCenter + LuminTheme.S(7f, 7f), iconColor, iconThickness);

        var textLeft = rectMin.X + LuminTheme.S(34f);
        var textRight = rectMax.X - (hasText ? clearSize : LuminTheme.S(10f));
        if (state.HintAlpha > 0.01f)
        {
            LuminDraw.TextClipped(
                drawList,
                new Vector2(textLeft, rectMin.Y),
                new Vector2(textRight, rectMax.Y),
                LuminTheme.Col(LuminTheme.TextMuted, state.HintAlpha),
                hint,
                new Vector2(0f, 0.5f));
        }

        // Clear button: drawn ×, enlarged hit target, only while there is a query.
        if (hasText)
        {
            var c = clearMin + new Vector2(clearSize * 0.5f, clearSize * 0.5f);
            var r = LuminTheme.S(4.5f);
            if (clearHovered)
                LuminDraw.CircleFilled(drawList, c, r * 2.1f, LuminTheme.Col(LuminTheme.WidgetActive), 24);
            var xColor = LuminTheme.Col(clearHovered ? LuminTheme.TextPrimary : LuminTheme.TextMuted);
            LuminDraw.Line(drawList, c - new Vector2(r, r), c + new Vector2(r, r), xColor, LuminTheme.S(1.6f));
            LuminDraw.Line(drawList, c + new Vector2(-r, r), c + new Vector2(r, -r), xColor, LuminTheme.S(1.6f));
        }

        // Clicking the plate or the clear button keeps the caret in the field.
        if (plateClicked || cleared)
            ImGui.SetKeyboardFocusHere();

        // Transparent native input overlaid on the plate.
        var inputMin = new Vector2(textLeft, rectMin.Y + (size.Y - ImGui.GetTextLineHeight()) * 0.5f);
        ImGui.SetCursorScreenPos(inputMin);
        bool changed;
        bool active;
        bool deactivated;
        using (LuminScope.Style()
                   .Color(ImGuiCol.FrameBg, LuminTheme.Transparent)
                   .Color(ImGuiCol.FrameBgHovered, LuminTheme.Transparent)
                   .Color(ImGuiCol.FrameBgActive, LuminTheme.Transparent)
                   .Var(ImGuiStyleVar.FrameBorderSize, 0f)
                   .Var(ImGuiStyleVar.FramePadding, Vector2.Zero))
        {
            ImGui.SetNextItemWidth(MathF.Max(8f, textRight - textLeft));
            // CallbackHistory makes the field own Up/Down so keyboard navigation does not
            // steal focus while the user walks the result list.
            changed = ImGui.InputText($"##{name}", ref text, maxLength, ImGuiInputTextFlags.CallbackHistory, ClaimArrowKeys);
            active = ImGui.IsItemActive();
            deactivated = ImGui.IsItemDeactivated();
        }

        var io = ImGui.GetIO();
        var move = 0;
        if (active)
        {
            if (ImGui.IsKeyPressed(ImGuiKey.DownArrow))
                move = 1;
            else if (ImGui.IsKeyPressed(ImGuiKey.UpArrow))
                move = -1;
        }

        var enter = ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false);
        // Ctrl+Enter stays reserved for the workspace "check plan" shortcut.
        var submitted = (active || deactivated) && enter && !io.KeyCtrl && !io.KeyShift;
        var escape = (active || deactivated) && ImGui.IsKeyPressed(ImGuiKey.Escape, false);
        if ((cleared || escape) && text.Length > 0)
        {
            text = string.Empty;
            changed = true;
            cleared = true;
        }

        state.Active = active;
        ImGui.SetCursorScreenPos(afterPlate);
        return new SearchFieldResult(changed, submitted, move, active, cleared);
    }

    // ---- Segmented pills -----------------------------------------------------------------

    public sealed class ChoicePillState
    {
        public float Hover;
        public float Selected;
    }

    /// <summary>
    /// Segmented choice control: a row of equal-width pills inside one track, the selected
    /// pill filled with an accent tint. Optional <paramref name="tooltips"/> explain each
    /// choice (and why a disabled one is unavailable). Returns the newly chosen index.
    /// </summary>
    public static int? ChoicePills(
        string id,
        IReadOnlyList<string> labels,
        int selected,
        IReadOnlyList<bool>? enabled = null,
        IReadOnlyList<string?>? tooltips = null,
        float? width = null)
    {
        var count = labels.Count;
        if (count == 0)
            return null;

        var height = LuminTheme.SlotHeight(32f);
        var totalWidth = width ?? ImGui.GetContentRegionAvail().X;
        var inset = LuminTheme.S(3);
        var trackMin = ImGui.GetCursorScreenPos();
        var trackMax = trackMin + new Vector2(totalWidth, height);
        var drawList = ImGui.GetWindowDrawList();
        var trackRounding = LuminTheme.S(LuminTheme.RadiusMd + 1);
        LuminDraw.RectFilled(drawList, trackMin, trackMax, LuminTheme.Col(LuminTheme.Widget), trackRounding);

        var pillWidth = (totalWidth - inset * 2f) / count;
        var changed = -1;
        for (var index = 0; index < count; index++)
        {
            var isSelected = index == selected;
            var isEnabled = enabled == null || enabled[index];
            var pillId = $"{id}##{index}";
            var state = LuminDraw.Anim<ChoicePillState>(ImGui.GetID(pillId));
            var pillMin = new Vector2(MathF.Round(trackMin.X + inset + pillWidth * index), trackMin.Y + inset);
            var pillMax = new Vector2(MathF.Round(trackMin.X + inset + pillWidth * (index + 1)), trackMax.Y - inset);

            ImGui.SetCursorScreenPos(pillMin);
            bool pressed;
            bool hovered;
            using (LuminScope.Disabled(!isEnabled))
            {
                pressed = ImGui.InvisibleButton(pillId, pillMax - pillMin) && isEnabled;
                hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);
            }

            if (pressed && !isSelected)
                changed = index;
            if (hovered && tooltips is not null && index < tooltips.Count && tooltips[index] is { } tip)
                ImGui.SetTooltip(tip);

            LuminDraw.Ease(ref state.Hover, hovered && isEnabled ? 1f : 0f, 16f);
            LuminDraw.Ease(ref state.Selected, isSelected ? 1f : 0f, 18f);

            var rounding = LuminTheme.S(LuminTheme.RadiusSm + 1);
            if (state.Selected > 0.01f)
            {
                LuminDraw.RectFilled(drawList, pillMin, pillMax, LuminTheme.Col(LuminPalette.Soft(LuminTone.Accent, 0.30f, LuminTheme.Widget), state.Selected), rounding);
                LuminDraw.Rect(drawList, pillMin, pillMax, LuminTheme.Col(LuminTheme.Accent, 0.65f * state.Selected), rounding, 1f);
            }
            else if (state.Hover > 0.01f)
            {
                LuminDraw.RectFilled(drawList, pillMin, pillMax, LuminTheme.Col(LuminTheme.WidgetHover, state.Hover), rounding);
            }

            var textColor = !isEnabled
                ? LuminTheme.TextDisabled
                : isSelected ? LuminTheme.TextPrimary : LuminTheme.TextSecondary;
            LuminDraw.TextClipped(drawList, pillMin, pillMax, LuminTheme.Col(textColor), labels[index], new Vector2(0.5f, 0.5f));
        }

        ImGui.SetCursorScreenPos(trackMin);
        ImGui.Dummy(new Vector2(totalWidth, height));
        return changed >= 0 ? changed : null;
    }

    // ---- Headings / tags / empty states ------------------------------------------------

    /// <summary>Accent bar + primary title used as a section header inside a page.</summary>
    public static void SectionHeading(string title, FontAwesomeIcon? icon = null)
    {
        var drawList = ImGui.GetWindowDrawList();
        var pos = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var height = ImGui.GetTextLineHeight();
        var barWidth = LuminTheme.S(3);

        LuminDraw.RectFilled(
            drawList,
            new Vector2(pos.X, pos.Y + LuminTheme.S(2)),
            new Vector2(pos.X + barWidth, pos.Y + height - LuminTheme.S(2)),
            LuminTheme.Col(LuminTheme.Accent),
            barWidth * 0.5f);

        var x = pos.X + barWidth + LuminTheme.S(8);
        if (icon is { } glyph)
        {
            var iconSize = LuminIcons.Measure(glyph);
            if (iconSize.X > 0)
            {
                LuminIcons.Draw(drawList, new Vector2(x, pos.Y + (height - iconSize.Y) * 0.5f), LuminTheme.Col(LuminTheme.Accent), glyph);
                x += iconSize.X + LuminTheme.S(7);
            }
        }

        LuminDraw.TextClipped(
            drawList,
            new Vector2(x, pos.Y),
            new Vector2(pos.X + width, pos.Y + height),
            LuminTheme.Col(LuminTheme.TextPrimary),
            title,
            new Vector2(0f, 0.5f));
        ImGui.Dummy(new Vector2(width, height));
        ImGui.Dummy(new Vector2(0, LuminTheme.S(2)));
    }

    /// <summary>
    /// Small rounded tag used in list rows (制作 / 采集 / 钓鱼 / 尚无自动来源). Draws at
    /// <paramref name="topLeft"/> centred in the slot height and returns the tag width.
    /// </summary>
    public static float TagPill(
        ImDrawListPtr drawList,
        Vector2 topLeft,
        float slotHeight,
        string text,
        Vector4 foreground,
        Vector4 background)
    {
        if (string.IsNullOrEmpty(text))
            return 0f;

        var paddingX = LuminTheme.S(8);
        var pillHeight = MathF.Min(slotHeight, ImGui.GetTextLineHeight() + LuminTheme.S(4));
        var textSize = ImGui.CalcTextSize(text);
        var pillWidth = textSize.X + paddingX * 2f;
        var pillMin = new Vector2(topLeft.X, topLeft.Y + (slotHeight - pillHeight) * 0.5f);
        var pillMax = new Vector2(topLeft.X + pillWidth, pillMin.Y + pillHeight);
        var rounding = pillHeight * 0.5f;

        LuminDraw.RectFilled(drawList, pillMin, pillMax, LuminTheme.Col(background), rounding);
        LuminDraw.Rect(drawList, pillMin, pillMax, LuminTheme.Col(foreground, 0.35f), rounding, 1f);
        LuminDraw.TextClipped(drawList, pillMin, pillMax, LuminTheme.Col(foreground), text, new Vector2(0.5f, 0.5f));
        return pillWidth;
    }

    /// <summary>Centered empty-state card with a title and a detail line.</summary>
    public static void EmptyState(string title, string detail, FontAwesomeIcon? icon = null)
        => LuminFeedback.EmptyState(title, detail, icon);
}
