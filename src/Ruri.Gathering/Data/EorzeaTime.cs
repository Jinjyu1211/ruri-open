using System;

namespace Ruri.Gathering.Data;

/// <summary>Eorzea clock: one Eorzean hour lasts 175 real seconds, one Eorzean day 70 minutes.</summary>
public static class EorzeaTime
{
    public const long RealMillisecondsPerEorzeaHour = 175_000;
    public const long RealMillisecondsPerEorzeaDay  = RealMillisecondsPerEorzeaHour * 24;

    /// <summary>Total Eorzean hours elapsed since the Unix epoch.</summary>
    public static long TotalHours(DateTimeOffset realTime)
        => realTime.ToUnixTimeMilliseconds() / RealMillisecondsPerEorzeaHour;

    /// <summary>Eorzean hour of day, 0..23.</summary>
    public static int HourOfDay(DateTimeOffset realTime)
        => (int)(TotalHours(realTime) % 24);

    /// <summary>Eorzean minute of day, 0..1439.</summary>
    public static int MinuteOfDay(DateTimeOffset realTime)
        => (int)(realTime.ToUnixTimeMilliseconds() * 60 / RealMillisecondsPerEorzeaHour % 1440);

    /// <summary>Real time at which the given total Eorzean hour begins.</summary>
    public static DateTimeOffset StartOfHour(long totalHours)
        => DateTimeOffset.FromUnixTimeMilliseconds(totalHours * RealMillisecondsPerEorzeaHour);

    /// <summary>Real time at which the given total Eorzean minute begins.</summary>
    public static DateTimeOffset StartOfMinute(long totalMinutes)
        => DateTimeOffset.FromUnixTimeMilliseconds(totalMinutes * RealMillisecondsPerEorzeaHour / 60);

    public static long TotalMinutes(DateTimeOffset realTime)
        => realTime.ToUnixTimeMilliseconds() * 60 / RealMillisecondsPerEorzeaHour;

    /// <summary>Earliest part of [from, to) whose Eorzean minute of day lies in [start, end) (may wrap).</summary>
    internal static UptimeWindow FirstTimeOverlap(DateTimeOffset from, DateTimeOffset to, int start, int end, DateTimeOffset now)
    {
        var minute = TotalMinutes(from);
        var last   = TotalMinutes(to);
        long? openedAt = null;
        // Membership only changes where the minute of day crosses start, end or midnight, so jump between those.
        while (minute < last)
        {
            var ofDay = (int)(minute % 1440);
            var inside = start <= end ? ofDay >= start && ofDay < end : ofDay >= start || ofDay < end;
            if (inside && openedAt == null)
            {
                openedAt = minute;
            }
            else if (!inside && openedAt != null)
            {
                var window = new UptimeWindow(StartOfMinute(openedAt.Value), StartOfMinute(minute));
                if (window.End > now)
                    return window;
                openedAt = null;
            }

            var next = 1440;
            if (start > ofDay && start < next)
                next = start;
            if (end > ofDay && end < next)
                next = end;
            minute += next - ofDay;
        }

        return openedAt != null
            ? new UptimeWindow(StartOfMinute(openedAt.Value), StartOfMinute(last))
            : UptimeWindow.Never;
    }
}

/// <summary>A real-time window in which something is available.</summary>
public readonly record struct UptimeWindow(DateTimeOffset Start, DateTimeOffset End)
{
    public static readonly UptimeWindow Always = new(DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
    public static readonly UptimeWindow Never  = new(DateTimeOffset.MaxValue, DateTimeOffset.MaxValue);

    public bool IsAlways => Start == DateTimeOffset.MinValue && End == DateTimeOffset.MaxValue;
    public bool IsNever  => Start == DateTimeOffset.MaxValue;

    public bool Contains(DateTimeOffset time)
        => time >= Start && time < End;
}

/// <summary>
/// Availability over the 24 Eorzean hours of a day as a bit mask (bit h = hour h is up).
/// Game tables give times as HHMM; windows are rounded down to whole hours like the client's
/// timers, which only ever open on the hour.
/// </summary>
public readonly record struct HourMask(uint Bits)
{
    public const uint AllHoursBits = (1u << 24) - 1;

    public static readonly HourMask AllDay = new(AllHoursBits);

    public bool IsAlwaysUp => (Bits & AllHoursBits) == AllHoursBits || Bits == 0;

    public bool IsUp(int hour)
        => IsAlwaysUp || (Bits & (1u << (hour % 24))) != 0;

    /// <summary>Window from HHMM <paramref name="start"/> (inclusive) to HHMM <paramref name="end"/> (exclusive).</summary>
    public static HourMask FromHhmm(int start, int end)
    {
        // The sheet writes 65535 for "no time limit" (every regular node in Dawntrail); any value
        // outside a clock time means always up, not a one-hour window.
        if (start is < 0 or > 2400 || end is < 0 or > 2400)
            return AllDay;

        var startHour = start / 100 % 24;
        var endHour   = (end + 99) / 100 % 24;
        if (startHour == endHour)
            return AllDay;

        var bits = 0u;
        for (var h = startHour; h != endHour; h = (h + 1) % 24)
            bits |= 1u << h;
        return new HourMask(bits);
    }

    public HourMask Union(HourMask other)
        => new(Bits | other.Bits);

    /// <summary>
    /// The current window if <paramref name="now"/> is up, otherwise the next one. Contiguous hours
    /// (including across midnight) form one window.
    /// </summary>
    public UptimeWindow NextWindow(DateTimeOffset now)
    {
        if (IsAlwaysUp)
            return UptimeWindow.Always;

        var hour = EorzeaTime.TotalHours(now);
        var start = hour;
        if (IsUp((int)(hour % 24)))
        {
            while (IsUp((int)((start - 1) % 24 + 24) % 24) && hour - start < 24)
                start--;
        }
        else
        {
            while (!IsUp((int)(start % 24)))
                start++;
        }

        var end = start;
        while (IsUp((int)(end % 24)) && end - start < 24)
            end++;
        return new UptimeWindow(EorzeaTime.StartOfHour(start), EorzeaTime.StartOfHour(end));
    }
}
