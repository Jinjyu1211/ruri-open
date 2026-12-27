using System.Collections.Generic;
using System;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Timing;
using Ruri.Gathering.Game;

namespace Ruri.Adapters.Dalamud;

/// <summary>What decides whether a local trip flies; read on the framework thread.</summary>
/// <param name="ZoneAllowsFlight">The zone has aether currents and the player has all of them (cities and duties have none).</param>
/// <param name="CanMount">The game accepts a mount right now.</param>
internal readonly record struct FlightTravelState(
    bool ZoneAllowsFlight,
    bool InDuty,
    bool Diving,
    bool Mounted,
    bool Mounting,
    bool InFlight,
    bool CanMount);

/// <summary>The player's flight-related settings (gathering settings page).</summary>
internal readonly record struct FlightTravelSettings(bool UseFlight, uint MountId, float MountDistance);

/// <summary>Game side of flying trips. All but <see cref="ReadSettings"/> on the framework thread.</summary>
internal interface IFlightTravelGame
{
    FlightTravelSettings ReadSettings();
    FlightTravelState Read();
    bool Mount(uint mountId);

    /// <summary>In the air this makes the mount descend first.</summary>
    void Dismount();

    /// <summary>Waypoints high above everything on the way, or null.</summary>
    IReadOnlyList<Vector3>? Cruise(Vector3 from, Vector3 to) => null;

    /// <summary>Over a low step the path runs into.</summary>
    void Jump()
    {
    }
}

internal enum FlightTravelChoice
{
    Ground,
    Fly,
    MountThenFly,
}

/// <summary>Fly or walk for one local trip (NPC, quest, fate). Pure; anything unknown walks.</summary>
internal static class FlightTravelPolicy
{
    public const float MinimumYalms = 40f;

    public static (FlightTravelChoice Choice, string Why) Choose(in FlightTravelState state, in FlightTravelSettings settings, float horizontalDistance)
    {
        if (!settings.UseFlight)
            return (FlightTravelChoice.Ground, "flight is off in the settings");
        if (state.InDuty)
            return (FlightTravelChoice.Ground, "in a duty");
        if (!state.ZoneAllowsFlight)
            return (FlightTravelChoice.Ground, "no flying in this zone");
        if (state.Diving)
            return (FlightTravelChoice.Ground, "under water");
        // NaN (unreadable position) also walks.
        if (!(horizontalDistance > Math.Max(MinimumYalms, settings.MountDistance)))
            return (FlightTravelChoice.Ground, "close");
        return state.Mounted || state.Mounting
            ? (FlightTravelChoice.Fly, "mounted")
            : (FlightTravelChoice.MountThenFly, "far");
    }
}

/// <summary>Owns one direct movement request at a time, through Navex or vnavmesh (see <see cref="NavigationIpc"/>).</summary>
public sealed partial class VnavmeshIpcNavigator : INavigator, IDisposable
{
    /// <summary>Shown while neither plugin is there.</summary>
    private const string EitherName = "Navex / vnavmesh";
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TravelTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A path that is still "running" while the player has not moved one yalm for this long is
    /// treated as stuck on geometry. Path computation and mount/take-off pauses take a few
    /// seconds; a full minute without movement is never part of a healthy route, while the
    /// absolute travel limit alone would leave the order frozen for 20 minutes.
    /// </summary>
    internal static readonly TimeSpan DefaultNoMovementTimeout = TimeSpan.FromSeconds(60);
    private const float MovementEpsilonSquared = 1f;

    /// <summary>
    /// A finished path must end this close (horizontally) to the destination. vnavmesh also goes
    /// idle when path finding fails ("no reachable polygon"), and that used to count as arrival.
    /// </summary>
    internal const float ArrivalTolerance = 12f;

    /// <summary>After a flight the rest is walked when the destination is further than this (straight line).</summary>
    internal const float FlightEndTolerance = 3f;

