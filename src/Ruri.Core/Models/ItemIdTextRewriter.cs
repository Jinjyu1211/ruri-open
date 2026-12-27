using System;
using System.Text.RegularExpressions;

namespace Ruri.Core.Models;

/// <summary>
/// Rewrites "物品 12345" / "item 12345" references in user-facing strategy and plan
/// messages into "物品 真实名称(12345)". Strategy-layer errors are built from raw item
/// ids (the planning core has no name catalog); this is applied once at the display
/// boundary so every message benefits instead of threading a name resolver through
/// every planner. Unknown ids are left untouched.
/// </summary>
public static partial class ItemIdTextRewriter
{
    [GeneratedRegex("(?<prefix>物品|item)\\s(?<id>[0-9]{1,10})")]
    private static partial Regex ItemReference();

    /// <param name="resolveName">Returns the display name for an item id, or null.</param>
    public static string? Rewrite(string? text, Func<uint, string?> resolveName)
    {
        if (string.IsNullOrEmpty(text) || resolveName is null)
            return text;

        return ItemReference().Replace(text, match =>
        {
            if (!uint.TryParse(match.Groups["id"].ValueSpan, out var id))
                return match.Value;
            var name = resolveName(id);
            return string.IsNullOrEmpty(name)
                ? match.Value
                : $"{match.Groups["prefix"].Value} {name}({id})";
        });
    }
}
