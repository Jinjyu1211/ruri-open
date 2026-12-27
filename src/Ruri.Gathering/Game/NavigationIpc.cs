using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace Ruri.Gathering.Game;

/// <summary>
/// The pathfinding plugin: Navex when it is loaded, else vnavmesh. Callers see vnavmesh's model (search, follow,
/// running); Navex plans and walks by plan id, so that is translated here. Calls throw when no plugin answers.
/// Framework thread only, except for awaiting <see cref="Pathfind"/>. One instance per user of the navigation.
/// Navex contract: AtmoOmen/Navex 1.0.4.0, src/Navex/Integration/PluginIPC.cs. Pending Manual Validation.
/// </summary>
public sealed class NavigationIpc
{
    public const string NavexName = "Navex";
    public const string VnavmeshName = "vnavmesh";

    private const long PresenceMs = 1000;

    // Navex NavigationMode. Its Hybrid mode is not used: it decides by itself whether to fly.
    private const int Ground = 1;
    private const int Flight = 2;

    // Navex NavigationPlanState.
    private const int Planning = 1;
    private const int Paused = 4;
    private const int Arrived = 5;
    private const int PlanFailed = 8;

    /// <summary>Navex PathfindStatus: the way ends before the destination.</summary>
    private const int Partial = 3;

    private const int RememberedSearches = 24;
    private static readonly TimeSpan SearchPoll = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan SearchLimit = TimeSpan.FromMinutes(2);

    private readonly IDalamudPluginInterface _pi;
    private readonly Action<string>? _log;
    private readonly Lazy<VnavmeshGates> _vnavmesh;
    private readonly Lazy<NavexGates> _navex;
    private readonly object _searchLock = new();
    private readonly LinkedList<Search> _searches = [];
    private readonly Queue<Leg> _legs = new();

    private long _presenceAt = long.MinValue;
    private bool _navexLoaded;
    private bool _vnavmeshLoaded;

    private float _tolerance = 0.25f;
    private ulong _move;
    private Vector3 _moveTarget;
    private float _moveTolerance;
    private bool _moveFly;
    private bool _moveShortened;
    private bool _moveEnded;

    /// <summary>The move is a followed way: searching the next stretch of it counts as running.</summary>
    private bool _following;

    /// <summary>The running path was given to vnavmesh although Navex is loaded.</summary>
    private bool _straightByVnavmesh;

    private sealed record Search(ulong Plan, IReadOnlyList<Vector3> Path, bool Whole);

    private readonly record struct Leg(Vector3 Target, ulong Plan);

    public NavigationIpc(IDalamudPluginInterface pi, Action<string>? log = null)
    {
        _pi = pi ?? throw new ArgumentNullException(nameof(pi));
        _log = log;
        _vnavmesh = new Lazy<VnavmeshGates>(() => new VnavmeshGates(pi));
        _navex = new Lazy<NavexGates>(() => new NavexGates(pi));
    }

    public bool UsesNavex
    {
        get
        {
            RefreshPresence();
            return _navexLoaded;
        }
    }

    public bool IsLoaded
    {
        get
        {
            RefreshPresence();
            return _navexLoaded || _vnavmeshLoaded;
        }
    }

    /// <summary>The plugin in use, for logs and messages.</summary>
    public string ActiveName => UsesNavex ? NavexName : VnavmeshName;

    /// <summary>Navex: the last move of this instance is over, also when it ended between two looks at it.</summary>
    public bool MoveEnded => _move != 0 && _moveEnded;

    // --- Mesh --------------------------------------------------------------------------------

    public bool IsReady()
    {
        if (!UsesNavex)
            return _vnavmesh.Value.IsReady.InvokeFunc();
        // Without flight data (a zone where it cannot be built) the ground is still usable.
        var nav = _navex.Value;
        return nav.IsReady.InvokeFunc() || (nav.IsGroundReady.InvokeFunc() && !nav.IsBuilding.InvokeFunc());
    }

    /// <summary>0 to 1; below 0 when nothing is being built.</summary>
    public float BuildProgress()
    {
        if (!UsesNavex)
            return _vnavmesh.Value.BuildProgress.InvokeFunc();
        var nav = _navex.Value;
        var ground = nav.GroundProgress.InvokeFunc();
        var flight = nav.FlightProgress.InvokeFunc();
        if (ground < 0 && flight < 0)
            return -1f;
        // Ground comes first; a part that is not being built counts by whether it is there.
        return (Part(ground, nav.IsGroundReady) + Part(flight, nav.IsFlightReady)) / 2f;

        static float Part(float progress, ICallGateSubscriber<bool> ready)
            => progress >= 0 ? Math.Min(progress, 1f) : ready.InvokeFunc() ? 1f : 0f;
    }

