using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Travel;

namespace Ruri.Quests.Movement;

/// <summary>One run of <see cref="QuestMover"/>: search, follow, watch, until a result.</summary>
internal sealed class MoveTrip
{
    private const int MaxLegs = 40;
    private const int MaxCalculations = 10;
    private const int MaxShortEnds = 3;
    private const int MaxShortFlights = 2;
    private const int MaxSides = 3;

    /// <summary>Path searches for one way around a place where a flight hangs.</summary>
    private const int SideDirections = 8;
    private const int MaxLandRetries = 2;

    /// <summary>Places flown to for a landing after it was refused.</summary>
    private const int MaxLandingPlaces = 6;
    private const float LandingRise = 4f;
    private const int MaxTakeoffSamples = 16;
    private const float DirectRange = 10f;
    private const float SeenDirectRange = 40f;
    private const float FlightReach = 1f;
    private const float RestartSlack = 5f;

    /// <summary>A path that ends further than this from the goal does not lead there (the search gave up on the way).</summary>
    private const float PartialGap = 6f;

    /// <summary>A path that does not get the player this much nearer is not worth following again.</summary>
    private const float WorthwhileGain = 2f;
    private const float WorthwhileFlightGain = 20f;

    /// <summary>Closer than this to the goal a flight that ends short is replaced by another way in.</summary>
    private const float NearGoal = 100f;

    /// <summary>Places beside the goal to land at, over the whole trip.</summary>
    private const int MaxLandings = 3;

    /// <summary>The longest walk from such a place.</summary>
    private const float MaxLandingWalk = 80f;

    /// <summary>The sky above such a place is free up to here.</summary>
    private const float OpenSky = 20f;

    /// <summary>Ledges stepped off in one trip.</summary>
    private const int MaxStepOffs = 3;
    private const float MaxDrop = 25f;
    private const int MaxStepOffSearches = 16;

    private static readonly TimeSpan StuckGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StuckWindow = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan StartGrace = TimeSpan.FromSeconds(2);

    /// <summary>All searches for a way around together.</summary>
    private static readonly TimeSpan SideSearchLimit = TimeSpan.FromSeconds(45);

    /// <summary>A flight around that stays in one place for this long has ended.</summary>
    private static readonly TimeSpan SideStandstill = TimeSpan.FromSeconds(6);

    private static readonly TimeSpan LandingFlightLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LandingStandstill = TimeSpan.FromSeconds(4);

    /// <summary>Close to the ground a landing that does not happen by now is refused.</summary>
    private static readonly TimeSpan LowLandTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StepOffLimit = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan StepOffStandstill = TimeSpan.FromSeconds(1);

    private static readonly float[] LandingRings = [3f, 7f, 12f, 18f, 26f];

    /// <summary>Degrees from the way to the goal.</summary>
    private static readonly float[] StepOffAngles = [0, 30, -30, 60, -60, 90, -90, 135, -135, 180];
    private static readonly float[] StepOffDistances = [2f, 4f, 6f, 9f, 12f];

    private readonly QuestMover _mover;
    private readonly IQuestMoveGame _game;
    private readonly QuestMoverOptions _options;
    private readonly CancellationToken _ct;
    private readonly DateTime _startedAt;

    private MoveRequest _request = null!;
    private MoveState _state = new();
    private Vector3 _goal;
    private Vector3 _destination;
    private IReadOnlyList<Vector3>? _direct;
    private bool _wantFly;
    private Vector3 _stuckAt = new(float.MaxValue);
    private int _stuckHere;
    private static readonly TimeSpan NudgeTime = TimeSpan.FromSeconds(2.5);
    private bool _cruising;
    private Vector3 _cruiseFrom;
    private int _cruises;
    private const int MaxCruises = 4;
    private const float OptionalFlightReach = 250f;
    private Vector3 _groundedAt;
    private DateTime _groundedSince;
    private Vector3 _flightFrom;
    private int _remounts;

    /// <summary>With this much left on foot, the player rides (and flies) after all.</summary>
    private const float RemountDistance = 60f;
    private const int MaxRemounts = 3;
    private static readonly TimeSpan RemountAfter = TimeSpan.FromSeconds(4);
    private const float TakeOffElsewhere = 30f;
    private bool _fly;
    private bool _land;
    private bool _snapTried;
    private bool _directTried;
    private bool _approxRetried;
    private bool _searchTimedOut;
    private bool _followRefused;
    private bool _partialFollowed;
    private bool _approachesUsed;
    private int _calculations;
    private int _shortEnds;
    private float _shortDistance = float.MaxValue;
    private int _landRetries;
    private int _stepOffs;

    private TimeSpan _budget;
    private DateTime _budgetStart;
    private DateTime _progressAt;
    private float _bestRemaining = float.MaxValue;
    private int _watchdogLevel;
    private Vector3 _watchdogPosition;

    public MoveTrip(QuestMover mover, CancellationToken cancellationToken)
    {
        _mover = mover;
        _game = mover.Game;
        _options = mover.Options;
        _ct = cancellationToken;
        _startedAt = mover.Now();
    }

    private enum Leg
    {
        Arrived,

        /// <summary>The path ended by itself.</summary>
        Ended,
        Replan,
    }

    /// <summary>A path was given to vnavmesh (or an old one was replaced) and has to be stopped.</summary>
    public bool PathStarted { get; private set; }

    public async Task<MoveResult> LandHereAsync()
    {
        _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
        return !_state.InFlight || await LandSomewhereAsync().ConfigureAwait(false)
            ? new MoveResult(MoveOutcome.Arrived)
            : new MoveResult(MoveOutcome.Stuck, "这里降落不下来");
    }

    public async Task<MoveResult> RunAsync(MoveRequest request)
    {
        _request = request;
        if (request.DisableNavmesh || request.Waypoints is { Count: > 0 })
            _direct = request.Waypoints is { Count: > 0 } points ? points : [request.Position];
        _goal = _direct is { Count: > 0 } ? _direct[^1] : request.Position;
        if (!MoveRules.IsFinite(_goal))
            return new MoveResult(MoveOutcome.NotOnMesh, "目标坐标无效");

        if (await WaitReadyAsync(needMesh: _direct is null).ConfigureAwait(false) is { } notReady)
            return notReady;
        if (_state.PathRunning)
            await _mover.StopPathAsync().ConfigureAwait(false);
        if (_state.AutoRunning)
            await _game.StopAutoRunAsync(_ct).ConfigureAwait(false);

        _wantFly = request.Fly && _state.CanFly;
        _land = request.Land && _wantFly;
        _fly = _wantFly || _state.Diving;
        var needed = !await IsAtAsync(_state, _goal, request.NeedDistance).ConfigureAwait(false);
        if (needed && !_fly && Vector3.Distance(_state.Position, _goal) >= RemountDistance)
            _mover.Log($"Going {Vector3.Distance(_state.Position, _goal):0} y on the ground: flight wanted {request.Fly}, possible here {_state.CanFly}, straight {_direct is not null}, mount {request.Mount?.ToString() ?? "any"}, territory {_state.Territory}.");
        if (await PrepareMountAsync(needed).ConfigureAwait(false) is { } noMount)
            return noMount;
        if (!needed)
            return await FinishAsync("").ConfigureAwait(false);

        _flightFrom = _groundedAt = _state.Position;
        _groundedSince = _mover.Now();
        _budgetStart = _progressAt = _mover.Now();
        _budget = MoveRules.TripBudget(Vector3.Distance(_state.Position, _goal));
        _watchdogPosition = _state.Position;
        for (var leg = 0; leg < MaxLegs; leg++)
        {
            var (plan, result) = await PlanAsync().ConfigureAwait(false);
            if (result is { } done)
                return done;
            if (plan is null)
                continue;

            await TakeOffAsync(plan).ConfigureAwait(false);
            PathStarted = true;
            if (!await _game.FollowAsync(plan, _fly, _ct).ConfigureAwait(false))
            {
                if (_followRefused)
                    return new MoveResult(MoveOutcome.Unavailable, "寻路插件现在不能移动角色");
                _followRefused = true;
                await DelayAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                continue;
            }

            OperationProgress.Report(_fly ? "任务移动：飞行前往目标" : "任务移动：前往目标");
            var budget = MoveRules.TripBudget(MoveRules.PathLength(_state.Position, plan));
            _budget = budget > _budget ? budget : _budget;
            var (end, failure) = await WatchAsync().ConfigureAwait(false);
            if (failure is { } failed)
                return failed;
            if (_cruising && end is not Leg.Arrived)
            {
                // The rest is searched from up here; a cruise that did not get anywhere is not flown again.
                _cruising = false;
                await _mover.StopPathAsync().ConfigureAwait(false);
                if (Vector3.Distance(_cruiseFrom, _state.Position) < FlightCruise.MinDistance / 2)
                {
                    _cruises = MaxCruises;
                    // Up against a ceiling or a wall: away from it before the search, which is stuck there as well.
                    await NudgeAsync(_cruiseFrom + new Vector3(0, 8f, 0)).ConfigureAwait(false);
                }

                if (await InterruptAsync().ConfigureAwait(false) is { } cut)
                    return cut;
                continue;
            }

            switch (end)
            {
                case Leg.Arrived:
                    return await FinishAsync("").ConfigureAwait(false);
                case Leg.Ended when await AfterEndAsync().ConfigureAwait(false) is { } over:
                    return over;
                case Leg.Replan:
                    await _mover.StopPathAsync().ConfigureAwait(false);
                    break;
            }
        }

        return new MoveResult(MoveOutcome.Stuck, $"反复寻路也到不了目标（还差 {DistanceText()}）");
    }

