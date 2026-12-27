using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Ui.Policy;

namespace Ruri.Ui.Lumin;

/// <summary>Numeric and text input composites.</summary>
public static class LuminInputs
{
    /// <summary>
    /// [−][ value ][+] stepper. Buttons step by <paramref name="step"/>; holding Shift steps
    /// by <paramref name="bigStep"/>. Typed values are clamped on every edit. Optional
    /// <paramref name="quickPicks"/> render small preset buttons when they fit the row.
    /// Returns true when the value changed this frame.
    /// </summary>
    public static bool QuantityStepper(
        string id,
        ref int value,
        int min = 1,
        int max = 999_999,
        float inputDesignWidth = 76f,
        int step = 1,
        int bigStep = 10,
        IReadOnlyList<int>? quickPicks = null,
        string? tooltip = null)
    {
        var before = value;
        var side = ImGui.GetFrameHeight();
        var shift = ImGui.GetIO().KeyShift;
        var (decTooltip, incTooltip) = StepperTooltips(step, bigStep);

        using (LuminScope.Id(id))
        {
            if (LuminButtons.IconButton("dec", FontAwesomeIcon.Minus, decTooltip, LuminButtonKind.Secondary, value > min, side))
                value = QuantityPolicy.Step(value, -(shift ? bigStep : step), min, max);
            ImGui.SameLine(0, LuminTheme.S(4));

            ImGui.SetNextItemWidth(LuminTheme.S(inputDesignWidth));
            var typed = value;
            if (ImGui.InputInt("##value", ref typed, 0, 0))
                value = QuantityPolicy.Clamp(typed, min, max);
            if (tooltip is not null && ImGui.IsItemHovered())
                ImGui.SetTooltip(tooltip);
            ImGui.SameLine(0, LuminTheme.S(4));

            if (LuminButtons.IconButton("inc", FontAwesomeIcon.Plus, incTooltip, LuminButtonKind.Secondary, value < max, side))
                value = QuantityPolicy.Step(value, shift ? bigStep : step, min, max);

            if (quickPicks is { Count: > 0 })
            {
                for (var i = 0; i < quickPicks.Count; i++)
                {
                    var pick = quickPicks[i];
                    var (label, pickTooltip) = QuickPickText(pick);
                    var width = LuminButtons.Width(label) - LuminTheme.S(8);
                    var right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
                    if (ImGui.GetItemRectMax().X + LuminTheme.S(6) + width > right)
                        break;
                    ImGui.SameLine(0, i == 0 ? LuminTheme.S(10) : LuminTheme.S(4));
                    var kind = value == pick ? LuminButtonKind.Secondary : LuminButtonKind.Ghost;
                    if (LuminButtons.Button(QuickPickId(i), label, null, kind, width, side, tooltip: pickTooltip))
                        value = QuantityPolicy.Clamp(pick, min, max);
                }
            }
        }

        return value != before;
    }

    // Stepper strings are identical every frame for the same step sizes / pick values.
    private static readonly Dictionary<(int Step, int BigStep), (string Dec, string Inc)> StepperTooltipCache = new();
    private static readonly Dictionary<int, (string Label, string Tooltip)> QuickPickTextCache = new();
    private static readonly List<string> QuickPickIds = new();

    private static (string Dec, string Inc) StepperTooltips(int step, int bigStep)
    {
        if (StepperTooltipCache.TryGetValue((step, bigStep), out var cached))
            return cached;

        var stepHint = $"单击 ±{step}，按住 Shift ±{bigStep}";
        cached = ($"减少（{stepHint}）", $"增加（{stepHint}）");
        if (StepperTooltipCache.Count < 64)
            StepperTooltipCache[(step, bigStep)] = cached;
        return cached;
    }

    private static (string Label, string Tooltip) QuickPickText(int pick)
    {
        if (QuickPickTextCache.TryGetValue(pick, out var cached))
            return cached;

        cached = (pick.ToString(), $"设为 {pick}");
        if (QuickPickTextCache.Count < 256)
            QuickPickTextCache[pick] = cached;
        return cached;
    }

    private static string QuickPickId(int index)
    {
        while (QuickPickIds.Count <= index)
            QuickPickIds.Add("pick" + QuickPickIds.Count);
        return QuickPickIds[index];
    }

