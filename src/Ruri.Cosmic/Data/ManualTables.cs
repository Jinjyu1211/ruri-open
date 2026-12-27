namespace Ruri.Cosmic.Data;

/// <summary>Hand-kept facts that are not in the sheets, plus tables ruri derives from the catalog.</summary>
public static class ManualTables
{
    /// <summary>Sinus EX+ dual-class missions and the missions that must be completed first.</summary>
    public static readonly IReadOnlyDictionary<ushort, ushort[]> UnlockPrerequisites = new Dictionary<ushort, ushort[]>
    {
        [499] = [82, 397],
        [500] = [217, 397],
        [501] = [262, 397],
        [505] = [37, 442],
        [506] = [127, 442],
        [507] = [307, 442],
        [510] = [172, 487],
        [511] = [352, 487],
    };

    /// <summary>Missions used to unlock higher ranks: rank 1..5, non-provisional, non-critical, on a known planet.</summary>
    public static bool IsUnlockMission(MissionInfo m)
        => m.Rank is >= 1 and <= 5 && !m.IsProvisional && !m.IsCritical && MoonRegistry.ByTerritory(m.TerritoryId) != null;

    /// <summary>Player level bracket used by leveling mode (90 / 50 / 10).</summary>
    public static byte LevelBracket(int level) => level >= 90 ? (byte)90 : level >= 50 ? (byte)50 : (byte)10;

    /// <summary>
    /// Leveling candidates for one planet, job and level bracket. Instead of a hand table ruri
    /// derives the list from the catalog: single-job basic missions whose derived level equals the
    /// bracket, non-collectable first (collectables need an unlock), then by sheet order. A longer
    /// list than the upstream three lets selection take whatever is already on the board.
    /// </summary>
    public static IReadOnlyList<MissionInfo> LevelingCandidates(MissionCatalog catalog, uint territoryId, byte job, byte bracket)
        => catalog.OnTerritory(territoryId)
            .Where(m => IsLevelingCandidate(m, job, bracket))
            .OrderBy(m => m.Has(MissionTraits.Collectable) || m.Has(MissionTraits.Reduction) ? 1 : 0)
            .ThenBy(m => m.SortKey == 0 ? m.Id : m.SortKey)
            .ThenBy(m => m.Id)
            .ToArray();

    public static bool IsLevelingCandidate(MissionInfo m, byte job, byte bracket)
        => m.Jobs.Count == 1 && m.FirstJob == job && m.DerivedLevel == bracket
            && !m.IsCritical && !m.IsProvisional && !m.IsMaster && m.Rank <= 3;

    public static bool HasLevelingMissions(MissionCatalog catalog, uint territoryId, byte job)
        => catalog.OnTerritory(territoryId).Any(m => IsLevelingCandidate(m, job, 10));
}

/// <summary>Missions found to be unworkable at runtime (no route / no fishing area); session-only.</summary>
public sealed class UnsupportedMissionSet
{
    private readonly HashSet<ushort> _ids = [];
    private readonly object _gate = new();

    public bool Contains(ushort id)
    {
        lock (_gate)
            return _ids.Contains(id);
    }

    public void Add(ushort id)
    {
        lock (_gate)
            _ids.Add(id);
    }

    public void Remove(ushort id)
    {
        lock (_gate)
            _ids.Remove(id);
    }

    public ushort[] Snapshot()
    {
        lock (_gate)
            return _ids.ToArray();
    }
}
