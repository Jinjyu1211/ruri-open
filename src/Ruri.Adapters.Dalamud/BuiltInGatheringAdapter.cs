using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Land gathering through Ruri's gathering engine (fishing excluded): one isolated target per
/// request, inventory is the only success signal, and every unknown state fails closed.
/// </summary>
public sealed partial class BuiltInGatheringAdapter : IUnloadAwareGatheringService, IGatheringAvailability
{
    private const string IntegrationName = "采集引擎";
    private const string GatherBuddyInternalName = "GatherBuddyReborn";
    private const string EngineOrigin = "基于 AtmoOmen/GatherBuddyReborn 7.5.0.5 移植";
    /// <summary>How long a reached target waits for the engine to finish a node's bonus items.</summary>
    private static readonly TimeSpan BonusLinger = TimeSpan.FromSeconds(30);

    /// <summary>How long a reached target waits for the engine to leave the Diadem (its own limit is 90 s).</summary>
    private static readonly TimeSpan DutyLeaveLimit = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan NoProgressLimit = TimeSpan.FromMinutes(20);

    /// <summary>One Eorzean day is 70 real minutes, so every timed node spawns within this window.</summary>
    private static readonly TimeSpan TimedNodeWaitAllowance = TimeSpan.FromMinutes(75);

    /// <summary>The engine can switch off in the same tick the last item lands; re-read once after this.</summary>
    private static readonly TimeSpan MaxStopConfirmDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(20);

    private readonly IFramework _framework;
    private readonly IInventoryProvider _inventory;
    private readonly IPluginLog _log;
    private readonly IBuiltInGatheringEngine _engine;
    private readonly Func<GatherCompletionDestination> _getReturnDestination;
    private readonly Func<GatherCompletionDestination, CancellationToken, Task<LifestreamReturnResult>>? _returnAfterGather;
    private readonly IGatheringUiCloser? _gatheringUiCloser;
    private readonly Func<bool> _isExternalGatherBuddyRunning;
    private readonly TimeSpan _pollInterval;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly SemaphoreSlim _cleanupGate = new(1, 1);
    private readonly CancellationTokenSource _unloadCancellation = new();
    private readonly object _sync = new();

    private IntegrationStatus _status = IntegrationStatus.Unavailable(IntegrationName, "尚未检测采集引擎。");
    private CancellationTokenSource? _activeCancellation;
    private bool _activeStarted;
    private bool _shutdownStarted;
    private bool _disposed;

