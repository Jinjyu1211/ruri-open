using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace Ruri.Ui.Lumin;

/// <summary>
/// Lumin visual theme for the Ruri windows: colour tokens (see <see cref="LuminPalette"/>),
/// spacing/radius scale, control metrics and the scoped global style. Values started from
/// framework/settings/colors.h + elements.h of the Lumin-Free-Imgui-Menu project (MIT),
/// independently adapted for Dalamud API 15. Scale follows the active ImGui font so the
/// design stays crisp at any UI scale without applying Dalamud's scale twice.
/// </summary>
public static class LuminTheme
{
    // ---- Colour tokens ---------------------------------------------------------
    // Properties (not fields): each read returns the active scheme's value, so a theme
    // switch (LuminPalette.Use) restyles every window from the next frame on.

    public static Vector4 Background => LuminPalette.Background;
    public static Vector4 Panel => LuminPalette.Panel;
    public static Vector4 Card => LuminPalette.Card;
    public static Vector4 Widget => LuminPalette.Widget;
    public static Vector4 WidgetHover => LuminPalette.WidgetHover;
    public static Vector4 WidgetActive => LuminPalette.WidgetActive;
    public static Vector4 Border => LuminPalette.Border;
    public static Vector4 BorderStrong => LuminPalette.BorderStrong;

    public static Vector4 TextPrimary => LuminPalette.TextPrimary;
    public static Vector4 TextSecondary => LuminPalette.TextSecondary;
    public static Vector4 TextMuted => LuminPalette.TextMuted;
    public static Vector4 TextDisabled => LuminPalette.TextDisabled;

    public static Vector4 Accent => LuminPalette.Accent;
    public static Vector4 AccentHover => LuminPalette.AccentHover;
    public static Vector4 AccentPressed => LuminPalette.AccentPressed;
    public static Vector4 OnAccent => LuminPalette.OnAccent;

    public static Vector4 StatusGood => LuminPalette.Good;
    public static Vector4 StatusWarn => LuminPalette.Warn;
    public static Vector4 StatusBad => LuminPalette.Bad;
    public static Vector4 StatusInfo => LuminPalette.Info;

    /// <summary>Neutral texture tint (images keep their own colours); not a theme colour.</summary>
    public static readonly Vector4 ImageTint = Vector4.One;

    public static readonly Vector4 Transparent = Vector4.Zero;

    // Switch track/knob colours.
    public static Vector4 OnTrack => LuminPalette.Mix(Widget, Accent, LuminPalette.Current.IsDark ? 0.22f : 0.16f);
    public static Vector4 OffTrack => Widget;
    public static Vector4 OnKnob => Accent;
    public static Vector4 OffKnob => LuminPalette.Current.SwitchOffKnob;
    public static Vector4 ErrorAccent => StatusBad;

    // ---- Spacing / radius scale (design px, convert with S()) --------------------

    public const float SpaceXs = 4f;
    public const float SpaceS = 8f;
    public const float SpaceM = 12f;
    public const float SpaceL = 16f;
    public const float SpaceXl = 24f;

    public const float RadiusSm = 6f;
    public const float RadiusMd = 8f;
    public const float RadiusLg = 12f;
    public const float RadiusPill = 999f;

    public static readonly Vector2 Padding = new(12, 12);
    public static readonly Vector2 CardPadding = new(14, 12);
    public const float WindowRounding = 12f;
    public const float ChildRounding = 10f;
    public const float FrameRounding = RadiusMd;
    public const float PopupRounding = 10f;
    public const float TabRounding = RadiusMd;
    public const float ScrollbarRounding = 8f;
    public const float SearchFieldHeight = 40f;
    public const float ResultRowHeight = 42f;
    public const float DetailIconSize = 48f;
    public const float RowIconSize = 28f;

    /// <summary>
    /// The UI font size used when the Lumin metrics were tuned. Dalamud's
    /// default UI font is approximately 17px.
    /// </summary>
    public const float DesignFontSize = 17f;

    /// <summary>
    /// Design-space to screen-space scale. ImGui.GetFontSize() already includes
    /// the user's Dalamud/DPI scale, so multiplying GlobalScale again would make
    /// title-bar controls, switches and command buttons grow twice.
    /// </summary>
    public static float Scale => CalculateScale(ImGui.GetFontSize());

    public static float CalculateScale(float fontSize) =>
        fontSize > 0f ? fontSize / DesignFontSize : 1f;

    /// <summary>Frame height implied by the design font plus its 6px frame padding.</summary>
    private const float DesignFrameHeight = DesignFontSize + 6f * 2f;

    public static float S(float value) => MathF.Round(value * Scale);

