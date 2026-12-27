using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Progression;

/// <summary>
/// Decides whether a tool is the upgraded form of the one a gear set was saved with. Only then may
/// ruri save it into the set by itself.
/// </summary>
public static class ToolLinePolicy
{
    /// <summary>Splits 超空间横头锤v1.2 into its stem and version (no suffix = version 0).</summary>
    public static (string Stem, Version Version) Split(string? name)
    {
        var text = (name ?? string.Empty).Trim();
        var at = text.LastIndexOfAny(['v', 'V']);
        if (at > 0 && Version.TryParse(text[(at + 1)..], out var version))
            return (text[..at].TrimEnd(), version);
        return (text, new Version(0, 0));
    }

    /// <summary>Same name, higher version.</summary>
    public static bool IsNewerName(string? saved, string? tool)
    {
        var (oldStem, oldVersion) = Split(saved);
        var (newStem, newVersion) = Split(tool);
        return oldStem.Length > 0 && oldStem == newStem && newVersion > oldVersion;
    }

    /// <summary>True when <paramref name="toolId"/> comes after <paramref name="savedId"/> in one of the upgrade chains.</summary>
    public static bool IsLaterInChain(uint savedId, uint toolId, IEnumerable<IReadOnlyList<uint>> chains)
    {
        ArgumentNullException.ThrowIfNull(chains);
        return savedId != 0 && toolId != 0 && chains.Any(chain =>
        {
            var from = IndexOf(chain, savedId);
            return from >= 0 && IndexOf(chain, toolId) > from;
        });
    }

    /// <summary>
    /// The upgrade consumes the old tool, so a saved tool that still exists was not upgraded.
    /// </summary>
    /// <param name="owned">Everything owned that can be read.</param>
    public static bool IsUpgrade(uint savedId, string? savedName, uint toolId, string? toolName, IReadOnlySet<uint> owned,
        IEnumerable<IReadOnlyList<uint>> chains)
    {
        ArgumentNullException.ThrowIfNull(owned);
        return savedId != 0 && toolId != 0 && savedId != toolId && !owned.Contains(savedId)
               && (IsNewerName(savedName, toolName) || IsLaterInChain(savedId, toolId, chains));
    }

    private static int IndexOf(IReadOnlyList<uint> chain, uint id)
    {
        for (var i = 0; i < chain.Count; i++)
        {
            if (chain[i] == id)
                return i;
        }

        return -1;
    }
}
