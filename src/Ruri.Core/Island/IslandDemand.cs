using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Island;

/// <summary>Supply level, same order as the game's CraftworkSupply (0 = 完全没有).</summary>
public enum IslandSupply
{
    Nonexistent = 0,
    Insufficient = 1,
    Sufficient = 2,
    Surplus = 3,
    Overflowing = 4,
}

/// <summary>Demand shift, same order as the game's CraftworkDemandShift.</summary>
public enum IslandDemandShift
{
    Skyrocketing = 0,
    Increasing = 1,
    None = 2,
    Decreasing = 3,
    Plummeting = 4,
}

/// <summary>The twelve weekly demand cycles: the day (1-7) demand peaks on, and how strongly.</summary>
public enum IslandDemandCycle
{
    Day2Weak,
    Day2Strong,
    Day3Weak,
    Day3Strong,
    Day4Weak,
    Day4Strong,
    Day5Weak,
    Day5Strong,
    Day6Weak,
    Day6Strong,
    Day7Weak,
    Day7Strong,
}

/// <summary>What the supply board said about one product on one day (0-6).</summary>
/// <param name="Crafted">Products exported this season before that day; null when not known.</param>
public sealed record IslandDemandObservation(int Day, IslandSupply Supply, IslandDemandShift Shift, int? Crafted = 0);

/// <summary>One possible season of a product: supply at the start of each day without any exports.</summary>
public sealed record IslandSupplyTrack(IslandDemandCycle? Cycle, IReadOnlyList<int> Supply, double Weight);

/// <summary>
/// The weekly demand cycles. The step tables are game facts; they were checked against five seasons of
/// public supply boards (1050 cells, the 8 that differ are products with unrecorded exports).
/// The shift shown on a day is that day's own step and ignores exports,
/// except on day 0 where it compares with last season and says nothing about this one.
/// </summary>
public static class IslandDemand
{
    public const int DaysPerSeason = 7;

    /// <summary>MJICraftworksSupplyDefine counts demand; supply s is demand 9 - s.</summary>
    public const int DemandOffset = 9;

    private static readonly int[][] Steps =
    [
        [-4, -4, 10, 0, 0, 0, 0],
        [-8, -7, 15, 0, 0, 0, 0],
        [0, -4, -4, 10, 0, 0, 0],
        [0, -8, -7, 15, 0, 0, 0],
        [0, 0, -4, -4, 10, 0, 0],
        [0, 0, -8, -7, 15, 0, 0],
        [0, 0, 0, -4, -4, 10, 0],
        [0, 0, 0, -8, -7, 15, 0],
        [0, -1, 5, -4, -4, -4, 10],
        [0, -1, 8, -7, -8, -7, 15],
        [0, -1, 8, -3, -4, -4, -4],
        [0, -1, 8, 0, -7, -8, -7],
    ];

    public static IReadOnlyList<IslandDemandCycle> Cycles { get; } = Enum.GetValues<IslandDemandCycle>();

    public static int Step(IslandDemandCycle cycle, int day) => Steps[(int)cycle][day];

    /// <summary>Supply on a day (0-6) when nothing was exported.</summary>
    public static int SupplyAt(IslandDemandCycle cycle, int day)
    {
        var sum = 0;
        for (var i = 0; i <= day; i++)
            sum += Steps[(int)cycle][i];
        return sum;
    }

    public static IslandSupply Level(int supply) => supply switch
    {
        <= -9 => IslandSupply.Nonexistent,
        <= -1 => IslandSupply.Insufficient,
        <= 7 => IslandSupply.Sufficient,
        <= 15 => IslandSupply.Surplus,
        _ => IslandSupply.Overflowing,
    };

    public static IslandDemandShift Shift(int step) => step switch
    {
        <= -7 => IslandDemandShift.Skyrocketing,
        <= -3 => IslandDemandShift.Increasing,
        <= 2 => IslandDemandShift.None,
        <= 6 => IslandDemandShift.Decreasing,
        _ => IslandDemandShift.Plummeting,
    };

    public static IslandSupplyTrack Track(IslandDemandCycle cycle, double weight = 1)
        => new(cycle, Enumerable.Range(0, DaysPerSeason).Select(d => SupplyAt(cycle, d)).ToArray(), weight);

    public static bool Matches(IslandDemandCycle cycle, IslandDemandObservation seen)
    {
        ArgumentNullException.ThrowIfNull(seen);
        if (seen.Day is < 0 or >= DaysPerSeason)
            return false;
        if (seen.Day > 0 && Shift(Step(cycle, seen.Day)) != seen.Shift)
            return false;
        // Unknown exports only ever raise supply.
        var supply = SupplyAt(cycle, seen.Day);
        return seen.Crafted is { } crafted
            ? Level(supply + crafted) == seen.Supply
            : Level(supply) <= seen.Supply;
    }

    public static IReadOnlyList<IslandDemandCycle> Candidates(IEnumerable<IslandDemandObservation> seen)
    {
        var list = seen as IReadOnlyCollection<IslandDemandObservation> ?? seen.ToList();
        return Cycles.Where(c => list.All(o => Matches(c, o))).ToList();
    }

