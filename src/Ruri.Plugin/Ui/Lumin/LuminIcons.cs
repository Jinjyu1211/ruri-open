using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;

namespace Ruri.Ui.Lumin;

/// <summary>
/// Indirection over the FontAwesome icon font. In game the window hosts register
/// <c>UiBuilder.IconFont</c>; the offline preview harness registers its own atlas font.
/// When no provider is registered every icon helper degrades to "no icon" instead of
/// touching a Dalamud static that does not exist outside the game.
/// </summary>
public static class LuminFonts
{
    private static Func<ImFontPtr>? _iconFontProvider;

    public static void UseIconFont(Func<ImFontPtr>? provider) => _iconFontProvider = provider;

    public static bool TryGetIconFont(out ImFontPtr font)
    {
        font = default;
        if (_iconFontProvider is null)
            return false;
        try
        {
            font = _iconFontProvider();
        }
        catch (Exception)
        {
            return false;
        }

        return !font.IsNull;
    }
}

/// <summary>FontAwesome glyph helpers (cached glyph strings, measurement, drawing).</summary>
public static class LuminIcons
{
    private static readonly Dictionary<FontAwesomeIcon, string> Glyphs = [];

    public static string Glyph(FontAwesomeIcon icon)
    {
        if (!Glyphs.TryGetValue(icon, out var glyph))
        {
            glyph = char.ConvertFromUtf32((int)icon);
            Glyphs[icon] = glyph;
        }

        return glyph;
    }

    /// <summary>Icon size at the current font size; zero when no icon font is available.</summary>
    public static Vector2 Measure(FontAwesomeIcon icon)
    {
        if (!LuminFonts.TryGetIconFont(out var font))
            return Vector2.Zero;
        ImGui.PushFont(font);
        var size = ImGui.CalcTextSize(Glyph(icon));
        ImGui.PopFont();
        return size;
    }

    /// <summary>Draws a glyph with its top-left at <paramref name="pos"/>.</summary>
    public static void Draw(ImDrawListPtr drawList, Vector2 pos, uint color, FontAwesomeIcon icon)
    {
        if (!LuminFonts.TryGetIconFont(out var font))
            return;
        // Native size of the icon atlas font: re-scaling glyphs here would blur them.
        drawList.AddText(font, font.FontSize, new Vector2(MathF.Round(pos.X), MathF.Round(pos.Y)), color, Glyph(icon));
    }

    /// <summary>Draws a glyph centred in the given rectangle.</summary>
    public static void DrawCentered(ImDrawListPtr drawList, Vector2 min, Vector2 max, uint color, FontAwesomeIcon icon)
    {
        var size = Measure(icon);
        if (size == Vector2.Zero)
            return;
        Draw(drawList, min + (max - min - size) * 0.5f, color, icon);
    }

    /// <summary>Inline icon laid out like text (participates in SameLine/ItemSize).</summary>
    public static void Inline(FontAwesomeIcon icon, Vector4 color)
    {
        if (!LuminFonts.TryGetIconFont(out var font))
            return;
        ImGui.PushFont(font);
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(Glyph(icon));
        ImGui.PopStyleColor();
        ImGui.PopFont();
    }
}
