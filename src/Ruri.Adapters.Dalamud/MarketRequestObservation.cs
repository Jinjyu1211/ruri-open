using System;
using System.Diagnostics;

namespace Ruri.Adapters.Dalamud;

/// <summary>Read-only observations of the client's market query results and outgoing purchases.</summary>
public interface IMarketRequestObserver
{
    MarketRequestObservation Read();
}

public readonly record struct MarketRequestObservation(
    bool IsAvailable,
    long ContextEpoch,
    long ResultSequence,
    long PurchaseSequence,
    uint ResultItemId,
    int ResultError,
    long? LastActivityAt,
    long? LastRejectionAt)
{
    // Only this observed transient rejection is eligible. Unknown error codes fail closed.
    public const int QueryRejected = 0x70000003;

    public bool ProvesQueryOnlyRejectionSince(MarketRequestObservation before, uint itemId)
        => IsAvailable && before.IsAvailable
           && ContextEpoch == before.ContextEpoch
           && ResultSequence > before.ResultSequence
           && PurchaseSequence == before.PurchaseSequence
           && ResultItemId == itemId && ResultError == QueryRejected;

    /// <summary>
    /// Weaker proof used only when Omni itself reports the request Failed: some market result
    /// arrived since <paramref name="before"/>, the context is unchanged and no purchase packet
    /// was sent. Other plugins' queries may have produced the latest result, so the item and
    /// error of that result are not required to be ours.
    /// </summary>
    public bool ProvesNoPurchaseSince(MarketRequestObservation before)
        => IsAvailable && before.IsAvailable
           && ContextEpoch == before.ContextEpoch
           && ResultSequence > before.ResultSequence
           && PurchaseSequence == before.PurchaseSequence;

    public TimeSpan QuietTimeRemaining(TimeSpan normalInterval, TimeSpan rejectionInterval)
    {
        var normal = LastActivityAt is { } activity
            ? normalInterval - Stopwatch.GetElapsedTime(activity) : TimeSpan.Zero;
        var rejected = LastRejectionAt is { } rejection
            ? rejectionInterval - Stopwatch.GetElapsedTime(rejection) : TimeSpan.Zero;
        return TimeSpan.FromTicks(Math.Max(0, Math.Max(normal.Ticks, rejected.Ticks)));
    }
}

/// <summary>No game actions. Every purchase attempt counts, even if the native call returns false.</summary>
internal sealed class MarketRequestObservationState : IMarketRequestObserver
{
    private readonly object _gate = new();
    private MarketRequestObservation _state;
    private ulong _context;

    public MarketRequestObservation Read()
    {
        lock (_gate) return _state with { IsAvailable = _state.IsAvailable && _context != 0 };
    }

    public void SetContext(ulong context)
    {
        lock (_gate)
        {
            if (_context == context) return;
            _context = context;
            _state = _state with { ContextEpoch = _state.ContextEpoch + 1 };
        }
    }

    public void SetAvailable(bool available)
    {
        lock (_gate)
            _state = _state with { IsAvailable = available, ContextEpoch = _state.ContextEpoch + 1 };
    }

    public void RecordResult(uint itemId, byte resultCount, int error)
    {
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            _state = _state with
            {
                ResultSequence = _state.ResultSequence + 1,
                ResultItemId = itemId,
                ResultError = resultCount == 0 ? error : 0,
                LastActivityAt = now,
                LastRejectionAt = resultCount == 0 && error != 0 ? now : _state.LastRejectionAt,
            };
        }
    }

    public void RecordPurchaseAttempt()
    {
        lock (_gate)
            _state = _state with
            {
                PurchaseSequence = _state.PurchaseSequence + 1,
                LastActivityAt = Stopwatch.GetTimestamp(),
            };
    }
}
