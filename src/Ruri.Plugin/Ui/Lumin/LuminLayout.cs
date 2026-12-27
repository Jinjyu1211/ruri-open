using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace Ruri.Ui.Lumin;

/// <summary>
/// Layout primitives: cards, card titles, form rows, key/value rows and right-aligned
/// toolbars. Cards measure their content in the same frame (no one-frame height lag):
/// content is recorded on channel 1 of a pooled <c>ImDrawListSplitter</c>, the rounded
/// surface is painted afterwards on channel 0. A one-column table hosts the content so
/// the card padding also constrains <c>GetContentRegionAvail</c> on the right side.
/// </summary>
public static class LuminLayout
{
    private readonly record struct CardFrame(ImDrawListPtr DrawList, ImDrawListSplitterPtr Splitter, bool TableOpen, Vector4 Fill, Vector4 Border, float Rounding, bool Marked);

    private static readonly List<ImDrawListSplitterPtr> SplitterPool = [];
    private static readonly Stack<CardFrame> OpenCards = new();

    // Card a jump leads to: scrolled into view for a few frames (content above it may still be
    // growing), its border marked for a moment.
    private const int FocusFrames = 4;
    private const double FocusSeconds = 2.0;
    private static string? _focusCard;
    private static int _focusFrames;
    private static double _focusUntil;

    /// <summary>The card with this id scrolls into view when it is drawn next. Null: forget the last one.</summary>
    public static void FocusCard(string? id)
    {
        _focusCard = id;
        _focusFrames = FocusFrames;
        _focusUntil = ImGui.GetTime() + FocusSeconds;
    }

    private static bool IsFocused(string id)
    {
        if (_focusCard is null || !string.Equals(_focusCard, id, StringComparison.Ordinal))
            return false;
        if (ImGui.GetTime() > _focusUntil)
        {
            _focusCard = null;
            return false;
        }

        if (_focusFrames > 0)
        {
            _focusFrames--;
            ImGui.SetScrollFromPosY(ImGui.GetCursorScreenPos().Y - ImGui.GetWindowPos().Y - LuminTheme.S(LuminTheme.SpaceXs), 0f);
        }

        return true;
    }

    /// <summary>Frees the native splitters. Call from the window's Dispose.</summary>
    public static void ReleaseNativeResources()
    {
        foreach (var splitter in SplitterPool)
        {
            splitter.ClearFreeMemory();
            splitter.Destroy();
        }

        SplitterPool.Clear();
        OpenCards.Clear();
    }

    /// <summary>
    /// Opens a card. Always dispose the returned scope (use <c>using</c>); the scope
    /// closes the inner table and merges the draw channels on every path.
    /// </summary>
    public static CardScope Card(
        string id,
        float width = 0f,
        float height = 0f,
        Vector4? fill = null,
        Vector4? border = null,
        Vector2? padding = null)
    {
        var marked = IsFocused(id);
        var drawList = ImGui.GetWindowDrawList();
        var depth = OpenCards.Count;
        while (SplitterPool.Count <= depth)
            SplitterPool.Add(ImGui.ImDrawListSplitter());
        var splitter = SplitterPool[depth];
        splitter.Split(drawList, 2);
        splitter.SetCurrentChannel(drawList, 1);

        var pad = LuminTheme.S(padding ?? LuminTheme.CardPadding);
        // PadOuterX: the one cell keeps its left/right padding (without it a borderless
        // table drops the outer padding and the content touches the card edge).
        var flags = ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.PadOuterX;
        if (height > 0)
            flags |= ImGuiTableFlags.ScrollY;
        bool open;
        using (LuminScope.Var(ImGuiStyleVar.CellPadding, pad))
            open = ImGui.BeginTable("##card-" + id, 1, flags, new Vector2(width, height));
        if (open)
        {
            ImGui.TableSetupColumn("##content", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
        }

        OpenCards.Push(new CardFrame(
            drawList,
            splitter,
            open,
            fill ?? LuminTheme.Card,
            border ?? LuminTheme.Border,
            LuminTheme.S(LuminTheme.RadiusLg),
            marked));
        return new CardScope(true);
    }

    private static void EndCard()
    {
        if (OpenCards.Count == 0)
            return;
        var frame = OpenCards.Pop();
        if (frame.TableOpen)
            ImGui.EndTable();

        frame.Splitter.SetCurrentChannel(frame.DrawList, 0);
        if (frame.TableOpen)
        {
            var min = ImGui.GetItemRectMin();
            var max = ImGui.GetItemRectMax();
            LuminDraw.RectFilled(frame.DrawList, min, max, LuminTheme.Col(frame.Fill), frame.Rounding);
            if (frame.Border.W > 0)
                LuminDraw.Rect(frame.DrawList, min, max, LuminTheme.Col(frame.Border), frame.Rounding, 1f);
            if (frame.Marked)
            {
                var left = (float)Math.Clamp((_focusUntil - ImGui.GetTime()) / FocusSeconds, 0.0, 1.0);
                LuminDraw.Rect(frame.DrawList, min, max, LuminTheme.Col(LuminTheme.Accent, MathF.Min(1f, left * 2f)), frame.Rounding, LuminTheme.S(1.5f));
            }
        }

        frame.Splitter.Merge(frame.DrawList);
    }

    public readonly struct CardScope(bool active) : IDisposable
    {
        public void Dispose()
        {
            if (active)
                EndCard();
        }
    }

    /// <summary>
    /// Card title row: optional accent icon, primary title and an optional muted subtitle
    /// that stays on the same line when it fits and wraps below otherwise.
    /// </summary>
    public static void CardTitle(string title, FontAwesomeIcon? icon = null, string? subtitle = null, Vector4? iconColor = null)
    {
        // Frame-aligned so a toolbar button placed on the same line (SameLineRight) lines
        // up with the title text instead of sitting below it.
        ImGui.AlignTextToFramePadding();
        if (icon is { } glyph && LuminFonts.TryGetIconFont(out _))
        {
            LuminIcons.Inline(glyph, iconColor ?? LuminTheme.Accent);
            ImGui.SameLine(0, LuminTheme.S(8));
        }

        ImGui.TextColored(LuminTheme.TextPrimary, title);
        if (string.IsNullOrWhiteSpace(subtitle))
            return;

        ImGui.SameLine(0, LuminTheme.S(10));
        if (ImGui.GetContentRegionAvail().X < ImGui.CalcTextSize(subtitle).X)
            ImGui.NewLine();
        ImGui.TextColored(LuminTheme.TextMuted, subtitle);
    }

    /// <summary>
    /// Continues the current line with a toolbar of <paramref name="width"/> flush to the
    /// right edge. Returns false (after starting a new line) when it would not fit.
    /// </summary>
    public static bool SameLineRight(float width)
    {
        ImGui.SameLine(0, LuminTheme.S(8));
        var available = ImGui.GetContentRegionAvail().X;
        if (available < width)
        {
            ImGui.NewLine();
            return false;
        }

        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + available - width);
        return true;
    }

