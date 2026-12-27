using System;
using System.Collections.Generic;
using System.Numerics;

namespace Ruri.Core.Travel;

/// <summary>
/// The long part of a flight without a path search: up, and straight above everything to near the goal. vnavmesh
/// searches a flight of 900 y for 40 s and then gives a part of it (延夏, 2026-11-24); the player only stands there.
/// </summary>
public static class FlightCruise
{
    /// <summary>Shorter flights are searched quickly.</summary>
    public const float MinDistance = 250f;

    /// <summary>The search takes over this far (flat) before the goal.</summary>
    public const float EndBefore = 110f;

    private static readonly float[] Lifts = [15f, 30f, 45f, MaxLift];

    /// <summary>Zones have ceilings no line shows (拉凯提卡大森林: stuck at 98 y, 2026-11-24).</summary>
    private const float MaxLift = 65f;
    private static readonly Vector3[] Around = [new(0, 0, 0), new(0, -4, 0), new(2.5f, 0, 0), new(-2.5f, 0, 0), new(0, 0, 2.5f), new(0, 0, -2.5f)];

    /// <summary>Points along the way to ask the mesh for the ground at.</summary>
    public static IEnumerable<Vector3> Samples(Vector3 from, Vector3 goal)
    {
        var flat = new Vector2(goal.X - from.X, goal.Z - from.Z);
        var length = flat.Length();
        if (!float.IsFinite(length) || length < MinDistance)
            yield break;
        var count = (int)Math.Min(MaxSamples, length / SampleStep);
        for (var i = 1; i < count; i++)
        {
            var at = Vector3.Lerp(from, goal, (float)i / count);
            yield return at with { Y = Math.Max(from.Y, goal.Y) + SampleFrom };
        }
    }

    private const float SampleStep = 30f;
    private const int MaxSamples = 60;
    private const float SampleFrom = 300f;

    /// <summary>Room between the highest ground and the rider.</summary>
    private const float OverGround = 18f;

    /// <param name="ground">
    /// Highest ground on the way, from the mesh: terrain far away is not loaded, and lines go through it (2026-11-24).
    /// </param>
    /// <param name="isClear">Nothing between two points; only asked for lines of this plan.</param>
    /// <returns>Waypoints without the start, or null when the search has to do all of it.</returns>
    public static IReadOnlyList<Vector3>? Plan(Vector3 from, Vector3 goal, Func<Vector3, Vector3, bool> isClear, float? ground = null)
    {
        ArgumentNullException.ThrowIfNull(isClear);
        var flat = new Vector2(goal.X - from.X, goal.Z - from.Z);
        var length = flat.Length();
        if (!float.IsFinite(length) || length < MinDistance)
            return null;
        var way = flat / length;
        var end = new Vector2(goal.X, goal.Z) - way * EndBefore;
        var start = from + new Vector3(0, 2f, 0);
        foreach (var lift in Lifts)
        {
            var height = Math.Max(Math.Max(from.Y, goal.Y) + lift, (ground ?? float.MinValue) + OverGround);
            if (height > Math.Max(from.Y, goal.Y) + MaxLift)
                return null;
            var top = new Vector3(from.X, height, from.Z);
            var over = new Vector3(end.X, height, end.Y);
            if (IsClear(start, top, isClear, thin: true) && IsClear(top, over, isClear, thin: false))
                return [top, over];
        }

        return null;
    }

    private static bool IsClear(Vector3 a, Vector3 b, Func<Vector3, Vector3, bool> isClear, bool thin)
    {
        for (var i = 0; i < (thin ? 1 : Around.Length); i++)
        {
            if (!isClear(a + Around[i], b + Around[i]))
                return false;
        }

        return true;
    }
}
