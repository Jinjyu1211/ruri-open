using System.Numerics;
using Dalamud.Plugin;
using Ruri.Cosmic.Runtime;
using Ruri.Gathering.Game;

namespace Ruri.Cosmic.Game;

/// <summary>vnavmesh IPC for the cosmic engine (ground movement only; never flies). All calls fail soft.</summary>
public sealed class VnavmeshNavigation : ICosmicNavigation
{
    private readonly Vnavmesh _nav;
    private readonly Dictionary<(Vector3, Vector3), Task<List<Vector3>>?> _pending = [];
    private readonly Dictionary<(Vector3, Vector3), float> _results = [];

    public VnavmeshNavigation(IDalamudPluginInterface pi) => _nav = new Vnavmesh(pi);

    public bool IsAvailable => _nav.IsLoaded;

    public bool IsReady => _nav.IsReady;

    public float BuildProgress => _nav.BuildProgress;

    public bool IsRunning => _nav.PathIsRunning() || _nav.PathfindInProgress();

    public bool MoveTo(Vector3 destination) => _nav.MoveTo(destination, false);

    public bool MoveCloseTo(Vector3 destination, float range)
    {
        if (_nav.MoveCloseTo(destination, false, range))
            return true;
        return MoveTo(destination);
    }

    public void Stop() => _nav.Stop();

    public void SetTolerance(float tolerance) => _nav.SetTolerance(tolerance);

    public Vector3? NearestPoint(Vector3 position, float horizontal, float vertical) => _nav.NearestPoint(position, horizontal, vertical);

    public float? PathLength(Vector3 from, Vector3 to)
    {
        var key = (Round(from), Round(to));
        if (_results.TryGetValue(key, out var done))
            return done;
        if (!_pending.TryGetValue(key, out var task))
        {
            task = _nav.Pathfind(from, to, false);
            _pending[key] = task;
            if (task == null)
            {
                _results[key] = -1;
                return -1;
            }
        }

        if (task == null)
            return -1;
        if (!task.IsCompleted)
            return null;
        _pending.Remove(key);
        float length = -1;
        if (task.IsCompletedSuccessfully && task.Result is { Count: > 0 } points)
        {
            length = 0;
            var prev = from;
            foreach (var p in points)
            {
                length += Vector3.Distance(prev, p);
                prev = p;
            }
        }

        if (_results.Count > 256)
            _results.Clear();
        _results[key] = length;
        return length;
    }

    private static Vector3 Round(Vector3 v) => new(MathF.Round(v.X), MathF.Round(v.Y), MathF.Round(v.Z));
}
