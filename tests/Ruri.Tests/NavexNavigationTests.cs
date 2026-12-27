using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Interfaces;
using Ruri.Gathering.Game;
using Xunit;
using PlanInfo = (int State, int PathStatus, int CurrentStep, int TotalSteps, int CurrentAction, System.Numerics.Vector3? Destination,
    System.Collections.Generic.List<System.Numerics.Vector3> Waypoints);

namespace Ruri.Tests;

/// <summary>Navex behind the vnavmesh-shaped layer; the fake follows PluginIPC.cs of Navex 1.0.4.0.</summary>
public sealed class NavexNavigationTests
{
    private const int Ground = 1, Flight = 2;
    private const int Planning = 1, Ready = 2, Moving = 3, Arrived = 5, Canceled = 6, PlanFailed = 8;
    private const int Complete = 1, Partial = 3;
    private static readonly Vector3 A = new(10, 0, 0), B = new(20, 0, 0), C = new(30, 0, 0);

    [Fact]
    public void NavexIsUsedWhenBothAreLoaded_AndVnavmeshWhenItIsAlone()
    {
        Assert.True(new NavigationIpc(new FakeNavex(vnavmesh: true).Plugin).UsesNavex);
        var alone = new NavigationIpc(new FakeNavex(navex: false, vnavmesh: true).Plugin);
        Assert.False(alone.UsesNavex);
        Assert.True(alone.IsLoaded);
        Assert.False(new NavigationIpc(new FakeNavex(navex: false).Plugin).IsLoaded);
    }

    [Fact]
    public void MoveTo_PassesModeAndTolerance_AndReportsItsStates()
    {
        var navex = new FakeNavex();
        var nav = new NavigationIpc(navex.Plugin);
        nav.SetTolerance(0.5f);
        Assert.True(nav.MoveTo(A, fly: true));
        Assert.Equal((A, Flight, 0.5f), navex.Moves.Single());
        Assert.True(nav.PathfindInProgress());
        Assert.False(nav.IsRunning());
        navex.Set(Moving);
        Assert.False(nav.PathfindInProgress());
        Assert.True(nav.IsRunning());
        navex.Finish(Arrived);
        Assert.False(nav.IsRunning());
        Assert.True(nav.MoveEnded);
    }

    [Fact]
    public void GroundMove_TurnsToFlightOnlyUnderWater()
    {
        var navex = new FakeNavex { RefuseGround = true };
        var nav = new NavigationIpc(navex.Plugin);
        Assert.False(nav.MoveTo(A, fly: false));
        Assert.Equal([Ground], navex.Moves.Select(static move => move.Mode));
        navex.Underwater = true;
        Assert.True(nav.MoveTo(A, fly: false));
        Assert.Equal(Flight, navex.Moves[^1].Mode);
    }

    [Fact]
    public void UnreachableDestination_GoesOnceToTheNearestPlace()
    {
        var navex = new FakeNavex();
        var nav = new NavigationIpc(navex.Plugin);
        Assert.True(nav.MoveTo(C, fly: false));
        navex.Finish(PlanFailed, Partial, B);
        Assert.True(nav.PathfindInProgress());
        Assert.Equal(B, navex.Moves[^1].To);
        navex.Finish(PlanFailed, Partial, A);
        Assert.False(nav.PathfindInProgress());
        Assert.False(nav.IsRunning());
        Assert.Equal(2, navex.Moves.Count);
        Assert.True(nav.MoveEnded);
    }

    [Fact]
    public async Task SearchedWay_IsExecutedAsThatPlan()
    {
        var navex = new FakeNavex { Way = [A, B, C] };
        var nav = new NavigationIpc(navex.Plugin);
        var way = await nav.Pathfind(Vector3.Zero, C, fly: false);
        Assert.Equal([A, B, C], way);
        // The first point is left out when the player stands on it.
        Assert.True(nav.Follow(way.Skip(1).ToArray(), fly: false));
        Assert.Single(navex.Executed);
        Assert.Empty(navex.Moves);
        Assert.True(nav.IsRunning());
    }

    [Fact]
    public async Task PartialSearch_ReturnsTheWay_AndFollowMovesToItsEnd()
    {
        var navex = new FakeNavex { Way = [A, B], WayFails = true };
        var nav = new NavigationIpc(navex.Plugin);
        var way = await nav.Pathfind(Vector3.Zero, C, fly: false);
        Assert.Equal([A, B], way);
        Assert.True(nav.Follow(way, fly: false));
        Assert.Empty(navex.Executed);
        Assert.Equal(B, navex.Moves.Single().To);
    }

    [Fact]
    public async Task CancelledSearch_CancelsThePlan()
    {
        var navex = new FakeNavex { SearchHangs = true };
        var nav = new NavigationIpc(navex.Plugin);
        using var cancel = new CancellationTokenSource();
        var search = nav.Pathfind(Vector3.Zero, C, fly: true, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search);
        Assert.Single(navex.Cancelled);
    }

