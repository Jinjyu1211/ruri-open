using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Logic;

/// <summary>
/// How often each mission has been seen on the basic board. Counts decay with a half-life so a
/// long session does not end up treating every mission as "frequent" (upstream never reset them).
/// </summary>
public sealed class SightingCounter
{
    private readonly Dictionary<ushort, (double Count, DateTime At)> _counts = [];

    public SightingCounter(TimeSpan? halfLife = null) => HalfLife = halfLife ?? TimeSpan.FromMinutes(20);

    public TimeSpan HalfLife { get; }

    public void Seen(ushort id, DateTime now) => _counts[id] = (Get(id, now) + 1, now);

    public double Get(ushort id, DateTime now)
    {
        if (!_counts.TryGetValue(id, out var e))
            return 0;
        var dt = (now - e.At).TotalSeconds;
        return dt <= 0 ? e.Count : e.Count * Math.Pow(0.5, dt / HalfLife.TotalSeconds);
    }

    public void Clear() => _counts.Clear();
}

public readonly record struct RerollPick(ushort MissionId, byte AbandonedRank);

/// <summary>
/// Reroll ("accept then abandon a slot to refresh the basic board"). Pure decision part: which
/// visible basic mission to take and drop.
/// </summary>
public static class RerollPlanner
{
    public const double FrequentThreshold = 3;

    public static char Group(byte rank) => rank switch
    {
        6 or 5 => 'X',
        4 => 'A',
        3 => 'B',
        2 => 'C',
        _ => 'D',
    };

    /// <summary>
    /// <paramref name="visible"/>: missions currently shown on the basic tab (already counted).
    /// Returns null when nothing should be rerolled.
    /// </summary>
    public static RerollPick? Choose(
        IReadOnlyList<MissionInfo> visible,
        CandidatePool pool,
        RunMode mode,
        byte lastAbandonedRank,
        Func<ushort, double> seen,
        Func<byte, int> jobLevel,
        Random rng)
    {
        var groups = visible.GroupBy(m => Group(m.Rank)).ToDictionary(g => g.Key, g => g.OrderBy(_ => rng.Next()).ToList());
        List<MissionInfo> G(char c) => groups.TryGetValue(c, out var l) ? l : [];

        MissionInfo? Frequent(List<MissionInfo> list)
            => list.FirstOrDefault(m => seen(m.Id) >= FrequentThreshold && (!m.IsDualClass || m.Jobs.All(j => jobLevel(j) >= 100)));
        MissionInfo? Pick(List<MissionInfo> list) => list.Count == 0 ? null : Frequent(list) ?? list[0];

        var poolHasExOrA = pool[MissionBucket.Ex].Count + pool[MissionBucket.A].Count > 0;
        var ex = G('X');
        var a = G('A');
        if (poolHasExOrA && ex.Count + a.Count > 0)
        {
            if (ex.Count > 2 && Pick(ex) is { } e1)
                return new(e1.Id, 5);
            if (a.Count > 2 && Pick(a) is { } a1)
                return new(a1.Id, 4);
            if (lastAbandonedRank == 4 && ex.Count > 0)
                return new(Pick(ex)!.Id, 5);
            if (a.Count > 0)
                return new(Pick(a)!.Id, 4);
            if (ex.Count > 0)
                return new(Pick(ex)!.Id, 5);
        }

        if (pool[MissionBucket.B].Count > 0 && Pick(G('B')) is { } b)
            return new(b.Id, 3);
        if (pool[MissionBucket.C].Count > 0 && Pick(G('C')) is { } c)
            return new(c.Id, 2);
        if (pool[MissionBucket.D].Count > 0 && Pick(G('D')) is { } d)
            return new(d.Id, 1);

        if (mode == RunMode.Leveling)
        {
            if (pool[MissionBucket.B].Count > 0)
            {
                var m = visible.FirstOrDefault(v => v.DerivedLevel == 50) ?? visible.FirstOrDefault(v => v.DerivedLevel == 10);
                if (m != null)
                    return new(m.Id, m.Rank);
            }

            if (pool[MissionBucket.C].Count > 0 && visible.FirstOrDefault(v => v.DerivedLevel == 10) is { } m10)
                return new(m10.Id, m10.Rank);
        }

        return null;
    }
}
