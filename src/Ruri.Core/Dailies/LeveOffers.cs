using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Core.Dailies;

/// <summary>One row of the issuer's list (Level 0 = not readable).</summary>
public sealed record LeveListRow(int Index, string Name, int Level);

/// <summary>Matches the rows of an issuer's list to the leves of the client's sheets.</summary>
public static class LeveOffers
{
    /// <summary>
    /// The leves a job's page offers, with the issuer they were read at. Null when the rows are not
    /// this job's page (the page before it is still shown, or the names cannot be read). A leve name
    /// belongs to one job only (CN sheets 2026-11), so a name of another job means another page.
    /// </summary>
    public static IReadOnlyList<LeveInfo>? Match(IReadOnlyList<LeveListRow> rows, uint jobId, LeveNpc issuer, IReadOnlyList<LeveInfo> all)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(issuer);
        ArgumentNullException.ThrowIfNull(all);
        if (rows.Count == 0)
            return [];
        var result = new Dictionary<uint, LeveInfo>();
        var ofJob = 0;
        foreach (var row in rows)
        {
            var named = all.Where(l => SameName(l.Name, row.Name)).ToList();
            if (named.Count == 0)
                continue; // a level heading, or a leve the catalog leaves out
            var mine = named.Where(l => l.JobId == jobId).ToList();
            if (mine.Count == 0)
                return null;
            ofJob++;
            if (mine.Count > 1)
                mine = mine.Where(l => l.Level == row.Level).ToList();
            if (mine.Count > 1)
                mine = mine.Where(l => l.Issuer?.NpcId == issuer.NpcId).ToList();
            if (mine.Count == 1)
                result[mine[0].LeveId] = mine[0].Issuer?.NpcId == issuer.NpcId ? mine[0] : mine[0] with { Issuer = issuer };
        }