    // --- Before setting off -------------------------------------------------------------------

    /// <summary>Waits for the player, the territory and (if needed) the mesh. Null when ready; the state is read.</summary>
    private async Task<MoveResult?> WaitReadyAsync(bool needMesh)
    {
        var started = _mover.Now();
        var stall = started;
        var bestProgress = float.MinValue;
        var rebuilt = false;
        while (true)
        {
            _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
            var now = _mover.Now();
            if (_state.Available && !_state.Loading)
            {
                if (_state.Territory != _request.Territory)
                    return new MoveResult(MoveOutcome.TerritoryChanged, "现在不在目标地图");
                if (_state.NavAvailable && (!needMesh || _state.MeshReady))
                    return null;
                if (!_state.NavAvailable)
                {
                    if (now - started >= TimeSpan.FromSeconds(5))
                        return new MoveResult(MoveOutcome.Unavailable, "寻路插件没装好或没启用（Navex 或 vnavmesh）");
                }
                else
                {
                    if (_state.MeshProgress > bestProgress)
                    {
                        bestProgress = _state.MeshProgress;
                        stall = now;
                        OperationProgress.Report(bestProgress >= 0
                            ? $"任务移动：等待导航网格（{bestProgress * 100:0}%）"
                            : "任务移动：等待导航网格加载");
                    }

                    if (now - started >= _options.MeshBuildTimeout)
                        return new MoveResult(MoveOutcome.NotOnMesh, "导航网格一直没准备好");
                    if (now - stall >= _options.MeshStallTimeout)
                    {
                        if (rebuilt || !_options.RebuildMesh || !_mover.RebuiltTerritories.Add(_state.Territory))
                            return new MoveResult(MoveOutcome.NotOnMesh, "这张地图的导航网格加载不出来");
                        rebuilt = true;
                        stall = now;
                        bestProgress = float.MinValue;
                        _mover.Log($"The mesh of territory {_state.Territory} does not load; rebuilding.");
                        await _game.RebuildMeshAsync(_ct).ConfigureAwait(false);
                    }
                }
            }
            else if (now - started >= _options.LoadTimeout)
            {
                return new MoveResult(MoveOutcome.Unavailable, "角色一直没有加载完");
            }

            await DelayAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
        }
    }

    private async Task<MoveResult?> PrepareMountAsync(bool needed)
    {
        if (_request.Mount == false)
        {
            if (_state.Mounted && !await DismountAsync().ConfigureAwait(false))
                _mover.Log("Still mounted; going on anyway.");
            if (_fly && !_state.Mounted && !_state.Diving)
                Ground("the step wants no mount");
            return null;
        }

        var wanted = _request.Mount == true
            || (_direct is null && needed && (_wantFly
                || Vector3.Distance(_state.Position, _goal) >= _options.MountDistance));
        if (_state.Diving || !wanted)
        {
            // A direct flight without a mount preference still needs the mount it was recorded with.
            if (_fly && !_state.Mounted && !_state.Diving)
                wanted = needed;
            else
                return null;
        }

        if (wanted && !_state.Mounted && !await MountAsync().ConfigureAwait(false) && _fly && !_state.Diving)
            Ground("no mount");
        return await InterruptAsync().ConfigureAwait(false);
    }

    private async Task<bool> MountAsync()
    {
        // Indoors a mount only gets in the way (2026-11-24, 小麦酒港).
        if (!_state.Mounted && await _game.IsIndoorsAsync(_state.Position, _ct).ConfigureAwait(false))
        {
            _mover.Log("No mount indoors; going on foot.");
            return false;
        }

        var started = _mover.Now();
        var nextTry = DateTime.MinValue;
        var accepted = false;
        while (true)
        {
            _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
            if (_state.Mounted && !_state.Mounting)
                return true;
            var now = _mover.Now();
            if (_state.InCombat || _state.Loading || !_state.Available || now - started >= _options.MountTimeout
                || (!accepted && !_state.Mounting && now - started >= _options.MountRefusedTimeout))
            {
                _mover.Log($"No mount (accepted={accepted}, combat={_state.InCombat}); going on foot.");
                return false;
            }

            if (now >= nextTry && _state.CanMount && !_state.Mounting && !_state.Casting
                && await _game.MountAsync(_ct).ConfigureAwait(false))
            {
                accepted = true;
                nextTry = now + _options.MountRetry;
            }

            await PollAsync().ConfigureAwait(false);
        }
    }