    public bool Rebuild()
        => UsesNavex ? _navex.Value.Rebuild.InvokeFunc() : _vnavmesh.Value.Rebuild.InvokeFunc();

    /// <summary>Navex has no such state; a refused move says so itself.</summary>
    public bool MovementAllowed()
        => UsesNavex || _vnavmesh.Value.MovementAllowed.InvokeFunc();

    public Vector3? NearestPoint(Vector3 position, float halfExtentXz, float halfExtentY)
        => UsesNavex
            ? _navex.Value.NearestGround.InvokeFunc(position, new Vector3(halfExtentXz, halfExtentY, halfExtentXz))
            : _vnavmesh.Value.NearestPoint.InvokeFunc(position, halfExtentXz, halfExtentY);

    /// <summary>The highest floor below the point.</summary>
    public Vector3? PointOnFloor(Vector3 position, bool allowUnlandable, float halfExtentXz)
    {
        if (!UsesNavex)
            return _vnavmesh.Value.PointOnFloor.InvokeFunc(position, allowUnlandable, halfExtentXz);

        // Navex only knows the nearest point in a box: boxes downwards, then again above what was found.
        var top = position.Y;
        for (var height = 4f; top > position.Y - 2048f; height *= 2)
        {
            if (Highest(top - height, top) is { } floor)
            {
                for (var i = 0; i < 6 && top - floor.Y > 1f && Highest(floor.Y + 0.5f, top) is { } higher && higher.Y > floor.Y + 0.4f; i++)
                    floor = higher;
                return floor;
            }

            top -= height;
        }

        return null;

        Vector3? Highest(float low, float high)
        {
            var half = (high - low) / 2f;
            var found = _navex.Value.NearestGround.InvokeFunc(
                position with { Y = low + half }, new Vector3(halfExtentXz, half, halfExtentXz));
            // Polygons reach out of the box; a point above the start is no floor below it.
            return found is { } point && point.Y <= position.Y + 0.1f && point.Y >= low - 1f ? point : null;
        }
    }

    // --- Searching ---------------------------------------------------------------------------

