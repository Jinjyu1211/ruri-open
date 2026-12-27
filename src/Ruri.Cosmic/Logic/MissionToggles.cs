using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Logic;

/// <summary>Enable/disable helpers shared by the table, chat commands and IPC.</summary>
public static class MissionToggles
{
    /// <summary>Enabling a mission also enables every predecessor of its chain.</summary>
    public static void SetEnabled(CosmicConfiguration cfg, MissionCatalog catalog, ushort id, bool enabled)
    {
        cfg.MissionOrDefault(id).Enabled = enabled;
        if (enabled && catalog.Get(id) is { } m)
            foreach (var p in m.Predecessors)
                cfg.MissionOrDefault(p).Enabled = true;
    }

    public static void Toggle(CosmicConfiguration cfg, MissionCatalog catalog, ushort id)
        => SetEnabled(cfg, catalog, id, !cfg.IsEnabled(id));

    public static void ClearAll(CosmicConfiguration cfg)
    {
        foreach (var s in cfg.Missions.Values)
            s.Enabled = false;
    }

    public static void Only(CosmicConfiguration cfg, MissionCatalog catalog, IEnumerable<ushort> ids)
    {
        ClearAll(cfg);
        foreach (var id in ids)
            SetEnabled(cfg, catalog, id, true);
    }

    /// <summary>Tolerant id list parsing: spaces/commas/semicolons, ignores junk, keeps known missions only.</summary>
    public static IReadOnlyList<ushort> ParseIds(string text, MissionCatalog catalog)
    {
        var list = new List<ushort>();
        foreach (var token in text.Split([' ', ',', '，', ';', '；', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (ushort.TryParse(token.Trim().TrimStart('#'), out var id) && catalog.Get(id) != null && !list.Contains(id))
                list.Add(id);
        }

        return list;
    }

    public static void SavePreset(CosmicConfiguration cfg, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return;
        cfg.EnablePresets[name.Trim()] = cfg.Missions.Where(kv => kv.Value.Enabled).Select(kv => kv.Key).OrderBy(x => x).ToList();
    }

    /// <summary>Load: enable the listed missions and disable all others.</summary>
    public static void LoadPreset(CosmicConfiguration cfg, MissionCatalog catalog, string name)
    {
        if (cfg.EnablePresets.TryGetValue(name, out var ids))
            Only(cfg, catalog, ids);
    }
}
