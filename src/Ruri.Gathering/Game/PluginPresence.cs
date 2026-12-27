using System;
using System.Collections.Generic;
using Dalamud.Plugin;

namespace Ruri.Gathering.Game;

/// <summary>
/// Shared "is plugin X loaded" lookup. Snapshots the loaded internal names at most once per second instead of
/// walking <see cref="IDalamudPluginInterface.InstalledPlugins"/> on every call.
/// </summary>
internal static class PluginPresence
{
    private const long RefreshMs = 1000;

    private sealed record Snapshot(long Taken, HashSet<string> Exact, HashSet<string> IgnoreCase);

    private static Snapshot? _snapshot;

    /// <summary>Exact (ordinal) internal-name match.</summary>
    public static bool IsLoaded(IDalamudPluginInterface pi, string internalName)
        => Get(pi).Exact.Contains(internalName);

    /// <summary>Case-insensitive internal-name match.</summary>
    public static bool IsLoadedIgnoreCase(IDalamudPluginInterface pi, string internalName)
        => Get(pi).IgnoreCase.Contains(internalName);

    private static Snapshot Get(IDalamudPluginInterface pi)
    {
        var now = Environment.TickCount64;
        var snapshot = _snapshot;
        if (snapshot != null && now - snapshot.Taken < RefreshMs)
            return snapshot;

        var exact = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var plugin in pi.InstalledPlugins)
                if (plugin.IsLoaded && plugin.InternalName != null)
                    exact.Add(plugin.InternalName);
        }
        catch
        {
            // fall through with whatever was collected
        }

        snapshot = new Snapshot(now, exact, new HashSet<string>(exact, StringComparer.OrdinalIgnoreCase));
        _snapshot = snapshot;
        return snapshot;
    }
}
