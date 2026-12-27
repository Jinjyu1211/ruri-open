namespace Ruri.Cosmic.Data;

/// <summary>Eorzea time helpers (1 Eorzea hour = 175 real seconds).</summary>
public static class EorzeaClock
{
    public const double RealSecondsPerEorzeaHour = 175.0;
    public const double EorzeaPerReal = 3600.0 / RealSecondsPerEorzeaHour;

    public static long EorzeaSeconds(DateTimeOffset utc) => (long)(utc.ToUnixTimeMilliseconds() / 1000.0 * EorzeaPerReal);

    public static int Hour(long eorzeaSeconds) => (int)(eorzeaSeconds / 3600 % 24);

    public static int Hour(DateTimeOffset utc) => Hour(EorzeaSeconds(utc));

    /// <summary>Real seconds until Eorzea hour <paramref name="targetHour"/> next begins.</summary>
    public static double SecondsUntilHour(long eorzeaSeconds, int targetHour)
    {
        var secOfDay = eorzeaSeconds % 86400;
        var target = targetHour * 3600L;
        var diff = target - secOfDay;
        if (diff <= 0)
            diff += 86400;
        return diff / EorzeaPerReal;
    }

    /// <summary>Real seconds left in a [start, end) window that is open now (wrapping midnight).</summary>
    public static double SecondsLeftInWindow(long eorzeaSeconds, int start, int end)
    {
        var secOfDay = eorzeaSeconds % 86400;
        var endSec = end * 3600L;
        var diff = endSec - secOfDay;
        if (diff <= 0)
            diff += 86400;
        _ = start;
        return diff / EorzeaPerReal;
    }

    public static bool IsAvailable(MissionInfo m, int hour)
        => !m.Has(MissionTraits.TimeBound) || CosmicRules.IsHourInWindow(hour, m.StartHour, m.EndHour);
}

public readonly record struct ForecastEntry(uint WeatherId, long StartUnixSeconds);

/// <summary>
/// Weather forecast for a cosmic planet. A weather period is 1400 s (8 Eorzea hours). The game is
/// asked for the current weather and the next 24 periods; consecutive duplicates are collapsed.
/// Refresh only on zone change, when the real weather disagrees, when the second entry has
/// started, or after 300 s (the upstream "refresh every tick" flag is not reproduced).
/// </summary>
public sealed class WeatherForecaster
{
    public const int PeriodSeconds = 1400;
    public const int Periods = 24;
    public const int MaxAgeSeconds = 300;

    private uint _territory;
    private long _builtAt = long.MinValue;

    public IReadOnlyList<ForecastEntry> Entries { get; private set; } = [];

    public static long PeriodStart(long unixSeconds) => unixSeconds / PeriodSeconds * PeriodSeconds;

    public bool NeedsRefresh(uint territoryId, uint currentWeatherId, long nowUnix)
    {
        if (territoryId != _territory || Entries.Count == 0)
            return true;
        if (currentWeatherId != 0 && Entries[0].WeatherId != currentWeatherId)
            return true;
        if (Entries.Count > 1 && Entries[1].StartUnixSeconds <= nowUnix)
            return true;
        return nowUnix - _builtAt >= MaxAgeSeconds;
    }

    /// <summary>
    /// Rebuild. <paramref name="weatherAtPeriod"/> returns the weather id for period offset i
    /// (0 = now); the current weather overrides period 0 when known.
    /// </summary>
    public void Refresh(uint territoryId, uint currentWeatherId, long nowUnix, Func<int, uint> weatherAtPeriod)
    {
        var list = new List<ForecastEntry>(Periods + 1);
        var first = currentWeatherId != 0 ? currentWeatherId : weatherAtPeriod(0);
        list.Add(new ForecastEntry(first, PeriodStart(nowUnix)));
        for (var i = 1; i <= Periods; i++)
        {
            var w = weatherAtPeriod(i);
            if (w == 0 || w == list[^1].WeatherId)
                continue;
            list.Add(new ForecastEntry(w, PeriodStart(nowUnix + (long)i * PeriodSeconds)));
        }

        Entries = list;
        _territory = territoryId;
        _builtAt = nowUnix;
    }

    public void Clear()
    {
        Entries = [];
        _territory = 0;
        _builtAt = long.MinValue;
    }
}
