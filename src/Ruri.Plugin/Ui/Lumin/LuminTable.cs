using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace Ruri.Ui.Lumin;

/// <summary>Column definition for <see cref="LuminTable.Begin"/>.</summary>
public readonly record struct LuminColumn(string Label, float Width = 0f, bool Stretch = false, bool AlignRight = false)
{
    public static LuminColumn Fixed(string label, float designWidth, bool alignRight = false)
        => new(label, designWidth, false, alignRight);

    public static LuminColumn Fill(string label, float weight = 1f)
        => new(label, weight, true);
}

/// <summary>
/// Consistent data tables: sticky muted header (numeric columns right-aligned), zebra
/// rows, subtle full-row hover/selection via a spanning selectable, and helpers for
/// right-aligned numeric cells. Long lists should combine <see cref="Begin"/> (with a
/// height) and <see cref="ClippedRows"/> so only visible rows are submitted.
/// </summary>
public static class LuminTable
{
    private static readonly Stack<IReadOnlyList<LuminColumn>> ColumnStack = new();

    /// <summary>
    /// Begins a table. Height &gt; 0 makes it scroll with a frozen header row; 0 sizes it
    /// to its content. Returns false when the table is clipped (do not call End then).
    /// </summary>
    public static bool Begin(string id, IReadOnlyList<LuminColumn> columns, float height = 0f, bool zebra = true, bool outerBorder = false)
    {
        var flags = ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.PadOuterX | ImGuiTableFlags.NoSavedSettings;
        if (zebra)
            flags |= ImGuiTableFlags.RowBg;
        if (outerBorder)
            flags |= ImGuiTableFlags.BordersOuter;
        if (height > 0)
            flags |= ImGuiTableFlags.ScrollY;

        bool open;
        using (LuminScope.Var(ImGuiStyleVar.CellPadding, LuminTheme.S(8, 6)))
            open = ImGui.BeginTable(id, columns.Count, flags, new Vector2(0, height));
        if (!open)
            return false;

        foreach (var column in columns)
        {
            if (column.Stretch)
                ImGui.TableSetupColumn(column.Label, ImGuiTableColumnFlags.WidthStretch, column.Width <= 0 ? 1f : column.Width);
            else
                ImGui.TableSetupColumn(column.Label, ImGuiTableColumnFlags.WidthFixed, LuminTheme.S(column.Width));
        }

        if (height > 0)
            ImGui.TableSetupScrollFreeze(0, 1);
        HeaderRow(columns);
        ColumnStack.Push(columns);
        return true;
    }

    public static void End()
    {
        if (ColumnStack.Count > 0)
            ColumnStack.Pop();
        ImGui.EndTable();
    }

    private static void HeaderRow(IReadOnlyList<LuminColumn> columns)
    {
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers, ImGui.GetTextLineHeight() + LuminTheme.S(6));
        for (var i = 0; i < columns.Count; i++)
        {
            ImGui.TableSetColumnIndex(i);
            var label = columns[i].Label;
            if (label.StartsWith("##", StringComparison.Ordinal))
                continue;
            if (columns[i].AlignRight)
                AlignRight(ImGui.CalcTextSize(label).X);
            ImGui.TextColored(LuminTheme.TextMuted, label);
        }
    }

    /// <summary>
    /// Starts a data row with a full-width hover/selection highlight. Cell widgets drawn
    /// afterwards stay interactive (the highlight allows overlap). Returns true when the
    /// row background itself was clicked.
    /// </summary>
    public static bool Row(string id, float minHeight = 0f, bool selected = false, bool interactive = true)
    {
        ImGui.TableNextRow(ImGuiTableRowFlags.None, minHeight);
        ImGui.TableSetColumnIndex(0);
        if (!interactive)
        {
            if (selected)
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, LuminTheme.Col(LuminPalette.Soft(LuminTone.Accent, 0.18f)));
            return false;
        }

        var cursor = ImGui.GetCursorPos();
        bool clicked;
        using (LuminScope.Style()
                   .Color(ImGuiCol.Header, LuminPalette.Soft(LuminTone.Accent, 0.20f))
                   .Color(ImGuiCol.HeaderHovered, LuminPalette.WithAlpha(LuminTheme.WidgetHover, 0.55f))
                   .Color(ImGuiCol.HeaderActive, LuminPalette.WithAlpha(LuminTheme.WidgetActive, 0.65f)))
        {
            clicked = ImGui.Selectable(
                "##row-" + id,
                selected,
                ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowItemOverlap,
                new Vector2(0, MathF.Max(minHeight - LuminTheme.S(12), ImGui.GetTextLineHeight())));
        }

        ImGui.SetCursorPos(cursor);
        return clicked;
    }

    /// <summary>Plain row (no hover highlight) for read-only summaries.</summary>
    public static void PlainRow(float minHeight = 0f) => ImGui.TableNextRow(ImGuiTableRowFlags.None, minHeight);

    /// <summary>Moves the cursor so an item of <paramref name="width"/> ends at the cell's right edge.</summary>
    public static void AlignRight(float width)
    {
        var available = ImGui.GetContentRegionAvail().X;
        if (available > width)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + available - width);
    }

    /// <summary>Right-aligned text cell (numbers, prices, counts).</summary>
    public static void NumberCell(string text, Vector4? color = null)
    {
        AlignRight(ImGui.CalcTextSize(text).X);
        ImGui.TextColored(color ?? LuminTheme.TextPrimary, text);
    }

    /// <summary>Vertically centres text in a row whose height exceeds the line height.</summary>
    public static void CenterTextInRow(float rowHeight)
    {
        var offset = (rowHeight - ImGui.GetTextLineHeight()) * 0.5f - LuminTheme.S(6);
        if (offset > 0)
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + offset);
    }

    /// <summary>
    /// Submits only the visible rows of a uniform-height list through ImGuiListClipper.
    /// <paramref name="drawRow"/> receives the row index; the clipper is always ended and
    /// destroyed, even when a row throws.
    /// </summary>
    public static void ClippedRows(int count, float rowHeight, Action<int> drawRow)
    {
        if (count <= 0)
            return;

        var clipper = ImGui.ImGuiListClipper();
        try
        {
            // A non-positive height lets the clipper measure the first row itself.
            if (rowHeight > 0)
                clipper.Begin(count, rowHeight);
            else
                clipper.Begin(count);
            while (clipper.Step())
            {
                for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                    drawRow(i);
            }

            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }
    }
}

