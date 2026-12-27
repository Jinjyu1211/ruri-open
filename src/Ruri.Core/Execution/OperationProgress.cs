using System;
using System.Threading;

namespace Ruri.Core.Execution;

/// <summary>
/// Receives phase and progress heartbeats from code running inside one managed operation.
/// Implementations must be thread-safe, cheap and must never throw: reports arrive from the
/// framework thread, thread-pool continuations and provider callbacks.
/// </summary>
public interface IOperationProgressSink
{
    /// <param name="phase">New human-readable phase, or null to keep the current phase.</param>
    void Report(string? phase);
}

/// <summary>
/// Ambient, flow-scoped progress reporting for the single active plugin operation.
///
/// The operation owner installs a sink with <see cref="Enter"/> before invoking the operation
/// delegate. Because the sink is stored in an <see cref="AsyncLocal{T}"/>, every awaited
/// continuation, <c>Task.Run</c> and framework callback started by that operation reports to the
/// same owner, while unrelated work (UI previews, other tests) never sees it. Code outside an
/// operation can call these methods freely; they are no-ops without an installed sink.
///
/// Report only real transitions or measurable progress (a step started, an item arrived, a
/// loading screen ended). Calling <see cref="Report"/> from every iteration of a polling loop
/// would hide a stall from the no-progress watchdog.
/// </summary>
public static class OperationProgress
{
    private static readonly AsyncLocal<IOperationProgressSink?> CurrentSink = new();

    /// <summary>The sink of the operation that owns the current asynchronous flow, if any.</summary>
    public static IOperationProgressSink? Current => CurrentSink.Value;

    /// <summary>Records progress and replaces the displayed phase.</summary>
    public static void Report(string phase)
    {
        if (string.IsNullOrWhiteSpace(phase))
            return;
        SafeReport(phase);
    }

    /// <summary>Records progress without changing the displayed phase.</summary>
    public static void Touch() => SafeReport(null);

    /// <summary>
    /// Installs <paramref name="sink"/> for the current asynchronous flow. Disposing the scope
    /// restores the previous sink for the remainder of the calling flow only.
    /// </summary>
    public static IDisposable Enter(IOperationProgressSink? sink)
    {
        var previous = CurrentSink.Value;
        CurrentSink.Value = sink;
        return new Scope(previous);
    }

    private static void SafeReport(string? phase)
    {
        var sink = CurrentSink.Value;
        if (sink is null)
            return;
        try
        {
            sink.Report(phase);
        }
        catch
        {
            // Diagnostics must never change the outcome of the operation being observed.
        }
    }

    private sealed class Scope(IOperationProgressSink? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                CurrentSink.Value = previous;
        }
    }
}
