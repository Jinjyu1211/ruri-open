using System;
using System.Numerics;
using Ruri.Core.Crafting;
using Ruri.Core.Models;

namespace Ruri.Ui.Lumin;

/// <summary>
/// One complete set of Lumin colour tokens. Every colour a Ruri window draws comes from the
/// active scheme (through <see cref="LuminPalette"/> / <see cref="LuminTheme"/>), so switching
/// the scheme restyles every window on the next frame. Pure data (no ImGui), so the
/// completeness and readability rules of both schemes are unit-tested.
/// </summary>
public sealed class LuminScheme
{
    /// <summary>Theme this scheme implements.</summary>
    public required UiThemeMode Mode { get; init; }

    /// <summary>Chinese display name (夜间 / 日间).</summary>
    public required string DisplayName { get; init; }

    /// <summary>True when surfaces are dark and text is light.</summary>
    public required bool IsDark { get; init; }

    // ---- Surfaces (elevation: background < panel < card; widget/hover/active for controls) ----

    public required Vector4 Background { get; init; }
    public required Vector4 Panel { get; init; }
    public required Vector4 Card { get; init; }
    public required Vector4 Widget { get; init; }
    public required Vector4 WidgetHover { get; init; }
    public required Vector4 WidgetActive { get; init; }
    public required Vector4 Border { get; init; }
    public required Vector4 BorderStrong { get; init; }

    // ---- Text hierarchy ----

    public required Vector4 TextPrimary { get; init; }
    public required Vector4 TextSecondary { get; init; }
    public required Vector4 TextMuted { get; init; }

    /// <summary>Disabled controls only; deliberately below body contrast.</summary>
    public required Vector4 TextDisabled { get; init; }

    // ---- Accent ----

    public required Vector4 Accent { get; init; }
    public required Vector4 AccentHover { get; init; }
    public required Vector4 AccentPressed { get; init; }

    /// <summary>Text on a filled accent surface.</summary>
    public required Vector4 OnAccent { get; init; }

    // ---- Status (icons, dots, bars and plain coloured text) ----

    public required Vector4 Good { get; init; }
    public required Vector4 Warn { get; init; }
    public required Vector4 Bad { get; init; }
    public required Vector4 Info { get; init; }

    /// <summary>Readable text on a soft tone fill (chips, banners, danger/warning buttons).</summary>
    public required Vector4 AccentText { get; init; }
    public required Vector4 GoodText { get; init; }
    public required Vector4 WarnText { get; init; }
    public required Vector4 BadText { get; init; }
    public required Vector4 InfoText { get; init; }

    // ---- Emergency stop (filled) ----

    public required Vector4 Emergency { get; init; }
    public required Vector4 EmergencyHover { get; init; }
    public required Vector4 EmergencyPressed { get; init; }
    public required Vector4 OnEmergency { get; init; }

    // ---- Effects and control details ----

    /// <summary>Soft tone fill strength of tinted buttons at rest / hovered / pressed.</summary>
    public required float SoftFill { get; init; }
    public required float SoftHover { get; init; }
    public required float SoftPressed { get; init; }

    /// <summary>Overlay (with alpha) that darkens/lightens alternate table rows.</summary>
    public required Vector4 ZebraTint { get; init; }

    /// <summary>Drop shadow of floating surfaces (toasts), with alpha.</summary>
    public required Vector4 Shadow { get; init; }

    /// <summary>Dim layer behind modal dialogs, with alpha.</summary>
    public required Vector4 ModalDim { get; init; }

    /// <summary>Knob of a switch in the off position.</summary>
    public required Vector4 SwitchOffKnob { get; init; }

    // ---- Game colours (crafting progress) ----

    /// <summary>Quality meter fill.</summary>
    public required Vector4 CraftQuality { get; init; }

    public required Vector4 ConditionGood { get; init; }
    public required Vector4 ConditionExcellent { get; init; }
    public required Vector4 ConditionPoor { get; init; }
    public required Vector4 ConditionCentered { get; init; }
    public required Vector4 ConditionSturdy { get; init; }
    public required Vector4 ConditionPliant { get; init; }
    public required Vector4 ConditionMalleable { get; init; }
    public required Vector4 ConditionPrimed { get; init; }
    public required Vector4 ConditionGoodOmen { get; init; }
    public required Vector4 ConditionRobust { get; init; }

    public Vector4 Tone(LuminTone tone) => tone switch
    {
        LuminTone.Accent => Accent,
        LuminTone.Good => Good,
        LuminTone.Warn => Warn,
        LuminTone.Bad => Bad,
        LuminTone.Info => Info,
        _ => TextMuted,
    };

    public Vector4 ToneText(LuminTone tone) => tone switch
    {
        LuminTone.Accent => AccentText,
        LuminTone.Good => GoodText,
        LuminTone.Warn => WarnText,
        LuminTone.Bad => BadText,
        LuminTone.Info => InfoText,
        _ => TextSecondary,
    };

