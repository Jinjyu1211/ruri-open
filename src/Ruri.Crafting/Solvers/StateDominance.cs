using Ruri.Core.Crafting;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Pareto-style dominance between step states. State A dominates B when every continuation
/// from B is matched or beaten by A. Buff durations and limited-use resources must be exactly
/// equal (states with different buff timelines are never merged), condition and previous
/// action must be equal, and only progress/quality/durability/CP/steps may be strictly better.
/// </summary>
public static class StateDominance
{
    public static bool Dominates(StepState a, StepState b)
        => Dominates(a, a.Index, b, b.Index);

    /// <summary>
    /// Dominance comparison that keeps the actual number of executed skill calls separate from
    /// the simulator's step index. No-step skills still consume action-count budget.
    /// </summary>
    public static bool Dominates(
        StepState a,
        int aActionCount,
        StepState b,
        int bActionCount)
    {
        if (ReferenceEquals(a, b))
            return aActionCount <= bActionCount;
        if (a.Progress < b.Progress)
            return false;
        if (a.Quality < b.Quality)
            return false;
        if (a.Durability < b.Durability)
            return false;
        if (a.RemainingCP < b.RemainingCP)
            return false;
        if (a.Index > b.Index)
            return false;
        if (aActionCount > bActionCount)
            return false;
        if (a.InnerQuietStacks < b.InnerQuietStacks)
            return false;

        // Context fields must match exactly: different condition, previous action or buff
        // durations change the legality and payoff of every continuation.
        if (a.Condition != b.Condition)
            return false;
        if (a.PreviousAction != b.PreviousAction)
            return false;
        if (a.WasteNotSteps != b.WasteNotSteps
            || a.ManipulationSteps != b.ManipulationSteps
            || a.VenerationSteps != b.VenerationSteps
            || a.InnovationSteps != b.InnovationSteps
            || a.GreatStridesSteps != b.GreatStridesSteps
            || a.FinalAppraisalSteps != b.FinalAppraisalSteps
            || a.MuscleMemorySteps != b.MuscleMemorySteps
            || a.ExpedienceSteps != b.ExpedienceSteps)
        {
            return false;
        }

        if (a.CarefulObservationLeft != b.CarefulObservationLeft)
            return false;
        if (a.HeartAndSoulAvailable != b.HeartAndSoulAvailable)
            return false;
        if (a.HasHeartAndSoul != b.HasHeartAndSoul)
            return false;
        if (a.TrainedPerfectionAvailable != b.TrainedPerfectionAvailable)
            return false;
        if (a.HasTrainedPerfection != b.HasTrainedPerfection)
            return false;
        if (a.QuickInnovationAvailable != b.QuickInnovationAvailable)
            return false;

        // Strictly better in at least one stat; otherwise the states are identical.
        return a.Progress > b.Progress
            || a.Quality > b.Quality
            || a.Durability > b.Durability
            || a.RemainingCP > b.RemainingCP
            || a.Index < b.Index
            || aActionCount < bActionCount
            || a.InnerQuietStacks > b.InnerQuietStacks;
    }
}