    /// <summary>
    /// The possible seasons of every product. The game deals the twelve cycles out evenly, so a
    /// product that fits several cycles leans to the ones that fewer products already have. A product
    /// that fits none (a wrong export count) is priced as if its latest level, at its full end, lasted.
    /// </summary>
    public static IReadOnlyDictionary<int, IReadOnlyList<IslandSupplyTrack>> Tracks(
        IReadOnlyDictionary<int, IReadOnlyList<IslandDemandObservation>> seenByProduct)
    {
        ArgumentNullException.ThrowIfNull(seenByProduct);
        var candidates = seenByProduct.ToDictionary(static p => p.Key, static p => Candidates(p.Value));
        var share = Math.Max(1, (candidates.Count + Cycles.Count - 1) / Cycles.Count);
        var free = Cycles.ToDictionary(static c => c, _ => (double)share);
        foreach (var only in candidates.Values.Where(static c => c.Count == 1))
            free[only[0]]--;

        var result = new Dictionary<int, IReadOnlyList<IslandSupplyTrack>>();
        foreach (var (product, cycles) in candidates)
        {
            if (cycles.Count == 0)
            {
                result[product] = [Flat(seenByProduct[product])];
                continue;
            }

            if (cycles.Count == 1)
            {
                result[product] = [Track(cycles[0])];
                continue;
            }

            var weights = cycles.Select(c => Math.Max(0.25, free[c])).ToArray();
            var total = weights.Sum();
            result[product] = cycles.Select((c, i) => Track(c, weights[i] / total)).ToArray();
        }

        return result;
    }

    private static IslandSupplyTrack Flat(IReadOnlyList<IslandDemandObservation> seen)
    {
        var last = seen.Where(static o => o.Day is >= 0 and < DaysPerSeason).OrderBy(static o => o.Day).LastOrDefault();
        var supply = last?.Supply switch
        {
            IslandSupply.Nonexistent => -9,
            IslandSupply.Insufficient => -1,
            IslandSupply.Sufficient => 7,
            IslandSupply.Surplus => 15,
            _ => 16,
        };
        // Exports already counted by the solver must not be added twice.
        supply -= last?.Crafted ?? 0;
        return new IslandSupplyTrack(null, Enumerable.Repeat(supply, DaysPerSeason).ToArray(), 1);
    }
}

/// <summary>Supply boards seen this season, so later days can tell the demand cycles apart.</summary>
public sealed class IslandDemandLog
{
    private readonly Dictionary<int, Dictionary<int, IslandDemandObservation>> _seen = new();

    // 1970-01-06 was a Tuesday.
    private const long FirstSeasonStart = (5 * 86400) + (8 * 3600);
    private const long SeasonSeconds = 7 * 86400;

    public long Season { get; private set; } = -1;

    public int Days => _seen.Values.SelectMany(static d => d.Keys).Distinct().Count();

    /// <summary>Season number of a moment: seasons change Tuesday 08:00 UTC.</summary>
    public static long SeasonOf(DateTimeOffset time)
        => (long)Math.Floor((time.ToUnixTimeSeconds() - FirstSeasonStart) / (double)SeasonSeconds);

    /// <summary>Day (0-6) of a moment inside its season.</summary>
    public static int DayOf(DateTimeOffset time)
        => (int)((time.ToUnixTimeSeconds() - FirstSeasonStart - (SeasonOf(time) * SeasonSeconds)) / 86400);

    /// <summary>Keeps one board; a new season drops the old one. The first board of a day stays.</summary>
    public void Add(long season, int day, IReadOnlyDictionary<int, (IslandSupply Supply, IslandDemandShift Shift)> board)
    {
        ArgumentNullException.ThrowIfNull(board);
        if (day is < 0 or >= IslandDemand.DaysPerSeason || season < Season)
            return;
        if (season != Season)
        {
            _seen.Clear();
            Season = season;
        }

        foreach (var (product, entry) in board)
            Keep(product, new IslandDemandObservation(day, entry.Supply, entry.Shift, Crafted: null));
    }

    /// <summary>The boards of one season with the exports before each day filled in where they are known.</summary>
    /// <param name="craftedBefore">Exports of a product before a day, null = unknown.</param>
    public IReadOnlyDictionary<int, IReadOnlyList<IslandDemandObservation>> Read(long season, Func<int, int, int?>? craftedBefore = null)
    {
        if (season != Season)
            return new Dictionary<int, IReadOnlyList<IslandDemandObservation>>();
        return _seen.ToDictionary(
            static p => p.Key,
            p => (IReadOnlyList<IslandDemandObservation>)p.Value.Values
                .OrderBy(static o => o.Day)
                .Select(o => o with { Crafted = craftedBefore?.Invoke(p.Key, o.Day) })
                .ToArray());
    }

    public string Serialize()
        => string.Join('\n', new[] { $"season {Season}" }.Concat(_seen
            .OrderBy(static p => p.Key)
            .SelectMany(static p => p.Value.Values.OrderBy(static o => o.Day)
                .Select(o => $"{p.Key} {o.Day} {(int)o.Supply} {(int)o.Shift}"))));

    /// <summary>Reads <see cref="Serialize"/> text; lines that do not parse are dropped.</summary>
    public static IslandDemandLog Parse(string? text)
    {
        var log = new IslandDemandLog();
        foreach (var line in (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 2 && p[0] == "season" && long.TryParse(p[1], out var season))
            {
                log.Season = season;
                continue;
            }

            if (p.Length != 4 || !int.TryParse(p[0], out var product) || !int.TryParse(p[1], out var day)
                || !int.TryParse(p[2], out var supply) || !int.TryParse(p[3], out var shift)
                || day is < 0 or >= IslandDemand.DaysPerSeason || supply is < 0 or > 4 || shift is < 0 or > 4)
            {
                continue;
            }

            log.Keep(product, new IslandDemandObservation(day, (IslandSupply)supply, (IslandDemandShift)shift, Crafted: null));
        }

        return log;
    }

    private void Keep(int product, IslandDemandObservation seen)
    {
        if (!_seen.TryGetValue(product, out var days))
            _seen[product] = days = new Dictionary<int, IslandDemandObservation>();
        days.TryAdd(seen.Day, seen);
    }
}
