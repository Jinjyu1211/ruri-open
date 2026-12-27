using System;
using System.Threading;
using Ruri.Core.Timing;
using Xunit;

namespace Ruri.Tests;

public sealed class MonotonicClockTests
{
    [Fact]
    public void StaysCloseToWallClockAndNeverGoesBackwards()
    {
        var first = MonotonicClock.UtcNow;
        Thread.Sleep(20);
        var second = MonotonicClock.UtcNow;

        Assert.Equal(DateTimeKind.Utc, first.Kind);
        Assert.True(second >= first.AddMilliseconds(15), $"{first:O} -> {second:O}");
        // Anchored to the system time at first use, so accidental mixing is off by at most the
        // size of a clock adjustment (none happens during the test run).
        Assert.True((second - DateTime.UtcNow).Duration() < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void OffsetViewMatchesDateTimeView()
    {
        var offset = MonotonicClock.UtcNowOffset;
        var plain = MonotonicClock.UtcNow;

        Assert.Equal(TimeSpan.Zero, offset.Offset);
        Assert.True((plain - offset.UtcDateTime).Duration() < TimeSpan.FromSeconds(1));
    }
}
