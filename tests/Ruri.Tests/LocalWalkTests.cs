using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Numerics;
using Ruri.Quests.Movement;
using Xunit;

namespace Ruri.Tests;

public sealed class LocalWalkTests
{
    /// <summary>A wall at x = 5 with a door between z = 8 and z = 11.</summary>
    private static Task<IReadOnlyList<Vector3?>> Steps(IReadOnlyList<(Vector3 From, Vector3 To)> steps, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Vector3?>>(steps.Select(static step =>
            (step.From.X < 5) != (step.To.X < 5) && step.From.Z is < 8 or > 11 ? (Vector3?)null : step.To).ToArray());

    [Fact]
    public async Task GoesThroughTheDoor()
    {
        var walk = await LocalWalk.FeelAsync(Vector3.Zero, 20, Steps, CancellationToken.None);
        var outside = walk.Places.OrderBy(static place => Vector3.Distance(place, new Vector3(10, 0, 0))).First();
        var way = walk.WayTo(outside);
        Assert.Equal(Vector3.Zero, way[0]);
        Assert.Equal(outside, way[^1]);
        Assert.Contains(way, static place => place.Z >= 7.5f);
        Assert.True(way.Count < 12);
    }

    [Fact]
    public async Task StaysInAClosedRoom()
    {
        var walk = await LocalWalk.FeelAsync(
            Vector3.Zero, 20, static (steps, _) => Task.FromResult<IReadOnlyList<Vector3?>>(
                steps.Select(static step => MathF.Abs(step.To.X) > 3 || MathF.Abs(step.To.Z) > 3 ? (Vector3?)null : step.To).ToArray()),
            CancellationToken.None);
        Assert.Equal(25, walk.Count);
    }

    [Fact]
    public async Task EndsWhereNothingIsWalkable()
    {
        var walk = await LocalWalk.FeelAsync(
            Vector3.One, 20, static (steps, _) => Task.FromResult<IReadOnlyList<Vector3?>>(new Vector3?[steps.Count]), CancellationToken.None);
        Assert.Equal([Vector3.One], walk.Places);
        Assert.Equal([Vector3.One], walk.WayTo(Vector3.One));
    }
}
