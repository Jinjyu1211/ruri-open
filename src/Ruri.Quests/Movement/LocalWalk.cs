using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Quests.Movement;

/// <summary>
/// Walkable ground around a point, felt step by step with the game's collision: for rooms the navmesh does not know
/// (金库灵柩亭, the inn of 小麦酒港, 2026-11-24).
/// </summary>
internal sealed class LocalWalk
{
    public const float Step = 1.25f;
    private const int MaxNodes = 2500;

    private static readonly (int X, int Z)[] Sides = [(1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1)];

    private readonly Dictionary<(int X, int Z), (Vector3 Place, (int X, int Z)? Parent)> _nodes = [];
    private readonly Vector3 _centre;

    private LocalWalk(Vector3 centre) => _centre = centre;

    public IEnumerable<Vector3> Places => _nodes.Values.Select(static node => node.Place);

    public int Count => _nodes.Count;

    /// <param name="steps">Where each step ends, null for the ones something is in the way of; one call is one frame.</param>
    public static async Task<LocalWalk> FeelAsync(
        Vector3 centre, float radius, Func<IReadOnlyList<(Vector3 From, Vector3 To)>, CancellationToken, Task<IReadOnlyList<Vector3?>>> steps, CancellationToken ct)
    {
        var walk = new LocalWalk(centre);
        walk._nodes[(0, 0)] = (centre, null);
        var wave = new List<(int X, int Z)> { (0, 0) };
        var rings = (int)(radius / Step);
        while (wave.Count > 0 && walk._nodes.Count < MaxNodes)
        {
            ct.ThrowIfCancellationRequested();
            var wanted = new List<((int X, int Z) From, (int X, int Z) To)>();
            foreach (var at in wave)
            {
                foreach (var (x, z) in Sides)
                {
                    var to = (X: at.X + x, Z: at.Z + z);
                    if (!walk._nodes.ContainsKey(to) && (to.X * to.X) + (to.Z * to.Z) <= rings * rings)
                        wanted.Add((at, to));
                }
            }

            if (wanted.Count == 0)
                break;
            var ends = await steps(
                wanted.Select(step => (walk._nodes[step.From].Place, walk.Aim(step.From, step.To))).ToArray(), ct).ConfigureAwait(false);
            wave.Clear();
            for (var i = 0; i < wanted.Count; i++)
            {
                if (ends[i] is { } end && walk._nodes.TryAdd(wanted[i].To, (end, wanted[i].From)))
                    wave.Add(wanted[i].To);
            }
        }

        return walk;
    }

    private Vector3 Aim((int X, int Z) from, (int X, int Z) to)
        => new(_centre.X + (to.X * Step), _nodes[from].Place.Y, _centre.Z + (to.Z * Step));

    /// <summary>From the centre to the place, both included; corners only.</summary>
    public IReadOnlyList<Vector3> WayTo(Vector3 place)
    {
        var key = _nodes.Where(pair => pair.Value.Place == place).Select(static pair => ((int X, int Z)?)pair.Key).FirstOrDefault();
        var way = new List<Vector3>();
        (int X, int Z)? direction = null;
        while (key is { } at)
        {
            var (here, parent) = _nodes[at];
            way.Add(here);
            if (parent is { } before)
            {
                var next = (at.X - before.X, at.Z - before.Z);
                // Straight on: the place between is no corner.
                if (direction == next && way.Count > 1)
                    way.RemoveAt(way.Count - 1);
                direction = next;
            }

            key = parent;
        }

        way.Reverse();
        return way;
    }
}
