using System;
using System.Collections.Generic;
using Ruri.Core.Integrations;

namespace Ruri.Core.Execution;

/// <summary>One pending gather (or fishing) step as the timed-node planner sees it.</summary>
/// <param name="ItemId">Item to gather.</param>
/// <param name="Remaining">How many are still missing.</param>
/// <param name="Wait">Zero when it can be gathered now, else the time until its next window opens.</param>
/// <param name="WindowEnd">End of the current (or next) window; null when the node is always up.</param>
public sealed record TimedGatherCandidate(uint ItemId, int Remaining, TimeSpan Wait, DateTimeOffset? WindowEnd)
{
    public bool InCurrentZone { get; init; }

    public bool CurrentJob { get; init; }

    /// <summary>False when the provider cannot stop on time (fishing, the Diadem): it must fit in the gap whole.</summary>
    public bool CanInterrupt { get; init; } = true;

    /// <summary>Rough time for the remaining quantity, travel excluded.</summary>
    public TimeSpan Estimate { get; init; }

    public bool IsTimed => Wait > TimeSpan.Zero || WindowEnd is not null;
}

public sealed record TimedGatherOptions
{
    public static readonly TimedGatherOptions Default = new();

    /// <summary>Other gathering ends this long before the next timed window opens.</summary>
    public TimeSpan TravelMargin { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>Shorter gaps are not worth starting other gathering for.</summary>
    public TimeSpan MinimumFill { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Added to <see cref="MinimumFill"/> when the other gathering is in another zone.</summary>
    public TimeSpan TravelAllowance { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>An open window with less than this left cannot be reached from another zone any more.</summary>
    public TimeSpan MinimumOpen { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The same for a node in the current zone.</summary>
    public TimeSpan MinimumOpenInZone { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// A running step gives up its wait for other gathering only above this. Must stay above the
    /// longest gap the planner would simply wait out, or the two would hand the step back and forth.
    /// </summary>
    public TimeSpan DeferThreshold => TravelMargin + MinimumFill + TravelAllowance + TimeSpan.FromSeconds(30);
}

public enum TimedGatherChoiceKind
{
    /// <summary>A timed node that is up now.</summary>
    Open,

    /// <summary>Something else that can be gathered while a timed node is not up.</summary>
    Fill,

    /// <summary>Nothing else fits: wait for the timed node that opens soonest.</summary>
    Wait,
}

/// <param name="Index">The candidate to run next.</param>
/// <param name="YieldAt">When that run has to stop (with what it has) for a timed node; null = no limit.</param>
/// <param name="WaitingIndex">The timed candidate being waited for, or -1.</param>
/// <param name="WaitingOpensAt">When that one opens.</param>
public sealed record TimedGatherChoice(
    int Index,
    TimedGatherChoiceKind Kind,
    DateTimeOffset? YieldAt = null,
    int WaitingIndex = -1,
    DateTimeOffset? WaitingOpensAt = null);

/// <summary>
/// Picks what to gather next when some of the pending items are on timed nodes: an open timed
/// node that closes soonest; else something that can be gathered now, stopped in time for the next
/// window; else the timed node that opens soonest. Pure. Gather steps depend on nothing, so any
/// order of them is valid.
/// </summary>
public static class TimedGatherPlanner
{
    /// <summary>A closing window that cannot be reached any more is looked at again this long after it ends.</summary>
    private static readonly TimeSpan ReplanAfterClose = TimeSpan.FromSeconds(5);

    /// <summary>Null when no candidate is timed: the caller keeps its own order.</summary>
    public static TimedGatherChoice? Choose(
        IReadOnlyList<TimedGatherCandidate> candidates,
        DateTimeOffset now,
        TimedGatherOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        options ??= TimedGatherOptions.Default;

        int open = -1, next = -1, closing = -1;
        var anyTimed = false;
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (!candidate.IsTimed)
                continue;
            anyTimed = true;
            if (candidate.Wait > TimeSpan.Zero)
            {
                if (next < 0 || candidate.Wait < candidates[next].Wait)
                    next = i;
            }
            else if (IsReachable(candidate, now, options))
            {
                if (open < 0 || candidate.WindowEnd < candidates[open].WindowEnd)
                    open = i;
            }
            else if (closing < 0 || candidate.WindowEnd < candidates[closing].WindowEnd)
            {
                closing = i;
            }
        }

        if (!anyTimed)
            return null;
        if (open >= 0)
            return new TimedGatherChoice(open, TimedGatherChoiceKind.Open);

        DateTimeOffset? opensAt = next >= 0 ? now + candidates[next].Wait : null;
        var stopAt = opensAt - options.TravelMargin;
        // The next opening of a window that is just closing is unknown until it closed, so this run
        // stops once for a new look (it only costs a restart) instead of going on past an opening
        // nobody knew about.
        DateTimeOffset? recheck = closing >= 0
            ? Later(candidates[closing].WindowEnd!.Value + ReplanAfterClose, now + options.MinimumFill)
            : null;
        if (recheck is not null && (stopAt is null || recheck < stopAt))
            stopAt = recheck;

        var fill = -1;
        for (var i = 0; i < candidates.Count; i++)
        {
            if (Fits(candidates[i], opensAt is null ? null : opensAt - now, options)
                && (fill < 0 || FillScore(candidates[i]) > FillScore(candidates[fill])))
            {
                fill = i;
            }
        }

        if (fill >= 0)
        {
            return new TimedGatherChoice(
                fill,
                TimedGatherChoiceKind.Fill,
                candidates[fill].CanInterrupt ? stopAt : null,
                next >= 0 ? next : closing,
                opensAt);
        }

        return next >= 0
            ? new TimedGatherChoice(next, TimedGatherChoiceKind.Wait, recheck, next, opensAt)
            : new TimedGatherChoice(closing, TimedGatherChoiceKind.Wait, candidates.Count > 1 ? recheck : null, closing);
    }

    /// <summary>
    /// When the soonest candidate other than <paramref name="chosen"/> can be worked on, or null.
    /// Counts only what can be interrupted (see <see cref="ShortestWholeFill"/> for the rest).
    /// </summary>
    public static DateTimeOffset? OtherReadyAt(
        IReadOnlyList<TimedGatherCandidate> candidates,
        int chosen,
        DateTimeOffset now,
        TimedGatherOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        options ??= TimedGatherOptions.Default;
        DateTimeOffset? soonest = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            // A window that is already closing has no known next opening; the choice's time limit
            // brings it up again once it closed.
            if (i == chosen || !candidate.IsTimed && !candidate.CanInterrupt
                || candidate.Wait <= TimeSpan.Zero && !IsReachable(candidate, now, options))
                continue;
            var readyAt = candidate.Wait > TimeSpan.Zero ? now + candidate.Wait : now;
            if (soonest is not { } best || readyAt < best)
                soonest = readyAt;
        }

        return soonest;
    }

    /// <summary>The shortest gap in which some other candidate that cannot be interrupted fits whole, or null.</summary>
    public static TimeSpan? ShortestWholeFill(
        IReadOnlyList<TimedGatherCandidate> candidates,
        int chosen,
        TimedGatherOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        options ??= TimedGatherOptions.Default;
        TimeSpan? shortest = null;
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (i == chosen || candidate.IsTimed || candidate.CanInterrupt)
                continue;
            var gap = WholeGap(candidate, options);
            if (shortest is not { } best || gap < best)
                shortest = gap;
        }

        return shortest;
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static bool IsReachable(TimedGatherCandidate candidate, DateTimeOffset now, TimedGatherOptions options)
        => candidate.WindowEnd is not { } end
           || end - now >= (candidate.InCurrentZone ? options.MinimumOpenInZone : options.MinimumOpen);

    private static bool Fits(TimedGatherCandidate candidate, TimeSpan? gap, TimedGatherOptions options)
    {
        if (candidate.IsTimed)
            return false;
        if (gap is not { } available)
            return true;
        return candidate.CanInterrupt
            ? available > options.TravelMargin + options.MinimumFill
                + (candidate.InCurrentZone ? TimeSpan.Zero : options.TravelAllowance)
            : available >= WholeGap(candidate, options);
    }

    private static TimeSpan WholeGap(TimedGatherCandidate candidate, TimedGatherOptions options)
        => candidate.Estimate + options.TravelMargin + options.TravelAllowance;

    /// <summary>Same zone (no teleport) before same job (no gearset change); ties keep the plan order.</summary>
    private static int FillScore(TimedGatherCandidate candidate)
        => (candidate.CanInterrupt ? 4 : 0) + (candidate.InCurrentZone ? 2 : 0) + (candidate.CurrentJob ? 1 : 0);
}

/// <summary>Whether a running gather should hand control back to the order layer. Pure.</summary>
public static class GatherHandBackPolicy
{
    /// <summary>A wait shorter than this is spent waiting rather than travelling elsewhere and back.</summary>
    public static readonly TimeSpan DefaultDeferThreshold = TimeSpan.FromSeconds(90);

    /// <summary>How long past its limit a run may still finish a node that is already open.</summary>
    public static readonly TimeSpan OpenNodeGrace = TimeSpan.FromSeconds(45);

    /// <summary>The engine waits for a timed node: is there other work to do meanwhile?</summary>
    public static bool ShouldDefer(GatherExecutionRequest request, TimeSpan wait, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.MayDefer)
            return false;
        if (request.Schedule?.DeferIfWaitAtLeast is { } whole && wait >= whole)
            return true;
        // Only work that has to fit whole is left, and it does not fit into this wait.
        if (request.OtherGatherReadyAt is null && request.Schedule?.DeferIfWaitAtLeast is not null)
            return false;
        var threshold = request.Schedule?.DeferThreshold ?? DefaultDeferThreshold;
        return wait > threshold && now + wait > (request.OtherGatherReadyAt ?? now) + threshold;
    }

    /// <summary>Whether the run has reached its time limit and can be stopped now.</summary>
    public static bool ShouldYield(GatherExecutionRequest request, GatherInterruptState state, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Schedule?.YieldAt is not { } yieldAt || now < yieldAt)
            return false;
        return state switch
        {
            GatherInterruptState.Free => true,
            GatherInterruptState.AtNode => now >= yieldAt + OpenNodeGrace,
            _ => false,
        };
    }
}
