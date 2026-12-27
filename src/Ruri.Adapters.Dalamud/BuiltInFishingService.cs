using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;
using Ruri.Fishing;

namespace Ruri.Adapters.Dalamud;

/// <summary>Ruri's built-in fisher as the service sees it. Every member runs on the framework thread.</summary>
internal interface IBuiltInFisher : IDisposable
{
    /// <summary>Null when the fisher can run on this client build.</summary>
    string? UnavailableReason { get; }

    bool IsRunning { get; }
    string Status { get; }
    string? Fault { get; }
    int TargetCatches { get; }

    bool TryStart(FishingPlan plan, out string detail);

    /// <summary>Ends a fishing run (reel in, quit) and any gig session.</summary>
    void RequestStop();

    bool IsSpearfishingWindowOpen { get; }
    bool IsGigging { get; }

    /// <summary>Every loaded gathering point (shadow points are gathering points).</summary>
    IReadOnlyList<SpearNode> ReadSpearfishNodes();

    /// <summary>Selects and interacts with a shadow point. Null when sent, else why not (Chinese).</summary>
    string? InteractWithNode(ulong objectId, float maxDistance, SpearInteraction how);

    /// <summary>Player, equipment, target and UI state for opening shadow points.</summary>
    SpearState ReadSpearState();

    /// <summary>Starts/stops collecting the game's log messages and error toasts.</summary>
    void WatchSpearMessages(bool on);

    /// <summary>Messages collected since the last call.</summary>
    IReadOnlyList<SpearMessage> TakeSpearMessages();

    /// <summary>The player is under water.</summary>
    bool IsDiving { get; }

    void StartGig(SpearfishTarget target, FishingActionSettings settings);

    bool IsInOceanFishing { get; }

    /// <summary>Player world position, or null when not loaded.</summary>
    Vector3? PlayerPosition { get; }

    /// <summary>Nearest walkable navmesh point within the box, or null (vnavmesh missing or nothing there).</summary>
    Vector3? NearestMeshPoint(Vector3 position, float horizontal, float vertical);

    /// <summary>Player facing in radians, or null when not loaded.</summary>
    float? PlayerRotation { get; }

    /// <summary>On a mount (or getting on/off one); casting is refused while mounted.</summary>
    bool IsMounted { get; }

    /// <summary>Sends the dismount general action once.</summary>
    void Dismount();

    /// <summary>Getting on or off a mount right now (the mount flag alone is not settled yet).</summary>
    bool IsMountAnimating { get; }

    /// <summary>Calls <paramref name="mountId"/> (0 = mount roulette) once; false when the game refuses.</summary>
    bool Mount(uint mountId);

    /// <summary>The current zone allows flying for this character (aether currents complete).</summary>
    bool CanFlyHere { get; }

    /// <summary>Turns the player to <paramref name="rotation"/> radians.</summary>
    void Face(float rotation);

    /// <summary>The game would accept Cast right now (action status 0): on foot, at water, spot not blocked.</summary>
    bool CanCast { get; }
}

/// <summary>
/// Position help for the fishing workflow: turns a fishing spot's map marker (centre of the
/// water, height unknown) into a reachable shore point and confirms the player got there.
/// </summary>
public interface IFishingPositionService
{
    Task<Vector3?> ResolveStandPointAsync(Vector3 marker, float radius, CancellationToken cancellationToken = default);

    Task<Vector3?> GetPlayerPositionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the player ready to fish where they stand: off the mount, facing
    /// <paramref name="rotation"/> when given, and (line fishing) able to cast. Returns null when
    /// ready, otherwise why not.
    /// </summary>
    Task<string?> PrepareToFishAsync(uint itemId, float? rotation, CancellationToken cancellationToken = default);

    /// <summary>
    /// What certainly stops this fish on the current character before travelling (spearfishing not
    /// unlocked, no 渔叉 equipped), in Chinese; null when nothing is known to. Call after the job switch.
    /// </summary>
    Task<string?> FindBlockerAsync(uint itemId, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    /// <summary>Recorded shadow positions of the spot the next spearfishing run is for (empty: unknown).</summary>
    void SetSpearPositions(IReadOnlyList<Vector3> positions)
    {
    }

    /// <summary>Positions of the points speared since the last call, in order.</summary>
    IReadOnlyList<Vector3> TakeSpearedPositions() => [];

    /// <summary>Remembers the player's current position and facing as a working stand point for the spot.</summary>
    Task RememberStandPointAsync(uint spotId, CancellationToken cancellationToken = default);

    /// <summary>Baits the fishing method for <paramref name="itemId"/> uses (preset baits first); empty when it has no preset.</summary>
    IReadOnlyList<uint> PlanBaits(uint itemId);

    /// <summary>
    /// Moves to <paramref name="target"/> the way gathering does: mounts for long trips, flies
    /// where the zone allows it, otherwise walks. True when the navigator reported arrival.
    /// </summary>
    Task<bool> MoveToAsync(Vector3 target, CancellationToken cancellationToken = default);
}

/// <summary>Fishing where the player stands, with a plan of the caller's.</summary>
public interface IInPlaceFishingService
{
    /// <summary>Catch facts of a fish; null when it is in no fish guide.</summary>
    Task<FishProfile?> GetProfileAsync(uint itemId, CancellationToken cancellationToken = default);

