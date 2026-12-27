using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Models;

/// <summary>
/// Recognises the windows of the world-visit chain, so it answers and closes only its own. Texts
/// from the CN client (2026-11): transport/Aetheryte rows 1–16 and Addon 12624 确定要移动到“X”吗？.
/// </summary>
public static class WorldVisitWindows
{
    public const string Menu = "SelectString";
    public const string WorldList = "WorldTravelSelect";
    public const string Confirm = "SelectYesno";

    private static readonly string[] AetheryteRows =
    [
        "跨界传送", "都市传送网", "冒险者住宅区传送", "设置返回点", "添加到收藏夹", "添加到免费点", "切换副本区",
        "拜访其他世界", "Visit Another World",
    ];

    public static bool IsAetheryteMenu(IEnumerable<string> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return entries.Any(entry => AetheryteRows.Any(row => entry.Contains(row, StringComparison.Ordinal)));
    }

    /// <summary>The "move to this world?" confirmation (not the instance one, Addon 17016).</summary>
    public static bool IsVisitConfirm(string? text, string targetWorld)
        => !string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(targetWorld)
           && (text.Contains("移动到", StringComparison.Ordinal) || text.Contains("Visit", StringComparison.OrdinalIgnoreCase))
           && text.Contains(targetWorld, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a failed chain closes this window.</summary>
    /// <param name="openBefore">It was already open when the chain started (and never closed since).</param>
    /// <param name="recognised">Its text is the chain's own.</param>
    /// <param name="interacted">The chain interacted with an aetheryte.</param>
    public static bool ShouldClose(bool openBefore, bool recognised, bool interacted)
        => interacted && recognised && !openBefore;
}
