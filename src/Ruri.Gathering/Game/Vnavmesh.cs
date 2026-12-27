using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Plugin;

namespace Ruri.Gathering.Game;

/// <summary>Navex or vnavmesh (see <see cref="NavigationIpc"/>). All calls fail soft and report false/null.</summary>
internal sealed class Vnavmesh
{
    private readonly NavigationIpc _nav;

    public Vnavmesh(IDalamudPluginInterface pi) => _nav = new NavigationIpc(pi);

    public bool IsLoaded => _nav.IsLoaded;

    /// <summary>The plugin in use.</summary>
    public string Name => _nav.ActiveName;

    public bool IsReady
    {
        get
        {
            try { return _nav.IsReady(); }
            catch { return false; }
        }
    }

    public float BuildProgress
    {
        get
        {
            try { return _nav.BuildProgress(); }
            catch { return 0; }
        }
    }

    public bool IsBusy => PathfindInProgress() || PathIsRunning();

    public bool MoveTo(Vector3 destination, bool fly)
    {
        try { return _nav.MoveTo(destination, fly); }
        catch { return false; }
    }

    public bool MoveCloseTo(Vector3 destination, bool fly, float range)
    {
        try { return _nav.MoveCloseTo(destination, fly, range); }
        catch { return false; }
    }

    /// <summary>Moves in a straight line (no pathfinding), e.g. flying into a windmire.</summary>
    public bool MoveDirect(Vector3 destination, bool fly)
    {
        try
        {
            return _nav.Follow([destination], fly);
        }
        catch
        {
            return false;
        }
    }

    public void Stop()
    {
        try { _nav.Stop(); }
        catch { }
    }

    public void SetTolerance(float tolerance)
    {
        try { _nav.SetTolerance(tolerance); }
        catch { }
    }

    public Vector3? NearestPoint(Vector3 position, float horizontal, float vertical)
    {
        try
        {
            return _nav.NearestPoint(position, horizontal, vertical);
        }
        catch
        {
            return null;
        }
    }

    public Vector3? PointOnFloor(Vector3 position, float halfExtent)
    {
        try
        {
            return _nav.PointOnFloor(position, false, halfExtent);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Starts an async pathfind query; null when the IPC is unavailable.</summary>
    public Task<List<Vector3>>? Pathfind(Vector3 from, Vector3 to, bool fly)
    {
        try { return _nav.Pathfind(from, to, fly); }
        catch { return null; }
    }

    internal bool PathfindInProgress()
    {
        try { return _nav.PathfindInProgress(); }
        catch { return false; }
    }

    internal bool PathIsRunning()
    {
        try { return _nav.IsRunning(); }
        catch { return false; }
    }
}