        return ofJob == 0 ? null : result.Values.ToList();
    }

    /// <summary>The list row of a leve (-1 when it is not offered, or two rows cannot be told apart).</summary>
    public static int RowOf(IReadOnlyList<LeveListRow> rows, LeveInfo leve)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(leve);
        var named = rows.Where(r => SameName(r.Name, leve.Name)).ToList();
        if (named.Count > 1)
            named = named.Where(r => r.Level == leve.Level).ToList();
        // A known level that differs is another leve of the same name.
        return named.Count == 1 && (named[0].Level == 0 || named[0].Level == leve.Level) ? named[0].Index : -1;
    }

    /// <summary>The level in a row's level text ("Lv. 90" is 90; 0 when there is none).</summary>
    public static int ParseLevel(string? text)
    {
        var digits = new string((text ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        return int.TryParse(digits, out var level) && level is > 0 and <= 200 ? level : 0;
    }

    private static bool SameName(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal);
}

/// <summary>What the issuers visited this round offer, per job page.</summary>
public sealed class LeveOfferBook
{
    private readonly Dictionary<(uint Issuer, uint Job), LevePage> _pages = [];
    private readonly HashSet<uint> _visited = [];

    private sealed record LevePage(bool Readable, IReadOnlyList<LeveInfo> Leves);

    public int VisitCount => _visited.Count;

    /// <summary>Pages that could not be read (issuer, job): their leves are planned unseen.</summary>
    public IReadOnlyList<(uint Issuer, uint Job)> UnreadablePages
        => _pages.Where(static p => !p.Value.Readable).Select(static p => p.Key).OrderBy(static k => k).ToList();

    /// <summary>Leves of one page that could be read (the 大规模 list of the same job adds to it).</summary>
    public void SetOffered(uint issuerId, uint jobId, IReadOnlyList<LeveInfo> leves)
    {
        ArgumentNullException.ThrowIfNull(leves);
        _visited.Add(issuerId);
        var known = _pages.TryGetValue((issuerId, jobId), out var page) && page.Readable ? page.Leves : [];
        _pages[(issuerId, jobId)] = new LevePage(true, known.Concat(leves).DistinctBy(static l => l.LeveId).ToList());
    }

    public void SetUnreadable(uint issuerId, uint jobId)
    {
        _visited.Add(issuerId);
        _pages[(issuerId, jobId)] = new LevePage(false, []);
    }

    /// <summary>
    /// The visit is over (also when the issuer could not be reached or its list did not open: without
    /// pages nothing is planned there, nothing could be accepted either). An issuer that seems to
    /// offer nothing at all on any page was most likely not read properly; pages whose leves may
    /// simply all be in the journal are believed.
    /// </summary>
    public void EndVisit(uint issuerId, Func<uint, bool> emptyIsPlausible)
    {
        ArgumentNullException.ThrowIfNull(emptyIsPlausible);
        _visited.Add(issuerId);
        var pages = _pages.Where(p => p.Key.Issuer == issuerId).ToList();
        if (pages.Any(static p => p.Value.Leves.Count > 0))
            return;
        foreach (var (key, _) in pages.Where(p => !emptyIsPlausible(p.Key.Job)))
            _pages[key] = new LevePage(false, []);
    }

    /// <summary>
    /// The leves that may be planned: the offered ones of the pages read, every leve of a page that
    /// could not be read, and (while choosing where to go next) those of issuers not visited yet.
    /// </summary>
    public IReadOnlyList<LeveInfo> Candidates(IEnumerable<LeveInfo> all, bool includeUnvisited)
    {
        ArgumentNullException.ThrowIfNull(all);
        var result = new Dictionary<uint, LeveInfo>();
        foreach (var leve in _pages.OrderBy(static p => p.Key).SelectMany(static p => p.Value.Leves))
            result.TryAdd(leve.LeveId, leve);
        foreach (var leve in all)
        {
            if (leve.Issuer is null || result.ContainsKey(leve.LeveId))
                continue;
            var take = _visited.Contains(leve.Issuer.NpcId)
                ? _pages.TryGetValue((leve.Issuer.NpcId, leve.JobId), out var page) && !page.Readable
                : includeUnvisited;
            if (take)
                result.Add(leve.LeveId, leve);
        }

        return result.Values.ToList();
    }

    /// <summary>
    /// The issuer to read next, or null when what was read is good enough. <paramref name="hopeful"/>
    /// is the plan that also counts the leves of issuers not visited yet, <paramref name="offered"/>
    /// the plan of what may really be taken. Once that one uses up the journal or the allowances,
    /// another trip is only worth it for a leveling leve in place of one done for gil.
    /// </summary>
    public LeveNpc? NextIssuer(IReadOnlyList<LevePick> hopeful, IReadOnlyList<LevePick> offered, bool full, int maxVisits)
    {
        ArgumentNullException.ThrowIfNull(hopeful);
        ArgumentNullException.ThrowIfNull(offered);
        if (_visited.Count >= maxVisits)
            return null;
        var groups = hopeful.Where(p => !_visited.Contains(p.Leve.Issuer!.NpcId)).GroupBy(static p => p.Leve.Issuer!.NpcId);
        if (full)
            groups = offered.Any(static p => p.ForGil) ? groups.Where(static g => g.Any(static p => !p.ForGil)) : [];
        return groups.OrderByDescending(static g => g.Any(static p => !p.ForGil))
            .ThenByDescending(static g => g.Sum(static p => p.ScorePerAllowance * Math.Max(1, p.Leve.AllowanceCost)))
            .ThenBy(static g => g.Key)
            .FirstOrDefault()?.First().Leve.Issuer;
    }
}

/// <summary>One city or camp of the trip: accept there, then hand in there.</summary>
/// <param name="Accept">New leves, per issuer.</param>
/// <param name="HandIn">Leves handed in here (accepted here or before, or already in the journal), per receiver.</param>
public sealed record LeveStop(uint City, IReadOnlyList<IReadOnlyList<LeveInfo>> Accept, IReadOnlyList<IReadOnlyList<LeveInfo>> HandIn);

/// <summary>Orders accepting and handing in so every city is visited once where that is possible.</summary>
public static class LeveRoute
{
    /// <summary>Crafting and fishing leves only are handed in on the way; field leves are run afterwards.</summary>
    public static IReadOnlyList<LeveStop> Plan(IReadOnlyList<LeveInfo> toAccept, IReadOnlyList<LeveInfo> inJournal, uint currentTerritory)
    {
        ArgumentNullException.ThrowIfNull(toAccept);
        ArgumentNullException.ThrowIfNull(inJournal);
        var here = LevePlanner.CityOf(currentTerritory);
        var waiting = inJournal.Where(static l => l.Kind != LeveKind.FieldGather && l.Client is not null).DistinctBy(static l => l.LeveId).ToList();
        var stops = new List<LeveStop>();
        // Where the player stands first, then the city with the most to accept.
        foreach (var city in toAccept.Where(static l => l.Issuer is not null).DistinctBy(static l => l.LeveId)
                     .GroupBy(static l => LevePlanner.CityOf(l.Issuer!.TerritoryId))
                     .OrderByDescending(g => g.Key == here).ThenByDescending(static g => g.Count()).ThenBy(static g => g.Key))
        {
            var accept = city.GroupBy(static l => l.Issuer!.NpcId).OrderByDescending(static g => g.Count()).ThenBy(static g => g.Key)
                .Select(static g => (IReadOnlyList<LeveInfo>)g.OrderBy(static l => l.JobId).ToList()).ToList();
            waiting.AddRange(city.Where(static l => l.Kind != LeveKind.FieldGather && l.Client is not null));
            stops.Add(new LeveStop(city.Key, accept, HandIns(waiting, city.Key, accept[^1][0].Issuer)));
        }

        // Leves from the journal (or with a receiver elsewhere) that were not on the way.
        foreach (var city in waiting.GroupBy(static l => LevePlanner.CityOf(l.Client!.TerritoryId))
                     .OrderByDescending(g => g.Key == here && stops.Count == 0).ThenByDescending(static g => g.Count()).ThenBy(static g => g.Key).ToList())
            stops.Add(new LeveStop(city.Key, [], HandIns(waiting, city.Key, null)));
        return stops;
    }

    private static List<IReadOnlyList<LeveInfo>> HandIns(List<LeveInfo> waiting, uint city, LeveNpc? from)
    {
        var mine = waiting.Where(l => LevePlanner.CityOf(l.Client!.TerritoryId) == city).ToList();
        waiting.RemoveAll(mine.Contains);
        return mine.GroupBy(static l => l.Client!.NpcId)
            .OrderBy(g => from is not null && g.First().Client!.TerritoryId == from.TerritoryId
                ? Vector3.Distance(g.First().Client!.Position, from.Position)
                : float.MaxValue)
            .ThenByDescending(static g => g.Count()).ThenBy(static g => g.Key)
            .Select(static g => (IReadOnlyList<LeveInfo>)g.ToList())
            .ToList();
    }
}