    internal BuiltInGatheringAdapter(
        IFramework framework,
        IInventoryProvider inventory,
        IPluginLog log,
        IBuiltInGatheringEngine engine,
        Func<bool> isExternalGatherBuddyRunning,
        TimeSpan pollInterval,
        Func<GatherCompletionDestination>? getReturnDestination = null,
        Func<GatherCompletionDestination, CancellationToken, Task<LifestreamReturnResult>>? returnAfterGather = null,
        IGatheringUiCloser? gatheringUiCloser = null)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _isExternalGatherBuddyRunning = isExternalGatherBuddyRunning ?? (() => false);
        _pollInterval = pollInterval > TimeSpan.Zero ? pollInterval : throw new ArgumentOutOfRangeException(nameof(pollInterval));
        _getReturnDestination = getReturnDestination ?? (() => GatherCompletionDestination.None);
        _returnAfterGather = returnAfterGather;
        _gatheringUiCloser = gatheringUiCloser;
    }

    public IntegrationStatus GetStatus() => Volatile.Read(ref _status);

    /// <summary>Fish data from the same engine instance, so fishing works without GatherBuddyReborn.</summary>
    public IFishingDataProvider CreateFishingDataProvider()
        => new BuiltInFishingDataProvider(_framework, _log, _engine);

    public async Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using var effectiveCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _unloadCancellation.Token);
        try
        {
            var status = await _framework.Run(ProbeOnFrameworkThread, effectiveCancellation.Token).ConfigureAwait(false);
            return Publish(status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_unloadCancellation.IsCancellationRequested)
        {
            return Publish(IntegrationStatus.Unavailable(IntegrationName, "插件卸载期间已取消检测。"));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[BuiltInGather] Probe failed.");
            return Publish(IntegrationStatus.Unavailable(IntegrationName, $"采集引擎检测失败：{Describe(ex)}"));
        }
    }

    /// <summary>
    /// Set by the plugin: makes sure the folklore tome an item needs is read (buys it with scrips
    /// and reads it when not). Returns null when fine, otherwise why not (the gather is rejected).
    /// </summary>
    public Func<uint, CancellationToken, Task<string?>>? EnsureFolklore { get; set; }

    /// <summary>
    /// Timed nodes only exist on the home world (2026-11-23: 山岳之相 refused with "无法使用此功能，不在原始服务器").
    /// Goes back there; returns null when the player is home, otherwise why not.
    /// </summary>
    public Func<CancellationToken, Task<string?>>? EnsureHomeWorld { get; set; }

    public async Task<ExternalRunResult> ExecuteGatherAsync(
        GatherExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        var itemId = request.ItemId;
        var quantity = request.Quantity;
        if (itemId == 0)
            return ExternalRunResult.Rejected("采集物品 ID 必须大于 0。");
        if (quantity is < 1 or > 999_999)
            return ExternalRunResult.Rejected("采集数量必须在 1..999999 之间。");
        if (request.GatheringKind is not (GatheringSourceKind.Land or GatheringSourceKind.Unknown))
            return ExternalRunResult.Rejected("采集引擎不包含钓鱼，不能执行捕鱼请求。");
        if (request.MinimumCollectability < 0)
            return ExternalRunResult.Rejected("最低收藏价值不能小于 0。");

        var gateHeld = false;
        CancellationTokenSource? operationCancellation = null;
        var started = false;
        try
        {
            using (var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _unloadCancellation.Token))
                await _runGate.WaitAsync(admission.Token).ConfigureAwait(false);
            gateHeld = true;

            operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _unloadCancellation.Token);
            lock (_sync)
            {
                ThrowIfDisposedLocked();
                if (_shutdownStarted)
                    throw new OperationCanceledException(_unloadCancellation.Token);
                _activeCancellation = operationCancellation;
                _activeStarted = false;
            }

            var token = operationCancellation.Token;
            var probe = await ProbeAsync(token).ConfigureAwait(false);
            if (!probe.IsAvailable)
                return ExternalRunResult.Rejected(probe.Detail ?? "采集引擎不可用。");
            if (probe.IsBusy)
                return ExternalRunResult.Rejected(probe.Detail ?? "采集引擎正忙。");

            // Legendary nodes need their folklore tome read first (bought with scrips if needed),
            // the same as the fisher does.
            if (EnsureFolklore is { } ensureFolklore
                && await ensureFolklore(itemId, token).ConfigureAwait(false) is { } folkloreProblem)
                return ExternalRunResult.Rejected(folkloreProblem);

            if (EnsureHomeWorld is { } ensureHome
                && await PreviewGatherAsync(itemId, token).ConfigureAwait(false) is { WindowEnd: not null }
                && await ensureHome(token).ConfigureAwait(false) is { } worldProblem)
                return ExternalRunResult.Rejected(worldProblem);

            var baseline = await _framework.Run(() => _inventory.GetSnapshot(), token).ConfigureAwait(false);
            if (!baseline.IsAvailable)
                return ExternalRunResult.Rejected($"无法读取背包，未启动采集：{baseline.UnavailableReason ?? "未知原因"}");

            var counted = request.AlternativeItemIds.Append(itemId).Distinct().ToArray();
            var currentTotal = counted.Sum(id => baseline.GetItemCount(id).Total);
            var targetTotalLong = (long)currentTotal + quantity;
            if (targetTotalLong > 999_999)
                return ExternalRunResult.Rejected("当前持有量加本次数量超过 999999 上限。");
            var targetTotal = (int)targetTotalLong;

            var start = await _framework.Run(
                    () =>
                    {
                        if (_isExternalGatherBuddyRunning())
                            return (Success: false, Detail: "GatherBuddyReborn 正在自动采集，请先关闭它，避免两边同时控制角色。");
                        if (_engine.IsEnabled)
                            return (Success: false, Detail: "采集引擎在派发前进入忙碌状态。");

                        if (!_engine.TryStart(
                                itemId,
                                quantity,
                                request.MinimumCollectability,
                                new GatherStartOptions
                                {
                                    BonusItemIds = request.BonusItemIds,
                                    AlternativeItemIds = request.AlternativeItemIds,
                                    StayInDuty = request.StayInDuty,
                                },
                                out var detail))
                            return (Success: false, Detail: detail);

                        // The engine is running from here on: a cancel below must still stop it.
                        started = true;
                        lock (_sync)
                        {
                            if (_shutdownStarted || operationCancellation.IsCancellationRequested)
                                return (Success: false, Detail: "任务在派发期间被取消。");
                            _activeStarted = true;
                        }
                        return (Success: true, Detail: detail);
                    },
                    token)
                .ConfigureAwait(false);

            if (!start.Success)
            {
                if (started)
                {
                    var cleanup = await CleanupAsync().ConfigureAwait(false);
                    if (!cleanup.Success)
                        return ExternalRunResult.Indeterminate($"采集启动失败且停止未完成：{start.Detail}；{cleanup.Detail}");
                }
                return ExternalRunResult.Rejected(start.Detail);
            }

            _log.Information(
                $"[BuiltInGather] {request.Mode} gather started: item {itemId}, delta {quantity}, target total {targetTotal}, collectable={request.Collectable}, minimum={request.MinimumCollectability}. {start.Detail}");
            OperationProgress.Report($"采集：物品 {itemId} {currentTotal}/{targetTotal}（采集引擎已启动）");

            var policy = new BuiltInGatheringRunPolicy(
                targetTotal,
                currentTotal,
                MonotonicClock.UtcNowOffset,
                NoProgressLimit,
                TimedNodeWaitAllowance);

            string? lastReportedStatus = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                await Task.Delay(_pollInterval, token).ConfigureAwait(false);

                var (observation, statusText) = await ObserveAsync(counted, token).ConfigureAwait(false);
                var verdict = policy.Observe(observation, MonotonicClock.UtcNowOffset);
                if (verdict == BuiltInGatherVerdict.EngineStopped)
                {
                    // The last item and the engine's own stop can land in the same tick.
                    await Task.Delay(StopConfirmDelay, token).ConfigureAwait(false);
                    (observation, statusText) = await ObserveAsync(counted, token).ConfigureAwait(false);
                    verdict = policy.Observe(observation, MonotonicClock.UtcNowOffset);
                }

                Publish(IntegrationStatus.Available(
                    IntegrationName,
                    observation.EngineEnabled,
                    GetStatus().Version,
                    $"定向采集 {observation.CurrentTotal}/{targetTotal}；{statusText}"));
                // Show what the engine is doing (travel, job switch, waiting reason), not just counts.
                if (policy.ProgressedOnLastObservation || !string.Equals(statusText, lastReportedStatus, StringComparison.Ordinal))
                {
                    lastReportedStatus = statusText;
                    OperationProgress.Report(
                        $"{request.Schedule?.DescribeFill(itemId, DateTimeOffset.UtcNow) ?? "采集"}：{statusText}（{observation.CurrentTotal}/{targetTotal}）");
                }

                // A timed node that was given up for this window: a run nobody put other work behind stops
                // with the reason instead of sitting out a wait longer than the no-progress limit.
                if (verdict == BuiltInGatherVerdict.Continue && observation.EngineWaiting && !request.MayDefer)
                {
                    var (gaveUp, nextWindow) = await _framework.Run(
                            () => _engine.InterruptState == GatherInterruptState.Free && _engine.UnavailableReason is { } reason
                                ? (reason, _engine.TimeUntilGatherable(itemId))
                                : ((string?)null, (TimeSpan?)null),
                            token)
                        .ConfigureAwait(false);
                    if (gaveUp != null && (nextWindow is null || nextWindow > NoProgressLimit))
                    {
                        var cleanup = await CleanupAsync().ConfigureAwait(false);
                        _log.Warning($"[BuiltInGather] Item {itemId} stopped at {observation.CurrentTotal}/{targetTotal}: {gaveUp}");
                        return ExternalRunResult.Indeterminate(
                            $"采集停在 {observation.CurrentTotal}/{targetTotal}：{gaveUp}"
                            + (nextWindow is { } next ? $"，下次出现还要 {Math.Ceiling(next.TotalMinutes):0} 分钟。" : "。")
                            + cleanup.Detail);
                    }
                }

                if (request.MayDefer
                    && verdict == BuiltInGatherVerdict.Continue
                    && observation.EngineWaiting
                    && await _framework.Run(
                        () => _engine.InterruptState == GatherInterruptState.Free ? _engine.TimeUntilGatherable(itemId) : null,
                        token).ConfigureAwait(false) is { } wait
                    && GatherHandBackPolicy.ShouldDefer(request, wait, DateTimeOffset.UtcNow))
                {
                    // Read before the cleanup: stopping the engine ends the run it belongs to.
                    var skipped = await _framework.Run(() => _engine.UnavailableReason, token).ConfigureAwait(false);
                    var cleanup = await CleanupAsync().ConfigureAwait(false);
                    if (cleanup.Success)
                    {
                        _log.Information($"[BuiltInGather] Item {itemId} waits {wait.TotalMinutes:0.#} min for its node; deferring behind other gathering.{(skipped is null ? string.Empty : " " + skipped)}");
                        return ExternalRunResult.Defer($"{(skipped is null ? string.Empty : skipped + "；")}物品 {itemId} 的采集点 {wait.TotalMinutes:0.#} 分钟后才出现，先做后面的步骤。");
                    }

                    return ExternalRunResult.Indeterminate($"等待限时点时停止采集失败：{cleanup.Detail}");
                }

                // Time to leave for a timed node of another queued step: hand back what is done so far.
                if (verdict == BuiltInGatherVerdict.Continue
                    && request.Schedule?.YieldAt is { } yieldAt
                    && DateTimeOffset.UtcNow >= yieldAt
                    && GatherHandBackPolicy.ShouldYield(
                        request,
                        await _framework.Run(() => _engine.InterruptState, token).ConfigureAwait(false),
                        DateTimeOffset.UtcNow))
                {
                    var cleanup = await CleanupAsync().ConfigureAwait(false);
                    if (!cleanup.Success)
                        return ExternalRunResult.Indeterminate($"为限时采集点让路时停止采集失败：{cleanup.Detail}");
                    _log.Information(
                        $"[BuiltInGather] Item {itemId} paused at {observation.CurrentTotal}/{targetTotal} for the timed node of item {request.Schedule.WaitingForItemId}.");
                    return ExternalRunResult.Defer(
                        $"为限时采集点重新安排，物品 {itemId} 先停在 {observation.CurrentTotal}/{targetTotal}，回头再采剩下的。");
                }

                switch (verdict)
                {
                    case BuiltInGatherVerdict.Continue:
                        continue;

                    case BuiltInGatherVerdict.InventoryUnavailable:
                    {
                        var cleanup = await CleanupAsync().ConfigureAwait(false);
                        return ExternalRunResult.Indeterminate($"采集中无法读取背包。{cleanup.Detail}");
                    }

                    case BuiltInGatherVerdict.ReachedTarget:
                    {
                        // Bonus items: the engine is still at the node taking them and stops by
                        // itself once the node closes; stopping it now would close the node
                        // after the first item (the gathering log left a node
                        // that held two missing entries after one).
                        if (request.BonusItemIds.Count > 0 && observation.EngineEnabled)
                        {
                            var lingerUntil = MonotonicClock.UtcNow + BonusLinger;
                            while (MonotonicClock.UtcNow < lingerUntil)
                            {
                                await Task.Delay(_pollInterval, token).ConfigureAwait(false);
                                var (lingering, _) = await ObserveAsync(counted, token).ConfigureAwait(false);
                                if (!lingering.EngineEnabled)
                                    break;
                            }
                        }

                        // Stopped right away, the player would stand inside the Diadem and nothing after this
                        // could teleport: let the engine close the node and leave first.
                        var leaveUntil = MonotonicClock.UtcNow + DutyLeaveLimit;
                        while (MonotonicClock.UtcNow < leaveUntil
                               && await _framework.Run(() => _engine.IsEnabled && _engine.LeavesDutyBeforeEnding, token).ConfigureAwait(false))
                            await Task.Delay(_pollInterval, token).ConfigureAwait(false);

                        var cleanup = await CleanupAsync().ConfigureAwait(false);
                        if (!cleanup.Success)
                            return ExternalRunResult.Indeterminate($"已达到目标数量，但停止采集失败：{cleanup.Detail}");

                        // With more gathering queued, go straight to the next node; return once at the end.
                        var postGather = request.ReturnWhenDone
                            ? await RunPostGatherReturnAsync(token).ConfigureAwait(false)
                            : "后面还有采集，直接前往下一个采集点。";
                        return ExternalRunResult.Completed(
                            $"采集已达到目标总数 {observation.CurrentTotal}/{targetTotal}。{postGather}");
                    }

                    case BuiltInGatherVerdict.EngineStopped:
                    {
                        var reason = await _framework.Run(() => _engine.LastError ?? _engine.StatusText, token).ConfigureAwait(false);
                        var cleanup = await CleanupAsync().ConfigureAwait(false);
                        return ExternalRunResult.Indeterminate(
                            $"采集在达到目标前停止（{observation.CurrentTotal}/{targetTotal}）：{reason}。{cleanup.Detail}");
                    }

                    case BuiltInGatherVerdict.NoProgress:
                    {
                        var cleanup = await CleanupAsync().ConfigureAwait(false);
                        return ExternalRunResult.Indeterminate(
                            $"定向采集超过 {policy.ActiveLimit} 没有新的进展（{observation.CurrentTotal}/{targetTotal}，等待={observation.EngineWaiting}，状态={statusText}）。{cleanup.Detail}");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            var cleanup = started
                ? await CleanupAsync().ConfigureAwait(false)
                : CleanupResult.Ok("尚未派发采集任务。");
            return cleanup.Success
                ? ExternalRunResult.Cancelled("采集已取消，采集引擎已停止。")
                : ExternalRunResult.Indeterminate($"采集已取消，但停止未完成：{cleanup.Detail}");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[BuiltInGather] Targeted gather failed closed.");
            var cleanup = started
                ? await CleanupAsync().ConfigureAwait(false)
                : CleanupResult.Ok("未启动采集。");
            return started
                ? ExternalRunResult.Indeterminate($"采集可能已开始：{Describe(ex)}。{cleanup.Detail}")
                : ExternalRunResult.Rejected($"未启动采集：{Describe(ex)}");
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_activeCancellation, operationCancellation))
                {
                    _activeCancellation = null;
                    _activeStarted = false;
                }
            }
            operationCancellation?.Dispose();
            if (gateHeld)
                _runGate.Release();
        }
    }

    public async Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (cancellationToken.IsCancellationRequested)
            return ExternalRunResult.Rejected("停止请求在派发前已取消。");

        CancellationTokenSource? active;
        lock (_sync)
        {
            if (_shutdownStarted)
                return ExternalRunResult.Rejected("插件卸载流程正在负责采集清理。");
            active = _activeCancellation;
        }
        if (active == null)
            return ExternalRunResult.Rejected("当前没有由 Ruri 启动的采集任务。");

        try
        {
            active.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The run completed between the ownership check and cancellation.
        }

        var cleanup = await CleanupAsync().ConfigureAwait(false);
        return cleanup.Success
            ? ExternalRunResult.Cancelled("已停止采集。")
            : ExternalRunResult.Indeterminate($"停止采集未完成：{cleanup.Detail}");
    }

    public void BeginUnload()
    {
        CancellationTokenSource? active;
        lock (_sync)
        {
            _shutdownStarted = true;
            active = _activeCancellation;
            Volatile.Write(ref _status, IntegrationStatus.Unavailable(
                IntegrationName,
                _disposed ? "适配器已释放。" : "适配器正在卸载。",
                _status.Version));
        }

        try
        {
            active?.Cancel();
            _unloadCancellation.Cancel();
        }
        catch (AggregateException ex)
        {
            _log.Error(ex, "[BuiltInGather] Unload cancellation failed.");
        }
        catch (ObjectDisposedException)
        {
            // A completing run can dispose its linked source concurrently.
        }
    }

    /// <summary>Called synchronously while already on the framework thread during unload.</summary>
    public void StopOwnedRequestForUnload()
    {
        if (!_framework.IsInFrameworkUpdateThread)
            throw new InvalidOperationException("采集卸载清理必须在 Framework 线程执行。");

        BeginUnload();
        bool owned;
        lock (_sync)
            owned = _activeStarted;
        if (!owned && !_engine.IsEnabled)
            return;

        try
        {
            _engine.Stop();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[BuiltInGather] Unload stop failed.");
        }
    }

    public void Dispose()
    {
        BeginUnload();
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        try
        {
            _engine.Dispose();
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[BuiltInGather] Engine dispose failed.");
        }
        Publish(IntegrationStatus.Unavailable(IntegrationName, "适配器已释放。", _status.Version));
    }

    private TimeSpan StopConfirmDelay
        => _pollInterval * 2 < MaxStopConfirmDelay ? _pollInterval * 2 : MaxStopConfirmDelay;

    private IntegrationStatus ProbeOnFrameworkThread()
    {
        lock (_sync)
        {
            if (_shutdownStarted || _disposed)
                return IntegrationStatus.Unavailable(IntegrationName, "适配器正在卸载。");
        }

        if (!_engine.TryEnsureCreated(out var createDetail))
            return IntegrationStatus.Unavailable(IntegrationName, createDetail);

        var version = EngineOrigin;
        if (!_engine.IsNavigationAvailable)
            return IntegrationStatus.Unavailable(IntegrationName, "采集需要寻路插件，请安装并启用 Navex 或 vnavmesh 后重试。", version);

        if (_isExternalGatherBuddyRunning())
        {
            return IntegrationStatus.Available(
                IntegrationName,
                isBusy: true,
                version,
                "GatherBuddyReborn 正在自动采集，采集引擎暂不接管。");
        }

        return IntegrationStatus.Available(
            IntegrationName,
            _engine.IsEnabled,
            version,
            $"{createDetail} 状态：{_engine.StatusText}");
    }

    private async Task<(BuiltInGatherObservation Observation, string StatusText)> ObserveAsync(IReadOnlyCollection<uint> counted, CancellationToken token)
        => await _framework.Run(
                () =>
                {
                    var inventory = _inventory.GetSnapshot();
                    return (new BuiltInGatherObservation(
                            inventory.IsAvailable,
                            inventory.IsAvailable ? counted.Sum(id => inventory.GetItemCount(id).Total) : 0,
                            _engine.IsEnabled,
                            _engine.IsWaiting),
                        _engine.StatusText);
                },
                token)
            .ConfigureAwait(false);

    private async Task<CleanupResult> CleanupAsync()
    {
        using var cleanupCancellation = new CancellationTokenSource(CleanupTimeout);
        var cleanupToken = cleanupCancellation.Token;
        try
        {
            await _cleanupGate.WaitAsync(cleanupToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CleanupResult.Failed($"采集清理等待超过 {CleanupTimeout.TotalSeconds:0.#} 秒。");
        }

        try
        {
            var stop = await _framework.Run(
                    () =>
                    {
                        try
                        {
                            _engine.Stop();
                            return CleanupResult.Ok("采集已停止。");
                        }
                        catch (Exception ex)
                        {
                            return CleanupResult.Failed($"停止采集失败：{Describe(ex)}");
                        }
                    },
                    cleanupToken)
                .ConfigureAwait(false);
            if (_gatheringUiCloser is null)
                return stop;

            (bool Success, string Detail) ui;
            try
            {
                ui = await _gatheringUiCloser.CloseAsync(cleanupToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ui = (false, $"关闭原生采集界面失败：{Describe(ex)}");
            }

            if (stop.Success && ui.Success)
                return CleanupResult.Ok($"{stop.Detail} {ui.Detail}");

            var details = new List<string>();
            if (!stop.Success)
                details.Add(stop.Detail);
            if (!ui.Success)
                details.Add($"{ui.Detail} 后续步骤已暂停。");
            return CleanupResult.Failed(string.Join("；", details));
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[BuiltInGather] Cleanup dispatch failed.");
            return CleanupResult.Failed(Describe(ex));
        }
        finally
        {
            _cleanupGate.Release();
        }
    }

    public Task<TimeSpan?> TimeUntilGatherableAsync(uint itemId, CancellationToken cancellationToken = default)
        => _framework.Run(
            () => _engine.TryEnsureCreated(out _) ? _engine.TimeUntilGatherable(itemId) : null,
            cancellationToken);

    private readonly object _previewLock = new();
    private Dictionary<uint, TaskCompletionSource<GatherAvailability?>>? _previews;

    /// <summary>Everything asked before the framework thread gets to it is answered in one run.</summary>
    public Task<GatherAvailability?> PreviewGatherAsync(uint itemId, CancellationToken cancellationToken = default)
    {
        Task<GatherAvailability?> answer;
        bool first;
        lock (_previewLock)
        {
            first = _previews is null;
            _previews ??= [];
            if (!_previews.TryGetValue(itemId, out var pending))
                _previews[itemId] = pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            answer = pending.Task;
        }

        if (first)
            _ = AnswerPreviewsAsync();
        return answer.WaitAsync(cancellationToken);
    }

    /// <summary>Not cancellable: the run answers for every caller that joined it.</summary>
    private async Task AnswerPreviewsAsync()
    {
        Dictionary<uint, TaskCompletionSource<GatherAvailability?>>? batch = null;
        Dictionary<uint, TaskCompletionSource<GatherAvailability?>> Take()
        {
            lock (_previewLock)
            {
                var taken = _previews ?? [];
                _previews = null;
                return taken;
            }
        }

        try
        {
            await _framework.Run(
                () =>
                {
                    batch = Take();
                    var ready = _engine.TryEnsureCreated(out _);
                    foreach (var (id, pending) in batch)
                    {
                        try
                        {
                            pending.TrySetResult(ready ? _engine.PreviewGather(id) : null);
                        }
                        catch (Exception ex)
                        {
                            pending.TrySetException(ex);
                        }
                    }
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            foreach (var pending in (batch ?? Take()).Values)
                pending.TrySetException(ex);
        }
    }

    private async Task<string> RunPostGatherReturnAsync(CancellationToken cancellationToken)
    {
        GatherCompletionDestination destination;
        try
        {
            destination = _getReturnDestination();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[BuiltInGather] Could not read the post-gather return setting.");
            return $"返回设置读取失败：{Describe(ex)}";
        }

        if (destination == GatherCompletionDestination.None)
            return "未设置完成后返回。";
        if (_returnAfterGather == null)
            return "已采集成功，但 Lifestream 返回服务未接入。";

        try
        {
            var result = await _returnAfterGather(destination, cancellationToken).ConfigureAwait(false);
            if (!result.Success)
                _log.Warning($"[BuiltInGather] Gathering succeeded but post-gather return failed: {result.Detail}");
            return result.Detail;
        }
        catch (Exception ex)
        {
            // Gathering is already inventory-confirmed; a convenience return failure must never
            // downgrade it and make the order layer gather the same materials again.
            _log.Warning(ex, "[BuiltInGather] Gathering succeeded but post-gather return threw.");
            return $"已采集成功，但完成后返回失败：{Describe(ex)}";
        }
    }

    private IntegrationStatus Publish(IntegrationStatus status)
    {
        lock (_sync)
        {
            if (_disposed || status.IsAvailable && _shutdownStarted)
            {
                status = IntegrationStatus.Unavailable(
                    IntegrationName,
                    _disposed ? "适配器已释放。" : "适配器正在卸载。",
                    status.Version ?? _status.Version);
            }
            Volatile.Write(ref _status, status);
            return status;
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_sync)
            ThrowIfDisposedLocked();
    }

    private void ThrowIfDisposedLocked()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(BuiltInGatheringAdapter));
    }

    private static string Describe(Exception exception)
        => $"{exception.GetType().Name}: {exception.Message}";

    private readonly record struct CleanupResult(bool Success, string Detail)
    {
        public static CleanupResult Ok(string detail) => new(true, detail);
        public static CleanupResult Failed(string detail) => new(false, detail);
    }
}

/// <summary>Framework-thread handle to the gathering engine; separated for lazy creation.</summary>
internal interface IBuiltInGatheringEngine : IDisposable
{
    bool TryEnsureCreated(out string detail);
    bool IsEnabled { get; }
    bool IsWaiting { get; }

    /// <summary>Whether the current run can be stopped right now.</summary>
    GatherInterruptState InterruptState => GatherInterruptState.Free;
    string StatusText { get; }
    string? LastError { get; }

    /// <summary>Why the running item's timed node is skipped for its current window, or null.</summary>
    string? UnavailableReason => null;

    bool IsNavigationAvailable { get; }
    bool TryStart(uint itemId, int quantity, int minimumCollectability, out string detail);

    /// <summary>Start with bonus items (see <see cref="GatherExecutionRequest.BonusItemIds"/>).</summary>
    bool TryStart(uint itemId, int quantity, int minimumCollectability, IReadOnlyCollection<uint> bonusItemIds, out string detail)
        => TryStart(itemId, quantity, minimumCollectability, out detail);

    /// <summary>Start with everything a request may ask for.</summary>
    bool TryStart(uint itemId, int quantity, int minimumCollectability, GatherStartOptions options, out string detail)
        => TryStart(itemId, quantity, minimumCollectability, options.BonusItemIds, out detail);

    /// <summary>The run is inside a duty (云冠群岛) and leaves it by itself before it ends.</summary>
    bool LeavesDutyBeforeEnding => false;

    void Stop();
    FishLocationResult GetFishLocation(FishLocationQuery query);
    TimeSpan? TimeUntilGatherable(uint itemId) => null;
    GatherAvailability? PreviewGather(uint itemId) => TimeUntilGatherable(itemId) is { } wait ? new GatherAvailability(wait, false, false) : null;
}
