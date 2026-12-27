using System;
using System.Diagnostics;

namespace Ruri.Core.Timing;

/// <summary>
/// Clock for local timeouts, deadlines, throttles and cache intervals. It starts at the system
/// time when first read and then advances with <see cref="Stopwatch"/>, so a system clock change
/// (NTP correction, manual adjustment) can never end a wait early, stretch it, or freeze a
/// throttle or cache until the wall clock catches up. Values stay close to wall-clock time, so
/// an accidental comparison with <see cref="DateTime.UtcNow"/> is off only by the size of a clock
/// adjustment. Never use it for timestamps that are displayed, persisted or sent to a server.
/// </summary>
public static class MonotonicClock
{
    private static readonly long OriginTimestamp = Stopwatch.GetTimestamp();
    private static readonly DateTime OriginUtc = DateTime.UtcNow;

    /// <summary>Monotonic "now" for deadline arithmetic (UTC kind).</summary>
    public static DateTime UtcNow => OriginUtc + Stopwatch.GetElapsedTime(OriginTimestamp);

    /// <summary><see cref="UtcNow"/> as a <see cref="DateTimeOffset"/> (zero offset).</summary>
    public static DateTimeOffset UtcNowOffset => new(UtcNow, TimeSpan.Zero);
}
