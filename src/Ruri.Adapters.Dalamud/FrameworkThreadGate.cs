using System;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Executes read-only game-memory reads on the Dalamud framework update thread.
/// Framework-thread callers read inline with unchanged semantics. Any other caller
/// (for example the external orchestration loop after an <c>await</c>) is marshaled
/// through <see cref="IFramework.RunOnFrameworkThread{T}(Func{T})"/> so unsafe
/// <c>InventoryManager</c>, object-table, and player-state access never races the
/// game thread. Dispatch failures and bounded-wait timeouts return the caller's
/// fail-closed value instead of an unknown state; exceptions thrown by the read
/// itself are rethrown unchanged to preserve the providers' existing contracts.
///
/// Plugin unload: <c>Dispose</c> runs on the framework thread, so a queued read cannot be
/// serviced until unload returns. <see cref="BeginShutdown"/> releases every waiting reader
/// immediately with its fail-closed value and makes later off-thread reads fail closed
/// without queuing, so unload never waits on (and never starves the pool with) blocked reads.
/// </summary>
internal static class FrameworkThreadGate
{
    /// <summary>
    /// Upper bound for an off-thread read. Aligned with the plugin's validated
    /// five-second shutdown bound; a framework thread that cannot service a read
    /// within this window is treated as unavailable, not retried.
    /// </summary>
    internal static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private static readonly ConditionalWeakTable<IFramework, CancellationTokenSource> Shutdowns = new();

    /// <summary>
    /// Marks <paramref name="framework"/> as unloading: pending off-thread reads return their
    /// fail-closed value now and future off-thread reads do not queue. Framework-thread reads
    /// still run inline because they cannot deadlock.
    /// </summary>
    public static void BeginShutdown(IFramework framework)
    {
        ArgumentNullException.ThrowIfNull(framework);
        var source = Shutdowns.GetValue(framework, static _ => new CancellationTokenSource());
        try
        {
            source.Cancel();
        }
        catch (AggregateException)
        {
            // Waiters only observe the token; a failing registration must not abort unload.
        }
    }

    /// <summary>True after <see cref="BeginShutdown"/> was called for this framework.</summary>
    public static bool IsShuttingDown(IFramework framework)
        => Shutdowns.TryGetValue(framework, out var source) && source.IsCancellationRequested;

    /// <param name="framework">Framework dispatcher owning the update thread.</param>
    /// <param name="read">Read-only projection executed on the framework thread.</param>
    /// <param name="failClosed">
    /// Factory for the fail-closed result used when the read cannot be dispatched or
    /// does not complete in time. Receives a diagnostic reason without game data.
    /// </param>
    public static T Read<T>(IFramework framework, Func<T> read, Func<string, T> failClosed)
    {
        ArgumentNullException.ThrowIfNull(framework);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(failClosed);

        if (framework.IsInFrameworkUpdateThread)
            return read();

        // Created on first use so a reader that starts waiting before unload still observes a
        // later BeginShutdown (one source per framework instance for the plugin lifetime).
        var shutdown = Shutdowns.GetValue(framework, static _ => new CancellationTokenSource()).Token;
        if (shutdown.IsCancellationRequested)
            return failClosed("插件正在卸载，跳过读取");

        Task<T> pending;
        try
        {
            pending = framework.RunOnFrameworkThread(read);
        }
        catch (Exception ex)
        {
            // Typically plugin unload racing a background poll; the framework queue
            // is gone, so the only safe answer is the fail-closed value.
            return failClosed($"无法切到游戏主线程读取（{ex.GetType().Name}）");
        }

        bool completed;
        try
        {
            completed = pending.Wait((int)ReadTimeout.TotalMilliseconds, shutdown);
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
        {
            // The queued read may still run after unload returns; it is side-effect free.
            return failClosed("插件正在卸载，已放弃读取");
        }
        catch (AggregateException ex)
        {
            var inner = ex.InnerException ?? ex;
            if (inner is TaskCanceledException && pending.IsCanceled)
                return failClosed("游戏主线程读取被取消");
            ExceptionDispatchInfo.Capture(inner).Throw();
            throw; // unreachable
        }

        if (!completed)
        {
            // The queued read may still run later; it is side-effect free, so the
            // orphaned execution is harmless. The caller must not act on unknown state.
            return failClosed("游戏主线程读取超时");
        }

        return pending.GetAwaiter().GetResult();
    }
}

/// <summary>Public lifetime hook for <see cref="FrameworkThreadGate"/> used by the plugin entry point.</summary>
public static class FrameworkThreadGateLifetime
{
    /// <summary>
    /// Call first thing in plugin <c>Dispose</c>: releases background readers waiting for the
    /// framework thread (which is busy running Dispose) with their fail-closed values.
    /// </summary>
    public static void BeginShutdown(IFramework framework) => FrameworkThreadGate.BeginShutdown(framework);

    /// <summary>True once unload started; callers should not queue new framework work.</summary>
    public static bool IsShuttingDown(IFramework framework) => FrameworkThreadGate.IsShuttingDown(framework);
}
