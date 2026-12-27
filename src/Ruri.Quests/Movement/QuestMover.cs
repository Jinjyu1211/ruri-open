using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Timing;

namespace Ruri.Quests.Movement;

/// <summary>Distances and times of <see cref="QuestMover"/>.</summary>
public sealed record QuestMoverOptions
{
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>A trip without a mount preference rides from this distance on.</summary>
    public float MountDistance { get; init; } = 50f;

    public TimeSpan GroundSearchTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Flight searches over a whole zone take longer than ground searches.</summary>
    public TimeSpan FlightSearchTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>For flights the data does not ask for.</summary>
    public TimeSpan OptionalFlightSearchTimeout { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>Mesh not ready and its build not moving on for this long.</summary>
    public TimeSpan MeshStallTimeout { get; init; } = TimeSpan.FromSeconds(90);

    public TimeSpan MeshBuildTimeout { get; init; } = TimeSpan.FromMinutes(10);

    public TimeSpan LoadTimeout { get; init; } = TimeSpan.FromSeconds(90);

    public TimeSpan MountTimeout { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>How long the game may refuse a mount before the trip walks.</summary>
    public TimeSpan MountRefusedTimeout { get; init; } = TimeSpan.FromSeconds(3);

    public TimeSpan MountRetry { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan LandTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan LandRetry { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>No progress for this long: the next step of the watchdog.</summary>
    public TimeSpan WatchdogInterval { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>A talk or window that holds the player this long ends the trip.</summary>
    public TimeSpan EventTimeout { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>End of any trip, pauses included.</summary>
    public TimeSpan HardLimit { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>Build the mesh again (once per territory) when neither a flight nor a ground path exists.</summary>
    public bool RebuildMesh { get; init; } = true;
}

/// <summary>
/// Moves the player to a point of the current territory through vnavmesh. Every call returns: arrival, a reason,
/// or cancellation. One trip at a time; the path is stopped when the call returns.
/// </summary>
public sealed class QuestMover
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private CancellationTokenSource? _current;

    /// <param name="log">Diagnostics in English.</param>
    /// <param name="now">Clock for all timeouts; default: <see cref="MonotonicClock"/>.</param>
    /// <param name="delay">Waiting between reads; default: <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    public QuestMover(
        IQuestMoveGame game,
        QuestMoverOptions? options = null,
        PathCorrections? corrections = null,
        Action<string>? log = null,
        Func<DateTime>? now = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        Game = game ?? throw new ArgumentNullException(nameof(game));
        Options = options ?? new QuestMoverOptions();
        Corrections = corrections ?? PathCorrections.Default;
        Log = log ?? (static _ => { });
        Now = now ?? (static () => MonotonicClock.UtcNow);
        Delay = delay ?? Task.Delay;
    }

    internal IQuestMoveGame Game { get; }

    internal QuestMoverOptions Options { get; }

    internal PathCorrections Corrections { get; }

    internal Action<string> Log { get; }

    internal Func<DateTime> Now { get; }

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; }

    /// <summary>Territories whose mesh was rebuilt already.</summary>
    internal HashSet<uint> RebuiltTerritories { get; } = [];

    /// <summary>Does not throw for anything that happens on the way; cancellation is an outcome, too.</summary>
    public async Task<MoveResult> MoveAsync(MoveRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await RunAsync(trip => trip.RunAsync(request), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lands (does not dismount). True at once when not in flight.</summary>
    public async Task<bool> LandAsync(CancellationToken cancellationToken)
        => (await RunAsync(static trip => trip.LandHereAsync(), cancellationToken).ConfigureAwait(false)).Arrived;

    /// <summary>Ends a running trip as cancelled and stops the path.</summary>
    public async Task StopAsync()
    {
        lock (_sync)
            _current?.Cancel();
        await StopPathAsync().ConfigureAwait(false);
    }

    internal async Task StopPathAsync()
    {
        try
        {
            await Game.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"Stopping the path failed: {ex.Message}");
        }
    }

    private async Task<MoveResult> RunAsync(Func<MoveTrip, Task<MoveResult>> run, CancellationToken cancellationToken)
    {
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled;
        }

        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_sync)
            _current = source;
        MoveTrip? trip = null;
        try
        {
            trip = new MoveTrip(this, source.Token);
            return await run(trip).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            return Cancelled;
        }
        catch (Exception ex)
        {
            Log($"Trip failed: {ex}");
            return new MoveResult(MoveOutcome.Unavailable, "移动时出错，原因见日志");
        }
        finally
        {
            if (trip?.PathStarted == true)
                await StopPathAsync().ConfigureAwait(false);
            lock (_sync)
                _current = null;
            source.Dispose();
            _gate.Release();
        }
    }

    private static MoveResult Cancelled => new(MoveOutcome.Cancelled, "移动被取消");
}