    /// <summary>Off the mount and facing water: turns around until the game would accept a cast. Null when ready, else why not (Chinese).</summary>
    Task<string?> FaceWaterAsync(CancellationToken cancellationToken = default);

    /// <summary>Fishes until stopped (<see cref="IExternalFishingService.StopAsync"/>), cancelled or out of time.</summary>
    Task<ExternalRunResult> FishPlanAsync(
        Func<FishingActionSettings, Func<uint, FishProfile?>, FishingPlan> plan, TimeSpan timeout, CancellationToken cancellationToken = default);
}

/// <summary>Catch facts by item id. Framework thread.</summary>
internal interface IFishProfileSource
{
    bool TryGet(uint itemId, out FishProfile? profile, out string detail);
}

/// <summary>
/// Fishes at the current spot with Ruri's built-in fisher. Navigation, bait purchase and inventory verification stay in
/// <see cref="FishingAutomationService"/>; this service only reports transport state.
/// </summary>
public sealed class BuiltInFishingService : IExternalFishingService, IFishingPositionService, IInPlaceFishingService
{
    private const string IntegrationName = "钓鱼";
    private static readonly TimeSpan RunTimeout = TimeSpan.FromHours(2);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan NodeRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan NodeLogInterval = TimeSpan.FromSeconds(10);
    private const float NodeSearchRadius = 80f;

    /// <summary>The spot's own points are followed as far as the client loads them (about 150 yalms).</summary>
    private const float SpotSearchRadius = 250f;
    private const float StandSearchHeight = 150f;
    private const float InteractDistance = 6f;
    private static readonly TimeSpan DismountTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan DismountRetry = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan FaceSettleDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CastReadyTimeout = TimeSpan.FromSeconds(3);

    private readonly IFramework _framework;
    private readonly ILogger _logger;
    private readonly IBuiltInFisher _fisher;
    private readonly IFishProfileSource? _profiles;
    private readonly Func<FishingActionSettings> _settings;
    private readonly INavigator? _navigator;
    private readonly Action<uint, Vector3, float>? _learnStandPoint;
    private readonly Func<GatheringSettings>? _movement;
    private static readonly TimeSpan MountTimeout = TimeSpan.FromSeconds(6);

    /// <summary>Pause after turning before the cast check (the client applies the new facing next frame).</summary>
    internal TimeSpan FaceDelay { get; init; } = FaceSettleDelay;

