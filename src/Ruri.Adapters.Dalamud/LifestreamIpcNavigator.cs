using System;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;
using Ruri.Core.Travel;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Provides native Telepo/AgentWorldTravel navigation and the explicitly requested
/// post-gather Lifestream shortcuts. Native travel never delegates to Lifestream.
/// </summary>
public sealed class LifestreamIpcNavigator : INavigator, IDisposable
{
    private const string IntegrationName = "Lifestream";
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(10);

    /// <summary>A cast that was cut off never gets to the loading screen.</summary>
    private static readonly TimeSpan TeleportResend = TimeSpan.FromSeconds(9);
    private static readonly TimeSpan TeleportStartupTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan NativeWorldStartupTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan TravelTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan AbortTimeout = TimeSpan.FromSeconds(2);
    private const int RequiredReadySamples = 2;

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly VnavmeshIpcNavigator _vnavmesh;
    private readonly ILogger _logger;
    private readonly ICallGateSubscriber<bool> _isBusy;
    private readonly ICallGateSubscriber<string, object> _executeCommand;
    private readonly ICallGateSubscriber<object> _abort;
    private readonly ICallGateSubscriber<uint, int, Vector3?> _getPlotEntrance;
    private readonly Func<string?>? _currentWorld;
    private readonly Func<bool>? _worldReady;
    private readonly Func<LifestreamReturnLocationSnapshot>? _currentLocation;
    private readonly global::Dalamud.Plugin.Services.IDataManager? _dataManager;
    private readonly Func<string, uint> _resolveNativeWorldId;
    private readonly Func<uint, ushort, bool> _dispatchNativeWorldTravel;
    private readonly Func<string, CancellationToken, Task<bool>>? _uiWorldVisit;
    private readonly Func<ushort> _readNativeCurrentWorldId;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly CancellationTokenSource _unloadCancellation = new();
    private readonly object _sync = new();
    private IntegrationStatus _status = IntegrationStatus.Unavailable(
        IntegrationName, "Lifestream 还没检测。");
    private bool _disposed;
    private bool _ownedTravel;

    /// <summary>City aethernet; null = cities are only teleported to.</summary>
    public ICityTravel? City { get; set; }