    /// <summary>A tone blended into a surface (chip, banner and selection fills).</summary>
    public Vector4 Soft(LuminTone tone, float amount = 0.16f, Vector4? surface = null)
        => LuminPalette.Mix(surface ?? Card, Tone(tone), amount);

    /// <summary>Fill / hover / pressed / label / border colours of a command button.</summary>
    public LuminButtonColors Button(LuminButtonKind kind) => kind switch
    {
        LuminButtonKind.Primary => new(Accent, AccentHover, AccentPressed, OnAccent, Vector4.Zero),
        LuminButtonKind.Danger => new(
            Soft(LuminTone.Bad, SoftFill, Widget),
            Soft(LuminTone.Bad, SoftHover, Widget),
            Soft(LuminTone.Bad, SoftPressed, Widget),
            BadText,
            Bad with { W = 0.35f }),
        LuminButtonKind.Emergency => new(Emergency, EmergencyHover, EmergencyPressed, OnEmergency, Vector4.Zero),
        LuminButtonKind.Warning => new(
            Soft(LuminTone.Warn, SoftFill, Widget),
            Soft(LuminTone.Warn, SoftHover, Widget),
            Soft(LuminTone.Warn, SoftPressed, Widget),
            WarnText,
            Warn with { W = 0.35f }),
        LuminButtonKind.Ghost => new(Vector4.Zero, Widget, WidgetHover, TextSecondary, Vector4.Zero),
        _ => new(Widget, WidgetHover, WidgetActive, TextPrimary, BorderStrong with { W = 0.55f }),
    };

    /// <summary>
    /// Every disabled button looks the same whatever its kind: a plain widget plate with
    /// disabled text, so "cannot be clicked" reads instantly in both schemes (a faded
    /// accent plate made the label unreadable on light surfaces).
    /// </summary>
    public LuminButtonColors DisabledButton(LuminButtonKind kind) => kind == LuminButtonKind.Ghost
        ? new(Vector4.Zero, Vector4.Zero, Vector4.Zero, TextDisabled, Vector4.Zero)
        : new(Widget, Widget, Widget, TextDisabled, BorderStrong with { W = 0.45f });

    /// <summary>Badge colour of a crafting condition, close to the in-game status orb.</summary>
    public Vector4 Condition(CraftCondition condition) => condition switch
    {
        CraftCondition.Good => ConditionGood,
        CraftCondition.Excellent => ConditionExcellent,
        CraftCondition.Poor => ConditionPoor,
        CraftCondition.Centered => ConditionCentered,
        CraftCondition.Sturdy => ConditionSturdy,
        CraftCondition.Pliant => ConditionPliant,
        CraftCondition.Malleable => ConditionMalleable,
        CraftCondition.Primed => ConditionPrimed,
        CraftCondition.GoodOmen => ConditionGoodOmen,
        CraftCondition.Robust => ConditionRobust,
        _ => TextSecondary,
    };
}

/// <summary>Colours of one command button kind (see <see cref="LuminScheme.Button"/>).</summary>
public readonly record struct LuminButtonColors(Vector4 Fill, Vector4 Hover, Vector4 Active, Vector4 Text, Vector4 Border);

/// <summary>The two built-in schemes: 夜间 (dark, the original Lumin look) and 日间 (light).</summary>
public static class LuminSchemes
{
    // Local helper: the schemes must not touch LuminPalette's static state while they are
    // being initialised (LuminPalette.Current falls back to Dark).
    private static Vector4 Rgb(byte r, byte g, byte b, byte a = 255) => new(r / 255f, g / 255f, b / 255f, a / 255f);