    /// <summary>Total width of a row of controls separated by the standard gap.</summary>
    public static float RowWidth(params float[] widths)
    {
        var total = 0f;
        for (var i = 0; i < widths.Length; i++)
            total += widths[i];
        return total + LuminTheme.S(8) * Math.Max(0, widths.Length - 1);
    }

    /// <summary>Vertical gap from the spacing scale.</summary>
    public static void Gap(float designHeight = LuminTheme.SpaceS)
        => ImGui.Dummy(new Vector2(0, LuminTheme.S(designHeight)));

    /// <summary>Thin divider line using the border token.</summary>
    public static void Divider()
    {
        var drawList = ImGui.GetWindowDrawList();
        var pos = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var y = MathF.Floor(pos.Y + LuminTheme.S(4)) + 0.5f;
        drawList.AddLine(new Vector2(pos.X, y), new Vector2(pos.X + width, y), LuminTheme.Col(LuminTheme.Border), 1f);
        ImGui.Dummy(new Vector2(width, LuminTheme.S(9)));
    }

    /// <summary>
    /// Begins a form row: a muted label column on wide layouts, a label line above the
    /// control on narrow ones. Returns the width left for the control.
    /// </summary>
    public static float FormRow(string label, float labelWidth = 112f, string? help = null)
    {
        var available = ImGui.GetContentRegionAvail().X;
        var labelColumn = LuminTheme.S(labelWidth);
        var stacked = LuminTheme.ToDesign(available) < labelWidth + 220f;
        var start = ImGui.GetCursorPosX();
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(LuminTheme.TextSecondary, label);
        if (help is not null && ImGui.IsItemHovered())
            ImGui.SetTooltip(help);
        if (stacked)
            return ImGui.GetContentRegionAvail().X;

        // SameLine(offset) would add the table column offset a second time inside cards;
        // SetCursorPosX uses the same window-local space as GetCursorPosX.
        ImGui.SameLine();
        ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), start + labelColumn));
        return MathF.Max(LuminTheme.S(80), available - labelColumn);
    }

    /// <summary>Muted caption line placed under a control, aligned with the control column.</summary>
    public static void FormHint(string text, float labelWidth = 112f, Vector4? color = null)
    {
        var available = ImGui.GetContentRegionAvail().X;
        var stacked = LuminTheme.ToDesign(available) < labelWidth + 220f;
        if (!stacked)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + LuminTheme.S(labelWidth));
        LuminWidgets.TextWrapped(color ?? LuminTheme.TextMuted, text);
    }

    /// <summary>Label / value pair on one line (value in primary text).</summary>
    public static void KeyValue(string key, string value, Vector4? valueColor = null, float keyWidth = 96f)
    {
        var start = ImGui.GetCursorPosX();
        ImGui.TextColored(LuminTheme.TextMuted, key);
        ImGui.SameLine();
        ImGui.SetCursorPosX(MathF.Max(ImGui.GetCursorPosX(), start + LuminTheme.S(keyWidth)));
        LuminWidgets.TextWrapped(valueColor ?? LuminTheme.TextPrimary, value);
    }
}
