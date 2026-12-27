using System;
using System.Numerics;
using System.Threading;
using Ruri.Core.Models;

namespace Ruri.Ui.Lumin;

/// <summary>Semantic tone shared by chips, banners, buttons and status dots.</summary>
public enum LuminTone
{
    Neutral,
    Accent,
    Good,
    Warn,
    Bad,
    Info,
}

/// <summary>
/// Colour tokens of the active Lumin scheme (no ImGui dependency, so the readability rules
/// are unit-tested). Every token reads <see cref="Current"/>, so <see cref="Use"/> restyles
/// every window from the next frame on. The schemes themselves live in
/// <see cref="LuminSchemes"/>; surfaces are listed from back to front and every text token
/// keeps at least 4.5:1 contrast on every surface it is used on, in both schemes.
/// </summary>
public static class LuminPalette
{
    private static LuminScheme? _current;
    private static int _revision;

    /// <summary>The active scheme (夜间 until <see cref="Use"/> selects another one).</summary>
    public static LuminScheme Current => Volatile.Read(ref _current) ?? LuminSchemes.Dark;

    /// <summary>Increments whenever the active scheme changes (for colour caches).</summary>
    public static int Revision => Volatile.Read(ref _revision);

    /// <summary>Selects the active scheme. Returns true when it actually changed.</summary>
    public static bool Use(LuminScheme scheme)
    {
        ArgumentNullException.ThrowIfNull(scheme);
        if (ReferenceEquals(Current, scheme))
            return false;
        Volatile.Write(ref _current, scheme);
        Interlocked.Increment(ref _revision);
        return true;
    }

    /// <summary>Selects the scheme of a persisted theme mode (unknown values → 夜间).</summary>
    public static bool Use(UiThemeMode mode) => Use(LuminSchemes.For(mode));

    // ---- Surfaces (elevation: background < panel < card < widget < hover < active) ----

    /// <summary>Window background.</summary>
    public static Vector4 Background => Current.Background;

    /// <summary>Fixed chrome: navigation rail, status header, popups.</summary>
    public static Vector4 Panel => Current.Panel;

    /// <summary>Content cards that group one task.</summary>
    public static Vector4 Card => Current.Card;

    /// <summary>Inputs, secondary buttons and other interactive plates.</summary>
    public static Vector4 Widget => Current.Widget;

    public static Vector4 WidgetHover => Current.WidgetHover;
    public static Vector4 WidgetActive => Current.WidgetActive;
    public static Vector4 Border => Current.Border;
    public static Vector4 BorderStrong => Current.BorderStrong;

    // ---- Text hierarchy (weight comes from contrast; the font has a single size) ----

    /// <summary>Titles, values and primary labels.</summary>
    public static Vector4 TextPrimary => Current.TextPrimary;

    /// <summary>Body copy and secondary labels.</summary>
    public static Vector4 TextSecondary => Current.TextSecondary;

    /// <summary>Captions, hints and column headers (still >= 4.5:1 on widgets).</summary>
    public static Vector4 TextMuted => Current.TextMuted;

    /// <summary>Disabled controls only; deliberately below body contrast.</summary>
    public static Vector4 TextDisabled => Current.TextDisabled;

    // ---- Accent ----

    public static Vector4 Accent => Current.Accent;
    public static Vector4 AccentHover => Current.AccentHover;
    public static Vector4 AccentPressed => Current.AccentPressed;

    /// <summary>Text drawn on a filled accent surface.</summary>
    public static Vector4 OnAccent => Current.OnAccent;

    // ---- Semantic status colours (always paired with text or an icon) ----

    public static Vector4 Good => Current.Good;
    public static Vector4 Warn => Current.Warn;
    public static Vector4 Bad => Current.Bad;
    public static Vector4 Info => Current.Info;

    /// <summary>Filled emergency control; <see cref="OnEmergency"/> text stays above 4.5:1.</summary>
    public static Vector4 Emergency => Current.Emergency;
    public static Vector4 EmergencyHover => Current.EmergencyHover;
    public static Vector4 EmergencyPressed => Current.EmergencyPressed;
    public static Vector4 OnEmergency => Current.OnEmergency;

    // ---- Effects ----

    public static Vector4 ZebraTint => Current.ZebraTint;
    public static Vector4 Shadow => Current.Shadow;
    public static Vector4 ModalDim => Current.ModalDim;

    public static Vector4 Tone(LuminTone tone) => Current.Tone(tone);

    /// <summary>Readable foreground for text drawn on a soft tone background.</summary>
    public static Vector4 ToneText(LuminTone tone) => Current.ToneText(tone);

    /// <summary>A tone blended into a surface; used for chip, banner and selection fills.</summary>
    public static Vector4 Soft(LuminTone tone, float amount = 0.16f, Vector4? surface = null)
        => Current.Soft(tone, amount, surface);

    /// <summary>
    /// <paramref name="color"/> moved toward the scheme's primary text colour until it reads
    /// at <paramref name="minimumRatio"/> on <paramref name="background"/> (for text in an
    /// arbitrary colour, such as crafting condition badges). Unchanged when already readable.
    /// </summary>
    public static Vector4 Readable(Vector4 color, Vector4 background, double minimumRatio = 4.5)
        => Readable(Current, color, background, minimumRatio);

    /// <inheritdoc cref="Readable(Vector4, Vector4, double)"/>
    public static Vector4 Readable(LuminScheme scheme, Vector4 color, Vector4 background, double minimumRatio = 4.5)
    {
        var opaque = color with { W = 1f };
        if (ContrastRatio(opaque, background) >= minimumRatio)
            return opaque;
        for (var step = 1; step <= 10; step++)
        {
            var candidate = Mix(opaque, scheme.TextPrimary with { W = 1f }, step / 10f);
            if (ContrastRatio(candidate, background) >= minimumRatio)
                return candidate;
        }

        return scheme.TextPrimary;
    }

    public static Vector4 Mix(Vector4 from, Vector4 to, float amount)
    {
        var t = Math.Clamp(amount, 0f, 1f);
        return new Vector4(
            from.X + (to.X - from.X) * t,
            from.Y + (to.Y - from.Y) * t,
            from.Z + (to.Z - from.Z) * t,
            from.W + (to.W - from.W) * t);
    }

    public static Vector4 WithAlpha(Vector4 color, float alpha) => color with { W = alpha };

    public static Vector4 Rgb(byte r, byte g, byte b, byte a = 255)
        => new(r / 255f, g / 255f, b / 255f, a / 255f);

    /// <summary>WCAG 2.x relative luminance of an opaque sRGB colour.</summary>
    public static double RelativeLuminance(Vector4 color)
    {
        static double Channel(float value)
        {
            var c = Math.Clamp((double)value, 0d, 1d);
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(color.X) + 0.7152 * Channel(color.Y) + 0.0722 * Channel(color.Z);
    }

    /// <summary>
    /// WCAG contrast ratio of <paramref name="foreground"/> (alpha-composited over the
    /// background first) against an opaque <paramref name="background"/>.
    /// </summary>
    public static double ContrastRatio(Vector4 foreground, Vector4 background)
    {
        var composite = Mix(background, foreground with { W = 1f }, foreground.W);
        var a = RelativeLuminance(composite);
        var b = RelativeLuminance(background);
        var lighter = Math.Max(a, b);
        var darker = Math.Min(a, b);
        return (lighter + 0.05) / (darker + 0.05);
    }
}
