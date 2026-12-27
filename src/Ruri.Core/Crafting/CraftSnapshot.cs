namespace Ruri.Core.Crafting;

/// <summary>
/// A real observation of the active in-game crafting session. Adapter implementations must
/// fail closed when the game state cannot be read; they must never synthesize these values.
/// </summary>
public sealed record CraftSnapshot
{
    public bool IsAvailable { get; init; }
    public bool IsCrafting { get; init; }
    public bool IsPreparingToCraft { get; init; }
    public bool IsActionExecuting { get; init; }
    public bool IsOccupied { get; init; }
    public bool CanExecuteAction { get; init; }
    public bool IsComplete { get; init; }
    public bool IsFailed { get; init; }
    public bool IsAborted { get; init; }
    public uint? RecipeId { get; init; }
    public uint? ClassJobId { get; init; }
    public CraftObservationBounds? Bounds { get; init; }
    public StepState? Step { get; init; }

    /// <summary>
    /// Adapter-local identity that remains stable across revisions for one craft session.
    /// Zero means no trusted active or terminal session has been observed.
    /// </summary>
    public long SessionId { get; init; }

    /// <summary>
    /// False when the current client exposes the step but no authoritative previous-action
    /// field. Live action acknowledgement must not infer that value from a simulator.
    /// </summary>
    public bool HasObservedPreviousAction { get; init; }

    /// <summary>
    /// Whether limited-use action counters/availability were all observed rather than defaulted.
    /// </summary>
    public bool HasCompleteActionResourceState { get; init; }

    /// <summary>
    /// Monotonically increasing adapter revision. It must change whenever session flags or
    /// observed step values change.
    /// </summary>
    public long Revision { get; init; }

    public string? ErrorMessage { get; init; }

    public bool HasUsableStep => IsAvailable && IsCrafting && SessionId > 0 && Step != null;

    public static CraftSnapshot Unavailable(string reason, long revision = 0) => new()
    {
        IsAvailable = false,
        Revision = revision,
        ErrorMessage = reason,
    };
}
