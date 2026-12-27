using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Progression;

/// <summary>
/// The <c>/ruri p</c> verbs that press windows directly, run single test steps or dump game state.
/// They need <see cref="Models.PluginConfiguration.DebugCommands"/> (or a debug build).
/// </summary>
public static class DebugCommandPolicy
{
    private static readonly HashSet<string> Verbs = new(StringComparer.Ordinal)
    {
        // Press / change something.
        "cb", "click", "kclick", "lclick", "interact", "menu0", "icon", "fill", "synth", "recipe", "tobag",
        "ip", "is", "ii", "ic", "csel", "ctab", "csub", "cdopen", "cdstart",
        "gctab", "gcdeliver", "gcreward", "gcdone", "levejob", "levejournal", "leveinit",
        "levestart", "levegather", "levereward", "leveabandon",
        "set", "tp", "tool", "research", "gpair", "cosmictest", "asmenu", "aethernet", "city", "world",
        "trade",
        "rput", "rlist", "rprice",
        // Dumps.
        "rdump", "bagwin", "fetes", "fetewatch", "addons", "near", "nodes", "vals", "kids", "ing", "ifind", "npcname", "mascots", "menu", "qmenu", "qbtn",
        "qstate", "qinfo", "gcrows", "levelist", "levenodes", "levenow", "levedetail", "levemark", "gatherwin", "leaveduty", "gcol", "mk", "qfish", "qrun", "qmove", "island", "sduty",
    };

    private static readonly HashSet<string> FirmamentVerbs = new(StringComparer.Ordinal) { "insptry", "supplydump" };

    /// <param name="parts">The command split at spaces, verb first.</param>
    public static bool IsDebug(IReadOnlyList<string> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count == 0)
            return false;
        var verb = parts[0].ToLowerInvariant();
        if (verb != "fm")
            return Verbs.Contains(verb);
        var sub = parts.Count > 1 ? parts[1].ToLowerInvariant() : string.Empty;
        return FirmamentVerbs.Contains(sub) || (sub == "insp" && parts.Contains("dump"));
    }
}
