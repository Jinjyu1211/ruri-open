using System;
using Ruri.Core.Crafting;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Separately-kept, explainable score components. The final ordering is a strict lexicographic
/// comparison — a hard gate can never be traded off against expected quality.
/// </summary>
public readonly record struct ScoreComponents(
    bool CanPossiblyFinish,
    bool HasGuaranteedFinish,
    bool ThresholdReachable,
    int Quality,
    int Progress,
    int RemainingCp,
    int RemainingDurability,
    int StepCount,
    int Ordinal)
{
    public static ScoreComponents Worst(int ordinal) => new(
        CanPossiblyFinish: false,
        HasGuaranteedFinish: false,
        ThresholdReachable: false,
        Quality: int.MinValue / 2,
        Progress: 0,
        RemainingCp: 0,
        RemainingDurability: 0,
        StepCount: int.MaxValue,
        Ordinal: ordinal);
}

/// <summary>
/// Lexicographic state comparison used by the deterministic beam search. Hard completion and
/// threshold gates always win. Callers can opt into actual action-count priority while keeping
/// the historical quality-first ordering as the default for previews and dry runs.
/// </summary>
public static class HeuristicScorer
{
    public static int Compare(ScoreComponents left, ScoreComponents right, SolverGoal goal)
    {
        // Hard gate: a state that cannot possibly finish is always worse.
        var comparison = left.CanPossiblyFinish.CompareTo(right.CanPossiblyFinish);
        if (comparison != 0)
            return comparison;

        // Worst-case completion: a conservative finish path is strictly better.
        comparison = left.HasGuaranteedFinish.CompareTo(right.HasGuaranteedFinish);
        if (comparison != 0)
            return comparison;

        if (goal.Kind is SolverGoalKind.MeetCollectableThreshold or SolverGoalKind.MaximizeHqQuality)
        {
            // A state that can still reach the threshold beats one that cannot.
            comparison = left.ThresholdReachable.CompareTo(right.ThresholdReachable);
            if (comparison != 0)
                return comparison;
        }

        comparison = left.Quality.CompareTo(right.Quality);
        if (comparison != 0)
            return comparison;

        comparison = left.Progress.CompareTo(right.Progress);
        if (comparison != 0)
            return comparison;

        comparison = left.RemainingCp.CompareTo(right.RemainingCp);
        if (comparison != 0)
            return comparison;

        comparison = left.RemainingDurability.CompareTo(right.RemainingDurability);
        if (comparison != 0)
            return comparison;

        comparison = right.StepCount.CompareTo(left.StepCount);
        if (comparison != 0)
            return comparison;

        return left.Ordinal.CompareTo(right.Ordinal);
    }

    /// <summary>
    /// Compatibility overload for callers that only have simulator states. New search code
    /// should pass actual action counts explicitly because no-step actions still count as
    /// executed skills.
    /// </summary>
    public static int CompareTerminal(StepState left, StepState right, SolverGoal goal)
        => CompareTerminal(left, left.Index, right, right.Index, goal, preferActionCount: false);

    /// <summary>
    /// Terminal comparison using the number of actual skill calls in each plan. Hard goals use
    /// threshold satisfaction, then action count, then quality. Quality-optimization goals keep
    /// quality first and use action count only as a tie-breaker.
    /// </summary>
    public static int CompareTerminal(
        StepState left,
        int leftActionCount,
        StepState right,
        int rightActionCount,
        SolverGoal goal,
        bool preferActionCount = false)
    {
        var leftQuality = left.Quality;
        var rightQuality = right.Quality;
        var leftThreshold = ThresholdMet(leftQuality, goal);
        var rightThreshold = ThresholdMet(rightQuality, goal);

        var comparison = leftThreshold.CompareTo(rightThreshold);
        if (comparison != 0)
            return comparison;

        if (preferActionCount && leftThreshold && rightThreshold)
        {
            comparison = rightActionCount.CompareTo(leftActionCount);
            if (comparison != 0)
                return comparison;
        }

        comparison = leftQuality.CompareTo(rightQuality);
        if (comparison != 0)
            return comparison;

        comparison = rightActionCount.CompareTo(leftActionCount);
        if (comparison != 0)
            return comparison;

        comparison = right.RemainingCP.CompareTo(left.RemainingCP);
        if (comparison != 0)
            return comparison;

        return right.Durability.CompareTo(left.Durability);
    }

    public static bool ThresholdMet(int quality, SolverGoal goal) => goal.Kind switch
    {
        SolverGoalKind.MeetCollectableThreshold => quality >= (goal.QualityThreshold ?? 0),
        SolverGoalKind.MaximizeHqQuality => quality >= (goal.QualityThreshold ?? int.MaxValue),
        _ => true,
    };

    public static bool GoalSatisfied(StepState final, SolverGoal goal) => goal.Kind switch
    {
        SolverGoalKind.MaximizeHqQuality => final.Quality >= (goal.QualityThreshold ?? int.MaxValue),
        SolverGoalKind.MeetCollectableThreshold => final.Quality >= (goal.QualityThreshold ?? 0),
        _ => true,
    };

    public static bool IsActionCountPrimary(SolverGoal goal, bool preferActionCount = false)
        => preferActionCount && goal.Kind is not SolverGoalKind.MaximizeExpectedQuality;
}
