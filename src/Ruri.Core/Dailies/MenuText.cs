using System;
using System.Collections.Generic;

namespace Ruri.Core.Dailies;

/// <summary>Finds NPC menu rows by text (never by a fixed row number: menus differ per NPC).</summary>
public static class MenuText
{
    /// <summary>Index of the first entry containing one of the keywords (keyword order wins), or -1.</summary>
    public static int Find(IReadOnlyList<string> entries, IReadOnlyList<string> keywords)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(keywords);
        foreach (var keyword in keywords)
        {
            if (string.IsNullOrEmpty(keyword))
                continue;
            for (var i = 0; i < entries.Count; i++)
            {
                if (entries[i]?.Contains(keyword, StringComparison.Ordinal) == true)
                    return i;
            }
        }

        return -1;
    }
}
