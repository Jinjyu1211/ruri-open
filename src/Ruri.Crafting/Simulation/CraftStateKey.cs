using Ruri.Core.Crafting;

namespace Ruri.Crafting.Simulation;

/// <summary>
/// Immutable, hashable key of a craft step state. It covers every field that can influence
/// the legality or payoff of a future action: step index, stats, condition, previous action,
/// all buff durations, and every limited-use resource. Missing a field here would silently
/// merge distinct states in transposition/dominance tables, so the key mirrors
/// <see cref="StepState"/> exactly and is kept in sync by tests.
/// </summary>
public readonly record struct CraftStateKey(
    int Index,
    int Durability,
    int Progress,
    int Quality,
    int RemainingCp,
    CraftCondition Condition,
    int CarefulObservationLeft,
    bool HeartAndSoulAvailable,
    bool HasHeartAndSoul,
    bool TrainedPerfectionAvailable,
    bool HasTrainedPerfection,
    bool QuickInnovationAvailable,
    int ExpedienceSteps,
    CraftAction PreviousAction,
    int WasteNotSteps,
    int ManipulationSteps,
    int InnerQuietStacks,
    int VenerationSteps,
    int InnovationSteps,
    int GreatStridesSteps,
    int FinalAppraisalSteps,
    int MuscleMemorySteps)
{
    public static CraftStateKey From(StepState state) => new(
        state.Index,
        state.Durability,
        state.Progress,
        state.Quality,
        state.RemainingCP,
        state.Condition,
        state.CarefulObservationLeft,
        state.HeartAndSoulAvailable,
        state.HasHeartAndSoul,
        state.TrainedPerfectionAvailable,
        state.HasTrainedPerfection,
        state.QuickInnovationAvailable,
        state.ExpedienceSteps,
        state.PreviousAction,
        state.WasteNotSteps,
        state.ManipulationSteps,
        state.InnerQuietStacks,
        state.VenerationSteps,
        state.InnovationSteps,
        state.GreatStridesSteps,
        state.FinalAppraisalSteps,
        state.MuscleMemorySteps);

    /// <summary>Completeness check: a state key is structurally valid when every field is in range.</summary>
    public bool IsValid(int maxProgress, int maxQuality, int maxDurability, int maxCp) =>
        Index >= 1
        && Durability is >= 0 && Durability <= maxDurability
        && Progress is >= 0 && Progress <= maxProgress
        && Quality is >= 0 && Quality <= maxQuality
        && RemainingCp is >= 0 && RemainingCp <= maxCp
        && InnerQuietStacks is >= 0 and <= 10
        && WasteNotSteps >= 0
        && ManipulationSteps >= 0
        && VenerationSteps >= 0
        && InnovationSteps >= 0
        && GreatStridesSteps >= 0
        && FinalAppraisalSteps >= 0
        && MuscleMemorySteps >= 0
        && ExpedienceSteps is >= 0 and <= 1
        && CarefulObservationLeft >= 0;
}
