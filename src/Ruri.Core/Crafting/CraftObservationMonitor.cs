using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;

namespace Ruri.Core.Crafting;

/// <summary>Thread-safe publication and waiting around <see cref="CraftObservationStateMachine"/>.</summary>
public sealed class CraftObservationMonitor : ICraftStateObserver
{
    private readonly object _sync = new();
    private readonly CraftObservationStateMachine _stateMachine = new();
    private TaskCompletionSource<long> _changed = CreateSignal();

    public CraftSnapshot Apply(CraftObservationFrame frame)
    {
        TaskCompletionSource<long>? completedSignal = null;
        CraftSnapshot snapshot;
        lock (_sync)
        {
            var previousRevision = _stateMachine.Current.Revision;
            snapshot = _stateMachine.Apply(frame);
            if (snapshot.Revision != previousRevision)
            {
                completedSignal = _changed;
                _changed = CreateSignal();
            }
        }

        completedSignal?.TrySetResult(snapshot.Revision);
        return snapshot;
    }

    public CraftSnapshot GetCurrentState()
    {
        lock (_sync)
            return _stateMachine.Current;
    }

    public async Task<CraftSnapshot> WaitForStateChangeAsync(
        long previousRevision,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        if (previousRevision < 0)
            throw new ArgumentOutOfRangeException(nameof(previousRevision));
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            Task<long> signal;
            lock (_sync)
            {
                var current = _stateMachine.Current;
                if (current.Revision > previousRevision)
                    return current;
                signal = _changed.Task;
            }

            var remaining = timeout == Timeout.InfiniteTimeSpan
                ? Timeout.InfiniteTimeSpan
                : timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            {
                throw new TimeoutException(
                    $"等待制作状态刷新超时（版本 {previousRevision}）{Describe(GetCurrentState())}。");
            }

            try
            {
                await signal.WaitAsync(remaining, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    $"等待制作状态刷新超时（版本 {previousRevision}）{Describe(GetCurrentState())}。");
            }
        }
    }

    /// <summary>What the last accepted state was (2026-11-29: the game had done the action, ruri saw nothing new).</summary>
    private static string Describe(CraftSnapshot state)
        => state.IsAvailable
            ? $"：最后的状态 第 {state.Step?.Index ?? 0} 步 进展 {state.Step?.Progress ?? 0}，可行动 {state.CanExecuteAction}，执行中 {state.IsActionExecuting}，制作中 {state.IsCrafting}"
            : $"：最后的状态不可用（{state.ErrorMessage}）";

    private static TaskCompletionSource<long> CreateSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
