using System.Collections.Generic;
using Ruri.Core.Models;

namespace Ruri.Ui.Policy;

/// <summary>
/// Theme choice rules shared by the settings page, the title-bar toggle and the plugin
/// start-up. Only two modes exist (夜间 / 日间): neither the game nor Dalamud exposes a
/// reliable "follow system" signal, so there is no automatic mode.
/// </summary>
internal static class ThemePolicy
{
    /// <summary>Segment labels in display order (index = <see cref="Index"/>).</summary>
    public static IReadOnlyList<string> Labels { get; } = ["夜间", "日间"];

    public static IReadOnlyList<string?> Descriptions { get; } =
    [
        "深色界面，适合夜间与游戏内暗场景（默认）。",
        "浅色界面，白色卡片与深色文字，适合明亮环境。",
    ];

    /// <summary>Unknown persisted values (hand-edited or newer configs) are treated as 夜间.</summary>
    public static UiThemeMode Normalize(UiThemeMode mode)
        => mode == UiThemeMode.Light ? UiThemeMode.Light : UiThemeMode.Dark;

    public static UiThemeMode Toggle(UiThemeMode mode)
        => Normalize(mode) == UiThemeMode.Dark ? UiThemeMode.Light : UiThemeMode.Dark;

    public static int Index(UiThemeMode mode) => Normalize(mode) == UiThemeMode.Light ? 1 : 0;

    public static UiThemeMode FromIndex(int index) => index == 1 ? UiThemeMode.Light : UiThemeMode.Dark;

    public static string Label(UiThemeMode mode) => Labels[Index(mode)];

    /// <summary>Tooltip of the quick toggle (names the mode it switches to).</summary>
    public static string ToggleTooltip(UiThemeMode mode)
        => Normalize(mode) == UiThemeMode.Dark ? "切换到日间模式" : "切换到夜间模式";

    /// <summary>Status/toast text after a switch.</summary>
    public static string Switched(UiThemeMode mode) => $"已切换到{Label(mode)}模式。";

    /// <summary>
    /// Parses the argument of <c>/ruri theme</c>: 夜间/dark/night, 日间/light/day, or empty
    /// (toggle). Returns false for anything else.
    /// </summary>
    public static bool TryParse(string? argument, UiThemeMode current, out UiThemeMode mode)
    {
        var text = argument?.Trim().ToLowerInvariant() ?? string.Empty;
        switch (text)
        {
            case "":
            case "toggle":
            case "切换":
                mode = Toggle(current);
                return true;
            case "dark":
            case "night":
            case "夜间":
            case "深色":
                mode = UiThemeMode.Dark;
                return true;
            case "light":
            case "day":
            case "日间":
            case "浅色":
                mode = UiThemeMode.Light;
                return true;
            default:
                mode = Normalize(current);
                return false;
        }
    }
}