    public LifestreamIpcNavigator(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        VnavmeshIpcNavigator vnavmesh,
        ILogger logger,
        Func<string?>? currentWorld = null,
        Func<bool>? worldReady = null,
        Func<LifestreamReturnLocationSnapshot>? currentLocation = null,
        global::Dalamud.Plugin.Services.IDataManager? dataManager = null,
        global::Dalamud.Plugin.Services.IObjectTable? objectTable = null,
        Func<string, uint>? resolveNativeWorldId = null,
        Func<uint, ushort, bool>? dispatchNativeWorldTravel = null,
        Func<ushort>? readNativeCurrentWorldId = null,
        Func<string, CancellationToken, Task<bool>>? uiWorldVisit = null)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _vnavmesh = vnavmesh ?? throw new ArgumentNullException(nameof(vnavmesh));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _currentWorld = currentWorld;
        _worldReady = worldReady;
        _currentLocation = currentLocation;
        _dataManager = dataManager;
        _resolveNativeWorldId = resolveNativeWorldId
            ?? (dataManager is null
                ? static _ => 0
                : world => NativeWorldTravel.ResolveWorldId(dataManager, world));
        _dispatchNativeWorldTravel = dispatchNativeWorldTravel
            ?? NativeWorldTravel.TravelTo;
        _uiWorldVisit = uiWorldVisit;
        _readNativeCurrentWorldId = readNativeCurrentWorldId
            ?? (objectTable is null
                ? static () => 0
                : () => NativeWorldTravel.GetCurrentWorldId(objectTable));
        _isBusy = pluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy");
        _executeCommand = pluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand");
        _abort = pluginInterface.GetIpcSubscriber<object>("Lifestream.Abort");
        _getPlotEntrance = pluginInterface.GetIpcSubscriber<uint, int, Vector3?>(
            "Lifestream.GetPlotEntrance");
    }

    public bool IsNavigating
    {
        get
        {
            lock (_sync)
                return _ownedTravel || _vnavmesh.IsNavigating;
        }
    }

    /// <summary>
    /// Runs a Lifestream travel command (the text after <c>/li</c>, e.g. an aethernet shard name)
    /// and waits until Lifestream is idle again. False when Lifestream is missing or stays busy
    /// past <paramref name="timeout"/>. Used for city districts without their own aetheryte.
    /// </summary>
    public async Task<bool> RunLifestreamCommandAsync(string command, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(command))
            return false;
        try
        {
            await _framework.Run(() => _executeCommand.InvokeAction(command), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning($"[Nav] Lifestream command '{command}' failed: {ex.Message}");
            return false;
        }

        _logger.Information($"[Nav] Lifestream command '{command}' sent.");
        var deadline = MonotonicClock.UtcNow + timeout;
        var sawBusy = false;
        while (MonotonicClock.UtcNow < deadline)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            var busy = await _framework.Run(() => { try { return _isBusy.InvokeFunc(); } catch { return false; } }, cancellationToken)
                .ConfigureAwait(false);
            sawBusy |= busy;
            if (sawBusy && !busy)
                return true;
        }

        return false;
    }

    public IntegrationStatus GetStatus() => Volatile.Read(ref _status);

    public async Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        try
        {
            var status = await _framework.Run(
                    () =>
                    {
                        ThrowIfDisposed();
                        var plugin = _pluginInterface.InstalledPlugins.FirstOrDefault(candidate =>
                            string.Equals(candidate.InternalName, IntegrationName, StringComparison.Ordinal));
                        if (plugin is null)
                            return IntegrationStatus.Unavailable(IntegrationName, "Lifestream 未安装。");
                        var version = plugin.Version.ToString();
                        if (!plugin.IsLoaded)
                            return IntegrationStatus.Unavailable(IntegrationName, "Lifestream 已安装但没启用。", version);
                        if (plugin.IsOutdated)
                            return IntegrationStatus.Unavailable(IntegrationName, "Lifestream 版本过旧（Dalamud 标记为过期）。", version);
                        var busy = _isBusy.InvokeFunc();
                        return IntegrationStatus.Available(
                            IntegrationName,
                            busy,
                            version,
                            busy ? "Lifestream 正忙。" : "Lifestream 已就绪。");
                    },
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
            _logger.Error(ex, "[Lifestream] IPC probe failed.");
            return Publish(IntegrationStatus.Unavailable(
                IntegrationName, $"检测 Lifestream 失败：{ex.GetType().Name}: {ex.Message}"));
        }
    }

    public Task<bool> TravelTo(
        Vector3 position,
        bool skipLanding = false,
        CancellationToken cancellationToken = default)
        => _vnavmesh.TravelTo(position, skipLanding, cancellationToken);

    public async Task<bool> TravelToArea(
        string areaName,
        Vector3 position,
        bool skipLanding = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(areaName) || !IsFinite(position))
            return false;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _unloadCancellation.Token);
        var gateHeld = false;
        try
        {
            await _runGate.WaitAsync(linked.Token).ConfigureAwait(false);
            gateHeld = true;

            // Resolve the area name to an aetheryte id and teleport natively. The native
            // Telepo call is the same primitive the game's teleport menu invokes, with no
            // UI churn. Unknown destinations fail closed instead of handing control to
            // Lifestream, which could issue a different route or leave the task indeterminate.
            var aetheryteId = _dataManager is null
                ? 0
                : NativeTelepo.ResolveAetheryteId(_dataManager, areaName);
            if (aetheryteId == 0)
            {
                _logger.Warning($"[Nav] No native aetheryte was resolved for area '{areaName}'.");
                return false;
            }

            // Elsewhere in the same city, the aethernet can be faster than the teleport.
            if (await EnterCityAsync(NativeTelepo.TerritoryOf(_dataManager!, aetheryteId), position, mayTeleport: false, linked.Token)
                    .ConfigureAwait(false) == true)
                return await _vnavmesh.TravelTo(position, skipLanding, linked.Token).ConfigureAwait(false);

            var teleportAccepted = await _framework.Run(
                    () => NativeTelepo.Teleport(aetheryteId),
                    linked.Token)
                .ConfigureAwait(false);
            if (!teleportAccepted)
            {
                _logger.Warning(
                    $"[Nav] Native teleport for area '{areaName}' was not accepted.");
                return false;
            }
            OperationProgress.Report($"导航：传送前往 {areaName}");
            var initial = await ReadCurrentLocationAsync(linked.Token).ConfigureAwait(false);
            var sawTransition = false;
            var readySamples = 0;
            var startupDeadline = MonotonicClock.UtcNow + StartupTimeout;
            var deadline = MonotonicClock.UtcNow + TravelTimeout;
            while (MonotonicClock.UtcNow < deadline)
            {
                linked.Token.ThrowIfCancellationRequested();
                var ready = await ReadWorldReadyAsync(linked.Token).ConfigureAwait(false);
                var current = await ReadCurrentLocationAsync(linked.Token).ConfigureAwait(false);
                sawTransition |= !ready || HasTeleportTransition(initial, current);
                readySamples = sawTransition && ready
                    ? readySamples + 1
                    : 0;
                if (readySamples >= RequiredReadySamples)
                {
                    OperationProgress.Report($"导航：已到达 {areaName}，开始寻路");
                    return await _vnavmesh.TravelTo(position, skipLanding, linked.Token)
                        .ConfigureAwait(false);
                }
                if (!sawTransition && MonotonicClock.UtcNow >= startupDeadline)
                    return false;
                await Task.Delay(PollInterval, linked.Token).ConfigureAwait(false);
            }

            return false;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Nav] Native cross-area travel failed.");
            return false;
        }
        finally
        {
            if (gateHeld)
                _runGate.Release();
        }
    }

    public async Task<bool> TravelViaAetheryte(
        uint aetheryteId,
        string aetheryteName,
        uint territoryId,
        Vector3 position,
        bool skipLanding = false,
        CancellationToken cancellationToken = default)
        => (skipLanding ? null : await TravelInCity(territoryId, position, cancellationToken).ConfigureAwait(false))
            ?? await TeleportThenPathAsync(aetheryteId, aetheryteName, territoryId, position, skipLanding, localPath: true, cancellationToken)
                .ConfigureAwait(false);

    public async Task<bool?> TravelInCity(uint territoryId, Vector3 position, CancellationToken cancellationToken = default)
        => IsFinite(position) && await EnterCityAsync(territoryId, position, mayTeleport: true, cancellationToken).ConfigureAwait(false) == true
            ? await _vnavmesh.TravelTo(position, cancellationToken: cancellationToken).ConfigureAwait(false)
            : null;

    /// <summary>
    /// Into a city's territory by teleport and aethernet; inside it the walk takes the aethernet on its own. Null when
    /// no way is known, false when one failed.
    /// </summary>
    /// <param name="position">Null = anywhere in the territory.</param>
    public async Task<bool?> EnterCityAsync(uint territoryId, Vector3? position, bool mayTeleport, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (City is not { } city || territoryId == 0)
            return null;
        var stopped = _vnavmesh.StopMark;
        CityRoute? route;
        try
        {
            route = await city.PlanAsync(territoryId, position, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning($"[City] No plan for territory {territoryId}: {ex.Message}");
            return null;
        }

        if (route is null || (route.Teleport is not null && !mayTeleport) || _vnavmesh.StopMark != stopped)
            return null;
        var ride = route is { From: { } board, To: { } leave } ? $"aethernet {board.Id}-{leave.Id}" : "walk";
        _logger.Information($"[City] Territory {territoryId}: teleport {route.Teleport?.Id ?? 0}, {ride}, about {route.Seconds:0} s.");
        if (route.Teleport is { } main
            && !await TeleportThenPathAsync(main.Id, main.Name, main.Territory, default, false, localPath: false, cancellationToken)
                .ConfigureAwait(false))
            return false;
        // In the goal's territory the walk decides again, with real path lengths.
        if (route.From is not { } from || from.Territory == territoryId)
            return true;
        return _vnavmesh.StopMark == stopped
            && await _vnavmesh.RideAsync(token => city.RideAsync(route, position, token), cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool?> TeleportToAetheryte(
        uint aetheryteId,
        string aetheryteName,
        uint territoryId,
        CancellationToken cancellationToken = default)
        => await TeleportThenPathAsync(aetheryteId, aetheryteName, territoryId, default, false, localPath: false, cancellationToken)
            .ConfigureAwait(false);

    private async Task<bool> TeleportThenPathAsync(
        uint aetheryteId,
        string aetheryteName,
        uint territoryId,
        Vector3 position,
        bool skipLanding,
        bool localPath,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (aetheryteId == 0 || territoryId == 0 || !IsFinite(position))
            return false;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _unloadCancellation.Token);
        var gateHeld = false;
        try
        {
            await _runGate.WaitAsync(linked.Token).ConfigureAwait(false);
            gateHeld = true;

            var initial = await ReadCurrentLocationAsync(linked.Token).ConfigureAwait(false);
            // Native Telepo teleport — identical to the game's own teleport menu action,
            // no UI addon is opened and no Lifestream command is queued. This is the same
            // primitive DR/Lifestream wrap internally, minus their UI churn.
            var dispatched = await NativeTelepo.TeleportAsync(_framework, aetheryteId, 0, linked.Token)
                .ConfigureAwait(false);
            if (!dispatched)
                return false;

            _logger.Information(
                $"[Nav] Native Telepo teleport to aetheryte "
                + $"{aetheryteId} ('{aetheryteName}') for territory {territoryId}.");
            OperationProgress.Report($"导航：传送到以太之光 {aetheryteName}");

            var sawTransition = false;
            var readySamples = 0;
            var startupDeadline = MonotonicClock.UtcNow + TeleportStartupTimeout;
            var resendAt = MonotonicClock.UtcNow + TeleportResend;
            var deadline = MonotonicClock.UtcNow + TravelTimeout;
            while (MonotonicClock.UtcNow < deadline)
            {
                linked.Token.ThrowIfCancellationRequested();
                // A shop that was just closing swallows the teleport (2026-11-24); the cast is over long before this.
                if (!sawTransition && MonotonicClock.UtcNow >= resendAt)
                {
                    resendAt = DateTime.MaxValue;
                    _logger.Information($"[Nav] Teleport to aetheryte {aetheryteId} has not started; sending it again.");
                    await NativeTelepo.TeleportAsync(_framework, aetheryteId, 0, linked.Token).ConfigureAwait(false);
                }

                var ready = await ReadWorldReadyAsync(linked.Token).ConfigureAwait(false);
                var current = await ReadCurrentLocationAsync(linked.Token).ConfigureAwait(false);
                sawTransition |= !ready || HasTeleportTransition(initial, current);
                if (!sawTransition && MonotonicClock.UtcNow >= startupDeadline)
                {
                    _logger.Warning($"[Nav] Teleport to aetheryte {aetheryteId} did not start.");
                    return false;
                }

                readySamples = sawTransition
                               && ready
                               && current.IsKnown
                               && current.CurrentTerritoryId == territoryId
                    ? readySamples + 1
                    : 0;
                if (readySamples >= RequiredReadySamples)
                {
                    if (!localPath)
                    {
                        _logger.Information("[Nav] Native Telepo arrival confirmed; caller moves on its own.");
                        return true;
                    }

                    _logger.Information(
                        $"[Nav] Native Telepo arrival confirmed; starting local path "
                        + $"to {position}.");
                    OperationProgress.Report($"导航：已到达 {aetheryteName}，开始寻路");
                    return await _vnavmesh.TravelTo(position, skipLanding, linked.Token)
                        .ConfigureAwait(false);
                }

                await Task.Delay(PollInterval, linked.Token).ConfigureAwait(false);
            }

            _logger.Warning(
                $"[Nav] Native Telepo teleport to closest aetheryte {aetheryteId} "
                + "did not reach a stable arrival state before timeout.");
            return false;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Nav] Native closest-aetheryte travel failed.");
            return false;
        }
        finally
        {
            if (gateHeld)
                _runGate.Release();
        }
    }

    /// <summary>
    /// Changes to a world in the current logical data center through the native UI chain
    /// when available. The direct AgentWorldTravel path is retained only for callers that
    /// do not provide a UI executor. This method never falls back to Lifestream.
    /// </summary>
    public async Task<WorldTravelResult> ChangeWorldAsync(
        string targetWorld,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(targetWorld))
            return WorldTravelResult.Failed("目标服务器为空。");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _unloadCancellation.Token);
        var gateHeld = false;
        var nativeDispatched = false;
        try
        {
            await _runGate.WaitAsync(linked.Token).ConfigureAwait(false);
            gateHeld = true;

            var current = await ReadCurrentWorldAsync(linked.Token).ConfigureAwait(false);
            if (string.Equals(current, targetWorld, StringComparison.OrdinalIgnoreCase))
                return WorldTravelResult.AlreadyThere(targetWorld);

            OperationProgress.Report($"跨服：从 {current ?? "未知服务器"} 前往 {targetWorld}");
            var worldId = _resolveNativeWorldId(targetWorld);
            if (worldId == 0)
            {
                _logger.Warning($"[Nav] No native world id was resolved for {targetWorld}.");
                return WorldTravelResult.Failed($"无法解析服务器 {targetWorld}，未调用 Lifestream 回退。");
            }

            var nativeSawTransition = false;
            var uiChainAttempted = false;
            if (_uiWorldVisit is not null)
            {
                // Calling AgentWorldTravel before opening the aetheryte menu is accepted
                // by the client method but rejected by the server with "申请已被取消".
                // A configured UI executor is therefore the primary and exclusive path.
                uiChainAttempted = true;
                _logger.Information(
                    "[Nav] Starting native world-visit UI chain; skipping the fast "
                    + "AgentWorldTravel path.");
                var uiDispatched = await _uiWorldVisit(targetWorld, linked.Token)
                    .ConfigureAwait(false);
                if (!uiDispatched)
                {
                    _logger.Warning(
                        $"[Nav] Native world-visit UI chain did not dispatch travel to {targetWorld}.");
                    return WorldTravelResult.Failed(
                        $"原生服务器切换到 {targetWorld} 未能通过主城水晶派发，未调用快速 Agent 或 Lifestream 回退。");
                }

                nativeDispatched = true;
                nativeSawTransition = true;
            }
            else
            {
                // Compatibility path for callers without a native UI executor.
                var nativeAccepted = await _framework.Run(
                        () =>
                        {
                            var currentId = _readNativeCurrentWorldId();
                            return _dispatchNativeWorldTravel(worldId, currentId);
                        },
                        linked.Token)
                    .ConfigureAwait(false);
                if (!nativeAccepted)
                {
                    _logger.Warning($"[Nav] Native world travel to {targetWorld} was not accepted.");
                    return WorldTravelResult.Failed($"原生服务器切换请求未被游戏接受：{targetWorld}。");
                }

                nativeDispatched = true;
                _logger.Information(
                    $"[Nav] Native world travel dispatched: {current} -> {targetWorld} "
                    + $"(worldId {worldId}).");
            }

            // A native agent call returning true only means the request was dispatched. The
            // game can still reject the visit immediately (for example, "申请已被取消")
            // without changing the world name or making Lifestream busy. Observe a short
            // startup window. If no transition starts, fail closed instead of handing the
            // request to Lifestream, which would hide the native rejection from the caller.
            var nativeStartupDeadline = MonotonicClock.UtcNow + NativeWorldStartupTimeout;

            // Arrival observation is world-name based, so it covers both paths.
            var readySamples = 0;
            var deadline = MonotonicClock.UtcNow + TravelTimeout;
            while (MonotonicClock.UtcNow < deadline)
            {
                linked.Token.ThrowIfCancellationRequested();
                var observedWorld = await ReadCurrentWorldAsync(linked.Token).ConfigureAwait(false);
                var clientReady = await ReadWorldReadyAsync(linked.Token).ConfigureAwait(false);
                var worldChanged = !string.Equals(
                    observedWorld,
                    current,
                    StringComparison.OrdinalIgnoreCase);
                // A world visit passes through a loading screen: the local player object
                // disappears (null world), BetweenAreas flags raise, or the world name
                // flips. Treat any of those as proof the native dispatch started moving.
                var wasInTransition = nativeSawTransition;
                nativeSawTransition |= !clientReady || worldChanged || observedWorld is null;
                if (!wasInTransition && nativeSawTransition)
                    OperationProgress.Report($"跨服：正在切换到 {targetWorld}（加载中）");
                var arrived = string.Equals(
                    observedWorld,
                    targetWorld,
                    StringComparison.OrdinalIgnoreCase);
                readySamples = arrived && clientReady
                    ? readySamples + 1
                    : 0;
                if (readySamples >= RequiredReadySamples)
                {
                    lock (_sync)
                        _ownedTravel = false;
                    OperationProgress.Report($"跨服：已到达 {targetWorld}");
                    return WorldTravelResult.Completed(targetWorld);
                }

                if (nativeDispatched
                    && ((nativeSawTransition
                         && clientReady
                         && observedWorld is not null
                         && !arrived)
                        || (!nativeSawTransition && MonotonicClock.UtcNow >= nativeStartupDeadline)))
                {
                    // The direct AgentWorldTravel write can be accepted yet silently
                    // ignored when no visit dialog was ever opened. Fall back to the
                    // native UI chain (teleport to a crystal, interact, pick the world,
                    // confirm) — still no Lifestream involvement.
                    if (!nativeSawTransition && !uiChainAttempted && _uiWorldVisit is not null)
                    {
                        uiChainAttempted = true;
                        _logger.Information(
                            "[Nav] Fast world-travel path stalled; running the native "
                            + "world-visit UI chain.");
                        var uiDispatched = await _uiWorldVisit(targetWorld, linked.Token)
                            .ConfigureAwait(false);
                        if (uiDispatched)
                        {
                            // The chain only returns true after the loading transition
                            // started; keep polling for the arrival side.
                            nativeSawTransition = true;
                            continue;
                        }
                    }
                    _logger.Warning(
                        $"[Nav] Native world travel to {targetWorld} did not reach a usable "
                        + "loading transition; Lifestream fallback is disabled.");
                    return WorldTravelResult.Failed(
                        $"原生服务器切换到 {targetWorld} 未进入有效加载状态，未调用 Lifestream 回退。");
                }
                await Task.Delay(PollInterval, linked.Token).ConfigureAwait(false);
            }

            return WorldTravelResult.Failed($"切换到服务器 {targetWorld} 超时。");
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return WorldTravelResult.Cancelled("服务器切换已取消。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Nav] Same-DC native world travel failed.");
            return WorldTravelResult.Failed($"服务器切换失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (gateHeld)
                _runGate.Release();
        }
    }

    /// <summary>
    /// Executes one validated Lifestream property shortcut after gathering. This owns only the
    /// command it dispatched, waits for the complete busy-to-idle cycle, and never sends free-form
    /// text supplied by an order or preset.
    /// </summary>
    public async Task<LifestreamReturnResult> ReturnAfterGatherAsync(
        GatherCompletionDestination destination,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (destination == GatherCompletionDestination.None)
            return LifestreamReturnResult.Skipped("采集完成后返回已关闭。");

        var command = ReturnCommand(destination);
        if (command == null)
            return LifestreamReturnResult.Failed("未知的采集完成返回目的地。");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _unloadCancellation.Token);
        var gateHeld = false;
        var dispatched = false;
        var completed = false;
        try
        {
            await _runGate.WaitAsync(linked.Token).ConfigureAwait(false);
            gateHeld = true;

            var location = await ReadCurrentLocationAsync(linked.Token).ConfigureAwait(false);
            var entrance = destination == GatherCompletionDestination.PrivateEstate
                ? await ReadPrivateEstateEntranceAsync(location, linked.Token).ConfigureAwait(false)
                : null;
            var decision = LifestreamReturnPolicy.Evaluate(destination, location, entrance);
            _logger.Information(
                $"[Return] Return preflight: Destination={ReturnDestinationLabel(destination)}, "
                + $"Dispatch={decision.ShouldDispatch}, Known={location.IsKnown}, "
                + $"Territory={location.CurrentTerritoryId}, World={location.CurrentWorldId}, "
                + $"Ward={(location.HasCurrentResidentialPlot ? location.CurrentWard.ToString() : "-")}, "
                + $"Plot={(location.HasCurrentResidentialPlot ? location.CurrentPlot.ToString() : "-")}, "
                + $"InsideHouse={location.IsInsideHouse}, InsideInn={location.IsInsideInn}, "
                + $"CurrentHouse={FormatHouse(location.CurrentHouse)}, "
                + $"PrivateEstate={FormatHouse(location.PrivateEstate)}, "
                + $"Position={FormatPoint(location.CurrentPosition)}, "
                + $"Entrance={FormatPoint(entrance)}, "
                + $"EntranceDistance={FormatDistance(location.CurrentPosition, entrance)}, "
                + $"Detail={decision.Detail}");
            if (!decision.ShouldDispatch)
            {
                return LifestreamReturnResult.Skipped(decision.Detail);
            }

            OperationProgress.Report($"返回：前往{ReturnDestinationLabel(destination)}");

            // Native path first: housing returns go through the game's ExecuteCommand bus
            // (district aetheryte teleport + ward switch), which is what the game's own UI
            // does. Lifestream stays only as a fallback for destinations the native path
            // cannot express yet (inn/fc/apartment).
            if (destination is GatherCompletionDestination.PrivateEstate
                               or GatherCompletionDestination.Auto
                && location.PrivateEstate is { } estate)
            {
                _logger.Information(
                    $"[Nav] Native estate return: territory {estate.TerritoryId}, " +
                    $"ward {estate.Ward}, plot {estate.Plot}.");
                var nativeDone = await NativeHousingReturn.ReturnToEstateAsync(
                        _framework,
                        estate,
                        () => ReadCurrentLocationAsync(linked.Token),
                        () => ReadWorldReadyAsync(linked.Token),
                        _logger,
                        linked.Token)
                    .ConfigureAwait(false);
                if (nativeDone)
                {
                    completed = true;
                    return LifestreamReturnResult.Completed(
                        $"原生传送已完成返回：{ReturnDestinationLabel(destination)}。");
                }

                _logger.Warning(
                    "[Nav] Native estate return did not complete; falling back to Lifestream.");
            }

            var status = await ProbeAsync(linked.Token).ConfigureAwait(false);
            if (!status.IsAvailable)
                return LifestreamReturnResult.Failed(status.Detail ?? "Lifestream 不可用。");
            if (status.IsBusy)
                return LifestreamReturnResult.Failed("Lifestream 正在执行其他任务，未接管现有会话。");

            dispatched = await _framework.Run(
                    () => Dispatch(command),
                    linked.Token)
                .ConfigureAwait(false);
            if (!dispatched)
                return LifestreamReturnResult.Failed("Lifestream 在派发前进入忙碌状态。");

            var sawBusy = false;
            var startupDeadline = MonotonicClock.UtcNow + StartupTimeout;
            var deadline = MonotonicClock.UtcNow + TravelTimeout;
            while (MonotonicClock.UtcNow < deadline)
            {
                linked.Token.ThrowIfCancellationRequested();
                var busy = await ReadBusyAsync(linked.Token).ConfigureAwait(false);
                sawBusy |= busy;
                if (sawBusy && !busy)
                {
                    lock (_sync)
                        _ownedTravel = false;
                    completed = true;
                    return LifestreamReturnResult.Completed(
                        $"Lifestream 已完成返回：{ReturnDestinationLabel(destination)}。");
                }

                if (!sawBusy && MonotonicClock.UtcNow >= startupDeadline)
                    return LifestreamReturnResult.Failed("Lifestream 接收命令后未进入运行状态。");
                await Task.Delay(PollInterval, linked.Token).ConfigureAwait(false);
            }

            return LifestreamReturnResult.Failed("Lifestream 返回超时。");
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return LifestreamReturnResult.Failed("Lifestream 返回已取消。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Lifestream] Post-gather return failed.");
            return LifestreamReturnResult.Failed(
                $"Lifestream 返回失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (dispatched && !completed)
                await AbortOwnedAsync().ConfigureAwait(false);
            if (gateHeld)
                _runGate.Release();
        }
    }

    public void Stop()
    {
        _ = AbortOwnedAsync();
        _vnavmesh.Stop();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _unloadCancellation.Cancel();
            Volatile.Write(ref _status, IntegrationStatus.Unavailable(
                IntegrationName, "Lifestream 连接已关闭。", _status.Version));
        }
        // The run gate and the unload token source are deliberately not disposed: a run that is
        // still unwinding after unload must be able to Release() the gate and observe the
        // cancelled token (OperationCanceledException), not hit ObjectDisposedException. Neither
        // holds an unmanaged handle here (no AvailableWaitHandle, no CancelAfter timer).
    }

    private bool Dispatch(string command)
    {
        ThrowIfDisposed();
        if (_isBusy.InvokeFunc())
            return false;
        _executeCommand.InvokeAction(command);
        lock (_sync)
            _ownedTravel = true;
        return true;
    }

    private async Task<bool> ReadBusyAsync(CancellationToken cancellationToken)
        => await _framework.Run(
                () =>
                {
                    ThrowIfDisposed();
                    return _isBusy.InvokeFunc();
                },
                cancellationToken)
            .ConfigureAwait(false);

    private async Task<string?> ReadCurrentWorldAsync(CancellationToken cancellationToken)
        => _currentWorld is null
            ? null
            : await _framework.Run(_currentWorld, cancellationToken).ConfigureAwait(false);

    private async Task<bool> ReadWorldReadyAsync(CancellationToken cancellationToken)
        => _worldReady is null
            || await _framework.Run(_worldReady, cancellationToken).ConfigureAwait(false);

    private async Task<LifestreamReturnLocationSnapshot> ReadCurrentLocationAsync(
        CancellationToken cancellationToken)
    {
        if (_currentLocation is null)
            return LifestreamReturnLocationSnapshot.Unknown;

        try
        {
            return await _framework.Run(_currentLocation, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning($"[Lifestream] 读取当前位置失败，继续执行一次返回请求：{ex.GetType().Name}: {ex.Message}");
            return LifestreamReturnLocationSnapshot.Unknown;
        }
    }

    private async Task<ReturnLocationPoint?> ReadPrivateEstateEntranceAsync(
        LifestreamReturnLocationSnapshot location,
        CancellationToken cancellationToken)
    {
        if (location.PrivateEstate is not { } target)
            return null;

        try
        {
            var entrance = await _framework.Run(
                    () => _getPlotEntrance.InvokeFunc(target.TerritoryId, target.Plot),
                    cancellationToken)
                .ConfigureAwait(false);
            return entrance is { } value
                ? new ReturnLocationPoint(value.X, value.Y, value.Z)
                : null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(
                $"[Lifestream] 查询私人住宅入口失败，继续使用住宅标识判断："
                + $"{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private async Task AbortOwnedAsync()
    {
        bool owned;
        lock (_sync)
            owned = _ownedTravel;
        if (!owned)
            return;
        using var abortCancellation = new CancellationTokenSource(AbortTimeout);
        try
        {
            await _framework.Run(
                    () =>
                    {
                        if (!_disposed)
                            _abort.InvokeAction();
                    },
                    abortCancellation.Token)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Lifestream] Failed to abort owned travel.");
        }
        finally
        {
            lock (_sync)
                _ownedTravel = false;
        }
    }

    private IntegrationStatus Publish(IntegrationStatus status)
    {
        lock (_sync)
        {
            if (_disposed)
                status = IntegrationStatus.Unavailable(
                    IntegrationName,
                    "Lifestream 连接已关闭。",
                    status.Version ?? _status.Version);
            Volatile.Write(ref _status, status);
            return status;
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_sync)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(LifestreamIpcNavigator));
        }
    }

    private static bool IsFinite(Vector3 position)
        => float.IsFinite(position.X) && float.IsFinite(position.Y) && float.IsFinite(position.Z);

    private static bool HasTeleportTransition(
        LifestreamReturnLocationSnapshot initial,
        LifestreamReturnLocationSnapshot current)
    {
        if (!initial.IsKnown)
            return current.IsKnown;
        if (!current.IsKnown)
            return false;
        if (initial.CurrentTerritoryId != current.CurrentTerritoryId)
            return true;
        return initial.CurrentPosition is { IsFinite: true } from
               && current.CurrentPosition is { IsFinite: true } to
               && from.DistanceSquaredTo(to) >= 25f;
    }

    private static string? ReturnCommand(GatherCompletionDestination destination)
        => destination switch
        {
            GatherCompletionDestination.Auto => "auto",
            GatherCompletionDestination.PrivateEstate => "home",
            GatherCompletionDestination.FreeCompanyEstate => "fc",
            GatherCompletionDestination.Apartment => "apartment",
            GatherCompletionDestination.Inn => "inn",
            _ => null,
        };

    private static string ReturnDestinationLabel(GatherCompletionDestination destination)
        => destination switch
        {
            GatherCompletionDestination.Auto => "自动住宅",
            GatherCompletionDestination.PrivateEstate => "私人住宅",
            GatherCompletionDestination.FreeCompanyEstate => "部队房",
            GatherCompletionDestination.Apartment => "公寓",
            GatherCompletionDestination.Inn => "旅馆",
            _ => "未知目的地",
        };

    private static string FormatHouse(ReturnHouseLocation? location)
        => location is { } value
            ? $"{value.TerritoryId}/{value.WorldId}/{value.Ward}/{value.Plot}/0x{value.Id:X}"
            : "-";

    private static string FormatPoint(ReturnLocationPoint? point)
        => point is { } value
            ? $"({value.X:F2},{value.Y:F2},{value.Z:F2})"
            : "-";

    private static string FormatDistance(
        ReturnLocationPoint? current,
        ReturnLocationPoint? target)
        => current is { IsFinite: true } from && target is { IsFinite: true } to
            ? MathF.Sqrt(from.DistanceSquaredTo(to)).ToString("F2")
            : "-";
}

public readonly record struct LifestreamReturnResult(bool Success, bool WasRequested, string Detail)
{
    public static LifestreamReturnResult Skipped(string detail) => new(true, false, detail);
    public static LifestreamReturnResult Completed(string detail) => new(true, true, detail);
    public static LifestreamReturnResult Failed(string detail) => new(false, true, detail);
}

public readonly record struct WorldTravelResult(bool Success, bool AlreadyAtTarget, bool WasRequested, string Detail)
{
    public static WorldTravelResult Completed(string world) => new(true, false, true, $"已切换到服务器：{world}。");
    public static WorldTravelResult AlreadyThere(string world) => new(true, true, false, $"已在服务器：{world}。");
    public static WorldTravelResult Failed(string detail) => new(false, false, true, detail);
    public static WorldTravelResult Cancelled(string detail) => new(false, false, true, detail);
}