    public static Vector2 S(float x, float y) => new(MathF.Round(x * Scale), MathF.Round(y * Scale));

    public static Vector2 S(Vector2 value) => new(MathF.Round(value.X * Scale), MathF.Round(value.Y * Scale));

    /// <summary>
    /// Inverse of <see cref="S(float)"/>: converts a measured screen width back
    /// into design space, so layout breakpoints stay comparable to the design
    /// constants they are tested against instead of drifting with font size.
    /// </summary>
    public static float ToDesign(float screenValue) => screenValue / Scale;

    /// <summary>
    /// Height of an element slot that holds text, as a multiple of ImGui's own frame
    /// height so Lumin widgets stay proportional to the stock widgets they sit next to.
    /// </summary>
    public static float SlotHeight(float designHeight) =>
        MathF.Round(ImGui.GetFrameHeight() * (designHeight / DesignFrameHeight));

    /// <summary>Standard command button height.</summary>
    public static float ButtonHeight => SlotHeight(34f);

    /// <summary>Compact button height used inside tables and cards.</summary>
    public static float SmallButtonHeight => MathF.Max(ImGui.GetFrameHeight(), SlotHeight(28f));

    public static uint Col(Vector4 color, float alphaMul = 1f)
        => ImGui.GetColorU32(new Vector4(color.X, color.Y, color.Z, color.W * alphaMul));

    public static Vector4 ToneColor(LuminTone tone) => LuminPalette.Tone(tone);

    // The colour half of the global style only depends on the active (immutable) scheme, so
    // it is computed once per scheme instead of per window per frame.
    private static LuminScheme? _globalColorScheme;
    private static (ImGuiCol Col, Vector4 Value)[] _globalColors = [];

    private static (ImGuiCol Col, Vector4 Value)[] GlobalColors()
    {
        var scheme = LuminPalette.Current;
        if (ReferenceEquals(scheme, _globalColorScheme))
            return _globalColors;

        var accentSoft = LuminPalette.Soft(LuminTone.Accent, 0.20f);
        _globalColors =
        [
            (ImGuiCol.WindowBg, Background),
            (ImGuiCol.ChildBg, Transparent),
            (ImGuiCol.PopupBg, Panel),
            (ImGuiCol.FrameBg, Widget),
            (ImGuiCol.FrameBgHovered, WidgetHover),
            (ImGuiCol.FrameBgActive, WidgetActive),
            (ImGuiCol.Text, TextPrimary),
            (ImGuiCol.TextDisabled, TextMuted),
            (ImGuiCol.Border, Border),
            (ImGuiCol.BorderShadow, Transparent),
            (ImGuiCol.Separator, Border),
            (ImGuiCol.SeparatorHovered, BorderStrong),
            (ImGuiCol.SeparatorActive, Accent),
            (ImGuiCol.Header, accentSoft),
            (ImGuiCol.HeaderHovered, LuminPalette.Soft(LuminTone.Accent, 0.30f)),
            (ImGuiCol.HeaderActive, LuminPalette.Soft(LuminTone.Accent, 0.38f)),
            (ImGuiCol.Button, Widget),
            (ImGuiCol.ButtonHovered, WidgetHover),
            (ImGuiCol.ButtonActive, WidgetActive),
            (ImGuiCol.CheckMark, Accent),
            (ImGuiCol.SliderGrab, Accent),
            (ImGuiCol.SliderGrabActive, AccentHover),
            (ImGuiCol.ScrollbarBg, Transparent),
            (ImGuiCol.ScrollbarGrab, WidgetActive),
            (ImGuiCol.ScrollbarGrabHovered, BorderStrong),
            (ImGuiCol.ScrollbarGrabActive, Accent),
            (ImGuiCol.Tab, Widget),
            (ImGuiCol.TabHovered, WidgetHover),
            // Left unstyled these keep Dalamud's default red, which clashes badly with Lumin.
            (ImGuiCol.TabActive, accentSoft),
            (ImGuiCol.TabUnfocused, Widget),
            (ImGuiCol.TabUnfocusedActive, accentSoft),
            (ImGuiCol.TitleBg, Panel),
            (ImGuiCol.TitleBgActive, LuminPalette.Mix(Panel, Card, 0.6f)),
            (ImGuiCol.TitleBgCollapsed, Panel),
            (ImGuiCol.TableHeaderBg, LuminPalette.Mix(Card, Widget, 0.55f)),
            (ImGuiCol.TableBorderStrong, Border),
            (ImGuiCol.TableBorderLight, LuminPalette.Mix(Card, Border, 0.75f)),
            (ImGuiCol.TableRowBg, Transparent),
            (ImGuiCol.TableRowBgAlt, LuminPalette.ZebraTint),
            (ImGuiCol.TextSelectedBg, LuminPalette.WithAlpha(Accent, 0.30f)),
            (ImGuiCol.PlotHistogram, Accent),
            (ImGuiCol.PlotHistogramHovered, AccentHover),
            (ImGuiCol.NavHighlight, Accent),
            (ImGuiCol.ModalWindowDimBg, LuminPalette.ModalDim),
            (ImGuiCol.ResizeGrip, LuminPalette.WithAlpha(Accent, 0.12f)),
            (ImGuiCol.ResizeGripHovered, LuminPalette.WithAlpha(Accent, 0.45f)),
            (ImGuiCol.ResizeGripActive, Accent),
            (ImGuiCol.DragDropTarget, Accent),
            // The remaining colours are set too, so no Dalamud default (dark) colour leaks into
            // the light scheme.
            (ImGuiCol.MenuBarBg, Panel),
            (ImGuiCol.PlotLines, Accent),
            (ImGuiCol.PlotLinesHovered, AccentHover),
            (ImGuiCol.NavWindowingHighlight, Accent),
            (ImGuiCol.NavWindowingDimBg, LuminPalette.ModalDim),
            (ImGuiCol.DockingPreview, LuminPalette.WithAlpha(Accent, 0.45f)),
            (ImGuiCol.DockingEmptyBg, Background),
        ];
        _globalColorScheme = scheme;
        return _globalColors;
    }