    private async Task<bool> DismountAsync()
    {
        var started = _mover.Now();
        var nextTry = DateTime.MinValue;
        while (_state.Mounted || _state.InFlight)
        {
            var now = _mover.Now();
            if (now - started >= _options.LandTimeout)
                return false;
            if (now >= nextTry && await _game.DismountAsync(_ct).ConfigureAwait(false))
                nextTry = now + TimeSpan.FromSeconds(1);
            await PollAsync().ConfigureAwait(false);
            _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>Presses land until the player is down; one press is often refused.</summary>
    private async Task<bool> LandAsync(TimeSpan timeout)
    {
        var started = _mover.Now();
        var nextTry = DateTime.MinValue;
        var pausedFrom = started;
        while (true)
        {
            _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
            if (!_state.InFlight)
            {
                // The touch-down counts as a jump for a moment, and the game refuses everything meanwhile.
                for (var i = 0; _state.Jumping && i < 20; i++)
                {
                    await PollAsync().ConfigureAwait(false);
                    _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
                }

                Pause(pausedFrom);
                return true;
            }

            var now = _mover.Now();
            if (now - started >= timeout || _state.Loading || !_state.Available)
            {
                Pause(pausedFrom);
                return false;
            }

            if (now >= nextTry)
            {
                await _game.DismountAsync(_ct).ConfigureAwait(false);
                nextTry = now + _options.LandRetry;
            }

            await PollAsync().ConfigureAwait(false);
        }
    }

    private readonly List<Vector3> _hungAt = [];
    private readonly List<Vector3> _landingsTried = [];
    private readonly List<Vector3> _steppedTo = [];
    private int _sidesTried;
    private bool _startSnapTried;

    /// <summary>Another way to a goal that no flight gets to; false when there is none or enough were tried.</summary>
    private async Task<bool> ApproachAsync()
    {
        _hungAt.Add(_state.Position);
        await _mover.StopPathAsync().ConfigureAwait(false);
        return await LandBesideAsync().ConfigureAwait(false) || await ApproachFromElsewhereAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// A goal under a roof is reached on foot: lands where the sky is free and a ground path leads to the goal (the
    /// npc of quest 1487 under eaves, 2026-11-24).
    /// </summary>
    private async Task<bool> LandBesideAsync()
    {
        if (_landingsTried.Count >= MaxLandings
            || await _game.NearestPointAsync(_goal, 3f, 3f, _ct).ConfigureAwait(false) is null)
            return false;
        var started = _mover.Now();
        foreach (var place in await PlacesAroundAsync().ConfigureAwait(false))
        {
            if (_landingsTried.Count >= MaxLandings || _mover.Now() - started >= SideSearchLimit)
                return false;
            if (_landingsTried.Any(tried => Vector3.Distance(tried, place) < 4f))
                continue;
            var sky = place with { Y = place.Y + OpenSky };
            if (await _game.PointOnFloorAsync(sky, _ct).ConfigureAwait(false) is not { } floor || MathF.Abs(floor.Y - place.Y) > 1.5f)
                continue;
            var (walk, failure) = await SearchAsync(place, _goal, false).ConfigureAwait(false);
            if (failure is not null)
                return false;
            if (walk.Count == 0 || !LeadsTo(walk, _goal) || MoveRules.PathLength(place, walk) > MaxLandingWalk)
                continue;
            var above = place with { Y = place.Y + 1.5f };
            var (down, noDown) = await SearchAsync(sky, above, true).ConfigureAwait(false);
            if (noDown is not null)
                return false;
            // Steep roofs are not part of the mesh, but the flight path has to go around them.
            if (down.Count == 0 || !LeadsTo(down, above) || MoveRules.PathLength(sky, down) > OpenSky * 1.5f)
                continue;
            var (there, noWay) = await SearchAsync(_state.Position, sky, true).ConfigureAwait(false);
            if (noWay is not null)
                return false;
            if (there.Count == 0 || !LeadsTo(there, sky))
                continue;

            _landingsTried.Add(place);
            _mover.Log($"No flight gets to {_goal:0.0}; landing beside it at {place:0.0}.");
            if (!await FollowDetourAsync([.. there, .. down], above, 3f).ConfigureAwait(false))
                return false;
            if (Vector3.Distance(_state.Position, above) < 8f && _state is { Loading: false, Available: true, Mounted: true }
                && await LandAsync(LowLandTimeout).ConfigureAwait(false))
            {
                Ground("landed beside the goal");
                return true;
            }
        }

        return false;
    }

    /// <summary>Places on the mesh around the goal, nearest first.</summary>
    private async Task<IReadOnlyList<Vector3>> PlacesAroundAsync()
    {
        var places = new List<Vector3>();
        foreach (var ring in LandingRings)
        {
            for (var i = 0; i < SideDirections; i++)
            {
                var angle = MathF.Tau * i / SideDirections;
                var probe = _goal + new Vector3(MathF.Cos(angle) * ring, 0, MathF.Sin(angle) * ring);
                if (await _game.NearestPointAsync(probe, 2.5f, 4f, _ct).ConfigureAwait(false) is { } place
                    && places.All(known => Vector3.Distance(known, place) > 2f))
                    places.Add(place);
            }
        }

        return places.OrderBy(place => Vector3.Distance(place, _goal)).ToArray();
    }

    /// <summary>The path gets to the point, not only towards it.</summary>
    private static bool LeadsTo(IReadOnlyList<Vector3> path, Vector3 point) => Vector3.Distance(path[^1], point) <= 3f;

    /// <summary>
    /// A flight that hangs on a roof or railing next to the goal often gets in from another side. Flies to a
    /// point beside the goal from where a path leads in without touching the places it hung at; false when
    /// there is none or enough were tried.
    /// </summary>
    private async Task<bool> ApproachFromElsewhereAsync()
    {
        const float Touch = 6f;
        if (++_sidesTried > MaxSides)
            return false;
        var (from, wayIn) = await FindSideAsync(Touch).ConfigureAwait(false);
        if (wayIn.Count == 0)
            return false;
        var (toSide, failure) = await SearchAsync(_state.Position, from, true).ConfigureAwait(false);
        // A way that does not get to the side would go on through walls.
        if (failure is not null || toSide.Count == 0 || Vector3.Distance(toSide[^1], from) > PartialGap)
            return false;
        _mover.Log($"Stuck near the goal; going in by {from:0.0}.");
        return await FollowDetourAsync([.. toSide, .. wayIn], _destination, FlightReach).ConfigureAwait(false);
    }

    /// <summary>Flies a way until its end, a standstill or its time limit; false when it could not be started.</summary>
    private async Task<bool> FollowDetourAsync(IReadOnlyList<Vector3> way, Vector3 end, float reach)
    {
        await TakeOffAsync(way).ConfigureAwait(false);
        PathStarted = true;
        if (!await _game.FollowAsync(way, true, _ct).ConfigureAwait(false))
            return false;
        var started = _mover.Now();
        // The detour has its own budget: without one, flying to and fro would never end.
        var limit = MoveRules.TripBudget(MoveRules.PathLength(_state.Position, way));
        var moved = started;
        var last = _state.Position;
        while (Vector3.Distance(_state.Position, end) > reach)
        {
            await PollAsync().ConfigureAwait(false);
            _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
            var now = _mover.Now();
            if (_state.Loading || !_state.Available || _state.Territory != _request.Territory || !_state.Mounted
                || _state.InEvent || _state.InCutscene
                || now - moved >= SideStandstill || now - started >= limit || now - _startedAt >= _options.HardLimit)
                break;
            if (Vector3.Distance(last, _state.Position) > 2f)
            {
                last = _state.Position;
                moved = now;
            }
        }

        await _mover.StopPathAsync().ConfigureAwait(false);
        Pause(started);
        return true;
    }

    /// <summary>The point beside the goal with the shortest way in; an empty way when there is none in time.</summary>
    private async Task<(Vector3 From, IReadOnlyList<Vector3> WayIn)> FindSideAsync(float touch)
    {
        var started = _mover.Now();
        foreach (var (aside, up) in new[] { (30f, 5f), (30f, 15f), (60f, 10f) })
        {
            (Vector3 From, IReadOnlyList<Vector3> WayIn) best = (default, []);
            var bestLength = float.MaxValue;
            for (var i = 0; i < SideDirections; i++)
            {
                if (_mover.Now() - started >= SideSearchLimit)
                    break;
                var angle = MathF.Tau * i / SideDirections;
                var side = _goal + new Vector3(MathF.Cos(angle) * aside, up, MathF.Sin(angle) * aside);
                // Limits the search and takes its time out of the budget; after a failure the next plan reads the state.
                var (wayIn, failure) = await SearchAsync(side, _destination, true).ConfigureAwait(false);
                if (failure is not null)
                    return (default, []);
                if (wayIn.Count == 0 || Vector3.Distance(wayIn[^1], _destination) > 3f
                    || _hungAt.Any(hung => PassesWithin([side, .. wayIn], hung, touch)))
                    continue;
                var length = MoveRules.PathLength(side, wayIn);
                if (length < bestLength)
                    (best, bestLength) = ((side, wayIn), length);
            }

            if (best.WayIn.Count > 0 || _mover.Now() - started >= SideSearchLimit)
                return best;
        }

        return (default, []);
    }

    private static bool PassesWithin(IReadOnlyList<Vector3> path, Vector3 point, float distance)
    {
        for (var i = 1; i < path.Count; i++)
        {
            var along = path[i] - path[i - 1];
            var length = along.LengthSquared();
            var t = length <= 0.001f ? 0f : Math.Clamp(Vector3.Dot(point - path[i - 1], along) / length, 0f, 1f);
            if (Vector3.Distance(point, path[i - 1] + along * t) < distance)
                return true;
        }

        return false;
    }

    /// <summary>Lands here, or where the mesh is near: a failed flight may hang over ground that cannot be landed on.</summary>
    private async Task<bool> LandSomewhereAsync()
    {
        if (await LandAsync(_options.LandTimeout).ConfigureAwait(false))
            return true;
        var origin = _state.Position;
        var tried = new List<Vector3> { origin };
        // Half in the slope the landing is refused; from a little above it is not (莫古雷欧, 2026-11-24).
        var low = await _game.NearestPointAsync(origin, 3f, 6f, _ct).ConfigureAwait(false) is { } floor
            && MoveRules.FlatDistance(floor, origin) < 3f && MathF.Abs(floor.Y - origin.Y) < 6f;
        if (low && await FlyToLandAsync(origin + new Vector3(0, LandingRise, 0)).ConfigureAwait(false)
            && await LandAsync(LowLandTimeout).ConfigureAwait(false))
            return true;
        foreach (var (aside, reach) in new[] { (0f, 15f), (low ? 7f : 20f, low ? 4f : 12f), (20f, 12f), (40f, 20f), (0f, 60f) })
        {
            for (var i = 0; i < (aside == 0 ? 1 : 4); i++)
            {
                if (_state.Loading || !_state.Available)
                    return false;
                var angle = MathF.Tau * i / 4;
                var probe = origin + new Vector3(MathF.Cos(angle) * aside, 0, MathF.Sin(angle) * aside);
                // Straight below or above a place that was tried the landing is refused as well.
                if (await _game.NearestPointAsync(probe, reach, aside == 0 ? reach : 40f, _ct).ConfigureAwait(false) is not { } ground
                    || tried.Any(known => MoveRules.FlatDistance(known, ground) < 3f))
                    continue;
                if (tried.Count > MaxLandingPlaces)
                    return false;
                tried.Add(ground);
                var before = _state.Position;
                if (!await FlyToLandAsync(ground).ConfigureAwait(false))
                    continue;
                if (await LandAsync(LowLandTimeout).ConfigureAwait(false))
                    return true;
                // Inside the terrain nothing moves the player any more; only a teleport helps.
                if (Vector3.Distance(before, _state.Position) < 1f)
                    return false;
            }
        }

        return false;
    }

    /// <summary>Flies over a place to land at; false when the path was not taken.</summary>
    private async Task<bool> FlyToLandAsync(Vector3 ground)
    {
        PathStarted = true;
        if (!await _game.FollowAsync([ground + new Vector3(0, 1.5f, 0)], true, _ct).ConfigureAwait(false))
            return false;
        _mover.Log($"Cannot land at {_state.Position:0.0}; flying to {ground:0.0} for it.");
        var pausedFrom = _mover.Now();
        var moved = pausedFrom;
        var last = _state.Position;
        while (_mover.Now() - pausedFrom < LandingFlightLimit && _mover.Now() - moved < LandingStandstill
               && Vector3.Distance(_state.Position, ground) > 3f && _state is { InFlight: true, Loading: false, Available: true })
        {
            await PollAsync().ConfigureAwait(false);
            _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
            if (Vector3.Distance(last, _state.Position) > 1f)
            {
                last = _state.Position;
                moved = _mover.Now();
            }
        }

        await _mover.StopPathAsync().ConfigureAwait(false);
        Pause(pausedFrom);
        return true;
    }

    // --- Planning ----------------------------------------------------------------------------

    /// <summary>A path to follow, a result, or neither (plan again).</summary>
    private async Task<(IReadOnlyList<Vector3>? Path, MoveResult? Result)> PlanAsync()
    {
        if (await InterruptAsync().ConfigureAwait(false) is { } interrupted)
            return (null, interrupted);
        if (OverBudget() is { } late)
            return (null, late);

        if (_state.Diving)
            _fly = true;
        else if (_fly && (_state.Swimming || !_state.Mounted))
            Ground("not on a mount");
        if (!_fly && _state.InFlight && (_wantFly || _request.FlightOptional) && !await LandSomewhereAsync().ConfigureAwait(false))
        {
            // A loading screen is waited out by the next plan.
            return _state.Loading || !_state.Available
                ? (null, null)
                : (null, new MoveResult(MoveOutcome.Stuck, "想改走地面，但这里降落不下来"));
        }

        if (_direct is not null)
        {
            _destination = Lifted(_goal);
            if (_calculations == 0)
                return (_land ? [.. _direct.Take(_direct.Count - 1), _destination] : _direct, null);
            // Set off again without walking back to the first waypoints.
            return ([.. RemainingDirect(), _destination], null);
        }

        if (_calculations == 0)
            _calculations = 1;
        if (!_fly && !_snapTried)
            await SnapGoalAsync().ConfigureAwait(false);
        _destination = Lifted(_goal);
        if (await IsAtAsync(_state, _destination, _request.EffectiveStopDistance).ConfigureAwait(false))
            return (null, await FinishAsync("").ConfigureAwait(false));

        _cruising = false;
        if (_fly && !_state.Diving && _cruises < MaxCruises
            && await _game.CruiseAsync(_state.Position, _destination, _ct).ConfigureAwait(false) is { Count: > 0 } cruise)
        {
            _cruises++;
            _cruising = true;
            _cruiseFrom = _state.Position;
            _mover.Log($"Cruising at {cruise[^1].Y:0} y to {cruise[^1]:0.0} ({Vector3.Distance(_state.Position, _destination):0} y to go).");
            return (cruise, null);
        }

        var from = _state.Position;
        if (_fly)
            from.Y += MoveRules.FlightStartLift(await IsNearDragonheadAsync().ConfigureAwait(false));
        if (_wallAhead && !_fly && _direct is null && !_state.InFlight)
        {
            _wallAhead = false;
            if (_openings < MaxOpenings && await ThroughOpeningAsync().ConfigureAwait(false) is { } round)
                return (round, null);
        }

        var (path, failure) = await SearchWithCorrectionsAsync(from).ConfigureAwait(false);
        if (failure is { } failed)
            return (null, failed);
        if (path.Count == 0)
            return await NoPathAsync().ConfigureAwait(false);
        // Indoors the mesh may go through walls (金库灵柩亭, 2026-11-24): the rays know better.
        if (!_fly && _direct is null && _openings < MaxOpenings && !_state.InFlight && !_state.Diving
            && Vector3.Distance(_state.Position, _goal) > OpeningRange
            && await _game.IsIndoorsAsync(_state.Position, _ct).ConfigureAwait(false)
            && !await _game.IsFreeWayAsync([_state.Position, .. path], FreeWay, _ct).ConfigureAwait(false)
            && await ThroughOpeningAsync().ConfigureAwait(false) is { } opening)
            return (opening, null);
        return Vector3.Distance(path[^1], _destination) > Math.Max(PartialGap, _request.EffectiveStopDistance + 1f)
            ? await PartialPathAsync(path).ConfigureAwait(false)
            : (path, null);
    }

    /// <summary>
    /// The search found no way to the goal and gives one to somewhere near it. Following such paths again and again
    /// does not get any nearer (and flies into walls), so it is done only while it helps.
    /// </summary>
    private async Task<(IReadOnlyList<Vector3>? Path, MoveResult? Result)> PartialPathAsync(IReadOnlyList<Vector3> path)
    {
        var position = _state.Position;
        var distance = Vector3.Distance(position, _destination);
        var gap = Vector3.Distance(path[^1], _destination);
        _mover.Log($"The path ends {gap:0.0} y before the goal ({distance:0.0} y away, fly={_fly}).");
        if (_state.Diving)
            return (path, null);
        if (!_fly)
        {
            return distance - gap >= WorthwhileGain || distance <= _request.EffectiveStopDistance + RestartSlack
                ? (path, null)
                : await DeadEndAsync(distance).ConfigureAwait(false);
        }

        if (gap >= NearGoal && distance - gap >= WorthwhileFlightGain && !(_request.FlightOptional && distance < OptionalFlightReach))
            return (path, null);
        // Inside something (2026-11-24, 雪棱拜坛: a quarter of an hour over 140 y): the walk is known to work.
        if (_request.FlightOptional)
        {
            Ground("the flight does not get there and is not asked for");
            return (null, null);
        }

        if (!_approachesUsed)
        {
            if (await ApproachAsync().ConfigureAwait(false))
                return (null, null);
            _approachesUsed = true;
            // Searched from another place, or cut off by a loading screen.
            if (_state.Loading || !_state.Available || Vector3.Distance(position, _state.Position) > 3f)
                return (null, null);
        }

        // Nothing better: as near as it gets, the rest is on foot.
        if (distance - gap >= WorthwhileFlightGain && !_partialFollowed)
        {
            _partialFollowed = true;
            return (path, null);
        }

        Ground("no flight gets there");
        return (null, null);
    }

    /// <summary>Over ground that is not on the mesh (the deck of 金库灵柩亭): near, or seen to be free.</summary>
    private async Task<bool> MayGoStraightAsync(float distance)
        => MathF.Abs(_state.Position.Y - _destination.Y) < 3f
            && (distance < DirectRange
                || (distance < SeenDirectRange && await _game.IsWalkableLineAsync(_state.Position, _destination, _ct).ConfigureAwait(false)));

    /// <summary>On foot it goes no further towards the goal.</summary>
    private async Task<(IReadOnlyList<Vector3>? Path, MoveResult? Result)> DeadEndAsync(float distance)
    {
        // On an island of the mesh (a lamp in 迦巴勒幻想图书馆, 2026-11-24).
        if (!_fly && _direct is null && _openings < MaxOpenings && !_state.InFlight && !_state.Diving)
        {
            _openings++;
            if (await OutAsync("The path ends", false).ConfigureAwait(false) is { } way)
                return (way, null);
        }

        if (await StepOffAsync().ConfigureAwait(false))
            return (null, null);
        if (!_directTried && await MayGoStraightAsync(distance).ConfigureAwait(false))
        {
            _directTried = true;
            _mover.Log($"The path ends; going straight over {distance:0.0} y.");
            return ([_destination], null);
        }

        return (null, new MoveResult(MoveOutcome.NotOnMesh, $"路走到头了，离目标还差 {distance:0} 米"));
    }

    /// <summary>
    /// Off a platform without a way down (carried things forbid mounts and teleports, quest 4519, 2026-11-24): walks
    /// straight over the edge to a floor below from where a path leads to the goal. True when the player is down there.
    /// </summary>
    private async Task<bool> StepOffAsync()
    {
        if (_stepOffs >= MaxStepOffs || _state.InFlight || _state.Swimming || _state.Diving || _state.InCombat)
            return false;
        _stepOffs++;
        var from = _state.Position;
        if (await FindStepOffAsync(from).ConfigureAwait(false) is not { } floor)
            return false;
        _steppedTo.Add(floor);
        var ahead = floor - from;
        ahead.Y = 0;
        var over = floor + Vector3.Normalize(ahead) * 0.5f;
        _mover.Log($"No way on foot from {from:0.0}; stepping down to {floor:0.0}.");
        PathStarted = true;
        if (!await _game.FollowAsync([over], false, _ct).ConfigureAwait(false))
            return false;

        var started = _mover.Now();
        var moved = started;
        var last = from;
        var jumps = 0;
        while (_mover.Now() - started < StepOffLimit)
        {
            await PollAsync().ConfigureAwait(false);
            _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
            if (_state.Loading || !_state.Available || _state.Territory != _request.Territory)
                break;
            var now = _mover.Now();
            if (!_state.Jumping && MathF.Abs(_state.Position.Y - floor.Y) < 1.5f && MoveRules.FlatDistance(_state.Position, over) < 2f)
                break;
            if (Vector3.Distance(last, _state.Position) > 0.5f)
            {
                last = _state.Position;
                moved = now;
            }
            else if (now - moved >= StepOffStandstill)
            {
                // A railing, or down at another place already.
                if (++jumps > 2)
                    break;
                moved = now;
                await _game.JumpAsync(_ct).ConfigureAwait(false);
            }
        }

        await _mover.StopPathAsync().ConfigureAwait(false);
        Pause(started);
        _startSnapTried = false;
        return MathF.Abs(_state.Position.Y - floor.Y) < 2f || Vector3.Distance(_state.Position, from) > 5f;
    }

    /// <summary>The floor to step down to: towards the goal first, and with a path on from there.</summary>
    private async Task<Vector3?> FindStepOffAsync(Vector3 from)
    {
        var started = _mover.Now();
        var searches = 0;
        var refused = new List<Vector3>(_steppedTo);
        var heading = MathF.Atan2(_destination.Z - from.Z, _destination.X - from.X);
        foreach (var degrees in StepOffAngles)
        {
            var angle = heading + degrees * MathF.PI / 180f;
            var ahead = new Vector3(MathF.Cos(angle), 0, MathF.Sin(angle));
            foreach (var away in StepOffDistances)
            {
                var probe = from + ahead * away;
                if (await _game.PointOnFloorAsync(probe with { Y = from.Y + 1f }, _ct).ConfigureAwait(false) is not { } floor
                    || MoveRules.FlatDistance(floor, probe) > 1.5f
                    || from.Y - floor.Y is < -0.5f or > MaxDrop
                    || refused.Any(known => Vector3.Distance(known, floor) < 3f))
                    continue;
                refused.Add(floor);
                if (++searches > MaxStepOffSearches || _mover.Now() - started >= SideSearchLimit)
                    return null;
                var (onward, failure) = await SearchAsync(floor, _destination, false).ConfigureAwait(false);
                if (failure is not null)
                    return null;
                if (onward.Count > 0 && LeadsTo(onward, _destination))
                    return floor;
            }
        }

        return null;
    }

    private IReadOnlyList<Vector3> RemainingDirect()
    {
        var points = _direct!;
        var nearest = 0;
        for (var i = 1; i < points.Count; i++)
        {
            if (Vector3.Distance(points[i], _state.Position) < Vector3.Distance(points[nearest], _state.Position))
                nearest = i;
        }

        return points.Skip(nearest).Take(Math.Max(0, points.Count - 1 - nearest)).ToArray();
    }

    private async Task<(IReadOnlyList<Vector3> Path, MoveResult? Failure)> SearchWithCorrectionsAsync(Vector3 from)
    {
        var route = new List<Vector3>();
        while (true)
        {
            var (segment, failure) = await SearchAsync(from, _destination, _fly).ConfigureAwait(false);
            if (failure is not null || segment.Count == 0)
                return (route.Count > 0 && failure is null ? route : [], failure);
            if (_fly)
                return (segment, null);
            var corrected = _mover.Corrections.Apply(_state.Territory, segment);
            route.AddRange(corrected.Points);
            if (!corrected.Recalculate || _calculations >= MaxCalculations)
                return (route, null);
            _calculations++;
            from = route[^1];
        }
    }

    /// <summary>One path search; empty when it failed or took too long.</summary>
    private async Task<(IReadOnlyList<Vector3> Path, MoveResult? Failure)> SearchAsync(Vector3 from, Vector3 to, bool fly)
    {
        _searchTimedOut = false;
        var started = _mover.Now();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        var search = _game.PathfindAsync(from, to, fly, cancel.Token);
        try
        {
            while (!search.IsCompleted)
            {
                var timeout = !fly ? _options.GroundSearchTimeout
                    : _request.FlightOptional ? _options.OptionalFlightSearchTimeout : _options.FlightSearchTimeout;
                if (_mover.Now() - started >= timeout)
                {
                    _mover.Log($"Path search {from:0.0} -> {to:0.0} (fly={fly}) gave nothing in {timeout.TotalSeconds:0} s.");
                    _searchTimedOut = true;
                    return ([], null);
                }

                await PollAsync().ConfigureAwait(false);
                _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
                if ((_state.Loading || !_state.Available || _state.Territory != _request.Territory)
                    && await InterruptAsync().ConfigureAwait(false) is { } interrupted)
                {
                    return ([], interrupted);
                }
            }

            var path = await search.ConfigureAwait(false);
            return (path.Where(MoveRules.IsFinite).ToArray(), null);
        }
        catch (Exception ex) when (!_ct.IsCancellationRequested)
        {
            _mover.Log($"Path search {from:0.0} -> {to:0.0} (fly={fly}) failed: {ex.Message}");
            return ([], null);
        }
        finally
        {
            Pause(started);
            if (!search.IsCompleted)
            {
                cancel.Cancel();
                _ = search.ContinueWith(
                    static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    /// The search gave no point to go to (also: only the start point, the 4601 hang). Arrive, go straight, try
    /// another way, or fail; never an empty path.
    /// </summary>
    private async Task<(IReadOnlyList<Vector3>? Path, MoveResult? Result)> NoPathAsync()
    {
        _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
        if (!_fly && _state.InFlight && _landRetries < MaxLandRetries)
        {
            _landRetries++;
            _mover.Log("No ground path from the air; landing first.");
            return await LandAsync(_options.LandTimeout).ConfigureAwait(false)
                ? (null, null)
                : (null, new MoveResult(MoveOutcome.Stuck, "飞行中找不到路，又降落不下来"));
        }

        var distance = Vector3.Distance(_state.Position, _destination);
        if (distance < Math.Max(_request.EffectiveStopDistance, _fly ? FlightReach : 0f))
            return (null, await FinishAsync("").ConfigureAwait(false));
        if (!_directTried && (distance < DirectRange || (!_fly && await MayGoStraightAsync(distance).ConfigureAwait(false))))
        {
            _directTried = true;
            _mover.Log($"No path over {distance:0.0} y; going straight.");
            return ([_destination], null);
        }

        if (_fly)
        {
            if (!_snapTried && !_state.Diving && await SnapGoalAsync().ConfigureAwait(false))
                return (null, null);
            if (!_state.Diving)
            {
                if (_direct is null && !_flownNear && await FlyNearAsync().ConfigureAwait(false))
                    return (null, null);
                Ground("no flight path");
                return (null, null);
            }
        }
        else if (_searchTimedOut)
        {
            return (null, new MoveResult(MoveOutcome.TimedOut, "寻路太久没有结果"));
        }

        // Standing off the mesh (on a ledge, a planter): step back onto it first.
        if (!_fly && !_startSnapTried)
        {
            _startSnapTried = true;
            if (await _game.NearestPointAsync(_state.Position, 10f, 8f, _ct).ConfigureAwait(false) is { } floor
                && Vector3.Distance(floor, _state.Position) > 0.5f)
            {
                _mover.Log($"Standing off the mesh at {_state.Position:0.0}; stepping to {floor:0.0}.");
                return ([floor], null);
            }
        }

        if (!_fly && _direct is null && _besideTries < MaxBesideTries && !_state.Diving
            && await WalkBesideAsync().ConfigureAwait(false) is { } beside)
            return (beside, null);
        if (_directTried && distance < _request.EffectiveStopDistance + RestartSlack)
            return (null, await FinishAsync($"停在离目标 {distance:0.0} 米的地方").ConfigureAwait(false));
        if (!_fly && await StepOffAsync().ConfigureAwait(false))
            return (null, null);

        if (_options.RebuildMesh && _mover.RebuiltTerritories.Add(_state.Territory))
        {
            _mover.Log($"No way to {_destination:0.0} in territory {_state.Territory}; rebuilding the mesh once.");
            OperationProgress.Report("任务移动：找不到路，重建导航网格");
            var started = _mover.Now();
            if (await _game.RebuildMeshAsync(_ct).ConfigureAwait(false))
            {
                await DelayAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                var notReady = await WaitReadyAsync(needMesh: true).ConfigureAwait(false);
                Pause(started);
                _snapTried = false;
                _goal = _request.Position;
                return (null, notReady);
            }
        }

        return (null, new MoveResult(MoveOutcome.NotOnMesh, $"找不到去目标的路（还差 {distance:0} 米）"));
    }

    /// <summary>Moves the goal to the nearest point of the mesh when it is off it. True when it changed.</summary>
    private async Task<bool> SnapGoalAsync()
    {
        _snapTried = true;
        if (await _game.NearestPointAsync(_goal, 4f, 4f, _ct).ConfigureAwait(false) is not null)
            return false;
        if (await _game.NearestPointAsync(_goal, 15f, 40f, _ct).ConfigureAwait(false) is not { } near)
            return false;
        _mover.Log($"{_goal:0.0} is not on the mesh; going to {near:0.0}.");
        _goal = near;
        return true;
    }

    private async Task TakeOffAsync(IReadOnlyList<Vector3> path)
    {
        if (!_fly || !_state.Mounted || _state.InFlight || _state.Diving)
            return;
        var step = Math.Max(1, path.Count / MaxTakeoffSamples);
        var inAir = await IsInAirAsync(_state.Position).ConfigureAwait(false);
        for (var i = 0; i < path.Count && !inAir; i += step)
            inAir = await IsInAirAsync(path[i]).ConfigureAwait(false);
        if (inAir)
            await _game.JumpAsync(_ct).ConfigureAwait(false);
    }

    private async Task<bool> IsInAirAsync(Vector3 point)
        => MoveRules.IsInAir(point, await _game.PointOnFloorAsync(point, _ct).ConfigureAwait(false));

    private async Task<bool> IsNearDragonheadAsync()
        => _state.Territory == MoveRules.DragonheadTerritory
            && await _game.FindObjectAsync(MoveRules.DragonheadAetheryte, _ct).ConfigureAwait(false) is { } aetheryte
            && Vector3.Distance(aetheryte.Position, _state.Position) < MoveRules.DragonheadRange;

    // --- On the way --------------------------------------------------------------------------

    private async Task<(Leg End, MoveResult? Failure)> WatchAsync()
    {
        var startedAt = _mover.Now();
        var sawRunning = false;
        var nextSprint = DateTime.MinValue;
        DateTime? eventSince = null;
        (Vector3 Waypoint, float Flat, Vector3 Player, DateTime At)? seen = null;
        _bestRemaining = float.MaxValue;
        while (true)
        {
            await PollAsync().ConfigureAwait(false);
            _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
            var now = _mover.Now();
            if (_state.Loading || !_state.Available || _state.Territory != _request.Territory)
                return (Leg.Replan, await InterruptAsync().ConfigureAwait(false));
            if (_state.InEvent || _state.InCutscene)
            {
                eventSince ??= now;
                if (now - _startedAt >= _options.HardLimit)
                    return (Leg.Replan, OverBudget());
                if (!_state.InCutscene && now - eventSince >= _options.EventTimeout)
                    return (Leg.Replan, new MoveResult(MoveOutcome.Stuck, "有对话或窗口占着角色，走不了"));
                continue;
            }

            if (eventSince is { } since)
            {
                Pause(since);
                eventSince = null;
                startedAt = now;
                seen = null;
                sawRunning = false;
            }

            if (OverBudget() is { } late)
                return (Leg.Replan, late);

            if (_fly && !_state.Diving && (_state.Swimming || (!_state.Mounted && !_state.Mounting)))
            {
                Ground(_state.Swimming ? "swimming" : "lost the mount");
                return (Leg.Replan, null);
            }

            if (!_fly && _state.Diving && _direct is null)
                return (Leg.Replan, null);
            if (await IsAtAsync(_state, _destination, _request.EffectiveStopDistance).ConfigureAwait(false))
                return (Leg.Arrived, null);

            sawRunning |= _state.PathRunning;
            if (!_state.PathRunning)
            {
                if (sawRunning || now - startedAt >= StartGrace)
                    return (Leg.Ended, null);
                continue;
            }

            var remaining = await _game.RemainingWaypointsAsync(_ct).ConfigureAwait(false);
            var length = remaining.Count > 0
                ? MoveRules.PathLength(_state.Position, remaining)
                : Vector3.Distance(_state.Position, _destination);
            if (await WatchdogAsync(length, now).ConfigureAwait(false) is { } action)
                return action;
            if (remaining.Count > 0 && now - startedAt >= StuckGrace && _calculations < MaxCalculations)
            {
                var next = remaining[0];
                var flat = MoveRules.FlatDistance(_state.Position, next);
                if (seen is not { } last || _state.Occupied || Vector3.Distance(last.Waypoint, next) > 0.1f)
                {
                    seen = (next, flat, _state.Position, now);
                }
                else if (now - last.At > StuckWindow)
                {
                    seen = (next, flat, _state.Position, now);
                    // Straight climbs and descents do not change the flat distance.
                    var moved = MathF.Abs(flat - last.Flat) >= 0.5f
                        || (_fly && Vector3.Distance(_state.Position, last.Player) >= 0.5f);
                    if (!moved)
                    {
                        var calculation = _calculations++;
                        _mover.Log($"Stuck at {_state.Position:0.0} ({calculation}).");
                        if (_fly && _direct is null && !_state.Diving)
                        {
                            if (Vector3.Distance(_stuckAt, _state.Position) > 6f)
                                (_stuckAt, _stuckHere) = (_state.Position, 0);
                            if (++_stuckHere is >= 2 and <= 4)
                            {
                                // Down, up, back: one of them leads out of what holds the rider.
                                var away = _stuckHere switch
                                {
                                    2 => _state.Position - new Vector3(0, 14f, 0),
                                    3 => _state.Position + new Vector3(0, 10f, 0),
                                    _ => Vector3.Lerp(_state.Position, _flightFrom, Math.Min(1f, 25f / Math.Max(25f, Vector3.Distance(_state.Position, _flightFrom)))),
                                };
                                await NudgeAsync(away).ConfigureAwait(false);
                                return (Leg.Replan, null);
                            }
                        }

                        // A chair in front of the npc: from here one talks as well.
                        if (!_fly && calculation >= 1 && Vector3.Distance(_state.Position, _destination) <= NearEnough
                            && MathF.Abs(_state.Position.Y - _destination.Y) < 2f && _request.EffectiveStopDistance >= 1f)
                            return (Leg.Arrived, null);
                        if (!_fly && calculation >= 1)
                            _wallAhead = true;

                        // Under a roof nothing lifts off (2026-11-24: five minutes on one spot): out on foot first.
                        if (_fly && _direct is null && !_state.Diving && calculation >= 2 && Vector3.Distance(_flightFrom, _state.Position) < 4f)
                        {
                            Ground("no way up from here");
                            return (Leg.Replan, null);
                        }

                        // Flights to a place under a roof hang above it: the rest is on foot.
                        if (_fly && _direct is null && !_state.Diving && calculation >= 1 && MoveRules.FlatDistance(_state.Position, _goal) < 40f
                            && !await ApproachAsync().ConfigureAwait(false))
                            Ground("stuck near the goal");
                        if (calculation % 6 != 1 || _sidesTried > 0 || (!_fly && _wantFly))
                            return (Leg.Replan, null);
                        await _game.JumpAsync(_ct).ConfigureAwait(false);
                    }
                }
            }

            if (await RemountAsync(length).ConfigureAwait(false))
                return (Leg.Replan, null);
            if (!_fly && !_state.Mounted && !_state.Mounting && _request.Sprint != false && now >= nextSprint)
            {
                nextSprint = now + TimeSpan.FromSeconds(1);
                if (_state.CanSprint
                    && length > MoveRules.SprintThreshold(_state.HasJog, _state.TerritoryIntendedUse))
                {
                    await _game.SprintAsync(_ct).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// No progress along the path for a while: jump, search again, then the ground, then give up. Unlike the stuck
    /// check it has no count after which it stops looking.
    /// </summary>
    private async Task<(Leg End, MoveResult? Failure)?> WatchdogAsync(float remaining, DateTime now)
    {
        if (_bestRemaining == float.MaxValue)
        {
            _bestRemaining = remaining;
        }
        else if (remaining <= _bestRemaining - 1f)
        {
            _bestRemaining = remaining;
            _progressAt = now;
            OperationProgress.Touch();
            if (_watchdogLevel > 0 && Vector3.Distance(_state.Position, _watchdogPosition) > 15f)
                _watchdogLevel = 0;
        }

        if (now - _progressAt < _options.WatchdogInterval)
            return null;
        _progressAt = now;
        _watchdogPosition = _state.Position;
        _watchdogLevel++;
        _mover.Log($"No progress at {_state.Position:0.0}, step {_watchdogLevel} (fly={_fly}).");
        switch (_watchdogLevel)
        {
            case 1 when !_state.InFlight && !_state.Diving:
                await _game.JumpAsync(_ct).ConfigureAwait(false);
                return null;
            case 1:
            case 2:
                return (Leg.Replan, null);
            case 3 when _fly && !_state.Diving && _direct is null:
                Ground("no progress in the air");
                _watchdogLevel = 0;
                return (Leg.Replan, null);
            default:
                return (Leg.Replan, new MoveResult(MoveOutcome.Stuck, $"卡住不动了（还差 {DistanceText()}）"));
        }
    }

    /// <summary>The path ended by itself. Null: plan again.</summary>
    private async Task<MoveResult?> AfterEndAsync()
    {
        if (await InterruptAsync().ConfigureAwait(false) is { } interrupted)
            return interrupted;
        var stop = _request.EffectiveStopDistance;
        var distance = Vector3.Distance(_state.Position, _destination);
        if (await IsAtAsync(_state, _destination, Math.Max(stop, _fly ? FlightReach : 0f) + 0.5f).ConfigureAwait(false))
            return await FinishAsync("").ConfigureAwait(false);
        if (!_request.RestartIfCancelled)
            return await FinishAsync($"移动中断，停在离目标 {distance:0.0} 米的地方").ConfigureAwait(false);
        if (distance <= stop + RestartSlack)
        {
            if (_approxRetried || _direct is not null)
                return await FinishAsync($"停在离目标 {distance:0.0} 米的地方").ConfigureAwait(false);
            _approxRetried = true;
            return null;
        }

        // vnavmesh also drops a path when a game condition changes; that is no dead end.
        _shortEnds = distance < _shortDistance - 10f ? 1 : _shortEnds + 1;
        _shortDistance = distance;
        _mover.Log($"The path ended {distance:0.0} y short ({_shortEnds}).");
        var flying = _fly && !_state.Diving && _direct is null;
        var near = MoveRules.FlatDistance(_state.Position, _goal) < NearGoal;
        if (_shortEnds < (flying && near ? MaxShortFlights : MaxShortEnds))
        {
            _calculations = Math.Max(_calculations, 1);
            return null;
        }

        if (flying)
        {
            _shortEnds = 0;
            if (!near || !await ApproachAsync().ConfigureAwait(false))
                Ground("flights end short");
            return null;
        }

        return new MoveResult(MoveOutcome.NotOnMesh, $"路走到头了，离目标还差 {distance:0} 米");
    }

    /// <summary>Stops, and lands when the trip wants it.</summary>
    private async Task<MoveResult> FinishAsync(string detail)
    {
        if (PathStarted)
            await _mover.StopPathAsync().ConfigureAwait(false);
        if (!_request.Land || _state.Diving || !_state.InFlight)
            return new MoveResult(MoveOutcome.Arrived, detail);
        if (await LandAsync(_options.LandTimeout).ConfigureAwait(false))
            return new MoveResult(MoveOutcome.Arrived, detail);

        // Not a place to land: try once more over the nearest walkable point.
        if (!_state.Loading && _state.Available
            && await _game.NearestPointAsync(_goal, 15f, 40f, _ct).ConfigureAwait(false) is { } near)
        {
            near.Y += 1f;
            PathStarted = true;
            if (await _game.FollowAsync([near], true, _ct).ConfigureAwait(false))
            {
                var until = _mover.Now() + TimeSpan.FromSeconds(6);
                while (_mover.Now() < until && Vector3.Distance(_state.Position, near) > 1f)
                {
                    await PollAsync().ConfigureAwait(false);
                    _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
                }

                await _mover.StopPathAsync().ConfigureAwait(false);
                if (await LandAsync(_options.LandTimeout).ConfigureAwait(false))
                    return new MoveResult(MoveOutcome.Arrived, detail);
            }
        }

        return new MoveResult(MoveOutcome.Stuck, "到了目标上空，但降落不下来");
    }

    // --- Shared ------------------------------------------------------------------------------

    /// <summary>Reads the state; waits out a loading screen. Not null when the trip is over because of it.</summary>
    private async Task<MoveResult?> InterruptAsync()
    {
        var started = _mover.Now();
        var loaded = false;
        while (true)
        {
            _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
            if (_state.Available && !_state.Loading)
                break;
            if (!loaded)
            {
                loaded = true;
                await _mover.StopPathAsync().ConfigureAwait(false);
            }

            if (_mover.Now() - started >= _options.LoadTimeout)
                return new MoveResult(MoveOutcome.Unavailable, "角色一直没有加载完");
            await PollAsync().ConfigureAwait(false);
        }

        if (_state.Territory != _request.Territory)
            return new MoveResult(MoveOutcome.TerritoryChanged, "移动途中换了地图");
        if (loaded)
            Pause(started);
        return null;
    }

    private async Task<bool> IsAtAsync(MoveState state, Vector3 destination, float stopDistance)
    {
        if (!(Vector3.Distance(state.Position, destination) < stopDistance))
            return false;
        var vertical = _request.EffectiveVerticalStopDistance;
        var target = _request.TargetBaseId is { } id && state.Position.Y - destination.Y > vertical
            ? await _game.FindObjectAsync(id, _ct).ConfigureAwait(false)
            : null;
        return MoveRules.IsArrived(state.Position, destination, stopDistance, vertical, target);
    }

    private Vector3 Lifted(Vector3 goal)
        => _fly && _land ? goal with { Y = goal.Y + MoveRules.LandingLift } : goal;

    private const float FlyNearRange = 80f;
    private bool _flownNear;

    /// <summary>A goal no flight gets to (indoors): flies most of the way, to open ground beside it.</summary>
    private async Task<bool> FlyNearAsync()
    {
        _flownNear = true;
        if (Vector3.Distance(_state.Position, _goal) < FlyNearRange)
            return false;
        var tried = 0;
        foreach (var probe in FarProbes())
        {
            if (await _game.NearestPointAsync(probe, 4f, 4f, _ct).ConfigureAwait(false) is not { } place
                || Vector3.Distance(place, _state.Position) < LoadedRange / 2)
                continue;
            var sky = place with { Y = place.Y + OpenSky };
            if (await _game.PointOnFloorAsync(sky, _ct).ConfigureAwait(false) is not { } floor || MathF.Abs(floor.Y - place.Y) > 1.5f)
                continue;
            if (++tried > MaxBesidePlaces / 4)
                return false;
            var above = place with { Y = place.Y + 1.5f };
            var (there, failed) = await SearchAsync(_state.Position, above, true).ConfigureAwait(false);
            if (failed is not null || _searchTimedOut)
                return false;
            if (there.Count == 0 || !LeadsTo(there, above))
                continue;
            _mover.Log($"No flight gets to {_goal:0.0}; first to {place:0.0}.");
            if (!await FollowDetourAsync(there, above, 3f).ConfigureAwait(false) || _state is not { Loading: false, Available: true })
                return false;
            if (_state.Mounted && Vector3.Distance(_state.Position, above) < 8f)
                await LandAsync(LowLandTimeout).ConfigureAwait(false);
            Ground("landed near the goal");
            return true;
        }

        return false;
    }

    private IEnumerable<Vector3> FarProbes()
    {
        var from = _state.Position;
        return FarRings
            .SelectMany(ring => Enumerable.Range(0, SideDirections).Select(i => MathF.Tau * i / SideDirections)
                .Select(angle => _goal + new Vector3(MathF.Cos(angle) * ring, 0, MathF.Sin(angle) * ring)))
            .OrderBy(probe => Vector3.Distance(probe, from));
    }

    private const int MaxBesideTries = 2;
    private const int MaxBesidePlaces = 12;
    private const float LoadedRange = 50f;
    private static readonly float[] FarRings = [16f, 26f, 38f];
    private static readonly TimeSpan BesideSearchLimit = TimeSpan.FromSeconds(8);
    private int _besideTries;

    /// <summary>
    /// Indoors where the mesh has nothing (金库灵柩亭, quest 2577): in through a place on the mesh outside from which one
    /// sees the goal through the door, and out the same way.
    /// </summary>
    private async Task<IReadOnlyList<Vector3>?> WalkBesideAsync()
    {
        _besideTries++;
        // Walls far away are not loaded.
        if (Vector3.Distance(_state.Position, _goal) > LoadedRange)
        {
            foreach (var probe in FarProbes())
            {
                if (await _game.NearestPointAsync(probe, 4f, 4f, _ct).ConfigureAwait(false) is not { } near)
                    continue;
                var (first, failed) = await SearchAsync(_state.Position, near, false).ConfigureAwait(false);
                if (failed is not null)
                    return null;
                if (first.Count == 0 || !LeadsTo(first, near))
                    continue;
                _mover.Log($"{_goal:0.0} is not on the mesh; first to {near:0.0}.");
                return first;
            }

            return null;
        }

        var room = await LocalWalk.FeelAsync(_goal, RoomRadius, _game.WalkStepsAsync, _ct).ConfigureAwait(false);
        var here = room.Places.OrderBy(place => Vector3.Distance(place, _state.Position)).First();
        if (Vector3.Distance(here, _state.Position) < LocalWalk.Step)
        {
            _mover.Log($"{_goal:0.0} is not on the mesh; felt the way there from {_state.Position:0.0} ({room.Count} places).");
            return [.. room.WayTo(here).Reverse()];
        }

        var started = _mover.Now();
        foreach (var place in await MeshPlacesAsync(room, _state.Position).ConfigureAwait(false))
        {
            if (_mover.Now() - started >= BesideSearchLimit)
                break;
            var (way, stop) = await SearchAsync(_state.Position, place, false).ConfigureAwait(false);
            if (stop is not null)
                return null;
            if (way.Count == 0 || !LeadsTo(way, place))
                continue;
            _mover.Log($"{_goal:0.0} is not on the mesh; in from {place:0.0}.");
            return [.. way, .. room.WayTo(place).Reverse()];
        }

        return await OutAsync("No way", false).ConfigureAwait(false);
    }

    /// <summary>Out of a room: felt to a place on the mesh with a way to the goal.</summary>
    private async Task<IReadOnlyList<Vector3>?> OutAsync(string why, bool free)
    {
        var room = await LocalWalk.FeelAsync(_state.Position, RoomRadius, _game.WalkStepsAsync, _ct).ConfigureAwait(false);
        var started = _mover.Now();
        foreach (var place in await MeshPlacesAsync(room, _goal).ConfigureAwait(false))
        {
            if (_mover.Now() - started >= BesideSearchLimit)
                break;
            if (Vector3.Distance(place, _state.Position) < 2f)
                continue;
            var (way, stop) = await SearchAsync(place, _goal, false).ConfigureAwait(false);
            if (stop is not null)
                return null;
            if (way.Count == 0 || !LeadsTo(way, _goal)
                || (free && !await _game.IsFreeWayAsync([place, .. way], FreeWay, _ct).ConfigureAwait(false)))
                continue;
            _mover.Log($"{why} at {_state.Position:0.0}; out by {place:0.0} ({room.Count} places felt).");
            return [.. room.WayTo(place).Skip(1), .. way];
        }

        _mover.Log($"{why} at {_state.Position:0.0} and none round it ({room.Count} places felt).");
        return null;
    }

    private const float RoomRadius = 30f;
    private const float PlaceSpacing = 4f;

    /// <summary>Places of the room that are on the mesh, the ones towards the point first.</summary>
    private async Task<IReadOnlyList<Vector3>> MeshPlacesAsync(LocalWalk room, Vector3 towards)
    {
        var places = new List<Vector3>();
        var asked = 0;
        foreach (var place in room.Places.OrderBy(place => Vector3.Distance(place, towards)).ToArray())
        {
            if (places.Count >= MaxBesidePlaces || asked >= MaxAsked)
                break;
            if (places.Any(known => Vector3.Distance(known, place) < PlaceSpacing))
                continue;
            asked++;
            if (await _game.NearestPointAsync(place, 0.6f, 1f, _ct).ConfigureAwait(false) is not null)
                places.Add(place);
        }

        return places;
    }

    private const int MaxAsked = 100;

    private const float NearEnough = 5f;
    private const int MaxOpenings = 3;
    private bool _wallAhead;
    private int _openings;

    /// <summary>The mesh goes through a wall here: felt to a place with a way that is free.</summary>
    private Task<IReadOnlyList<Vector3>?> ThroughOpeningAsync()
    {
        _openings++;
        return OutAsync("A wall ahead", true);
    }

    private const float OpeningRange = 6f;
    private const float FreeWay = 30f;

    /// <summary>A short straight flight, to get out of a corner.</summary>
    private async Task NudgeAsync(Vector3 to)
    {
        var from = _state.Position;
        if (!await _game.FollowAsync([to], true, _ct).ConfigureAwait(false))
            return;
        var started = _mover.Now();
        while (_mover.Now() - started < NudgeTime && _state is { Loading: false, Available: true } && Vector3.Distance(_state.Position, to) > 2f)
        {
            await PollAsync().ConfigureAwait(false);
            _state = await _game.ReadAsync(_ct).ConfigureAwait(false);
        }

        await _mover.StopPathAsync().ConfigureAwait(false);
        _mover.Log($"Away from {from:0.0} towards {to:0.0}: now at {_state.Position:0.0}.");
    }

    /// <summary>
    /// A long way on foot because the mount was refused for a moment, or the flight did not start: tries again on the
    /// way. True when the path has to be searched again.
    /// </summary>
    private async Task<bool> RemountAsync(float remaining)
    {
        if (_fly || _direct is not null || _request.Mount == false || _state.Diving || _state.Swimming || _state.InCombat
            || remaining < RemountDistance || _remounts >= MaxRemounts || _mover.Now() - _groundedSince < RemountAfter)
            return false;
        var flies = _wantFly && MoveRules.FlatDistance(_state.Position, _goal) >= RemountDistance
            && (!_state.Mounted || Vector3.Distance(_state.Position, _groundedAt) >= TakeOffElsewhere);
        if (_state.Mounted ? !flies : !_state.CanMount)
            return false;
        _remounts++;
        await _mover.StopPathAsync().ConfigureAwait(false);
        if (!_state.Mounted && !await MountAsync().ConfigureAwait(false))
        {
            _groundedSince = _mover.Now();
            return true;
        }

        _mover.Log($"Riding after all ({remaining:0} y to go, fly={flies}).");
        if (flies)
        {
            _fly = true;
            _land = _request.Land;
            _flightFrom = _state.Position;
        }

        _groundedSince = _mover.Now();
        return true;
    }

    private void Ground(string why)
    {
        _mover.Log($"Flight given up: {why}.");
        _fly = false;
        _land = false;
        _directTried = false;
        // Not again on this trip, unless it was only the mount.
        if (_request.FlightOptional && why is not ("no mount" or "not on a mount" or "lost the mount"))
            _wantFly = false;
        _groundedAt = _state.Position;
        _groundedSince = _mover.Now();
    }

    /// <summary>Takes the time since <paramref name="since"/> out of the budget and the watchdog.</summary>
    private void Pause(DateTime since)
    {
        var duration = _mover.Now() - since;
        _budgetStart += duration;
        _progressAt += duration;
    }

    private MoveResult? OverBudget()
    {
        var now = _mover.Now();
        return now - _budgetStart >= _budget || now - _startedAt >= _options.HardLimit
            ? new MoveResult(MoveOutcome.TimedOut, $"移动超时（还差 {DistanceText()}）")
            : null;
    }

    private string DistanceText() => $"{Vector3.Distance(_state.Position, _destination):0} 米";

    private Task PollAsync() => DelayAsync(_options.Poll);

    private Task DelayAsync(TimeSpan time)
    {
        _ct.ThrowIfCancellationRequested();
        return _mover.Delay(time, _ct);
    }
}