    [Fact]
    public void UnknownWaypoints_AreLegsOneAfterTheOther_AndStopDropsTheRest()
    {
        var navex = new FakeNavex();
        var nav = new NavigationIpc(navex.Plugin);
        Assert.True(nav.Follow([A, B, C], fly: true));
        Assert.Equal([A], navex.Moves.Select(static move => move.To));
        navex.Finish(Arrived);
        // No gap between the legs: a quest trip takes that for the end of the way.
        Assert.True(nav.IsRunning());
        Assert.Equal([A, B], navex.Moves.Select(static move => move.To));
        Assert.Equal([B, C], nav.Waypoints());
        nav.Stop();
        Assert.False(nav.IsRunning());
        Assert.False(nav.PathfindInProgress());
        Assert.Equal(2, navex.Moves.Count);
    }

    [Fact]
    public void LegsStop_WhenAnotherMoveReplacesThem()
    {
        var navex = new FakeNavex();
        var nav = new NavigationIpc(navex.Plugin);
        Assert.True(nav.Follow([A, B], fly: false));
        navex.Finish(Canceled);
        Assert.False(nav.IsRunning());
        Assert.Single(navex.Moves);
    }

    [Fact]
    public void UnknownWaypoints_GoToVnavmeshWhenItIsLoadedToo()
    {
        var navex = new FakeNavex(vnavmesh: true);
        var nav = new NavigationIpc(navex.Plugin);
        Assert.True(nav.Follow([A, B], fly: false));
        Assert.Equal([A, B], navex.Straight);
        Assert.Empty(navex.Moves);
        Assert.True(nav.IsRunning());
        Assert.Equal([A, B], nav.Waypoints());
        nav.Stop();
        Assert.Null(navex.Straight);
        Assert.False(nav.IsRunning());
    }

    [Fact]
    public void GroundWithoutFlightData_IsReadyOnceNothingIsBuilt()
    {
        var navex = new FakeNavex { AllReady = false, GroundReady = true, FlightProgress = 0.5f };
        var nav = new NavigationIpc(navex.Plugin);
        Assert.False(nav.IsReady());
        Assert.Equal(0.75f, nav.BuildProgress());
        navex.FlightProgress = -1f;
        Assert.True(nav.IsReady());
        Assert.Equal(-1f, nav.BuildProgress());
    }

    [Fact]
    public void PointOnFloor_IsTheHighestFloorBelow()
    {
        var navex = new FakeNavex { Floors = [60f, 40f, 37f, -5f] };
        var nav = new NavigationIpc(navex.Plugin);
        Assert.Equal(40f, nav.PointOnFloor(new Vector3(0, 50, 0), true, 3f)!.Value.Y);
        Assert.Equal(-5f, nav.PointOnFloor(new Vector3(0, 30, 0), true, 3f)!.Value.Y);
        Assert.Null(nav.PointOnFloor(new Vector3(0, -10, 0), true, 3f));
    }