    /// <summary>
    /// How long to look for a shadow point before ending the stop: covers objects still loading
    /// after arrival and the moment a spent point needs to come up elsewhere. The workflow then
    /// moves on to the spot's other positions.
    /// </summary>
    internal TimeSpan NoNodeTimeout { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>The same after a point was used: whatever else is up is loaded already.</summary>
    internal TimeSpan NextNodeTimeout { get; init; } = TimeSpan.FromSeconds(3);

    private readonly object _spearSync = new();
    private IReadOnlyList<Vector3> _spearPositions = [];
    private readonly List<Vector3> _speared = [];

    public void SetSpearPositions(IReadOnlyList<Vector3> positions)
    {
        lock (_spearSync)
        {
            _spearPositions = positions ?? [];
            _speared.Clear();
        }
    }

    public IReadOnlyList<Vector3> TakeSpearedPositions()
    {
        lock (_spearSync)
        {
            var taken = _speared.ToArray();
            _speared.Clear();
            return taken;
        }
    }

    /// <summary>How long the spearfishing window may take to open after interacting.</summary>
    internal TimeSpan WindowOpenTimeout { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>How long the player may need to stand still and free before interacting.</summary>
    internal TimeSpan SettleTimeout { get; init; } = TimeSpan.FromSeconds(6);

    /// <summary>How long freshly changed equipment may take to show an off-hand tool.</summary>
    internal TimeSpan GearSettleTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Pause after the window closes before moving on (the player is still held a moment).</summary>
    internal TimeSpan SpearSettleDelay { get; init; } = TimeSpan.FromSeconds(1);

    private CancellationTokenSource? _spearCancellation;
    private int _spearActive;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly CancellationTokenSource _unloadCancellation = new();
    private IntegrationStatus _status = IntegrationStatus.Unavailable(IntegrationName, "尚未检测钓鱼。");
    private int _disposed;

    internal BuiltInFishingService(
        IFramework framework,
        ILogger logger,
        IBuiltInFisher fisher,
        IFishProfileSource? profiles,
        Func<FishingActionSettings> settings,
        INavigator? navigator = null,
        Action<uint, Vector3, float>? learnStandPoint = null,
        Func<GatheringSettings>? movement = null)
    {
        _learnStandPoint = learnStandPoint;
        _movement = movement;
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _fisher = fisher ?? throw new ArgumentNullException(nameof(fisher));
        _profiles = profiles;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _navigator = navigator;
    }

    public IntegrationStatus GetStatus() => Volatile.Read(ref _status);

    // In-place fishing for callers that position the player themselves (cosmic missions).
    // Framework thread only; the caller owns the stop decision.
    public string? InPlaceUnavailableReason => _fisher.UnavailableReason;
    public bool InPlaceIsRunning => _fisher.IsRunning;
    public string InPlaceStatus => _fisher.Status;
    public string? InPlaceFault => _fisher.Fault;
    public FishingActionSettings InPlaceSettings => _settings();

    public (bool Started, string Detail) TryStartInPlace(FishingPlan plan)
    {
        if (_fisher.IsRunning || _fisher.IsGigging || Volatile.Read(ref _spearActive) != 0)
            return (false, "钓鱼正在被其他任务使用。");
        var ok = _fisher.TryStart(plan, out var detail);
        return (ok, detail);
    }

    public void RequestStopInPlace() => _fisher.RequestStop();

    public async Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        try
        {
            var status = await _framework.Run(
                    () => _fisher.UnavailableReason is { } reason
                        ? IntegrationStatus.Unavailable(IntegrationName, reason)
                        : IntegrationStatus.Available(
                            IntegrationName,
                            _fisher.IsRunning,
                            detail: _profiles == null ? "就绪（无鱼类数据，按咬钩一律提竿）" : "就绪"),
                    cancellationToken)
                .ConfigureAwait(false);
            return Publish(status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[BuiltInFishing] Probe failed.");
            return Publish(IntegrationStatus.Unavailable(IntegrationName, $"钓鱼检测失败：{ex.GetType().Name}: {ex.Message}"));
        }
    }

    public Task<ExternalRunResult> ExecuteFishingAsync(
        uint itemId,
        int quantity,
        FishingExecutionOptions options,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (itemId == 0 || quantity <= 0)
            return Task.FromResult(ExternalRunResult.Rejected("钓鱼需要有效的鱼和数量。"));
        ArgumentNullException.ThrowIfNull(options);
        var settings = _settings();
        if (options.HookActionOverride != 0)
            settings = settings with { HookActionOverride = options.HookActionOverride };
        return RunAsync(
            settings,
            () =>
            {
                if (TryGetSpearfish(itemId, out var spear, out var spearDetail))
                {
                    return _navigator == null
                        ? (false, "刺鱼需要寻路插件（Navex 或 vnavmesh），当前不可用。", null)
                        : (true, spearDetail, spear);
                }

                if (!TryPlan(itemId, options, settings, out var plan, out var planDetail))
                    return (false, planDetail, null);
                return _fisher.TryStart(plan!, out var startDetail)
                    ? (true, $"{planDetail}；{startDetail}", (SpearfishTarget?)null)
                    : (false, startDetail, null);
            },
            options.Timeout.GetValueOrDefault(RunTimeout),
            cancellationToken);
    }

    public Task<FishProfile?> GetProfileAsync(uint itemId, CancellationToken cancellationToken = default)
        => _framework.Run(() => _profiles != null && _profiles.TryGet(itemId, out var profile, out _) ? profile : null, cancellationToken);

    public async Task<string?> FaceWaterAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!await DismountAsync(cancellationToken).ConfigureAwait(false))
            return "下不了坐骑，没法抛竿。";
        // Landing from a mount or ending a walk refuses the cast for a moment: no turning around for that.
        if (await WaitCanCastAsync(CastReadyTimeout, cancellationToken).ConfigureAwait(false))
            return null;
        var rotation = await _framework.Run(() => _fisher.PlayerRotation, cancellationToken).ConfigureAwait(false) ?? 0f;
        foreach (var facing in FishingFacings.Around(rotation).Skip(1))
        {
            await _framework.Run(() => _fisher.Face(facing), cancellationToken).ConfigureAwait(false);
            if (await WaitCanCastAsync(FaceDelay, cancellationToken).ConfigureAwait(false))
            {
                _logger.Information($"[BuiltInFishing] Water found facing {facing:0.00} (was {rotation:0.00}).");
                return null;
            }
        }

        await _framework.Run(() => _fisher.Face(rotation), cancellationToken).ConfigureAwait(false);
        return "这里抛不了竿（四周没有水面，或钓场正在警惕）";
    }

    public Task<ExternalRunResult> FishPlanAsync(
        Func<FishingActionSettings, Func<uint, FishProfile?>, FishingPlan> plan, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ThrowIfDisposed();
        var settings = _settings();
        return RunAsync(
            settings,
            () =>
            {
                var built = plan(settings, id => _profiles != null && _profiles.TryGet(id, out var profile, out _) ? profile : null);
                return _fisher.TryStart(built, out var detail)
                    ? (true, $"{DescribePlan(built)}；{detail}", (SpearfishTarget?)null)
                    : (false, detail, null);
            },
            timeout,
            cancellationToken);
    }

