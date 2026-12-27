using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Ruri.Core.Crafting;
using Ruri.Core.Models;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Tests that read or switch the process-wide active Lumin scheme share this collection so
/// they never run in parallel with each other.
/// </summary>
[CollectionDefinition(Name)]
public sealed class LuminPaletteCollection
{
    public const string Name = "LuminPalette";
}

[Collection(LuminPaletteCollection.Name)]
public sealed class LuminSchemeTests
{
    /// <summary>Colour tokens that are overlays and intentionally translucent.</summary>
    private static readonly HashSet<string> TranslucentTokens =
    [
        nameof(LuminScheme.ZebraTint),
        nameof(LuminScheme.Shadow),
        nameof(LuminScheme.ModalDim),
    ];

    public static IEnumerable<object[]> Schemes()
        => LuminSchemes.All.Select(scheme => new object[] { scheme.Mode });

    private static LuminScheme S(UiThemeMode mode) => LuminSchemes.For(mode);

    private static IEnumerable<(string Name, Vector4 Color)> ColorTokens(LuminScheme scheme)
        => typeof(LuminScheme)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.PropertyType == typeof(Vector4))
            .Select(property => (property.Name, (Vector4)property.GetValue(scheme)!));

    private static (string Name, Vector4 Color)[] Surfaces(LuminScheme scheme) =>
    [
        (nameof(LuminScheme.Background), scheme.Background),
        (nameof(LuminScheme.Panel), scheme.Panel),
        (nameof(LuminScheme.Card), scheme.Card),
        (nameof(LuminScheme.Widget), scheme.Widget),
    ];

    private static void AssertReadable(Vector4 foreground, Vector4 background, string what, double minimum = 4.5)
    {
        var ratio = LuminPalette.ContrastRatio(foreground, background);
        Assert.True(ratio >= minimum, $"{what}: {ratio:0.00} < {minimum}");
    }

    [Fact]
    public void EveryThemeModeHasExactlyOneScheme()
    {
        var modes = Enum.GetValues<UiThemeMode>();
        Assert.Equal(modes.Length, LuminSchemes.All.Length);
        foreach (var mode in modes)
            Assert.Equal(mode, Assert.Single(LuminSchemes.All, scheme => scheme.Mode == mode).Mode);
        Assert.Same(LuminSchemes.Dark, LuminSchemes.For(UiThemeMode.Dark));
        Assert.Same(LuminSchemes.Light, LuminSchemes.For(UiThemeMode.Light));
        Assert.Same(LuminSchemes.Dark, LuminSchemes.For((UiThemeMode)99));
        Assert.True(LuminSchemes.Dark.IsDark);
        Assert.False(LuminSchemes.Light.IsDark);
        Assert.Equal("夜间", LuminSchemes.Dark.DisplayName);
        Assert.Equal("日间", LuminSchemes.Light.DisplayName);
    }

    [Theory]
    [MemberData(nameof(Schemes))]
    public void EveryColourTokenIsDefinedAndOpaqueUnlessItIsAnOverlay(UiThemeMode mode)
    {
        var tokens = ColorTokens(S(mode)).ToList();
        Assert.True(tokens.Count >= 40, $"only {tokens.Count} colour tokens");
        foreach (var (name, color) in tokens)
        {
            Assert.All(new[] { color.X, color.Y, color.Z, color.W }, channel => Assert.InRange(channel, 0f, 1f));
            if (TranslucentTokens.Contains(name))
                Assert.True(color.W is > 0f and < 1f, $"{mode}.{name} should be a translucent overlay");
            else
                Assert.True(color.W == 1f, $"{mode}.{name} must be opaque (alpha {color.W})");
        }
    }

    [Fact]
    public void BothSchemesDefineTheSameTokensWithDistinctValues()
    {
        var dark = ColorTokens(LuminSchemes.Dark).ToDictionary(token => token.Name, token => token.Color);
        var light = ColorTokens(LuminSchemes.Light).ToDictionary(token => token.Name, token => token.Color);
        Assert.Equal(dark.Keys.OrderBy(k => k), light.Keys.OrderBy(k => k));
        // Surfaces and text must really flip; a copy-pasted dark value in the light scheme
        // would make that token unreadable.
        foreach (var name in new[] { "Background", "Panel", "Card", "Widget", "TextPrimary", "TextSecondary", "TextMuted", "Accent" })
            Assert.NotEqual(dark[name], light[name]);
    }

    [Fact]
    public void DarkSchemeKeepsTheOriginalLuminLook()
    {
        var dark = LuminSchemes.Dark;
        Assert.Equal(LuminPalette.Rgb(24, 24, 28), dark.Background);
        Assert.Equal(LuminPalette.Rgb(29, 29, 35), dark.Panel);
        Assert.Equal(LuminPalette.Rgb(34, 34, 41), dark.Card);
        Assert.Equal(LuminPalette.Rgb(43, 43, 53), dark.Widget);
        Assert.Equal(LuminPalette.Rgb(238, 238, 244), dark.TextPrimary);
        Assert.Equal(LuminPalette.Rgb(176, 180, 255), dark.Accent);
        Assert.Equal(LuminPalette.Rgb(196, 56, 52), dark.Emergency);
        Assert.Equal(LuminPalette.Rgb(250, 184, 76), dark.CraftQuality);
    }

    [Fact]
    public void LightSchemeIsActuallyLight()
    {
        var light = LuminSchemes.Light;
        foreach (var (name, surface) in Surfaces(light))
            Assert.True(LuminPalette.RelativeLuminance(surface) > 0.7, $"{name} is not a light surface");
        Assert.True(LuminPalette.RelativeLuminance(light.TextPrimary) < 0.05);
        var dark = LuminSchemes.Dark;
        foreach (var (name, surface) in Surfaces(dark))
            Assert.True(LuminPalette.RelativeLuminance(surface) < 0.05, $"{name} is not a dark surface");
    }

    [Theory]
    [MemberData(nameof(Schemes))]
    public void TextTokensReadOnEverySurface(UiThemeMode mode)
    {
        var scheme = S(mode);
        foreach (var (surfaceName, surface) in Surfaces(scheme))
        {
            AssertReadable(scheme.TextPrimary, surface, $"{mode} TextPrimary on {surfaceName}");
            AssertReadable(scheme.TextSecondary, surface, $"{mode} TextSecondary on {surfaceName}");
            AssertReadable(scheme.TextMuted, surface, $"{mode} TextMuted on {surfaceName}");
        }

        // Captions also sit on hovered rows and inputs.
        AssertReadable(scheme.TextMuted, scheme.WidgetHover, $"{mode} TextMuted on WidgetHover");
        AssertReadable(scheme.TextPrimary, scheme.WidgetActive, $"{mode} TextPrimary on WidgetActive");
    }

    [Theory]
    [MemberData(nameof(Schemes))]
    public void DisabledTextIsVisibleButClearlyDimmer(UiThemeMode mode)
    {
        var scheme = S(mode);
        var ratio = LuminPalette.ContrastRatio(scheme.TextDisabled, scheme.Card);
        Assert.InRange(ratio, 2.0, 4.49);
        Assert.True(LuminPalette.ContrastRatio(scheme.TextDisabled, scheme.Widget) >= 2.0);
    }

    [Theory]
    [MemberData(nameof(Schemes))]
    public void StatusColoursReadAsTextAndOnTheirSoftFills(UiThemeMode mode)
    {
        var scheme = S(mode);
        foreach (var tone in Enum.GetValues<LuminTone>())
        {
            // Plain coloured text / icons on cards, chrome and the window background.
            AssertReadable(scheme.Tone(tone), scheme.Card, $"{mode} {tone} on Card");
            AssertReadable(scheme.Tone(tone), scheme.Panel, $"{mode} {tone} on Panel");
            AssertReadable(scheme.ToneText(tone), scheme.Card, $"{mode} {tone} text on Card");
            AssertReadable(scheme.ToneText(tone), scheme.Panel, $"{mode} {tone} text on Panel");
            if (tone == LuminTone.Neutral)
                continue;

            // Chips (0.18) and banners (0.14) on cards, nav/header selection on panels.
            foreach (var amount in new[] { 0.14f, 0.18f, 0.20f })
            {
                AssertReadable(scheme.ToneText(tone), scheme.Soft(tone, amount), $"{mode} {tone} text on soft {amount}");
                AssertReadable(scheme.TextPrimary, scheme.Soft(tone, amount), $"{mode} TextPrimary on {tone} banner {amount}");
                AssertReadable(scheme.TextPrimary, scheme.Soft(tone, amount, scheme.Panel), $"{mode} TextPrimary on {tone} panel fill {amount}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Schemes))]
    public void EveryButtonKindKeepsItsLabelReadableInEveryState(UiThemeMode mode)
    {
        var scheme = S(mode);
        foreach (var kind in Enum.GetValues<LuminButtonKind>())
        {
            var colors = scheme.Button(kind);
            foreach (var surface in new[] { scheme.Card, scheme.Panel })
            {
                // Transparent fills show the surface behind the button.
                Vector4 Over(Vector4 fill) => LuminPalette.Mix(surface, fill with { W = 1f }, fill.W);
                AssertReadable(colors.Text, Over(colors.Fill), $"{mode} {kind} rest");
                AssertReadable(colors.Text, Over(colors.Hover), $"{mode} {kind} hover");
                AssertReadable(colors.Text, Over(colors.Active), $"{mode} {kind} pressed");
            }

            var disabled = scheme.DisabledButton(kind);
            Assert.Equal(scheme.TextDisabled, disabled.Text);
        }

        Assert.Equal(Vector4.Zero, scheme.DisabledButton(LuminButtonKind.Ghost).Fill);
        Assert.Equal(scheme.Widget, scheme.DisabledButton(LuminButtonKind.Primary).Fill);
    }

    [Theory]
    [MemberData(nameof(Schemes))]
    public void AccentLinksAndSelectionsStayReadable(UiThemeMode mode)
    {
        var scheme = S(mode);
        AssertReadable(scheme.Accent, scheme.Card, $"{mode} accent link on Card");
        AssertReadable(scheme.Accent, scheme.Panel, $"{mode} accent link on Panel");
        AssertReadable(scheme.AccentHover, scheme.Card, $"{mode} accent link hover on Card");
        foreach (var amount in new[] { 0.16f, 0.20f, 0.30f })
            AssertReadable(scheme.TextPrimary, scheme.Soft(LuminTone.Accent, amount, scheme.Panel), $"{mode} selected row {amount}");
        AssertReadable(scheme.OnEmergency, scheme.Emergency, $"{mode} emergency label");
        AssertReadable(scheme.OnAccent, scheme.Accent, $"{mode} primary label");
    }

    [Theory]
    [MemberData(nameof(Schemes))]
    public void NonTextIndicatorsAreDistinguishable(UiThemeMode mode)
    {
        // WCAG 1.4.11: bars and dots need 3:1 against what they sit on.
        var scheme = S(mode);
        foreach (var bar in new[] { scheme.Accent, scheme.Good, scheme.Warn, scheme.Bad, scheme.Info, scheme.CraftQuality })
            Assert.True(LuminPalette.ContrastRatio(bar, scheme.Widget) >= 3.0, $"{mode} bar {bar}");
        Assert.True(LuminPalette.ContrastRatio(scheme.SwitchOffKnob, scheme.Widget) >= 2.0, $"{mode} switch knob");
        Assert.True(LuminPalette.ContrastRatio(scheme.BorderStrong, scheme.Card) >= 1.4, $"{mode} strong border");
    }

    [Theory]
    [MemberData(nameof(Schemes))]
    public void CraftConditionBadgesAreReadableAfterAdjustment(UiThemeMode mode)
    {
        var scheme = S(mode);
        foreach (var condition in Enum.GetValues<CraftCondition>())
        {
            var color = scheme.Condition(condition);
            Assert.Equal(1f, color.W);
            var fill = LuminPalette.Mix(scheme.Card, color, 0.20f);
            AssertReadable(LuminPalette.Readable(scheme, color, fill), fill, $"{mode} {condition} badge");
        }
    }

    [Fact]
    public void ReadableLeavesGoodColoursAloneAndFixesPoorOnes()
    {
        var light = LuminSchemes.Light;
        Assert.Equal(light.TextPrimary, LuminPalette.Readable(light, light.TextPrimary, light.Card));
        var pale = LuminPalette.Rgb(250, 220, 120);
        Assert.True(LuminPalette.ContrastRatio(pale, light.Card) < 4.5);
        var fixedColor = LuminPalette.Readable(light, pale, light.Card);
        Assert.True(LuminPalette.ContrastRatio(fixedColor, light.Card) >= 4.5);
        Assert.Equal(1f, fixedColor.W);
    }

    [Fact]
    public void UseSwitchesTheActiveSchemeAndBumpsTheRevision()
    {
        var original = LuminPalette.Current;
        try
        {
            LuminPalette.Use(UiThemeMode.Dark);
            var revision = LuminPalette.Revision;
            Assert.False(LuminPalette.Use(UiThemeMode.Dark));
            Assert.Equal(revision, LuminPalette.Revision);

            Assert.True(LuminPalette.Use(UiThemeMode.Light));
            Assert.Same(LuminSchemes.Light, LuminPalette.Current);
            Assert.Equal(revision + 1, LuminPalette.Revision);
            Assert.Equal(LuminSchemes.Light.Background, LuminPalette.Background);
            Assert.Equal(LuminSchemes.Light.ToneText(LuminTone.Bad), LuminPalette.ToneText(LuminTone.Bad));

            Assert.True(LuminPalette.Use((UiThemeMode)42));
            Assert.Same(LuminSchemes.Dark, LuminPalette.Current);
        }
        finally
        {
            LuminPalette.Use(original);
        }
    }
}

public sealed class ThemePolicyTests
{
    [Theory]
    [InlineData(UiThemeMode.Dark, UiThemeMode.Dark)]
    [InlineData(UiThemeMode.Light, UiThemeMode.Light)]
    [InlineData((UiThemeMode)7, UiThemeMode.Dark)]
    [InlineData((UiThemeMode)(-1), UiThemeMode.Dark)]
    public void NormalizeFallsBackToDark(UiThemeMode input, UiThemeMode expected)
        => Assert.Equal(expected, ThemePolicy.Normalize(input));

    [Fact]
    public void ToggleFlipsBetweenTheTwoModes()
    {
        Assert.Equal(UiThemeMode.Light, ThemePolicy.Toggle(UiThemeMode.Dark));
        Assert.Equal(UiThemeMode.Dark, ThemePolicy.Toggle(UiThemeMode.Light));
        Assert.Equal(UiThemeMode.Light, ThemePolicy.Toggle((UiThemeMode)9));
    }

    [Fact]
    public void LabelsIndicesAndTooltipsAgree()
    {
        Assert.Equal(["夜间", "日间"], ThemePolicy.Labels);
        Assert.Equal(ThemePolicy.Labels.Count, ThemePolicy.Descriptions.Count);
        foreach (var mode in Enum.GetValues<UiThemeMode>())
        {
            Assert.Equal(mode, ThemePolicy.FromIndex(ThemePolicy.Index(mode)));
            Assert.Equal(LuminSchemes.For(mode).DisplayName, ThemePolicy.Label(mode));
            Assert.Contains(ThemePolicy.Label(ThemePolicy.Toggle(mode)), ThemePolicy.ToggleTooltip(mode));
            Assert.Contains(ThemePolicy.Label(mode), ThemePolicy.Switched(mode));
        }

        Assert.Equal(UiThemeMode.Dark, ThemePolicy.FromIndex(-3));
    }

    [Theory]
    [InlineData("", UiThemeMode.Dark, UiThemeMode.Light)]
    [InlineData(null, UiThemeMode.Light, UiThemeMode.Dark)]
    [InlineData("  toggle ", UiThemeMode.Dark, UiThemeMode.Light)]
    [InlineData("日间", UiThemeMode.Dark, UiThemeMode.Light)]
    [InlineData("LIGHT", UiThemeMode.Dark, UiThemeMode.Light)]
    [InlineData("day", UiThemeMode.Light, UiThemeMode.Light)]
    [InlineData("夜间", UiThemeMode.Light, UiThemeMode.Dark)]
    [InlineData("Dark", UiThemeMode.Light, UiThemeMode.Dark)]
    [InlineData("night", UiThemeMode.Dark, UiThemeMode.Dark)]
    public void ParsesThemeCommandArguments(string? argument, UiThemeMode current, UiThemeMode expected)
    {
        Assert.True(ThemePolicy.TryParse(argument, current, out var mode));
        Assert.Equal(expected, mode);
    }

    [Fact]
    public void RejectsUnknownThemeArgumentsWithoutChangingTheMode()
    {
        Assert.False(ThemePolicy.TryParse("purple", UiThemeMode.Light, out var mode));
        Assert.Equal(UiThemeMode.Light, mode);
    }
}

public sealed class UiThemeConfigurationTests
{
    [Fact]
    public void NewConfigurationDefaultsToDark()
        => Assert.Equal(UiThemeMode.Dark, new PluginConfiguration().UiTheme);

    [Fact]
    public void ConfigurationsSavedBeforeTheSettingExistedLoadAsDark()
    {
        // A pre-2026-10-18 config has no UiTheme member at all.
        var legacy = JsonSerializer.Deserialize<PluginConfiguration>("""{"Version":4,"CraftingEnabled":true,"ShowCraftProgressPanel":false}""")!;
        Assert.Equal(UiThemeMode.Dark, legacy.UiTheme);
        Assert.False(legacy.ShowCraftProgressPanel);
    }

    [Fact]
    public void ThemeChoiceRoundTripsAsANumber()
    {
        var json = JsonSerializer.Serialize(new PluginConfiguration { UiTheme = UiThemeMode.Light });
        Assert.Contains("\"UiTheme\":1", json);
        Assert.Equal(UiThemeMode.Light, JsonSerializer.Deserialize<PluginConfiguration>(json)!.UiTheme);
    }

    [Fact]
    public void UnknownStoredValuesAreShownAsDark()
    {
        var future = JsonSerializer.Deserialize<PluginConfiguration>("""{"UiTheme":5}""")!;
        Assert.Equal(UiThemeMode.Dark, ThemePolicy.Normalize(future.UiTheme));
        Assert.Same(LuminSchemes.Dark, LuminSchemes.For(future.UiTheme));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public void MigrationLeavesTheThemeChoiceAlone(int version)
    {
        var configuration = new PluginConfiguration { Version = version, UiTheme = UiThemeMode.Light };
        PluginConfigurationMigration.Apply(configuration);
        Assert.Equal(UiThemeMode.Light, configuration.UiTheme);
    }
}
