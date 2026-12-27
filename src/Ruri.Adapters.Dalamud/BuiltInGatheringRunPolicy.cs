using System;

namespace Ruri.Adapters.Dalamud;

/// <summary>What one inventory/engine observation means for a running built-in gather.</summary>
internal enum BuiltInGatherVerdict
{
    /// <summary>Keep polling.</summary>
    Continue,

    /// <summary>The inventory reached the requested total.</summary>
    ReachedTarget,

    /// <summary>The engine switched itself off before the target was observed.</summary>
    EngineStopped,

    /// <summary>The inventory could not be read; the run must fail closed.</summary>
    InventoryUnavailable,

    /// <summary>No inventory increase within the allowed window.</summary>
    NoProgress,
}

/// <summary>One poll of the built-in gathering engine and the player's inventory.</summary>
internal readonly record struct BuiltInGatherObservation(
    bool InventoryAvailable,
    int CurrentTotal,
    bool EngineEnabled,
    bool EngineWaiting);

/// <summary>
/// Pure decision logic for a built-in gather run: tracks progress against the requested total
/// and applies a no-progress limit that is longer while the engine waits for a timed node.
/// Inventory is the only success signal; engine state is never trusted on its own.
/// </summary>
internal sealed class BuiltInGatheringRunPolicy
{
    private readonly TimeSpan _noProgressLimit;
    private readonly TimeSpan _waitingNoProgressLimit;
    private DateTimeOffset _lastProgressAt;
    private DateTimeOffset _lastWaitingAt;

    public BuiltInGatheringRunPolicy(
        int targetTotal,
        int startTotal,
        DateTimeOffset startedAt,
        TimeSpan noProgressLimit,
        TimeSpan waitingNoProgressLimit)
    {
        if (noProgressLimit <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(noProgressLimit));

        TargetTotal = targetTotal;
        LastObservedTotal = startTotal;
        _lastProgressAt = startedAt;
        _lastWaitingAt = startedAt;
        _noProgressLimit = noProgressLimit;
        _waitingNoProgressLimit = waitingNoProgressLimit > noProgressLimit ? waitingNoProgressLimit : noProgressLimit;
    }

    public int TargetTotal { get; }

    public int LastObservedTotal { get; private set; }

    /// <summary>The no-progress limit applied to the latest observation.</summary>
    public TimeSpan ActiveLimit { get; private set; }

    /// <summary>True when the latest observation raised the inventory total.</summary>
    public bool ProgressedOnLastObservation { get; private set; }

    public BuiltInGatherVerdict Observe(BuiltInGatherObservation observation, DateTimeOffset now)
    {
        ProgressedOnLastObservation = false;
        if (!observation.InventoryAvailable)
            return BuiltInGatherVerdict.InventoryUnavailable;

        if (observation.CurrentTotal > LastObservedTotal)
        {
            LastObservedTotal = observation.CurrentTotal;
            _lastProgressAt = now;
            ProgressedOnLastObservation = true;
        }

        if (observation.CurrentTotal >= TargetTotal)
            return BuiltInGatherVerdict.ReachedTarget;

        if (!observation.EngineEnabled)
            return BuiltInGatherVerdict.EngineStopped;

        // Time spent waiting for a timed node does not count against the short limit: after a 40 minute
        // wait the engine still needs its time to get to the node.
        if (observation.EngineWaiting)
            _lastWaitingAt = now;
        ActiveLimit = observation.EngineWaiting ? _waitingNoProgressLimit : _noProgressLimit;
        var since = observation.EngineWaiting || _lastWaitingAt < _lastProgressAt ? _lastProgressAt : _lastWaitingAt;
        return now - since >= ActiveLimit
            ? BuiltInGatherVerdict.NoProgress
            : BuiltInGatherVerdict.Continue;
    }
}
