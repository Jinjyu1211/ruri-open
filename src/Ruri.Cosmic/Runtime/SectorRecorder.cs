using System.Numerics;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Runtime;

/// <summary>
/// Measures a node's standable sector on the navmesh, a few angles per frame: for every 1° the
/// candidate points 1.0–2.0 y away must snap to the mesh within 0.5 y horizontally and 5 y
/// vertically; the longest contiguous valid arc becomes the sector and its middle the stand point.
/// </summary>
public sealed class SectorRecorder
{
    private const int AnglesPerTick = 24;
    private static readonly float[] Distances = [1.0f, 1.5f, 2.0f];
    private readonly ICosmicNavigation _nav;
    private RouteNode? _node;
    private GatherRoute? _route;
    private readonly bool[] _valid = new bool[360];
    private int _next;

    public SectorRecorder(ICosmicNavigation nav) => _nav = nav;

    public bool Busy => _node != null;

    /// <summary>Advance; returns the route when one node finished (caller saves it).</summary>
    public GatherRoute? Tick(RouteStore routes, uint routeId)
    {
        if (!_nav.IsReady)
            return null;
        if (_node == null)
        {
            _route = routes.Get(routeId);
            _node = _route?.Nodes?.FirstOrDefault(n => !n.SectorRecorded);
            _next = 0;
            if (_node == null)
                return null;
        }

        var center = _node.Position.V;
        for (var i = 0; i < AnglesPerTick && _next < 360; i++, _next++)
        {
            var ok = true;
            foreach (var d in Distances)
            {
                var candidate = SectorGeometry.PointAt(center, _next, d);
                var snapped = _nav.NearestPoint(candidate, 0.5f, 5f);
                if (snapped is not { } p || new Vector2(p.X - candidate.X, p.Z - candidate.Z).Length() > 0.5f || MathF.Abs(p.Y - candidate.Y) > 5f)
                {
                    ok = false;
                    break;
                }
            }

            _valid[_next] = ok;
        }

        if (_next < 360)
            return null;

        var arc = SectorGeometry.LongestArc(_valid);
        if (arc is { } a)
        {
            _node.SectorStart = a.Start;
            _node.SectorEnd = a.End;
            _node.MinDistance = 1.0f;
            _node.MaxDistance = 2.0f;
            var mid = SectorGeometry.Normalize(a.Start + SectorGeometry.Span(a.Start, a.End) / 2);
            var stand = SectorGeometry.PointAt(center, mid, 1.5f);
            _node.Stand = Vec3Dto.From(_nav.NearestPoint(stand, 1f, 5f) ?? stand);
        }

        _node.SectorRecorded = true;
        var done = _route;
        _node = null;
        _route = null;
        return done;
    }
}