    /// <summary>
    /// The way between two points; empty when there is none. It may end before the destination, as with vnavmesh.
    /// Start on the framework thread.
    /// </summary>
    public Task<List<Vector3>> Pathfind(Vector3 from, Vector3 to, bool fly, CancellationToken cancellationToken = default)
    {
        if (UsesNavex)
            return NavexSearchAsync(from, to, fly, cancellationToken);
        var gates = _vnavmesh.Value;
        try
        {
            return gates.PathfindCancelable.InvokeFunc(from, to, fly, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Older vnavmesh builds have only the plain search.
            return gates.Pathfind.InvokeFunc(from, to, fly);
        }
    }

    private async Task<List<Vector3>> NavexSearchAsync(Vector3 from, Vector3 to, bool fly, CancellationToken cancellationToken)
    {
        var nav = _navex.Value;
        var plan = nav.CreatePlan.InvokeFunc(from, to, fly ? Flight : Ground, _tolerance);
        if (plan == 0)
            return [];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(SearchLimit);
        try
        {
            while (true)
            {
                var info = nav.PlanInfo.InvokeFunc(plan);
                if (info.State != Planning)
                {
                    // A failed plan still has the way to the nearest place it gets to.
                    if (info.Waypoints is not { Count: > 0 } path)
                        return [];
                    Remember(new Search(plan, path.ToArray(), info.State != PlanFailed));
                    return path;
                }

                await Task.Delay(SearchPoll, limit.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            nav.CancelPlan.InvokeFunc(plan);
            throw;
        }
    }

    private void Remember(Search search)
    {
        lock (_searchLock)
        {
            _searches.AddFirst(search);
            if (_searches.Count > RememberedSearches)
                _searches.RemoveLast();
        }
    }

    // --- Moving ------------------------------------------------------------------------------

    public void SetTolerance(float tolerance)
    {
        _tolerance = tolerance;
        if (!UsesNavex)
            _vnavmesh.Value.SetTolerance.InvokeAction(tolerance);
    }

    public bool MoveTo(Vector3 destination, bool fly)
        => UsesNavex
            ? NavexMove(destination, fly, _tolerance)
            : _vnavmesh.Value.PathfindAndMoveTo.InvokeFunc(destination, fly);

    public bool MoveCloseTo(Vector3 destination, bool fly, float range)
        => UsesNavex
            ? NavexMove(destination, fly, range)
            : _vnavmesh.Value.PathfindAndMoveCloseTo.InvokeFunc(destination, fly, range);

    /// <summary>
    /// Follows waypoints as they are. Navex cannot do that: ways it searched itself are run as such, others go to
    /// vnavmesh when that is loaded too, else Navex searches a way to each of the points.
    /// </summary>
    public bool Follow(IReadOnlyList<Vector3> waypoints, bool fly)
    {
        if (waypoints.Count == 0)
            return false;
        if (!UsesNavex)
        {
            _vnavmesh.Value.MoveTo.InvokeAction([.. waypoints], fly);
            return true;
        }

        var (legs, known) = Split(waypoints);
        Forget();
        if (!known && _vnavmeshLoaded)
        {
            _navex.Value.Stop.InvokeAction();
            _vnavmesh.Value.MoveTo.InvokeAction([.. waypoints], fly);
            _straightByVnavmesh = true;
            return true;
        }

        _moveFly = fly;
        _following = true;
        foreach (var leg in legs)
            _legs.Enqueue(leg);
        return NextLeg();
    }

    /// <summary>Cuts waypoints into stretches of earlier searches and single points.</summary>
    private (List<Leg> Legs, bool Known) Split(IReadOnlyList<Vector3> waypoints)
    {
        Search[] searches;
        lock (_searchLock)
            searches = [.. _searches];
        var legs = new List<Leg>();
        var known = true;
        for (var at = 0; at < waypoints.Count;)
        {
            var length = 0;
            ulong plan = 0;
            foreach (var search in searches)
            {
                for (var start = 0; start < search.Path.Count; start++)
                {
                    var run = 0;
                    while (at + run < waypoints.Count && start + run < search.Path.Count && search.Path[start + run] == waypoints[at + run])
                        run++;
                    if (run <= length)
                        continue;
                    length = run;
                    // Callers leave out a first point at the player's feet.
                    plan = search.Whole && at == 0 && start <= 1 && start + run == search.Path.Count ? search.Plan : 0;
                }
            }

            known &= length > 0;
            at += Math.Max(1, length);
            legs.Add(new Leg(waypoints[at - 1], plan));
        }

        return (legs, known);
    }

    private bool NextLeg()
    {
        if (!_legs.TryDequeue(out var leg))
            return false;
        if (leg.Plan != 0 && _navex.Value.ExecutePlan.InvokeFunc(leg.Plan))
        {
            Began(leg.Plan, leg.Target, _moveFly, _tolerance);
            return true;
        }

        if (NavexStart(leg.Target, _moveFly, _tolerance))
            return true;
        _legs.Clear();
        return false;
    }

    private bool NavexMove(Vector3 destination, bool fly, float tolerance)
    {
        Forget();
        return NavexStart(destination, fly, tolerance);
    }

    private bool NavexStart(Vector3 destination, bool fly, float tolerance)
    {
        var nav = _navex.Value;
        var plan = nav.MoveTo.InvokeFunc(destination, fly ? Flight : Ground, tolerance);
        // Under water there is no ground mode. Only there: on foot a flight would wait for a mount for ever.
        if (plan == 0 && !fly && nav.IsUnderwater.InvokeFunc(destination))
            plan = nav.MoveTo.InvokeFunc(destination, Flight, tolerance);
        if (plan == 0)
        {
            _log?.Invoke($"[Navex] Move to {destination:0.0} refused (fly={fly}).");
            return false;
        }

        Began(plan, destination, fly, tolerance);
        return true;
    }

    private void Began(ulong plan, Vector3 target, bool fly, float tolerance)
    {
        _move = plan;
        _moveTarget = target;
        _moveFly = fly;
        _moveTolerance = tolerance;
        _moveShortened = _moveEnded = false;
    }

    private void Forget()
    {
        _legs.Clear();
        _move = 0;
        _moveShortened = _moveEnded = _straightByVnavmesh = _following = false;
    }

    /// <summary>Goes on after the end of a leg, or as near as it gets when there is no way to the destination.</summary>
    private void Advance()
    {
        if (_move == 0 || _moveEnded)
            return;
        var info = _navex.Value.PlanInfo.InvokeFunc(_move);
        if (info.State is >= Planning and <= Paused)
            return;
        if (info.State == Arrived && _legs.Count > 0 && NextLeg())
            return;
        // vnavmesh goes to the nearest place it can reach; Navex refuses but says where that is.
        if (info.State == PlanFailed && info.PathStatus == Partial && !_moveShortened
            && info.Destination is { } end && Vector3.Distance(end, _moveTarget) > 0.5f)
        {
            _log?.Invoke($"[Navex] No way to {_moveTarget:0.0}; going to {end:0.0}, {Vector3.Distance(end, _moveTarget):0.0} y before it.");
            if (NavexStart(end, _moveFly, _moveTolerance))
            {
                _moveShortened = true;
                return;
            }
        }

        _log?.Invoke($"[Navex] Move to {_moveTarget:0.0} over: state={info.State}, path={info.PathStatus}.");
        _legs.Clear();
        _moveEnded = true;
    }

    /// <summary>Of anybody's move, as vnavmesh reports it.</summary>
    public bool PathfindInProgress()
        => UsesNavex ? CurrentState() == Planning : _vnavmesh.Value.PathfindInProgress.InvokeFunc();

    /// <summary>Of anybody's move, as vnavmesh reports it.</summary>
    public bool IsRunning()
    {
        if (!UsesNavex)
            return _vnavmesh.Value.IsRunning.InvokeFunc();
        if (_straightByVnavmesh && _vnavmeshLoaded && _vnavmesh.Value.IsRunning.InvokeFunc())
            return true;
        var state = CurrentState();
        return state is > Planning and <= Paused || (state == Planning && _following && !_moveEnded);
    }

    private int CurrentState()
    {
        Advance();
        var nav = _navex.Value;
        var current = nav.CurrentPlan.InvokeFunc();
        return current == 0 ? 0 : nav.PlanInfo.InvokeFunc(current).State;
    }

    /// <summary>What is left of the running path.</summary>
    public List<Vector3> Waypoints()
    {
        if (!UsesNavex || (_straightByVnavmesh && _vnavmeshLoaded))
            return _vnavmesh.Value.ListWaypoints.InvokeFunc() ?? [];
        var nav = _navex.Value;
        var current = nav.CurrentPlan.InvokeFunc();
        if (current == 0)
            return [];
        List<Vector3> left = [.. nav.PlanInfo.InvokeFunc(current).Waypoints ?? []];
        if (current == _move)
        {
            foreach (var leg in _legs)
                left.Add(leg.Target);
        }

        return left;
    }

    public void Stop()
    {
        var both = _straightByVnavmesh;
        Forget();
        if (!UsesNavex)
        {
            _vnavmesh.Value.Stop.InvokeAction();
            return;
        }

        try
        {
            if (both && _vnavmeshLoaded)
                _vnavmesh.Value.Stop.InvokeAction();
        }
        finally
        {
            _navex.Value.Stop.InvokeAction();
        }
    }

    private void RefreshPresence()
    {
        var now = Environment.TickCount64;
        if (_presenceAt != long.MinValue && now - _presenceAt < PresenceMs)
            return;
        bool navex = false, vnavmesh = false;
        try
        {
            foreach (var plugin in _pi.InstalledPlugins)
            {
                if (!plugin.IsLoaded)
                    continue;
                navex |= string.Equals(plugin.InternalName, NavexName, StringComparison.Ordinal);
                vnavmesh |= string.Equals(plugin.InternalName, VnavmeshName, StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (InvalidOperationException)
        {
            // The list changed while it was read; the next look gets it.
            return;
        }

        (_navexLoaded, _vnavmeshLoaded) = (navex, vnavmesh);
        _presenceAt = now;
    }

    /// <summary>Subscribed one by one: an older vnavmesh may lack some of them.</summary>
    private sealed class VnavmeshGates(IDalamudPluginInterface pi)
    {
        private readonly Dictionary<string, object> _gates = [];

        public ICallGateSubscriber<bool> IsReady => Get("Nav.IsReady", pi.GetIpcSubscriber<bool>);
        public ICallGateSubscriber<float> BuildProgress => Get("Nav.BuildProgress", pi.GetIpcSubscriber<float>);
        public ICallGateSubscriber<bool> Rebuild => Get("Nav.Rebuild", pi.GetIpcSubscriber<bool>);
        public ICallGateSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>> PathfindCancelable
            => Get("Nav.PathfindCancelable", pi.GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>);
        public ICallGateSubscriber<Vector3, Vector3, bool, Task<List<Vector3>>> Pathfind
            => Get("Nav.Pathfind", pi.GetIpcSubscriber<Vector3, Vector3, bool, Task<List<Vector3>>>);
        public ICallGateSubscriber<Vector3, bool, bool> PathfindAndMoveTo
            => Get("SimpleMove.PathfindAndMoveTo", pi.GetIpcSubscriber<Vector3, bool, bool>);
        public ICallGateSubscriber<Vector3, bool, float, bool> PathfindAndMoveCloseTo
            => Get("SimpleMove.PathfindAndMoveCloseTo", pi.GetIpcSubscriber<Vector3, bool, float, bool>);
        public ICallGateSubscriber<bool> PathfindInProgress => Get("SimpleMove.PathfindInProgress", pi.GetIpcSubscriber<bool>);
        public ICallGateSubscriber<List<Vector3>, bool, object> MoveTo => Get("Path.MoveTo", pi.GetIpcSubscriber<List<Vector3>, bool, object>);
        public ICallGateSubscriber<bool> IsRunning => Get("Path.IsRunning", pi.GetIpcSubscriber<bool>);
        public ICallGateSubscriber<bool> MovementAllowed => Get("Path.GetMovementAllowed", pi.GetIpcSubscriber<bool>);
        public ICallGateSubscriber<List<Vector3>> ListWaypoints => Get("Path.ListWaypoints", pi.GetIpcSubscriber<List<Vector3>>);
        public ICallGateSubscriber<float, object> SetTolerance => Get("Path.SetTolerance", pi.GetIpcSubscriber<float, object>);
        public ICallGateSubscriber<object> Stop => Get("Path.Stop", pi.GetIpcSubscriber<object>);
        public ICallGateSubscriber<Vector3, float, float, Vector3?> NearestPoint
            => Get("Query.Mesh.NearestPoint", pi.GetIpcSubscriber<Vector3, float, float, Vector3?>);
        public ICallGateSubscriber<Vector3, bool, float, Vector3?> PointOnFloor
            => Get("Query.Mesh.PointOnFloor", pi.GetIpcSubscriber<Vector3, bool, float, Vector3?>);

        private T Get<T>(string name, Func<string, T> subscribe)
            where T : class
        {
            lock (_gates)
            {
                if (_gates.TryGetValue(name, out var known))
                    return (T)known;
                var gate = subscribe("vnavmesh." + name);
                _gates[name] = gate;
                return gate;
            }
        }
    }

    private sealed class NavexGates(IDalamudPluginInterface pi)
    {
        public readonly ICallGateSubscriber<bool> IsReady = pi.GetIpcSubscriber<bool>("Navex.Nav.IsReady");
        public readonly ICallGateSubscriber<bool> IsGroundReady = pi.GetIpcSubscriber<bool>("Navex.Nav.IsGroundReady");
        public readonly ICallGateSubscriber<bool> IsFlightReady = pi.GetIpcSubscriber<bool>("Navex.Nav.IsFlightReady");
        public readonly ICallGateSubscriber<bool> IsBuilding = pi.GetIpcSubscriber<bool>("Navex.Nav.IsBuilding");
        public readonly ICallGateSubscriber<float> GroundProgress = pi.GetIpcSubscriber<float>("Navex.Nav.GroundProgress");
        public readonly ICallGateSubscriber<float> FlightProgress = pi.GetIpcSubscriber<float>("Navex.Nav.FlightProgress");
        public readonly ICallGateSubscriber<bool> Rebuild = pi.GetIpcSubscriber<bool>("Navex.Nav.Rebuild");
        public readonly ICallGateSubscriber<Vector3, Vector3, Vector3?> NearestGround =
            pi.GetIpcSubscriber<Vector3, Vector3, Vector3?>("Navex.Query.Ground.NearestPoint");
        public readonly ICallGateSubscriber<Vector3, bool> IsUnderwater = pi.GetIpcSubscriber<Vector3, bool>("Navex.Query.IsUnderwater");
        public readonly ICallGateSubscriber<Vector3, Vector3, int, float, ulong> CreatePlan =
            pi.GetIpcSubscriber<Vector3, Vector3, int, float, ulong>("Navex.Plan.Create");
        public readonly ICallGateSubscriber<ulong, bool> CancelPlan = pi.GetIpcSubscriber<ulong, bool>("Navex.Plan.Cancel");
        public readonly ICallGateSubscriber<ulong, (int State, int PathStatus, int CurrentStep, int TotalSteps, int CurrentAction,
            Vector3? Destination, List<Vector3> Waypoints)> PlanInfo =
            pi.GetIpcSubscriber<ulong, (int, int, int, int, int, Vector3?, List<Vector3>)>("Navex.Plan.GetInfo");
        public readonly ICallGateSubscriber<ulong, bool> ExecutePlan = pi.GetIpcSubscriber<ulong, bool>("Navex.Move.Execute");
        public readonly ICallGateSubscriber<Vector3, int, float, ulong> MoveTo = pi.GetIpcSubscriber<Vector3, int, float, ulong>("Navex.Move.To");
        public readonly ICallGateSubscriber<ulong> CurrentPlan = pi.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID");
        public readonly ICallGateSubscriber<object> Stop = pi.GetIpcSubscriber<object>("Navex.Move.Stop");
    }
}