    /// <summary>How long a trip waits for the game to accept a mount before it simply walks.</summary>
    internal static TimeSpan MountRefusedTimeout { get; set; } = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan MountTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LandTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan MountRetry = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan DismountRetry = TimeSpan.FromSeconds(1.5);

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly ILogger _logger;
    private readonly NavigationIpc _navigation;
    private readonly Func<Vector3?>? _readPlayerPosition;
    private readonly TimeSpan _noMovementTimeout;
    private static readonly TimeSpan JumpAfter = TimeSpan.FromSeconds(2);
    private const int MaxJumps = 3;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly CancellationTokenSource _unloadCancellation = new();
    private readonly object _sync = new();

    private IntegrationStatus _status = IntegrationStatus.Unavailable(
        EitherName,
        "寻路插件还没检测。");
    private bool _disposed;
    private bool _ownedNavigation;

    /// <summary>Raised by <see cref="Stop"/>: a trip with several legs must not set off again afterwards.</summary>
    private int _stopRequests;
    private CancellationTokenSource? _ride;

    /// <summary>City aethernet; null = every city is walked through.</summary>
    public ICityTravel? City { get; set; }

    /// <summary>Changes with every <see cref="Stop"/>.</summary>
    internal int StopMark => Volatile.Read(ref _stopRequests);

    /// <summary>Null: every trip is a ground path unless the caller asks to fly.</summary>
    internal IFlightTravelGame? FlightGame { get; set; }

    /// <summary>Wires <see cref="FlightGame"/> in the plugin build; not implemented in the offline test build.</summary>
    partial void AttachFlightGame(IDalamudPluginInterface pluginInterface);

    /// <param name="readPlayerPosition">
    /// Optional framework-thread reader for the local player position. When supplied, a
    /// running path that makes no movement for <paramref name="noMovementTimeout"/> is stopped
    /// and reported as failed instead of waiting for the 20-minute travel limit.
    /// </param>
    public VnavmeshIpcNavigator(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        ILogger logger,
        Func<Vector3?>? readPlayerPosition = null,
        TimeSpan? noMovementTimeout = null)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _readPlayerPosition = readPlayerPosition;
        _noMovementTimeout = noMovementTimeout is { } timeout && timeout > TimeSpan.Zero
            ? timeout
            : DefaultNoMovementTimeout;

        _navigation = new NavigationIpc(pluginInterface, logger.Information);