    /// <summary>
    /// Push the Lumin look onto the current window's full frame. The returned
    /// scope owns every pushed color/var and restores them on Dispose, so the
    /// style never leaks into other plugins even if a draw is interrupted.
    /// </summary>
    public static LuminUiStyleScope PushGlobalStyle()
    {
        var scope = new LuminUiStyleScope();
        foreach (var (col, value) in GlobalColors())
            PushColor(scope, col, value);

        PushVar(scope, ImGuiStyleVar.WindowRounding, S(WindowRounding));
        PushVar(scope, ImGuiStyleVar.ChildRounding, S(ChildRounding));
        PushVar(scope, ImGuiStyleVar.FrameRounding, S(FrameRounding));
        PushVar(scope, ImGuiStyleVar.PopupRounding, S(PopupRounding));
        PushVar(scope, ImGuiStyleVar.TabRounding, S(TabRounding));
        PushVar(scope, ImGuiStyleVar.GrabRounding, S(RadiusSm));
        PushVar(scope, ImGuiStyleVar.WindowPadding, S(Padding));
        PushVar(scope, ImGuiStyleVar.FramePadding, S(10, 6));
        PushVar(scope, ImGuiStyleVar.ItemSpacing, S(8, 8));
        PushVar(scope, ImGuiStyleVar.ItemInnerSpacing, S(6, 6));
        PushVar(scope, ImGuiStyleVar.CellPadding, S(8, 6));
        PushVar(scope, ImGuiStyleVar.IndentSpacing, S(16));
        PushVar(scope, ImGuiStyleVar.ScrollbarSize, S(12));
        PushVar(scope, ImGuiStyleVar.ScrollbarRounding, S(ScrollbarRounding));
        PushVar(scope, ImGuiStyleVar.WindowBorderSize, 1f);
        PushVar(scope, ImGuiStyleVar.ChildBorderSize, 1f);
        PushVar(scope, ImGuiStyleVar.PopupBorderSize, 1f);
        PushVar(scope, ImGuiStyleVar.FrameBorderSize, 0f);

        return scope;
    }

    internal static void PushColor(LuminUiStyleScope scope, ImGuiCol col, Vector4 value)
    {
        ImGui.PushStyleColor(col, value);
        scope.RecordColor();
    }

    internal static void PushVar(LuminUiStyleScope scope, ImGuiStyleVar var, float value)
    {
        ImGui.PushStyleVar(var, value);
        scope.RecordVar();
    }

    internal static void PushVar(LuminUiStyleScope scope, ImGuiStyleVar var, Vector2 value)
    {
        ImGui.PushStyleVar(var, value);
        scope.RecordVar();
    }
}

/// <summary>Owns the pushed Lumin style stack for one window frame.</summary>
public sealed class LuminUiStyleScope : IDisposable
{
    private int _colorCount;
    private int _varCount;
    private bool _disposed;

    internal void RecordColor() => _colorCount++;

    internal void RecordVar() => _varCount++;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_varCount > 0)
        {
            ImGui.PopStyleVar(_varCount);
        }

        if (_colorCount > 0)
        {
            ImGui.PopStyleColor(_colorCount);
        }

        _disposed = true;
    }
}
