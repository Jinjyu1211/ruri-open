using Xunit;
using System;
using System.Linq;
using System.Numerics;
using Ruri.Core.Travel;

namespace Ruri.Tests;

public sealed class FlightCruiseTests
{
    private static readonly Vector3 Goal = new(800, 20, 0);

    [Fact]
    public void LongFlightsGoUpAndStraightToNearTheGoal()
    {
        var plan = FlightCruise.Plan(Vector3.Zero, Goal, static (_, _) => true);
        Assert.NotNull(plan);
        Assert.Equal([new Vector3(0, 35, 0), new Vector3(690, 35, 0)], plan);
    }

    [Fact]
    public void ShortFlightsAreSearched() => Assert.Null(FlightCruise.Plan(Vector3.Zero, new Vector3(249, 0, 0), static (_, _) => true));

    [Fact]
    public void GoesOverWhatIsInTheWay()
    {
        // A ridge of 50 y in the middle, with the room the rider needs.
        var plan = FlightCruise.Plan(Vector3.Zero, Goal, static (a, b) => a.X == b.X || Math.Min(a.Y, b.Y) > 50);
        Assert.NotNull(plan);
        Assert.Equal(65, plan[0].Y);
        // Higher than a zone may allow: the search does it.
        Assert.Null(FlightCruise.Plan(Vector3.Zero, Goal, static (a, b) => a.X == b.X || Math.Min(a.Y, b.Y) > 90));
    }

    [Fact]
    public void GoesOverGroundTheLinesDoNotSee()
    {
        var plan = FlightCruise.Plan(Vector3.Zero, Goal, static (_, _) => true, ground: 60);
        Assert.NotNull(plan);
        Assert.Equal(78, plan[0].Y);
        Assert.Null(FlightCruise.Plan(Vector3.Zero, Goal, static (_, _) => true, ground: 120));
        var samples = FlightCruise.Samples(Vector3.Zero, Goal).ToArray();
        Assert.Equal(25, samples.Length);
        Assert.All(samples, static sample => Assert.Equal(320, sample.Y));
        Assert.Empty(FlightCruise.Samples(Vector3.Zero, new Vector3(100, 0, 0)));
    }

    [Fact]
    public void UnderARoofOrBehindAWallTheSearchDoesIt()
    {
        Assert.Null(FlightCruise.Plan(Vector3.Zero, Goal, static (a, b) => a.X != b.X));
        Assert.Null(FlightCruise.Plan(Vector3.Zero, Goal, static (a, b) => a.X == b.X && a.Z == b.Z));
        Assert.Null(FlightCruise.Plan(new Vector3(float.NaN), Goal, static (_, _) => true));
    }
}