    /// <summary>
    /// 夜间: the pre-2026-10-18 palette, except that captions (TextMuted) are slightly brighter
    /// so they stay at 4.5:1 on hovered rows, the emergency-stop hover is a touch darker, and
    /// danger/warning buttons tint less when hovered/pressed, so every label stays readable.
    /// </summary>
    public static LuminScheme Dark { get; } = new()
    {
        Mode = UiThemeMode.Dark,
        DisplayName = "夜间",
        IsDark = true,

        Background = Rgb(24, 24, 28),
        Panel = Rgb(29, 29, 35),
        Card = Rgb(34, 34, 41),
        Widget = Rgb(43, 43, 53),
        WidgetHover = Rgb(53, 53, 66),
        WidgetActive = Rgb(63, 63, 80),
        Border = Rgb(50, 50, 62),
        BorderStrong = Rgb(72, 72, 90),

        TextPrimary = Rgb(238, 238, 244),
        TextSecondary = Rgb(186, 186, 202),
        TextMuted = Rgb(158, 158, 178),
        TextDisabled = Rgb(104, 104, 122),

        Accent = Rgb(176, 180, 255),
        AccentHover = Rgb(196, 199, 255),
        AccentPressed = Rgb(150, 154, 232),
        OnAccent = Rgb(24, 24, 36),

        Good = Rgb(75, 205, 130),
        Warn = Rgb(235, 175, 60),
        Bad = Rgb(235, 100, 85),
        Info = Rgb(120, 160, 235),
        AccentText = Rgb(206, 208, 255),
        GoodText = Rgb(132, 226, 170),
        WarnText = Rgb(250, 208, 128),
        BadText = Rgb(255, 172, 162),
        InfoText = Rgb(168, 196, 250),

        Emergency = Rgb(196, 56, 52),
        EmergencyHover = Rgb(210, 64, 58),
        EmergencyPressed = Rgb(170, 46, 44),
        OnEmergency = Rgb(255, 255, 255),

        SoftFill = 0.20f,
        SoftHover = 0.28f,
        SoftPressed = 0.34f,
        ZebraTint = Rgb(255, 255, 255) with { W = 0.025f },
        Shadow = Rgb(0, 0, 0) with { W = 0.40f },
        ModalDim = Rgb(0, 0, 0) with { W = 0.55f },
        SwitchOffKnob = Rgb(112, 108, 150),

        CraftQuality = Rgb(250, 184, 76),
        ConditionGood = Rgb(240, 112, 122),
        ConditionExcellent = Rgb(222, 168, 255),
        ConditionPoor = Rgb(150, 150, 168),
        ConditionCentered = Rgb(236, 206, 92),
        ConditionSturdy = Rgb(112, 162, 240),
        ConditionPliant = Rgb(112, 212, 142),
        ConditionMalleable = Rgb(120, 140, 232),
        ConditionPrimed = Rgb(186, 128, 232),
        ConditionGoodOmen = Rgb(242, 164, 84),
        ConditionRobust = Rgb(92, 196, 204),
    };

    /// <summary>
    /// 日间: white cards on a cool grey background, near-black text and an indigo accent.
    /// Status colours are darkened so they stay readable as text on white.
    /// </summary>
    public static LuminScheme Light { get; } = new()
    {
        Mode = UiThemeMode.Light,
        DisplayName = "日间",
        IsDark = false,

        Background = Rgb(238, 240, 245),
        Panel = Rgb(246, 247, 250),
        Card = Rgb(255, 255, 255),
        Widget = Rgb(236, 238, 244),
        WidgetHover = Rgb(225, 228, 237),
        WidgetActive = Rgb(212, 216, 229),
        Border = Rgb(219, 222, 231),
        BorderStrong = Rgb(186, 191, 207),

        TextPrimary = Rgb(23, 25, 35),
        TextSecondary = Rgb(58, 62, 80),
        TextMuted = Rgb(92, 97, 118),
        TextDisabled = Rgb(150, 154, 172),

        Accent = Rgb(79, 84, 214),
        AccentHover = Rgb(66, 71, 196),
        AccentPressed = Rgb(56, 60, 172),
        OnAccent = Rgb(255, 255, 255),

        Good = Rgb(17, 120, 66),
        Warn = Rgb(150, 90, 0),
        Bad = Rgb(196, 48, 38),
        Info = Rgb(36, 99, 200),
        AccentText = Rgb(54, 58, 170),
        GoodText = Rgb(12, 98, 54),
        WarnText = Rgb(120, 70, 0),
        BadText = Rgb(158, 30, 24),
        InfoText = Rgb(24, 76, 162),

        Emergency = Rgb(196, 44, 40),
        EmergencyHover = Rgb(178, 36, 33),
        EmergencyPressed = Rgb(156, 30, 28),
        OnEmergency = Rgb(255, 255, 255),

        SoftFill = 0.10f,
        SoftHover = 0.18f,
        SoftPressed = 0.26f,
        ZebraTint = Rgb(20, 24, 40) with { W = 0.03f },
        Shadow = Rgb(20, 24, 40) with { W = 0.18f },
        ModalDim = Rgb(16, 18, 28) with { W = 0.35f },
        SwitchOffKnob = Rgb(150, 155, 176),

        CraftQuality = Rgb(176, 104, 0),
        ConditionGood = Rgb(196, 52, 70),
        ConditionExcellent = Rgb(140, 70, 200),
        ConditionPoor = Rgb(100, 100, 118),
        ConditionCentered = Rgb(150, 112, 0),
        ConditionSturdy = Rgb(40, 96, 196),
        ConditionPliant = Rgb(22, 128, 70),
        ConditionMalleable = Rgb(64, 82, 200),
        ConditionPrimed = Rgb(130, 64, 190),
        ConditionGoodOmen = Rgb(176, 92, 10),
        ConditionRobust = Rgb(0, 120, 130),
    };

    /// <summary>Every built-in scheme (tests iterate this).</summary>
    public static LuminScheme[] All { get; } = [Dark, Light];

    /// <summary>Scheme for a persisted mode; unknown values fall back to dark.</summary>
    public static LuminScheme For(UiThemeMode mode) => mode == UiThemeMode.Light ? Light : Dark;
}