    [Fact]
    public async Task Navigator_ShowsNavex_AndArrivesOverIt()
    {
        var navex = new FakeNavex();
        var at = Vector3.Zero;
        using var navigator = new VnavmeshIpcNavigator(navex.Plugin, new FakeFramework(), new NullLogger(), () => at);
        var status = await navigator.ProbeAsync();
        Assert.True(status.IsAvailable);
        Assert.Equal("Navex", status.IntegrationName);
        // Over before the first look at it.
        navex.OnMove = to => { at = to; navex.Finish(Arrived); };
        Assert.True(await navigator.TravelTo(C).WaitAsync(TimeSpan.FromSeconds(5)));
        navex.OnMove = _ => navex.Finish(PlanFailed);
        Assert.False(await navigator.TravelTo(new Vector3(500, 0, 0)).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Navigator_NamesBothPluginsWhenNoneIsInstalled()
    {
        using var navigator = new VnavmeshIpcNavigator(new FakeNavex(navex: false).Plugin, new FakeFramework(), new NullLogger());
        var status = await navigator.ProbeAsync();
        Assert.False(status.IsAvailable);
        Assert.Equal("Navex / vnavmesh", status.IntegrationName);
        Assert.False(await navigator.TravelTo(A));
    }

    private sealed class FakeNavex
    {
        private readonly Dictionary<ulong, PlanInfo> _plans = [];
        private ulong _next;
        private ulong _current;

        public FakeNavex(bool navex = true, bool vnavmesh = false)
        {
            if (navex)
                Plugin.Plugins.Add(new InstalledPluginState { InternalName = "Navex", Version = new Version(1, 0, 4, 0), IsLoaded = true });
            if (vnavmesh)
                Plugin.Plugins.Add(new InstalledPluginState { InternalName = "vnavmesh", Version = new Version(0, 7, 7, 0), IsLoaded = true });
            Plugin.Register("Navex.Nav.IsReady", new FuncCallGate<bool>(() => AllReady));
            Plugin.Register("Navex.Nav.IsGroundReady", new FuncCallGate<bool>(() => GroundReady));
            Plugin.Register("Navex.Nav.IsFlightReady", new FuncCallGate<bool>(() => AllReady));
            Plugin.Register("Navex.Nav.IsBuilding", new FuncCallGate<bool>(() => FlightProgress >= 0));
            Plugin.Register("Navex.Nav.GroundProgress", new FuncCallGate<float>(() => -1f));
            Plugin.Register("Navex.Nav.FlightProgress", new FuncCallGate<float>(() => FlightProgress));
            Plugin.Register("Navex.Nav.Rebuild", new FuncCallGate<bool>(() => true));
            Plugin.Register("Navex.Query.Ground.NearestPoint", new BinaryCallGate<Vector3, Vector3, Vector3?>((p, half) =>
                Floors.Where(y => MathF.Abs(y - p.Y) <= half.Y).OrderBy(y => MathF.Abs(y - p.Y)).Select(y => (Vector3?)(p with { Y = y })).FirstOrDefault()));
            Plugin.Register("Navex.Query.IsUnderwater", new UnaryCallGate<Vector3, bool>(_ => Underwater));
            Plugin.Register("Navex.Plan.Create", new QuaternaryCallGate<Vector3, Vector3, int, float, ulong>((_, to, _, _) =>
            {
                var state = SearchHangs ? Planning : WayFails ? PlanFailed : Ready;
                _plans[++_next] = (state, WayFails ? Partial : Complete, 0, Way.Count, -1, to, [.. Way]);
                return _next;
            }));
            Plugin.Register("Navex.Plan.Cancel", new UnaryCallGate<ulong, bool>(plan =>
            {
                Cancelled.Add(plan);
                return true;
            }));
            Plugin.Register("Navex.Plan.GetInfo", new UnaryCallGate<ulong, PlanInfo>(
                plan => _plans.TryGetValue(plan, out var info) ? info : (0, -1, 0, 0, -1, null, [])));
            Plugin.Register("Navex.Move.Execute", new UnaryCallGate<ulong, bool>(plan =>
            {
                if (!_plans.TryGetValue(plan, out var info) || info.State != Ready)
                    return false;
                Executed.Add(plan);
                _plans[plan] = info with { State = Moving };
                _current = plan;
                return true;
            }));
            Plugin.Register("Navex.Move.To", new TernaryCallGate<Vector3, int, float, ulong>((to, mode, tolerance) =>
            {
                Moves.Add((to, mode, tolerance));
                if (mode == Ground && RefuseGround)
                    return 0;
                _plans[++_next] = (Planning, -1, 0, 1, -1, to, [to]);
                var plan = _current = _next;
                OnMove?.Invoke(to);
                return plan;
            }));
            Plugin.Register("Navex.Move.CurrentPlanID", new FuncCallGate<ulong>(() => _current));
            Plugin.Register("Navex.Move.Stop", new FuncCallGate<object>(action: () =>
            {
                if (_current != 0)
                    Finish(Canceled);
            }));
            Plugin.Register("vnavmesh.Path.MoveTo", new BinaryCallGate<List<Vector3>, bool, object>(action: (way, _) => Straight = way));
            Plugin.Register("vnavmesh.Path.IsRunning", new FuncCallGate<bool>(() => Straight is not null));
            Plugin.Register("vnavmesh.Path.ListWaypoints", new FuncCallGate<List<Vector3>>(() => Straight ?? []));
            Plugin.Register("vnavmesh.Path.Stop", new FuncCallGate<object>(action: () => Straight = null));
        }

        public FakePluginInterface Plugin { get; } = new();
        public List<(Vector3 To, int Mode, float Tolerance)> Moves { get; } = [];
        public List<ulong> Executed { get; } = [];
        public List<ulong> Cancelled { get; } = [];
        public List<Vector3>? Straight { get; private set; }
        public List<Vector3> Way { get; init; } = [];
        public float[] Floors { get; init; } = [];
        public bool WayFails { get; init; }
        public bool SearchHangs { get; init; }
        public bool RefuseGround { get; init; }
        public bool Underwater { get; set; }
        public bool AllReady { get; init; } = true;
        public bool GroundReady { get; init; } = true;
        public float FlightProgress { get; set; } = -1f;
        public Action<Vector3>? OnMove { get; set; }

        public void Set(int state) => _plans[_current] = _plans[_current] with { State = state };

        public void Finish(int state, int pathStatus = 0, Vector3? end = null)
        {
            _plans[_current] = (state, pathStatus, 0, 0, -1, end ?? _plans[_current].Destination, []);
            _current = 0;
        }
    }

    private sealed class QuaternaryCallGate<T1, T2, T3, T4, TResult>(Func<T1, T2, T3, T4, TResult> function)
        : Dalamud.Plugin.Ipc.ICallGateSubscriber<T1, T2, T3, T4, TResult>
    {
        public bool HasFunction => true;

        public TResult InvokeFunc(T1 argument1, T2 argument2, T3 argument3, T4 argument4) => function(argument1, argument2, argument3, argument4);

        public void InvokeAction(T1 argument1, T2 argument2, T3 argument3, T4 argument4) => throw new InvalidOperationException();
    }

    private sealed class NullLogger : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception ex, string message) { }
    }
}