    private async Task<bool> WaitCanCastAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + limit;
        while (true)
        {
            if (await _framework.Run(() => _fisher.CanCast, cancellationToken).ConfigureAwait(false))
                return true;
            if (MonotonicClock.UtcNow >= deadline)
                return false;
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <param name="start">Starts the fisher (or names a spearfish) on the framework thread.</param>
    private async Task<ExternalRunResult> RunAsync(
        FishingActionSettings settings,
        Func<(bool Accepted, string Detail, SpearfishTarget? Spear)> start,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _unloadCancellation.Token);
        var gateHeld = false;
        var started = false;
        try
        {
            await _runGate.WaitAsync(linked.Token).ConfigureAwait(false);
            gateHeld = true;

            var (accepted, detail, spearTarget) = await _framework.Run(
                    () =>
                    {
                        ThrowIfDisposed();
                        if (_fisher.UnavailableReason is { } reason)
                            return (false, reason, (SpearfishTarget?)null);
                        if (_fisher.IsRunning || _fisher.IsGigging)
                            return (false, "钓鱼已在运行。", null);
                        return start();
                    },
                    linked.Token)
                .ConfigureAwait(false);
            if (!accepted)
                return ExternalRunResult.Rejected(detail);

            started = true;
            _logger.Information($"[BuiltInFishing] {detail}");

            if (timeout <= TimeSpan.Zero)
                timeout = RunTimeout;
            if (spearTarget is { } target)
                return await SpearfishAsync(target, settings, timeout, linked.Token).ConfigureAwait(false);

            var deadline = MonotonicClock.UtcNow + timeout;
            string? shownStatus = null;
            while (MonotonicClock.UtcNow < deadline)
            {
                await Task.Delay(PollInterval, linked.Token).ConfigureAwait(false);
                var (running, fault, catches, status) = await _framework.Run(
                        () => (_fisher.IsRunning, _fisher.Fault, _fisher.TargetCatches, _fisher.Status),
                        linked.Token)
                    .ConfigureAwait(false);
                // Show what the fisher is doing (waiting for a window, GP, a refused step …)
                // in the task overlay, not only in the log.
                if (running && status != shownStatus)
                {
                    shownStatus = status;
                    Ruri.Core.Execution.OperationProgress.Report($"钓鱼：{status}");
                }

                if (running)
                    continue;

                // Stopped on request (the workflow saw enough fish) or ended on its own.
                return fault == null
                    ? ExternalRunResult.Completed($"钓鱼已停止，本次钓到目标 {catches} 条。")
                    : ExternalRunResult.Indeterminate($"钓鱼停止：{fault}（本次钓到目标 {catches} 条）");
            }

            await StopAsync(CancellationToken.None).ConfigureAwait(false);
            return ExternalRunResult.Indeterminate("钓鱼在超时前没有结束，已停止。");
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            if (!started)
                return ExternalRunResult.Cancelled("钓鱼在开始前被取消。");
            var stop = await StopAsync(CancellationToken.None).ConfigureAwait(false);
            return stop.Disposition == ExternalRunDisposition.Cancelled
                ? stop
                : ExternalRunResult.Indeterminate($"钓鱼已取消，但未确认收竿：{stop.Detail}");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[BuiltInFishing] Fishing failed.");
            if (started)
                await StopAsync(CancellationToken.None).ConfigureAwait(false);
            return started
                ? ExternalRunResult.Indeterminate($"钓鱼异常：{ex.GetType().Name}: {ex.Message}")
                : ExternalRunResult.Rejected($"钓鱼启动失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (gateHeld)
                _runGate.Release();
        }
    }

    /// <summary>True while the player is on the ocean fishing boat (fish in place, no travel or bait purchase).</summary>
    public Task<bool> IsInOceanFishingAsync(CancellationToken cancellationToken = default)
        => Volatile.Read(ref _disposed) != 0
            ? Task.FromResult(false)
            : _framework.Run(() => _fisher.IsInOceanFishing, cancellationToken);

    /// <summary>
    /// Nearest walkable point to a spot marker, searched in growing boxes around it. The marker
    /// is the middle of the water, so the nearest mesh point is the shore. The player must
    /// already be in the spot's zone (the navmesh only covers the loaded zone).
    /// </summary>
    public Task<Vector3?> ResolveStandPointAsync(Vector3 marker, float radius, CancellationToken cancellationToken = default)
        => _framework.Run(
            () =>
            {
                var centreY = _fisher.PlayerPosition?.Y ?? marker.Y;
                var probe = new Vector3(marker.X, centreY, marker.Z);
                foreach (var horizontal in new[] { Math.Max(10f, radius), Math.Max(30f, radius * 2f), 80f })
                {
                    if (_fisher.NearestMeshPoint(probe, horizontal, StandSearchHeight) is { } point)
                        return (Vector3?)point;
                }

                return null;
            },
            cancellationToken);

    public Task<Vector3?> GetPlayerPositionAsync(CancellationToken cancellationToken = default)
        => _framework.Run(() => _fisher.PlayerPosition, cancellationToken);

    public async Task<string?> PrepareToFishAsync(uint itemId, float? rotation, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!await DismountAsync(cancellationToken).ConfigureAwait(false))
            return "下不了坐骑，没法抛竿。";

        // Spearfishing walks to shadow nodes on its own; only line fishing needs the shore check.
        var spear = await _framework.Run(() => TryGetSpearfish(itemId, out _, out _), cancellationToken).ConfigureAwait(false);
        if (spear)
            return null;

        if (rotation is { } facing && float.IsFinite(facing))
        {
            await _framework.Run(() => _fisher.Face(facing), cancellationToken).ConfigureAwait(false);
            await Task.Delay(FaceDelay, cancellationToken).ConfigureAwait(false);
        }

        var deadline = MonotonicClock.UtcNow + CastReadyTimeout;
        while (true)
        {
            if (await _framework.Run(() => _fisher.CanCast, cancellationToken).ConfigureAwait(false))
                return null;
            if (MonotonicClock.UtcNow >= deadline)
                return "这里抛不了竿（不在水边，或钓场正在警惕）。";
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<string?> FindBlockerAsync(uint itemId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        // The gearset may still be going on: only an answer that stays is believed.
        var deadline = MonotonicClock.UtcNow + GearSettleTimeout;
        while (true)
        {
            var (spear, state) = await _framework.Run(
                    () => TryGetSpearfish(itemId, out _, out _) ? (true, _fisher.ReadSpearState()) : (false, new SpearState()),
                    cancellationToken)
                .ConfigureAwait(false);
            if (!spear)
                return null;
            var blocker = SpearOpening.Blocker(state);
            if (blocker is null || MonotonicClock.UtcNow >= deadline)
            {
                _logger.Information(
                    $"[Spearfish] Check: job {state.ClassJobId} lv{state.Level}, off-hand {state.OffHandItemId?.ToString() ?? "unreadable"}, "
                    + $"quest {state.SpearfishingUnlocked?.ToString() ?? "unreadable"}; {blocker ?? "ok"}.");
                return blocker;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>No baits of its own: the plan follows the fish catalog, whose baits the caller already stocks.</summary>
    public IReadOnlyList<uint> PlanBaits(uint itemId) => [];

    public Task RememberStandPointAsync(uint spotId, CancellationToken cancellationToken = default)
    {
        if (_learnStandPoint == null || spotId == 0 || Volatile.Read(ref _disposed) != 0)
            return Task.CompletedTask;
        return _framework.Run(
            () =>
            {
                if (_fisher.PlayerPosition is { } position && _fisher.PlayerRotation is { } rotation)
                    _learnStandPoint(spotId, position, rotation);
            },
            cancellationToken);
    }

    public async Task<bool> MoveToAsync(Vector3 target, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_navigator == null)
            return false;

        var movement = ReadMovementSettings();
        var (distance, mounted, canFly) = await _framework.Run(
                () => (_fisher.PlayerPosition is { } p ? Vector2.Distance(new Vector2(p.X, p.Z), new Vector2(target.X, target.Z)) : float.MaxValue,
                    _fisher.IsMounted,
                    _fisher.CanFlyHere),
                cancellationToken)
            .ConfigureAwait(false);
        var longTrip = distance > movement.MountDistance;
        if (longTrip && !mounted)
            mounted = await MountAsync(movement.MountId, cancellationToken).ConfigureAwait(false);

        // vnavmesh's second PathfindAndMoveTo argument (INavigator's skipLanding) means "fly".
        var fly = mounted && longTrip && movement.UseFlight && canFly;
        _logger.Information(
            $"[BuiltInFishing] Moving {distance:0}y to {target:0.0}: {(fly ? "flying" : mounted ? "riding" : "on foot")}.");
        return await _navigator.TravelTo(target, skipLanding: fly, cancellationToken).ConfigureAwait(false);
    }

    private GatheringSettings ReadMovementSettings()
    {
        try
        {
            return _movement?.Invoke() ?? new GatheringSettings();
        }
        catch (Exception ex)
        {
            _logger.Warning($"[BuiltInFishing] Could not read the movement settings: {ex.Message}");
            return new GatheringSettings();
        }
    }

    private async Task<bool> MountAsync(uint mountId, CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + MountTimeout;
        var nextAttempt = MonotonicClock.UtcNow;
        while (MonotonicClock.UtcNow < deadline)
        {
            var (mounted, animating) = await _framework.Run(() => (_fisher.IsMounted, _fisher.IsMountAnimating), cancellationToken)
                .ConfigureAwait(false);
            if (mounted && !animating)
                return true;
            if (!mounted && MonotonicClock.UtcNow >= nextAttempt)
            {
                nextAttempt = MonotonicClock.UtcNow + DismountRetry;
                await _framework.Run(() => _fisher.Mount(mountId), cancellationToken).ConfigureAwait(false);
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        _logger.Warning("[BuiltInFishing] Could not mount; going on foot.");
        return false;
    }

    private async Task<bool> DismountAsync(CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + DismountTimeout;
        var nextAttempt = MonotonicClock.UtcNow;
        while (await _framework.Run(() => _fisher.IsMounted, cancellationToken).ConfigureAwait(false))
        {
            if (MonotonicClock.UtcNow >= deadline)
                return false;
            if (MonotonicClock.UtcNow >= nextAttempt)
            {
                nextAttempt = MonotonicClock.UtcNow + DismountRetry;
                await _framework.Run(() => _fisher.Dismount(), cancellationToken).ConfigureAwait(false);
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    public async Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return ExternalRunResult.Cancelled("钓鱼已释放。");

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(StopTimeout);
        try
        {
            // A spearfishing loop moves between nodes outside the engine; cancel it first.
            try
            {
                Volatile.Read(ref _spearCancellation)?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The loop already finished.
            }

            var running = await _framework.Run(
                    () =>
                    {
                        _fisher.RequestStop();
                        return _fisher.IsRunning;
                    },
                    stop.Token)
                .ConfigureAwait(false);
            while (running || Volatile.Read(ref _spearActive) != 0)
            {
                await Task.Delay(PollInterval, stop.Token).ConfigureAwait(false);
                running = await _framework.Run(() => _fisher.IsRunning, stop.Token).ConfigureAwait(false);
            }

            return ExternalRunResult.Cancelled("钓鱼已收竿。");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return ExternalRunResult.Indeterminate("钓鱼停止请求已发出，但未确认收竿。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[BuiltInFishing] Stop failed.");
            return ExternalRunResult.Indeterminate($"钓鱼停止失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _unloadCancellation.Cancel();
        Volatile.Write(ref _status, IntegrationStatus.Unavailable(IntegrationName, "已释放。"));
        _fisher.Dispose();
        // The gate and unload token stay undisposed so a run still unwinding can release them.
    }

    /// <summary>True when the catalog marks <paramref name="itemId"/> as a spearfish; framework thread.</summary>
    internal bool TryGetSpearfish(uint itemId, out SpearfishTarget target, out string detail)
    {
        target = default;
        detail = string.Empty;
        if (_profiles == null || !_profiles.TryGet(itemId, out var profile, out _) || profile is not { IsSpearfish: true })
            return false;

        target = new SpearfishTarget(profile.SpearfishSize, profile.SpearfishSpeed);
        detail = target.Size == 0 && target.Speed == 0
            ? $"刺鱼：{profile.Name}（没有鱼影大小/速度数据，见鱼影就刺）"
            : $"刺鱼：{profile.Name}（鱼影大小 {target.Size}，速度 {target.Speed}）";
        return true;
    }

    /// <summary>
    /// Spearfishing around the current position: go to the nearest shadow point (under water with
    /// a 3D path), open it, spear the matching shadows until the window closes, then the next one.
    /// Runs until stopped (the workflow sees enough fish in the bags), no point is up for
    /// <see cref="NoNodeTimeout"/>, or every point that is up refused to open.
    /// </summary>
    private async Task<ExternalRunResult> SpearfishAsync(SpearfishTarget target, FishingActionSettings settings, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var spear = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Volatile.Write(ref _spearCancellation, spear);
        Interlocked.Exchange(ref _spearActive, 1);
        var book = new SpearNodeBook();
        SpearSpotFilter filter;
        lock (_spearSync)
            filter = new SpearSpotFilter(_spearPositions);
        await _framework.Run(() => _fisher.WatchSpearMessages(true), spear.Token).ConfigureAwait(false);
        var deadline = MonotonicClock.UtcNow + timeout;
        var lastNodeSeen = MonotonicClock.UtcNow;
        var nextNodeLog = MonotonicClock.UtcNow;
        var sessions = 0;
        try
        {
            while (MonotonicClock.UtcNow < deadline)
            {
                spear.Token.ThrowIfCancellationRequested();

                var (loaded, player, diving) = await _framework.Run(
                        () => (_fisher.ReadSpearfishNodes(), _fisher.PlayerPosition, _fisher.IsDiving),
                        spear.Token)
                    .ConfigureAwait(false);
                var origin = player ?? default;
                var node = default(SpearNode);
                var exhausted = false;
                var nodes = filter.Apply(loaded, origin, NodeSearchRadius);
                var found = player is not null
                    && book.TryPick(nodes, origin, SpotSearchRadius, Environment.TickCount64, out node, out exhausted);
                if (found || MonotonicClock.UtcNow >= nextNodeLog)
                {
                    nextNodeLog = MonotonicClock.UtcNow + NodeLogInterval;
                    _logger.Information(
                        $"[Spearfish] {(found ? $"Next point {node.BaseId}@{node.Position:0.0}" : $"No point of the spot is up")}; "
                        + $"player {(player is null ? "not readable" : $"{origin:0.0}")}{(diving ? " diving" : string.Empty)}; {book.Describe(nodes, origin)} ({loaded.Count} of all kinds).");
                }

                if (!found)
                {
                    if (exhausted)
                        return ExternalRunResult.Indeterminate(book.LastRefused
                            ? SpearfishReport.Refused(book.LastFailure ?? "原因未知", sessions)
                            : SpearfishReport.NotOpened(book.LastFailure ?? "原因未知", sessions));
                    if (MonotonicClock.UtcNow - lastNodeSeen > (sessions > 0 ? NextNodeTimeout : NoNodeTimeout))
                        return ExternalRunResult.Indeterminate(SpearfishReport.NoneFound(NodeSearchRadius, sessions));
                    await Task.Delay(NodeRetryDelay, spear.Token).ConfigureAwait(false);
                    continue;
                }

                var opened = await OpenNodeAsync(node, spear.Token).ConfigureAwait(false);
                if (opened.Result != SpearOpenResult.Opened)
                {
                    spear.Token.ThrowIfCancellationRequested();
                    _logger.Warning($"[Spearfish] Point {node.BaseId}@{node.Position:0.0} not opened ({opened.Result}): {opened.Reason}");
                    // The game said why: no point and no other position would change that.
                    if (opened.Result == SpearOpenResult.Fatal)
                        return ExternalRunResult.Indeterminate($"刺鱼停止：{opened.Reason}（已刺 {sessions} 个鱼影点）。");
                    if (opened.Result == SpearOpenResult.Refused)
                        book.GiveUp(node.Id, opened.Reason);
                    else
                        book.Failed(node.Id, Environment.TickCount64, opened.Reason);
                    lastNodeSeen = MonotonicClock.UtcNow;
                    continue;
                }

                sessions++;
                _logger.Information($"[Spearfish] Window open at {node.BaseId}@{node.Position:0.0} (point {sessions}).");
                Ruri.Core.Execution.OperationProgress.Report($"刺鱼：第 {sessions} 个鱼影点");
                await _framework.Run(() => _fisher.StartGig(target, settings), spear.Token).ConfigureAwait(false);
                while (await _framework.Run(() => _fisher.IsGigging, spear.Token).ConfigureAwait(false))
                    await Task.Delay(PollInterval, spear.Token).ConfigureAwait(false);
                book.Spent(node.Id);
                filter.Opened(node.BaseId);
                lock (_spearSync)
                    _speared.Add(node.Position);
                await Task.Delay(SpearSettleDelay, spear.Token).ConfigureAwait(false);
                lastNodeSeen = MonotonicClock.UtcNow;
            }

            return ExternalRunResult.Indeterminate("刺鱼在超时前没有结束，已停止。");
        }
        catch (OperationCanceledException) when (spear.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // StopAsync: the workflow has what it needs.
            return ExternalRunResult.Completed($"刺鱼已停止，共刺 {sessions} 个鱼影点。");
        }
        finally
        {
            Volatile.Write(ref _spearCancellation, null);
            try
            {
                await _framework.Run(
                        () =>
                        {
                            _fisher.RequestStop();
                            _fisher.WatchSpearMessages(false);
                        },
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Warning($"[BuiltInFishing] Gig cleanup failed: {ex.Message}");
            }

            Interlocked.Exchange(ref _spearActive, 0);
        }
    }

    private enum SpearOpenResult
    {
        Opened,

        /// <summary>Not at the point or not free to act; worth another try later.</summary>
        NotReached,

        /// <summary>At the point, every way of interacting used, no window.</summary>
        Refused,

        /// <summary>The game named a reason that stops all spearfishing.</summary>
        Fatal,
    }

    /// <summary>
    /// Goes to the shadow point, gets off the mount and opens it, going through
    /// <see cref="SpearOpening.Tries"/>. Every try logs what the client reports before and after.
    /// </summary>
    private async Task<(SpearOpenResult Result, string Reason)> OpenNodeAsync(SpearNode node, CancellationToken cancellationToken)
    {
        var messages = new List<SpearMessage>();
        var newAddons = new List<string>();
        SpearState? last = null;
        foreach (var attempt in SpearOpening.Tries)
        {
            if (await StandAtNodeAsync(node, attempt.StandOff, cancellationToken).ConfigureAwait(false) is { } notThere)
            {
                // Only the first try must get there; a later one that cannot step aside is skipped.
                if (last is null)
                    return (SpearOpenResult.NotReached, notThere);
                _logger.Information($"[Spearfish] Try '{attempt.Name}' skipped: {notThere}");
                continue;
            }

            if (!await DismountAsync(cancellationToken).ConfigureAwait(false))
                return (SpearOpenResult.NotReached, "下不了坐骑");
            if (await WaitUntilFreeAsync(cancellationToken).ConfigureAwait(false) is { } busy)
                return (SpearOpenResult.NotReached, busy);

            var (before, refused) = await _framework.Run(
                    () =>
                    {
                        _fisher.TakeSpearMessages();
                        var state = _fisher.ReadSpearState();
                        if (state.Position is { } at && SpearOpening.Facing(at, node.Position) is { } facing)
                            _fisher.Face(facing);
                        return (state, _fisher.InteractWithNode(node.Id, InteractDistance, attempt.How));
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            _logger.Information($"[Spearfish] Try '{attempt.Name}' ({attempt.How}): {SpearOpening.Describe(before, node)}{(refused is null ? string.Empty : $"; not sent: {refused}")}.");
            if (refused is not null)
                return (SpearOpenResult.NotReached, refused);

            var open = await WaitForWindowAsync(cancellationToken).ConfigureAwait(false);
            var (after, heard) = await _framework.Run(() => (_fisher.ReadSpearState(), _fisher.TakeSpearMessages()), cancellationToken)
                .ConfigureAwait(false);
            if (!open && after.Gathering)
            {
                // It started; the window may still be opening.
                open = await WaitForWindowAsync(cancellationToken).ConfigureAwait(false);
                var (later, more) = await _framework.Run(() => (_fisher.ReadSpearState(), _fisher.TakeSpearMessages()), cancellationToken)
                    .ConfigureAwait(false);
                after = later;
                heard = [.. heard, .. more];
            }

            last = after;
            messages.AddRange(heard);
            var appeared = SpearOpening.NewAddons(before.VisibleAddons, after.VisibleAddons);
            newAddons.AddRange(appeared);
            _logger.Information(
                $"[Spearfish] After '{attempt.Name}': window {(open ? "open" : "not open")}; {SpearOpening.Describe(after, node)}; "
                + $"new addons [{string.Join(", ", appeared)}]; messages [{string.Join(" | ", heard.Select(m => $"{m.Id}:{m.Text}"))}].");
            if (open)
                return (SpearOpenResult.Opened, string.Empty);
            foreach (var message in heard)
            {
                if (SpearOpening.FatalReason(message) is { } fatal)
                    return (SpearOpenResult.Fatal, $"{fatal}（游戏提示：{message.Text}）");
            }

            // Something did open or start; interacting again could close it or act twice.
            if (after.Gathering || after.Busy is not null)
                return (SpearOpenResult.Refused,
                    $"交互后进入状态 {after.Conditions}，但没有认出刺鱼窗口（新窗口 {(appeared.Count == 0 ? "无" : string.Join("/", appeared))}）");
        }

        return (SpearOpenResult.Refused, SpearOpening.RefusedReason(last ?? new SpearState(), node, newAddons, messages));
    }

    /// <summary>Gets the player <paramref name="standOff"/> yalms from the point. Null when within reach, else why not (Chinese).</summary>
    private async Task<string?> StandAtNodeAsync(SpearNode node, float standOff, CancellationToken cancellationToken)
    {
        var (player, rotation, diving, canFly, mounted) = await _framework.Run(
                () => (_fisher.PlayerPosition, _fisher.PlayerRotation, _fisher.IsDiving, _fisher.CanFlyHere, _fisher.IsMounted), cancellationToken)
            .ConfigureAwait(false);
        if (player is not { } from)
            return "读不到角色位置";

        var stand = SpearOpening.StandPoint(from, rotation ?? 0, node.Position, standOff);
        if (Vector3.Distance(from, stand) <= SpearOpening.StandTolerance)
            return null;

        var fly = SpearApproach.Needs3DPath(from, node.Position, diving);
        // Going under from the surface: only a flying mount can follow a path straight down. Under
        // water a mount is several times faster than swimming on the way to a far point.
        var movement = ReadMovementSettings();
        var far = Vector3.Distance(from, stand) > movement.MountDistance;
        if (fly && !mounted && canFly && (!diving || far))
            await MountAsync(movement.MountId, cancellationToken).ConfigureAwait(false);
        var arrived = await _navigator!.TravelTo(stand, skipLanding: fly, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        player = await _framework.Run(() => _fisher.PlayerPosition, cancellationToken).ConfigureAwait(false);
        // The navigator only judges the horizontal distance; what counts is being at the point.
        if (player is { } at && Vector3.Distance(at, node.Position) <= InteractDistance)
            return null;
        var gap = SpearApproach.Problem(player, node.Position)
            ?? $"离鱼影点还有 {Vector3.Distance(player!.Value, node.Position):0.0} 米";
        return arrived ? $"导航说到了，但{gap}" : $"走不到鱼影点：{gap}";
    }

    /// <summary>Waits until the player stands still and no condition blocks interacting. Null when ready, else why not (Chinese).</summary>
    private async Task<string?> WaitUntilFreeAsync(CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + SettleTimeout;
        var previous = await _framework.Run(() => _fisher.ReadSpearState(), cancellationToken).ConfigureAwait(false);
        while (true)
        {
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
            var current = await _framework.Run(() => _fisher.ReadSpearState(), cancellationToken).ConfigureAwait(false);
            var still = previous.Position is { } a && current.Position is { } b && Vector3.Distance(a, b) < 0.1f;
            if (still && current.Busy is null)
                return null;
            if (MonotonicClock.UtcNow >= deadline)
                return current.Busy is { } busy ? $"角色一直处于 {busy} 状态，没法交互" : "角色一直在移动，没法交互";
            previous = current;
        }
    }

    private async Task<bool> WaitForWindowAsync(CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + WindowOpenTimeout;
        while (MonotonicClock.UtcNow < deadline)
        {
            if (await _framework.Run(() => _fisher.IsSpearfishingWindowOpen, cancellationToken).ConfigureAwait(false))
                return true;
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>Builds the plan from catch facts, or a hook-every-bite plan when there are none.</summary>
    internal bool TryPlan(uint itemId, FishingExecutionOptions options, FishingActionSettings settings, out FishingPlan? plan, out string detail)
    {
        plan = null;
        FishProfile? known = null;
        if (_profiles != null && _profiles.TryGet(itemId, out var found, out _))
            known = found;
        var collectable = options.Collectable ?? known?.IsCollectable == true;

        if (known is { } profile)
        {
            plan = FishingPlanner.Build(
                profile with { IsCollectable = collectable }, id => _profiles!.TryGet(id, out var p, out _) ? p : null, settings,
                options.MinimumCollectability);
            detail = DescribePlan(plan);
            return true;
        }

        plan = FishingPlanner.BuildGeneric(itemId, $"物品 {itemId}", options.InitialBaitId, settings);
        detail = "没有该鱼的咬钩数据，按任意咬钩提竿";
        return true;
    }

    private static string DescribePlan(FishingPlan plan)
    {
        var mooch = plan.PhaseFor(hasIntuition: plan.Intuition != null).MoochFish.Length;
        return $"计划：{plan.TargetName}"
            + (plan.Intuition != null ? "（先钓前置鱼触发捕鱼人之识）" : string.Empty)
            + (mooch > 0 ? $"，以小钓大 {mooch} 级" : string.Empty)
            + (plan.Collectable ? "，收藏品" : string.Empty);
    }

    private IntegrationStatus Publish(IntegrationStatus status)
    {
        if (Volatile.Read(ref _disposed) != 0)
            status = IntegrationStatus.Unavailable(IntegrationName, "已释放。");
        Volatile.Write(ref _status, status);
        return status;
    }

    private void ThrowIfDisposed()
        => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
}
