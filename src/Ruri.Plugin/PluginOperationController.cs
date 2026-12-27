using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;

namespace Ruri;

internal enum PluginOperationKind
{
    Execution,
    PlanCheck,
}

/// <summary>Read-only view of the active operation for UI/diagnostics.</summary>
internal sealed record PluginOperationStatus(
    string Name,
    PluginOperationKind Kind,
    string? Phase,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset LastProgressAtUtc,
    TimeSpan SinceLastProgress,
    bool IsStopping,
    TimeSpan? SinceStopRequested,
    bool IsStalled);

/// <summary>An operation whose single-operation ownership was force-released after a stop timeout.</summary>
internal sealed record AbandonedOperationInfo(
    string Name,
    string? Phase,
    DateTimeOffset AbandonedAtUtc,
    bool HasExited);

/// <summary>
/// Watchdog policy for <see cref="PluginOperationController"/>. All values are deliberately
/// generous: the watchdog only diagnoses and never cancels work on its own; the stop grace
/// period only applies after the user (or unload/emergency stop) already requested cancellation.
/// </summary>
internal sealed record PluginOperationWatchdogOptions
{
    /// <summary>
    /// Default no-progress warning threshold. Ten minutes covers the longest legitimate silent
    /// phase we know of between progress reports (a 10-minute native teleport/world-visit
    /// timeout); longer waits such as fishing windows produce a warning but are not stopped.
    /// </summary>
    public static readonly TimeSpan DefaultStallWarningThreshold = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Default bound between a stop request and forced release of operation ownership. The
    /// slowest bounded cleanup path after cancellation is about 15-20 seconds (Questionable stop
    /// confirmation 15 s, GatherBuddy list restore 8 s, Omni cancellation 5 s); 45 s leaves
    /// headroom so a healthy operation is never abandoned.
    /// </summary>
    public static readonly TimeSpan DefaultStopGracePeriod = TimeSpan.FromSeconds(45);

    /// <summary>How often the background watchdog re-evaluates the active operation.</summary>
    public static readonly TimeSpan DefaultEvaluationInterval = TimeSpan.FromSeconds(5);

    public static PluginOperationWatchdogOptions Default { get; } = new();

    /// <summary>Background evaluation period; <see cref="Timeout.InfiniteTimeSpan"/> disables the loop (tests).</summary>
    public TimeSpan EvaluationInterval { get; init; } = DefaultEvaluationInterval;

    public TimeSpan StopGracePeriod { get; init; } = DefaultStopGracePeriod;

    /// <summary>Read on every evaluation so configuration changes take effect immediately.</summary>
    public Func<TimeSpan> StallWarningThreshold { get; init; } = static () => DefaultStallWarningThreshold;

    /// <summary>Invoked once per threshold multiple while no progress is reported.</summary>
    public Action<PluginOperationStatus>? OnStalled { get; init; }

    /// <summary>Invoked when ownership is force-released because a stop did not complete in time.</summary>
    public Action<PluginOperationStatus>? OnAbandoned { get; init; }

    /// <summary>Invoked when a previously abandoned operation finally exits.</summary>
    public Action<AbandonedOperationInfo>? OnAbandonedExited { get; init; }

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}

/// <summary>
/// Owns the plugin's single active operation and its cancellation lifetime.
///
/// Operations always start on the thread pool, never inline on the caller (normally the
/// ImGui/framework thread), so a slow synchronous prefix such as plan import, preflight or a
/// cached solver result can never freeze a frame. Each operation receives an ambient
/// <see cref="OperationProgress"/> sink; a no-progress watchdog reports suspected stalls with
/// the current phase, and a stop that does not complete within the grace period force-releases
/// ownership so the plugin never stays permanently wedged in "running".
/// </summary>
internal sealed class PluginOperationController
{
    private readonly object _sync = new();
    private readonly Action<string, Exception>? _onUnhandledException;
    private readonly Action? _onCancel;
    private readonly PluginOperationWatchdogOptions _watchdog;
    private readonly TimeProvider _time;
    private ActiveOperation? _active;
    private AbandonedOperationInfo? _lastAbandoned;
    private ActiveOperation? _lastAbandonedSource;
    private int _liveAbandonedCount;
    private bool _isShuttingDown;