    /// <summary>Full-width text input with an inline hint; returns true when edited.</summary>
    public static bool Text(string id, string hint, ref string value, int maxLength = 128, float width = -1f)
    {
        ImGui.SetNextItemWidth(width);
        return ImGui.InputTextWithHint("##" + id, hint, ref value, maxLength);
    }

    /// <summary>
    /// Frame-height filter box used by every list filter (方案、记录): a leading
    /// magnifier, the hint, and a × button while there is text. Esc inside the box clears
    /// it, matching the order search field. Returns true when the text changed.
    /// </summary>
    public static bool Filter(string id, string hint, ref string value, int maxLength = 64, float width = -1f)
    {
        var height = ImGui.GetFrameHeight();
        var total = width > 0 ? width : ImGui.GetContentRegionAvail().X;
        var pos = ImGui.GetCursorScreenPos();
        var hasText = value.Length > 0;
        var iconSpace = LuminTheme.S(26);
        var clearSpace = hasText ? height : 0f;

        // Clear button first: overlapping items give hover to the first submission.
        var cleared = false;
        var clearHovered = false;
        if (hasText)
        {
            ImGui.SetCursorScreenPos(new Vector2(pos.X + total - clearSpace, pos.Y));
            cleared = ImGui.InvisibleButton("##" + id + "-clear", new Vector2(clearSpace, height));
            clearHovered = ImGui.IsItemHovered();
            if (clearHovered)
                ImGui.SetTooltip("清空筛选（Esc）");
            ImGui.SetCursorScreenPos(pos);
        }

        bool changed;
        bool active;
        bool inputHovered;
        using (LuminScope.Var(ImGuiStyleVar.FramePadding, new Vector2(iconSpace, ImGui.GetStyle().FramePadding.Y)))
        {
            ImGui.SetNextItemWidth(total);
            changed = ImGui.InputTextWithHint("##" + id, hint, ref value, maxLength);
            active = ImGui.IsItemActive();
            inputHovered = ImGui.IsItemHovered();
        }

        var drawList = ImGui.GetWindowDrawList();
        var center = new Vector2(pos.X + LuminTheme.S(14), pos.Y + height * 0.5f);
        var iconColor = LuminTheme.Col(active ? LuminTheme.Accent : LuminTheme.TextMuted);
        var thickness = LuminTheme.S(1.5f);
        LuminDraw.Circle(drawList, center + LuminTheme.S(-1.2f, -1.2f), LuminTheme.S(4.6f), iconColor, thickness, 24);
        LuminDraw.Line(drawList, center + LuminTheme.S(2.3f, 2.3f), center + LuminTheme.S(6f, 6f), iconColor, thickness);

        if (hasText)
        {
            // Plate behind the × so long text never shows through it.
            var clearMin = new Vector2(pos.X + total - clearSpace, pos.Y);
            var c = clearMin + new Vector2(clearSpace * 0.5f, height * 0.5f);
            var r = LuminTheme.S(4f);
            LuminDraw.RectFilled(drawList, clearMin, clearMin + new Vector2(clearSpace, height), LuminTheme.Col(active ? LuminTheme.WidgetActive : inputHovered || clearHovered ? LuminTheme.WidgetHover : LuminTheme.Widget), LuminTheme.S(LuminTheme.FrameRounding), ImDrawFlags.RoundCornersRight);
            if (clearHovered)
                LuminDraw.CircleFilled(drawList, c, r * 2.1f, LuminTheme.Col(LuminTheme.WidgetActive), 20);
            var xColor = LuminTheme.Col(clearHovered ? LuminTheme.TextPrimary : LuminTheme.TextMuted);
            LuminDraw.Line(drawList, c - new Vector2(r, r), c + new Vector2(r, r), xColor, thickness);
            LuminDraw.Line(drawList, c + new Vector2(-r, r), c + new Vector2(r, -r), xColor, thickness);
        }

        if ((cleared || (active && ImGui.IsKeyPressed(ImGuiKey.Escape, false))) && value.Length > 0)
        {
            value = string.Empty;
            changed = true;
        }

        return changed;
    }
}