        AttachFlightGame(pluginInterface);
    }

    public bool IsNavigating
    {
        get
        {
            lock (_sync)
                return _ownedNavigation || _ride is not null;
        }
    }

    public IntegrationStatus GetStatus() => Volatile.Read(ref _status);

    /// <summary>Actively checks plugin load state and the IPC gates needed by navigation.</summary>
    public async Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        try
        {
            var status = await _framework.Run(
                    () =>
                    {
                        ThrowIfDisposed();
                        // Ordinal, matching the Artisan/GatherBuddy probes: Dalamud internal
                        // names are exact identifiers, and a lenient match could accept an
                        // unvalidated fork of the plugin.
                        var name = _navigation.ActiveName;
                        var plugin = _pluginInterface.InstalledPlugins
                            .Where(candidate => candidate.InternalName is NavigationIpc.NavexName or NavigationIpc.VnavmeshName)
                            .OrderByDescending(candidate => candidate.InternalName == name)
                            .FirstOrDefault();
                        if (plugin == null)
                            return IntegrationStatus.Unavailable(EitherName, "没有寻路插件，请安装并启用 Navex 或 vnavmesh。");
                        name = plugin.InternalName;

                        var version = plugin.Version.ToString();
                        if (!plugin.IsLoaded)
                        {
                            return IntegrationStatus.Unavailable(
                                name,
                                $"{name} 已安装但没启用。",
                                version);
                        }
                        if (plugin.IsOutdated)
                        {
                            return IntegrationStatus.Unavailable(
                                name,
                                $"{name} 版本过旧（Dalamud 标记为过期）。",
                                version);
                        }

                        var ready = _navigation.IsReady();
                        var movementAllowed = _navigation.MovementAllowed();
                        var pathRunning = _navigation.IsRunning();
                        var detail = $"导航网格{(ready ? "已就绪" : "未就绪")}，{(movementAllowed ? "可移动" : "不可移动")}，{(pathRunning ? "正在寻路" : "未在寻路")}。";
                        return new IntegrationStatus(
                            name,
                            ready && movementAllowed,
                            pathRunning,
                            version,
                            detail,
                            DateTimeOffset.UtcNow);
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            return PublishStatus(status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Navigation] IPC probe failed.");
            return PublishStatus(IntegrationStatus.Unavailable(
                _navigation.ActiveName,
                $"检测 {_navigation.ActiveName} 失败：{ex.GetType().Name}: {ex.Message}"));
        }
    }

    /// <summary>Nearest walkable point to <paramref name="position"/> (search box half sizes), or null.</summary>
    public Task<Vector3?> NearestPointAsync(Vector3 position, float halfExtentXz, float halfExtentY, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            try
            {
                return _navigation.NearestPoint(position, halfExtentXz, halfExtentY);
            }
            catch (Exception ex)
            {
                _logger.Warning($"[Navigation] NearestPoint failed: {ex.Message}");
                return null;
            }
        }, cancellationToken);

    public async Task<bool> TravelTo(
        Vector3 position,
        bool skipLanding = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!IsFinite(position))
            return false;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _unloadCancellation.Token);
        var gateHeld = false;
        var stopMark = Volatile.Read(ref _stopRequests);
        try
        {
            await _runGate.WaitAsync(linked.Token).ConfigureAwait(false);
            gateHeld = true;
            var status = await ProbeAsync(linked.Token).ConfigureAwait(false);
            // Right after a zone change the mesh of the new zone is still loading (2026-11-23: a trip
            // 70 ms after the arrival failed at once).
            for (var waited = TimeSpan.Zero; IsMeshLoading(status) && waited < MeshLoadTimeout; waited += MeshPoll)
            {
                if (StoppedSince(stopMark))
                    return false;
                if (waited == TimeSpan.Zero)
                    OperationProgress.Report("导航：等待地图的导航网格加载");
                await Task.Delay(MeshPoll, linked.Token).ConfigureAwait(false);
                status = await ProbeAsync(linked.Token).ConfigureAwait(false);
            }

            if (!status.IsAvailable)
            {
                _logger.Warning($"[Navigation] Trip refused: {status.Detail}");
                return false;
            }

            // Long trips where the player can fly go by air, then land and walk what is left. A flight
            // that does not work out falls back to the ground path, so a trip never fails because of it.
            var remounts = 0;
            rideAgain:
            if (!skipLanding && await PrepareFlightAsync(position, linked.Token).ConfigureAwait(false))
            {
                // A point that is not on the mesh (a map marker under the ground) makes a path that ends
                // somewhere on the way (2026-11-23): fly to the nearest point that is.
                var goal = await MeshGoalAsync(position, linked.Token).ConfigureAwait(false);
                for (var cruises = 0; cruises < MaxCruises && !StoppedSince(stopMark); cruises++)
                {
                    if (!await CruiseAsync(goal, linked.Token).ConfigureAwait(false))
                        break;
                }

                var flown = !StoppedSince(stopMark)
                    && await RunPathAsync(goal, fly: true, linked.Token).ConfigureAwait(false);
                if (StoppedSince(stopMark) || linked.IsCancellationRequested)
                    return false;
                if (!flown)
                    _logger.Warning("[Navigation] Flight did not arrive; landing and walking the rest.");
                if (!await LandAsync(stopMark, linked.Token).ConfigureAwait(false))
                {
                    _logger.Warning("[Navigation] Could not land after the flight; not treating it as arrival.");
                    return false;
                }

                if (flown && (goal != position || await IsAtAsync(position, linked.Token).ConfigureAwait(false)))
                    return true;
            }
            else if (!skipLanding && City is { } city && !StoppedSince(stopMark))
            {
                await RideAsync(token => city.ShortenAsync(position, token), linked.Token).ConfigureAwait(false);
            }

            if (StoppedSince(stopMark))
                return false;
            // The mount is refused for a moment after a talk or a zone change: not a reason to walk all the way.
            var mayRide = !skipLanding && remounts < MaxRemounts;
            var rides = false;
            var arrived = await RunPathAsync(
                    position,
                    skipLanding,
                    linked.Token,
                    mayRide ? async token => rides = await CanRideNowAsync(position, token).ConfigureAwait(false) : null)
                .ConfigureAwait(false);
            if (!rides || StoppedSince(stopMark))
                return arrived;
            remounts++;
            goto rideAgain;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Navigation] Direct navigation failed.");
            return false;
        }
        finally
        {
            if (gateHeld)
                _runGate.Release();
        }
    }

    /// <summary>A trip by the city aethernet, which <see cref="Stop"/> ends. A failure only means that it was not made.</summary>
    internal async Task<bool> RideAsync(Func<CancellationToken, Task<bool>> ride, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _unloadCancellation.Token);
        lock (_sync)
            _ride = stop;
        try
        {
            return await ride(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.Warning($"[City] Aethernet trip not possible, walking: {ex.Message}");
            return false;
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_ride, stop))
                    _ride = null;
            }
        }
    }

    private static readonly TimeSpan MeshLoadTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan MeshPoll = TimeSpan.FromMilliseconds(500);

    private static bool IsMeshLoading(IntegrationStatus status)
        => !status.IsAvailable && status.Detail?.StartsWith("导航网格未就绪，可移动", StringComparison.Ordinal) == true;

    private async Task<Vector3> MeshGoalAsync(Vector3 position, CancellationToken cancellationToken)
    {
        if (await NearestPointAsync(position, 4f, 4f, cancellationToken).ConfigureAwait(false) is not null)
            return position;
        if (await NearestPointAsync(position, 15f, 40f, cancellationToken).ConfigureAwait(false) is not { } near)
            return position;
        _logger.Information($"[Navigation] {position:0.0} is not on the mesh; going to {near:0.0}.");
        return near;
    }

    private const int MaxCruises = 3;

    /// <summary>The long straight part of a flight; false when there is none or it did not get anywhere.</summary>
    private async Task<bool> CruiseAsync(Vector3 goal, CancellationToken cancellationToken)
    {
        if (FlightGame is not { } game || _readPlayerPosition is null)
            return false;
        var (from, plan) = await _framework.Run(
                () => _readPlayerPosition() is { } at && IsFinite(at) ? (at, game.Cruise(at, goal)) : (default, null),
                cancellationToken)
            .ConfigureAwait(false);
        if (plan is not { Count: > 0 })
            return false;
        _logger.Information($"[Navigation] Cruising at {plan[^1].Y:0} to {plan[^1]:0.0} ({Vector3.Distance(from, goal):0} y to go).");
        await _framework.Run(
                () =>
                {
                    if (!game.Read().InFlight)
                        game.Jump();
                    lock (_sync)
                        _ownedNavigation = true;
                    _navigation.Follow(plan, true);
                },
                cancellationToken)
            .ConfigureAwait(false);
        var moved = MonotonicClock.UtcNow;
        var last = from;
        try
        {
            while (MonotonicClock.UtcNow - moved < CruiseStandstill)
            {
                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                var (running, at) = await _framework.Run(() => (_navigation.IsRunning(), _readPlayerPosition()), cancellationToken).ConfigureAwait(false);
                if (at is { } now && Vector3.Distance(now, last) >= 1f)
                {
                    last = now;
                    moved = MonotonicClock.UtcNow;
                    OperationProgress.Touch();
                }

                if (!running && MonotonicClock.UtcNow - moved > TimeSpan.FromMilliseconds(600))
                    break;
            }
        }
        finally
        {
            await StopOwnedAsync().ConfigureAwait(false);
        }

        return Vector3.Distance(from, last) >= Ruri.Core.Travel.FlightCruise.MinDistance / 2;
    }

    private static readonly TimeSpan CruiseStandstill = TimeSpan.FromSeconds(4);
    private const int MaxRemounts = 2;
    private static readonly TimeSpan RemountLook = TimeSpan.FromSeconds(4);

    /// <summary>On foot where the rest of the way could be flown.</summary>
    private async Task<bool> CanRideNowAsync(Vector3 destination, CancellationToken cancellationToken)
    {
        if (FlightGame is not { } game || _readPlayerPosition is null)
            return false;
        var settings = game.ReadSettings();
        var (state, distance) = await _framework.Run(
                () => (game.Read(), HorizontalDistance(_readPlayerPosition(), destination)),
                cancellationToken)
            .ConfigureAwait(false);
        var rides = state is { Mounted: false, CanMount: true }
            && FlightTravelPolicy.Choose(state, settings, distance).Choice == FlightTravelChoice.MountThenFly;
        if (rides)
            _logger.Information($"[Navigation] {distance:0} y left on foot and the mount is ready now; flying the rest.");
        return rides;
    }

    private bool StoppedSince(int mark)
        => Volatile.Read(ref _stopRequests) != mark;

    /// <summary>True once the player is mounted and the trip should fly; false = walk as before.</summary>
    private async Task<bool> PrepareFlightAsync(Vector3 destination, CancellationToken cancellationToken)
    {
        if (FlightGame is not { } game || _readPlayerPosition is null)
            return false;
        try
        {
            var settings = game.ReadSettings();
            var stopMark = Volatile.Read(ref _stopRequests);
            var (state, distance) = await _framework.Run(
                    () => (game.Read(), HorizontalDistance(_readPlayerPosition(), destination)),
                    cancellationToken)
                .ConfigureAwait(false);
            var (choice, why) = FlightTravelPolicy.Choose(state, settings, distance);
            _logger.Debug($"[Navigation] Trip of {distance:0} y to {destination:0.0}: {choice} ({why}).");
            if (choice == FlightTravelChoice.Ground)
                return false;

            var deadline = MonotonicClock.UtcNow + MountTimeout;
            var refusedDeadline = MonotonicClock.UtcNow + MountRefusedTimeout;
            var nextAttempt = DateTime.MinValue;
            var accepted = false;
            while (true)
            {
                if (state.Mounted && !state.Mounting)
                    return true;
                var now = MonotonicClock.UtcNow;
                if (StoppedSince(stopMark) || now >= deadline || (!accepted && !state.Mounting && now >= refusedDeadline))
                {
                    _logger.Information($"[Navigation] Not mounted (accepted={accepted}); walking {distance:0} y instead of flying.");
                    return false;
                }

                var mayTry = now >= nextAttempt && !state.Mounting && state.CanMount;
                (state, var tried) = await _framework.Run(
                        () =>
                        {
                            var sent = mayTry && game.Mount(settings.MountId);
                            return (game.Read(), sent);
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                if (tried)
                {
                    accepted = true;
                    nextAttempt = now + MountRetry;
                    OperationProgress.Report("导航：上坐骑");
                }

                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning($"[Navigation] Flight state unreadable, walking: {ex.Message}");
            return false;
        }
    }

    /// <summary>Gets the player down and off the mount after a flight. False when that did not work (or was stopped).</summary>
    private async Task<bool> LandAsync(int stopMark, CancellationToken cancellationToken)
    {
        if (FlightGame is not { } game)
            return true;
        var deadline = MonotonicClock.UtcNow + LandTimeout;
        var nextAttempt = DateTime.MinValue;
        while (!StoppedSince(stopMark))
        {
            var now = MonotonicClock.UtcNow;
            var attempt = now >= nextAttempt;
            var state = await _framework.Run(
                    () =>
                    {
                        var current = game.Read();
                        if (attempt && (current.Mounted || current.InFlight))
                            game.Dismount();
                        return current;
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (!state.Mounted && !state.InFlight && !state.Mounting)
                return true;
            if (attempt)
                nextAttempt = now + DismountRetry;
            if (now >= deadline)
                return false;
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    private async Task<bool> IsAtAsync(Vector3 destination, CancellationToken cancellationToken)
        => _readPlayerPosition is not null
            && await _framework.Run(_readPlayerPosition, cancellationToken).ConfigureAwait(false) is { } at
            && Vector3.Distance(at, destination) <= FlightEndTolerance;

    private static float HorizontalDistance(Vector3? from, Vector3 to)
        => from is { } at && IsFinite(at)
            ? Vector2.Distance(new Vector2(at.X, at.Z), new Vector2(to.X, to.Z))
            : float.NaN;

    /// <summary>Runs one path and reports whether it arrived. Cancellation propagates; the owned path is stopped.</summary>
    private async Task<bool> RunPathAsync(
        Vector3 position, bool fly, CancellationToken cancellationToken, Func<CancellationToken, Task<bool>>? interrupt = null)
    {
        var dispatched = false;
        var completed = false;
        try
        {
            dispatched = await _framework.Run(
                    () => Dispatch(position, fly),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!dispatched)
                return false;

            OperationProgress.Report(fly ? "导航：飞行前往中" : "导航：寻路移动中");
            var sawBusy = false;
            var startupDeadline = MonotonicClock.UtcNow + StartupTimeout;
            var deadline = MonotonicClock.UtcNow + TravelTimeout;
            Vector3? movementAnchor = null;
            var jumps = 0;
            var lastMovementAt = MonotonicClock.UtcNow;
            var nextLook = MonotonicClock.UtcNow + RemountLook;
            while (MonotonicClock.UtcNow < deadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var busy = await ReadBusyAsync(cancellationToken).ConfigureAwait(false);
                // Navex can be there (or give up) before the first look.
                sawBusy |= busy || _navigation.MoveEnded;
                if (sawBusy && !busy)
                {
                    completed = true;
                    return await ArrivedAsync(position, cancellationToken).ConfigureAwait(false);
                }
                if (!sawBusy && MonotonicClock.UtcNow >= startupDeadline)
                {
                    _logger.Warning(
                        "[Navigation] PathfindAndMoveTo was accepted but no path activity was observed.");
                    return false;
                }

                if (interrupt is not null && busy && MonotonicClock.UtcNow >= nextLook)
                {
                    nextLook = MonotonicClock.UtcNow + RemountLook;
                    if (await interrupt(cancellationToken).ConfigureAwait(false))
                        return false;
                }

                if (busy && _readPlayerPosition is not null)
                {
                    var observedPosition = await _framework.Run(_readPlayerPosition, cancellationToken)
                        .ConfigureAwait(false);
                    if (observedPosition is { } current && IsFinite(current))
                    {
                        if (movementAnchor is not { } anchor
                            || Vector3.DistanceSquared(anchor, current) >= MovementEpsilonSquared)
                        {
                            movementAnchor = current;
                            lastMovementAt = MonotonicClock.UtcNow;
                            jumps = 0;
                            OperationProgress.Touch();
                        }
                        else if (!fly && jumps < MaxJumps && FlightGame is { } jumper
                                 && MonotonicClock.UtcNow - lastMovementAt >= JumpAfter * (jumps + 1)
                                 && await _framework.Run(() => _navigation.IsRunning(), cancellationToken).ConfigureAwait(false))
                        {
                            // Held up by a low step (2026-11-24): the search takes it for walkable.
                            jumps++;
                            _logger.Information($"[Navigation] No movement near {current}; jump {jumps}.");
                            await _framework.Run(jumper.Jump, cancellationToken).ConfigureAwait(false);
                        }
                        else if (!fly && jumps >= MaxJumps && MonotonicClock.UtcNow - lastMovementAt >= JumpAfter * (MaxJumps + 2))
                        {
                            _logger.Warning($"[Navigation] Still held up near {current} after {jumps} jumps; stopping the owned path as stuck.");
                            return false;
                        }
                        else if (MonotonicClock.UtcNow - lastMovementAt >= _noMovementTimeout)
                        {
                            _logger.Warning(
                                $"[Navigation] Path is running but the player has not moved for "
                                + $"{_noMovementTimeout.TotalSeconds:0} seconds near {current}; "
                                + "stopping the owned path as stuck.");
                            return false;
                        }
                    }
                }

                await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            }

            _logger.Warning("[Navigation] Navigation timed out before an idle boundary was observed.");
            return false;
        }
        finally
        {
            if (dispatched && !completed)
                await StopOwnedAsync().ConfigureAwait(false);
            else if (completed)
            {
                lock (_sync)
                    _ownedNavigation = false;
            }
        }
    }

    /// <summary>True when the player ended near <paramref name="destination"/> (or no position reader is wired).</summary>
    private async Task<bool> ArrivedAsync(Vector3 destination, CancellationToken cancellationToken)
    {
        if (_readPlayerPosition is null)
            return true;
        var current = await _framework.Run(_readPlayerPosition, cancellationToken).ConfigureAwait(false);
        if (current is not { } at || !IsFinite(at))
        {
            _logger.Warning("[Navigation] Path finished but the player position could not be read; not treating it as arrival.");
            return false;
        }

        var distance = Vector2.Distance(new Vector2(at.X, at.Z), new Vector2(destination.X, destination.Z));
        if (distance <= ArrivalTolerance)
            return true;
        _logger.Warning(
            $"[Navigation] Path finished {distance:0.0}y short of {destination} (player at {at}); "
            + "path finding most likely failed. Not treating it as arrival.");
        return false;
    }

    public Task<bool> TravelToArea(
        string areaName,
        Vector3 position,
        bool skipLanding = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        // The pathfinding plugin cannot change territory. LifestreamIpcNavigator owns this operation.
        _logger.Warning($"[Navigation] Cross-area navigation requires Lifestream ({areaName}).");
        return Task.FromResult(false);
    }

    public void Stop()
    {
        Interlocked.Increment(ref _stopRequests);
        CancellationTokenSource? ride;
        lock (_sync)
            ride = _ride;
        try
        {
            ride?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The trip just ended.
        }

        _ = StopOwnedAsync();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _unloadCancellation.Cancel();
            Volatile.Write(
                ref _status,
                IntegrationStatus.Unavailable(
                    _status.IntegrationName,
                    "寻路插件连接已关闭。",
                    _status.Version));
        }
        // The run gate and the unload token source are deliberately not disposed: a run that is
        // still unwinding after unload must be able to Release() the gate and observe the
        // cancelled token (OperationCanceledException), not hit ObjectDisposedException. Neither
        // holds an unmanaged handle here (no AvailableWaitHandle, no CancelAfter timer).
    }

    private bool Dispatch(Vector3 position, bool skipLanding)
    {
        ThrowIfDisposed();
        if (!_navigation.IsReady() || !_navigation.MovementAllowed())
            return false;
        if (_navigation.IsRunning() || _navigation.PathfindInProgress())
            return false;

        var accepted = _navigation.MoveTo(position, skipLanding);
        if (accepted)
        {
            lock (_sync)
                _ownedNavigation = true;
        }
        return accepted;
    }

    private async Task<bool> ReadBusyAsync(CancellationToken cancellationToken)
        => await _framework.Run(
                () =>
                {
                    ThrowIfDisposed();
                    return _navigation.IsRunning() || _navigation.PathfindInProgress();
                },
                cancellationToken)
            .ConfigureAwait(false);

    private async Task StopOwnedAsync()
    {
        bool owned;
        lock (_sync)
            owned = _ownedNavigation;
        if (!owned)
            return;
        using var stopCancellation = new CancellationTokenSource(StopTimeout);

        try
        {
            await _framework.Run(
                    () =>
                    {
                        if (!_disposed)
                            _navigation.Stop();
                    },
                    stopCancellation.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Navigation] Failed to stop the owned path.");
        }
        finally
        {
            lock (_sync)
                _ownedNavigation = false;
        }
    }

    private static bool IsFinite(Vector3 position)
        => float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);

    private void ThrowIfDisposed()
    {
        lock (_sync)
            ThrowIfDisposedLocked();
    }

    private void ThrowIfDisposedLocked()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(VnavmeshIpcNavigator));
    }

    private IntegrationStatus PublishStatus(IntegrationStatus status)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                status = IntegrationStatus.Unavailable(
                    _status.IntegrationName,
                    "寻路插件连接已关闭。",
                    status.Version ?? _status.Version);
            }

            Volatile.Write(ref _status, status);
            return status;
        }
    }
}