/// <summary>Result of a confirmation modal frame.</summary>
public enum LuminConfirmResult
{
    None,
    Confirmed,
    Cancelled,
    /// <summary>Third option (e.g. "追加") when the modal offers one.</summary>
    Alternate,
}

/// <summary>Confirmation dialogs for destructive or irreversible actions.</summary>
public static class LuminPopups
{
    /// <summary>
    /// Draws the modal opened by <c>ImGui.OpenPopup(popupId)</c> in the same ID scope.
    /// Esc cancels. Returns the user's decision for this frame.
    /// </summary>
    public static LuminConfirmResult Confirm(
        string popupId,
        string title,
        string body,
        string confirmLabel,
        LuminButtonKind confirmKind = LuminButtonKind.Danger,
        string cancelLabel = "取消",
        string? alternateLabel = null,
        Dalamud.Interface.FontAwesomeIcon? icon = null)
    {
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.GetCenter(), ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        var result = LuminConfirmResult.None;
        using var style = LuminScope.Var(ImGuiStyleVar.WindowPadding, LuminTheme.S(18, 16));
        if (!ImGui.BeginPopupModal(popupId, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoSavedSettings))
            return result;

        var wrap = MathF.Min(LuminTheme.S(380), viewport.WorkSize.X - LuminTheme.S(80));
        var tone = confirmKind is LuminButtonKind.Danger or LuminButtonKind.Emergency ? LuminTone.Bad : LuminTone.Accent;
        var glyph = icon ?? (tone == LuminTone.Bad ? Dalamud.Interface.FontAwesomeIcon.ExclamationTriangle : Dalamud.Interface.FontAwesomeIcon.InfoCircle);
        LuminLayout.CardTitle(title, glyph, iconColor: LuminPalette.Tone(tone));
        ImGui.Dummy(new Vector2(wrap, LuminTheme.S(4)));
        using (LuminScope.TextWrap(ImGui.GetCursorPosX() + wrap))
            ImGui.TextColored(LuminTheme.TextSecondary, body);
        ImGui.Dummy(new Vector2(0, LuminTheme.S(8)));

        var confirmWidth = LuminButtons.Width(confirmLabel);
        var cancelWidth = LuminButtons.Width(cancelLabel);
        var alternateWidth = alternateLabel is null ? 0f : LuminButtons.Width(alternateLabel);
        var total = confirmWidth + cancelWidth + (alternateLabel is null ? 0f : alternateWidth + LuminTheme.S(8)) + LuminTheme.S(8);
        var row = MathF.Max(wrap, total);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + row - total);
        if (LuminButtons.Button(popupId + "-cancel", cancelLabel, kind: LuminButtonKind.Secondary, width: cancelWidth))
            result = LuminConfirmResult.Cancelled;
        if (alternateLabel is not null)
        {
            ImGui.SameLine(0, LuminTheme.S(8));
            if (LuminButtons.Button(popupId + "-alternate", alternateLabel, kind: LuminButtonKind.Secondary, width: alternateWidth))
                result = LuminConfirmResult.Alternate;
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button(popupId + "-confirm", confirmLabel, kind: confirmKind, width: confirmWidth))
            result = LuminConfirmResult.Confirmed;
        if (result == LuminConfirmResult.None && ImGui.IsKeyPressed(ImGuiKey.Escape, false))
            result = LuminConfirmResult.Cancelled;

        if (result != LuminConfirmResult.None)
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
        return result;
    }
}
