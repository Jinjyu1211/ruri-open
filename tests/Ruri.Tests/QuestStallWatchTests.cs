using System;
using System.Numerics;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestStallWatchTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 23, 22, 0, 0, TimeSpan.Zero);

    [Fact]
    public void StandingStillAndFreeForTheLimitIsAStall()
    {
        var watch = new QuestStallWatch(TimeSpan.FromSeconds(60));
        Assert.False(watch.IsStalled(new Vector3(1, 2, 3), 4, false, Start));
        Assert.False(watch.IsStalled(new Vector3(1, 2.4f, 3), 4, false, Start.AddSeconds(59)));
        Assert.True(watch.IsStalled(new Vector3(1, 2.4f, 3), 4, false, Start.AddSeconds(60)));
    }

    [Fact]
    public void MovingBeingBusyAndANewStepStartOver()
    {
        var watch = new QuestStallWatch(TimeSpan.FromSeconds(60));
        watch.IsStalled(Vector3.Zero, 1, false, Start);
        Assert.False(watch.IsStalled(new Vector3(5, 0, 0), 1, false, Start.AddSeconds(59)));
        Assert.False(watch.IsStalled(new Vector3(5, 0, 0), 1, true, Start.AddSeconds(118)));
        Assert.False(watch.IsStalled(new Vector3(5, 0, 0), 2, false, Start.AddSeconds(177)));
        Assert.False(watch.IsStalled(new Vector3(5, 0, 0), 2, false, Start.AddSeconds(236)));
        Assert.True(watch.IsStalled(new Vector3(5, 0, 0), 2, false, Start.AddSeconds(237)));
        watch.Reset();
        Assert.False(watch.IsStalled(new Vector3(5, 0, 0), 2, false, Start.AddSeconds(400)));
    }

    [Fact]
    public void AnUnknownPositionIsNeverAStall()
    {
        var watch = new QuestStallWatch(TimeSpan.FromSeconds(60));
        watch.IsStalled(null, 1, false, Start);
        Assert.False(watch.IsStalled(null, 1, false, Start.AddMinutes(10)));
    }
}
