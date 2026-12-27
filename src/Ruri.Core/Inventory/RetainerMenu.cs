using System;
using System.Collections.Generic;

namespace Ruri.Core.Inventory;

/// <summary>
/// Finds an entry of the retainer's menu by its text. The menu's entries carry live text in brackets
/// (「道具管理　[现使用栏位：58]」, 「查看雇员探险情况　[结束]」), so a loose "contains 结束" picks the finished
/// venture instead of the leave entry.
/// </summary>
public static class RetainerMenu
{
    /// <summary>Index of the entry that is exactly <paramref name="localized"/>; the fallbacks only count when the client has no text for it.</summary>
    public static int FindExact(IReadOnlyList<string> entries, string? localized, IReadOnlyList<string> fallbacks)
        => Find(entries, localized, fallbacks, static (entry, label) => string.Equals(entry, label, StringComparison.OrdinalIgnoreCase));

    /// <summary>Same, matching the start of the entry (for entries followed by a live counter).</summary>
    public static int FindPrefix(IReadOnlyList<string> entries, string? localized, IReadOnlyList<string> fallbacks)
        => Find(entries, localized, fallbacks, static (entry, label) => entry.StartsWith(label, StringComparison.OrdinalIgnoreCase));

    /// <summary>The fixed part of a menu text: what comes before its bracket.</summary>
    public static string? FixedPart(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var part = text.Split(['[', '［', '（', '('], 2)[0].Trim();
        return part.Length == 0 ? null : part;
    }

    private static int Find(IReadOnlyList<string> entries, string? localized, IReadOnlyList<string> fallbacks, Func<string, string, bool> match)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(fallbacks);
        IReadOnlyList<string> labels = string.IsNullOrWhiteSpace(localized) ? fallbacks : [localized.Trim()];
        foreach (var label in labels)
        {
            for (var i = 0; i < entries.Count; i++)
            {
                if (match(entries[i].Trim(), label))
                    return i;
            }
        }

        return -1;
    }
}