    public PluginOperationController(
        Action<string, Exception>? onUnhandledException = null,
        Action? onCancel = null,
        PluginOperationWatchdogOptions? watchdog = null)
    {
        _onUnhandledException = onUnhandledException;
        _onCancel = onCancel;
        _watchdog = watchdog ?? PluginOperationWatchdogOptions.Default;
        _time = _watchdog.TimeProvider ?? TimeProvider.System;
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
                return _active != null;
        }
    }

    public string? ActiveOperationName
    {
        get
        {
            lock (_sync)
                return _active?.Name;
        }
    }

    public PluginOperationKind? ActiveOperationKind
    {
        get
        {
            lock (_sync)
                return _active?.Kind;
        }
    }

    /// <summary>True after a stop was requested for the active operation and it has not exited yet.</summary>
    public bool IsStopping
    {
        get
        {
            lock (_sync)
                return _active?.IsCancelRequested == true;
        }
    }

    /// <summary>Most recent operation whose ownership was force-released after a stop timeout.</summary>
    public AbandonedOperationInfo? LastAbandonedOperation
    {
        get
        {
            lock (_sync)
                return _lastAbandoned;
        }
    }

    /// <summary>Number of force-released operations whose tasks have still not exited.</summary>
    public int LiveAbandonedOperationCount => Volatile.Read(ref _liveAbandonedCount);

    /// <summary>Snapshot of the active operation, or null when idle.</summary>
    public PluginOperationStatus? GetStatus()
    {
        ActiveOperation? active;
        lock (_sync)
            active = _active;
        return active?.CreateStatus(_time, SafeStallThreshold());
    }

    public bool TryStart(string name, Func<CancellationToken, Task> operation)
        => TryStart(name, PluginOperationKind.Execution, operation);

    public bool TryStart(
        string name,
        PluginOperationKind kind,
        Func<CancellationToken, Task> operation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(operation);

        ActiveOperation active;
        lock (_sync)
        {
            if (_isShuttingDown || _active != null)
                return false;

            active = new ActiveOperation(name, kind, _time);
            _active = active;
        }

        // Never pass the operation token to Task.Run: a stop requested before the pool picks the
        // delegate up would cancel the proxy task without running the delegate, and operations
        // that publish their own terminal state (data initialization) would then never do so.
        var operationTask = Task.Run(() => StartOnPool(active, operation));
        _ = ObserveAsync(active, operationTask);
        return true;
    }

    public void Cancel(bool forceExternalCleanup = false)
    {
        ActiveOperation? active;
        lock (_sync)
            active = _active;

        active?.MarkCancelRequested();
        try
        {
            active?.CancellationSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Completion raced with cancellation; the operation is already stopped.
        }
        catch (AggregateException ex)
        {
            ReportUnhandled(active?.Name ?? "operation cancellation", ex);
        }

        if (!forceExternalCleanup && active?.Kind == PluginOperationKind.PlanCheck)
            return;

        try
        {
            _onCancel?.Invoke();
        }
        catch (Exception ex)
        {
            ReportUnhandled(active?.Name ?? "external cancellation cleanup", ex);
        }
    }

    public bool BeginShutdownAndWait(TimeSpan timeout)
    {
        ActiveOperation? active;
        lock (_sync)
        {
            _isShuttingDown = true;
            active = _active;
        }

        if (active == null)
            return true;

        Cancel(forceExternalCleanup: true);
        return active.Completion.Wait(timeout);
    }

    /// <summary>
    /// Evaluates the stall warning and stop-grace rules once. The background loop calls this
    /// periodically; tests call it directly after advancing a fake clock.
    /// </summary>
    internal void EvaluateWatchdog()
    {
        ActiveOperation? active;
        lock (_sync)
            active = _active;
        if (active != null)
            EvaluateWatchdog(active);
    }

    private static Task StartOnPool(ActiveOperation active, Func<CancellationToken, Task> operation)
    {
        // The AsyncLocal sink flows into every continuation of this operation only.
        OperationProgress.Enter(active);
        return operation(active.Token)
            ?? Task.FromException(new InvalidOperationException("任务没有启动"));
    }

    private void EvaluateWatchdog(ActiveOperation active)
    {
        if (active.Completion.IsCompleted)
            return;

        var threshold = SafeStallThreshold();
        var status = active.CreateStatus(_time, threshold);
        if (status.IsStopping)
        {
            if (status.SinceStopRequested is not { } sinceStop
                || sinceStop < _watchdog.StopGracePeriod)
            {
                return;
            }

            AbandonedOperationInfo? abandoned = null;
            lock (_sync)
            {
                if (ReferenceEquals(_active, active) && !active.Completion.IsCompleted)
                {
                    _active = null;
                    active.MarkAbandoned();
                    abandoned = new AbandonedOperationInfo(
                        active.Name,
                        status.Phase,
                        _time.GetUtcNow(),
                        HasExited: false);
                    _lastAbandoned = abandoned;
                    _lastAbandonedSource = active;
                    Interlocked.Increment(ref _liveAbandonedCount);
                }
            }

            if (abandoned != null)
                InvokeCallback(_watchdog.OnAbandoned, status, active.Name);
            return;
        }

        if (active.TryClaimStallWarning(status.SinceLastProgress, threshold))
            InvokeCallback(_watchdog.OnStalled, status with { IsStalled = true }, active.Name);
    }

    private TimeSpan SafeStallThreshold()
    {
        try
        {
            var threshold = _watchdog.StallWarningThreshold();
            return threshold > TimeSpan.Zero
                ? threshold
                : PluginOperationWatchdogOptions.DefaultStallWarningThreshold;
        }
        catch
        {
            return PluginOperationWatchdogOptions.DefaultStallWarningThreshold;
        }
    }

    private async Task ObserveAsync(ActiveOperation active, Task operationTask)
    {
        try
        {
            var interval = _watchdog.EvaluationInterval;
            if (interval > TimeSpan.Zero && interval != Timeout.InfiniteTimeSpan)
            {
                while (!operationTask.IsCompleted)
                {
                    await Task.WhenAny(operationTask, Task.Delay(interval, _time))
                        .ConfigureAwait(false);
                    if (!operationTask.IsCompleted)
                        EvaluateWatchdog(active);
                }
            }

            await operationTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (active.CancellationSource.IsCancellationRequested)
        {
            // Cancellation is an expected terminal state owned by this controller.
        }
        catch (Exception ex)
        {
            ReportUnhandled(active.Name, ex);
        }
        finally
        {
            active.CancellationSource.Dispose();

            AbandonedOperationInfo? exited = null;
            lock (_sync)
            {
                if (ReferenceEquals(_active, active))
                    _active = null;
                if (active.IsAbandoned)
                {
                    Interlocked.Decrement(ref _liveAbandonedCount);
                    exited = new AbandonedOperationInfo(
                        active.Name,
                        active.Phase,
                        _time.GetUtcNow(),
                        HasExited: true);
                    if (ReferenceEquals(_lastAbandonedSource, active) && _lastAbandoned is { } last)
                        _lastAbandoned = last with { HasExited = true };
                }
            }

            active.CompletionSource.TrySetResult();
            if (exited != null)
            {
                try
                {
                    _watchdog.OnAbandonedExited?.Invoke(exited);
                }
                catch (Exception ex)
                {
                    ReportUnhandled(active.Name, ex);
                }
            }
        }
    }

    private void InvokeCallback(
        Action<PluginOperationStatus>? callback,
        PluginOperationStatus status,
        string operationName)
    {
        if (callback == null)
            return;
        try
        {
            callback(status);
        }
        catch (Exception ex)
        {
            ReportUnhandled(operationName, ex);
        }
    }

    private void ReportUnhandled(string operationName, Exception exception)
    {
        try
        {
            _onUnhandledException?.Invoke(operationName, exception);
        }
        catch
        {
            // Error reporting must never fault the lifecycle task.
        }
    }

    private sealed class ActiveOperation : IOperationProgressSink
    {
        private readonly object _gate = new();
        private readonly TimeProvider _time;
        private readonly long _startedTimestamp;
        private string? _phase;
        private long _lastProgressTimestamp;
        private DateTimeOffset _lastProgressUtc;
        private long? _cancelRequestedTimestamp;
        private int _stallWarnings;
        private bool _abandoned;

        public ActiveOperation(string name, PluginOperationKind kind, TimeProvider time)
        {
            Name = name;
            Kind = kind;
            _time = time;
            CancellationSource = new CancellationTokenSource();
            Token = CancellationSource.Token;
            _startedTimestamp = time.GetTimestamp();
            StartedAtUtc = time.GetUtcNow();
            _lastProgressTimestamp = _startedTimestamp;
            _lastProgressUtc = StartedAtUtc;
        }

        public string Name { get; }
        public PluginOperationKind Kind { get; }
        public CancellationTokenSource CancellationSource { get; }
        public CancellationToken Token { get; }
        public DateTimeOffset StartedAtUtc { get; }

        public TaskCompletionSource CompletionSource { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Completion => CompletionSource.Task;

        public bool IsCancelRequested
        {
            get
            {
                lock (_gate)
                    return _cancelRequestedTimestamp.HasValue;
            }
        }

        public bool IsAbandoned
        {
            get
            {
                lock (_gate)
                    return _abandoned;
            }
        }

        public string? Phase
        {
            get
            {
                lock (_gate)
                    return _phase;
            }
        }

        public void Report(string? phase)
        {
            var now = _time.GetTimestamp();
            var nowUtc = _time.GetUtcNow();
            lock (_gate)
            {
                if (!string.IsNullOrWhiteSpace(phase))
                    _phase = phase.Trim();
                _lastProgressTimestamp = now;
                _lastProgressUtc = nowUtc;
                _stallWarnings = 0;
            }
        }

        public void MarkCancelRequested()
        {
            var now = _time.GetTimestamp();
            lock (_gate)
                _cancelRequestedTimestamp ??= now;
        }

        public void MarkAbandoned()
        {
            lock (_gate)
                _abandoned = true;
        }

        /// <summary>Claims the next warning slot (one per threshold multiple of silence).</summary>
        public bool TryClaimStallWarning(TimeSpan sinceLastProgress, TimeSpan threshold)
        {
            lock (_gate)
            {
                if (sinceLastProgress < threshold * (_stallWarnings + 1))
                    return false;
                _stallWarnings++;
                return true;
            }
        }

        public PluginOperationStatus CreateStatus(TimeProvider time, TimeSpan stallThreshold)
        {
            lock (_gate)
            {
                var sinceProgress = time.GetElapsedTime(_lastProgressTimestamp);
                TimeSpan? sinceStop = _cancelRequestedTimestamp is { } stopAt
                    ? time.GetElapsedTime(stopAt)
                    : null;
                return new PluginOperationStatus(
                    Name,
                    Kind,
                    _phase,
                    StartedAtUtc,
                    _lastProgressUtc,
                    sinceProgress < TimeSpan.Zero ? TimeSpan.Zero : sinceProgress,
                    _cancelRequestedTimestamp.HasValue,
                    sinceStop,
                    sinceProgress >= stallThreshold);
            }
        }
    }
}
