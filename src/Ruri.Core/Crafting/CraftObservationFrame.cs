namespace Ruri.Core.Crafting;

/// <summary>
/// Describes whether a native craft observation can be trusted before any session data is
/// projected. Adapters must use <see cref="ReadFailed"/> instead of filling missing fields
/// with defaults.
/// </summary>
public enum CraftObservationSourceState
{
    Unknown,
    Ready,
    LoggedOut,
    BetweenAreas,
    Unloading,
    ReadFailed,
}

public enum SynthesisAddonState
{
    Unknown,
    Missing,
    NotReady,
    Ready,
}

public enum CraftSessionPhase
{
    Unknown,
    Idle,
    Active,
    Succeeded,
    Failed,
    Aborted,
}

/// <summary>Observed upper bounds for the active craft and player CP.</summary>
public sealed record CraftObservationBounds
{
    public int MaxDurability { get; init; }
    public int MaxProgress { get; init; }
    public int MaxQuality { get; init; }
    public int MaxCP { get; init; }
}

/// <summary>
/// A single complete UI/status read. Nullable action-history fields distinguish an unknown
/// value from an observed zero/false value.
/// </summary>
public sealed record CraftObservedStep
{
    public int Index { get; init; }
    public int Durability { get; init; }
    public int Progress { get; init; }
    public int Quality { get; init; }
    public int RemainingCP { get; init; }
    public CraftCondition Condition { get; init; }
    public CraftAction? PreviousAction { get; init; }

    public int InnerQuietStacks { get; init; }
    public int WasteNotSteps { get; init; }
    public int ManipulationSteps { get; init; }
    public int VenerationSteps { get; init; }
    public int InnovationSteps { get; init; }
    public int GreatStridesSteps { get; init; }
    public int FinalAppraisalSteps { get; init; }
    public int MuscleMemorySteps { get; init; }
    public int SteadyHandSteps { get; init; }
    public int SteadyHandLeft { get; init; }
    public int MaterialMiracleLeft { get; init; }
    public int MaterialMiracleMs { get; init; }
    public int ExpedienceSteps { get; init; }

    public int? CarefulObservationLeft { get; init; }
    public bool? HeartAndSoulAvailable { get; init; }
    public bool HasHeartAndSoul { get; init; }
    public bool? TrainedPerfectionAvailable { get; init; }
    public bool HasTrainedPerfection { get; init; }
    public bool? QuickInnovationAvailable { get; init; }
}

/// <summary>
/// Platform-neutral input to the craft observation state machine. Native pointers, exceptions,
/// timestamps, and polling counters must never be retained in this record.
/// </summary>
public sealed record CraftObservationFrame
{
    public CraftObservationSourceState SourceState { get; init; }
    public SynthesisAddonState AddonState { get; init; }
    public CraftSessionPhase SessionPhase { get; init; }
    public bool IsPreparingToCraft { get; init; }

    public uint? RecipeId { get; init; }
    public uint? ClassJobId { get; init; }
    public CraftObservationBounds? Bounds { get; init; }
    public CraftObservedStep? Step { get; init; }

    public bool? IsActionExecuting { get; init; }
    public bool? IsOccupied { get; init; }
    public bool? CanExecuteAction { get; init; }

    /// <summary>A stable adapter-owned code, never an exception message or stack trace.</summary>
    public string? ErrorCode { get; init; }
}
