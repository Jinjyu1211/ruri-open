using System;
using Ruri.Core.Crafting;

namespace Ruri.Crafting.Solvers;

/// <summary>What the solver optimizes. Hard constraints always win (lexicographic order).</summary>
public enum SolverGoalKind
{
    /// <summary>Complete progress without failing durability; quality is unconstrained.</summary>
    CompleteOnly,

    /// <summary>Complete and meet the collectable minimum quality threshold.</summary>
    MeetCollectableThreshold,

    /// <summary>Complete and reach maximum quality (HQ) — hard requirement.</summary>
    MaximizeHqQuality,

    /// <summary>Complete and maximize expected quality; quality beyond completion is soft.</summary>
    MaximizeExpectedQuality,
}

/// <summary>Goal plus an explicit quality threshold when one is required.</summary>
public sealed record SolverGoal(SolverGoalKind Kind, int? QualityThreshold = null)
{
    public static SolverGoal FromCraft(Ruri.Core.Crafting.CraftState craft) => new(
        craft.RequireHq
            ? SolverGoalKind.MaximizeHqQuality
            : craft.IsCollectable || craft.RequiredQuality > 0
                ? SolverGoalKind.MeetCollectableThreshold
                : SolverGoalKind.CompleteOnly,
        craft.RequireHq
            ? craft.CraftQualityMax
            : craft.IsCollectable || craft.RequiredQuality > 0
                ? Math.Max(craft.RequiredQuality, 0)
                : null);

    /// <summary>Minimum quality that must be reached for the goal (0 = none, int.MaxValue = max quality).</summary>
    public int RequiredQuality =>
        Kind switch
        {
            SolverGoalKind.MeetCollectableThreshold => QualityThreshold ?? 0,
            SolverGoalKind.MaximizeHqQuality => QualityThreshold ?? int.MaxValue,
            _ => 0,
        };
}

/// <summary>Risk posture for stochastic solving.</summary>
public enum RiskProfile
{
    /// <summary>Guarantee worst-case completion; random-success actions only when a fallback path is already secured.</summary>
    Conservative,

    /// <summary>Maximize the probability of meeting thresholds and expected quality.</summary>
    Balanced,

    /// <summary>Maximize expected quality/HQ while keeping completion probability above a floor.</summary>
    Aggressive,
}

/// <summary>Budget and behavior options for one solve request.</summary>
public sealed record SolverOptions
{
    public static readonly TimeSpan DefaultUiTimeBudget = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan DefaultDryRunTimeBudget = TimeSpan.FromSeconds(5);

    public SolverGoal Goal { get; init; } = new(SolverGoalKind.CompleteOnly);

    public RiskProfile RiskProfile { get; init; } = RiskProfile.Conservative;

    /// <summary>Beam width for the deterministic beam search.</summary>
    public int BeamWidth { get; init; } = 32;

    /// <summary>Maximum action depth for any search.</summary>
    public int MaxDepth { get; init; } = 40;

    /// <summary>Hard node-expansion budget.</summary>
    public int MaxExpandedNodes { get; init; } = 40_000;

    /// <summary>Soft wall-clock budget; the search stops at the next layer boundary after it.</summary>
    public TimeSpan TimeBudget { get; init; } = DefaultUiTimeBudget;

    /// <summary>Allow stochastic actions to be considered (Expectimax path).</summary>
    public bool AllowStochastic { get; init; }

    /// <summary>When true, the router prefers the Expectimax solver even for deterministic action sets.</summary>
    public bool PreferProbabilityAnalysis { get; init; }

    /// <summary>Probability cutoff for merging tiny chance branches into OtherOutcome (Expectimax).</summary>
    public double ProbabilityCutoff { get; init; } = 0.001d;

    /// <summary>Minimum completion probability an Aggressive plan must keep (0..1).</summary>
    public double AggressiveCompletionFloor { get; init; } = 0.8d;

    /// <summary>Monte Carlo verification rounds; 0 disables the evaluator.</summary>
    public int MonteCarloRounds { get; init; }

    /// <summary>Fixed seed for reproducible Monte Carlo / stochastic evaluation.</summary>
    public int Seed { get; init; } = 0xC0FFEE;

    /// <summary>Maximum depth of the expert policy tree.</summary>
    public int ExpertTreeMaxDepth { get; init; } = 14;

    /// <summary>Maximum number of policy nodes in an expert tree.</summary>
    public int ExpertTreeMaxNodes { get; init; } = 400;

    /// <summary>
    /// When true, the deterministic/global solvers rank hard-goal candidates by the number of
    /// actual skill calls first, then remaining durability/CP, then quality. This is the live
    /// per-action mode; dry-run/preview callers keep the historical quality-first ordering.
    /// </summary>
    public bool PreferCompletionMargin { get; init; }

    /// <summary>Live-only recovery: replay a verified route, then one bounded quality-first search if necessary.</summary>
    public bool EnableLiveRecovery { get; init; }

    public static SolverOptions ForUi() => new()
    {
        TimeBudget = DefaultUiTimeBudget,
        BeamWidth = 24,
        MaxExpandedNodes = 12_000,
        MonteCarloRounds = 0,
    };

    public static SolverOptions ForDryRun() => new()
    {
        TimeBudget = DefaultDryRunTimeBudget,
        BeamWidth = 48,
        MaxExpandedNodes = 80_000,
        // Same plan-length limit as ForLive: a preflight must not reject a route the live loop
        // (which re-solves with MaxDepth 64) would accept. The 2026-10-13 benchmark found level-100
        // HQ routes of 41-50 actions that only the 40-action preflight limit was rejecting.
        MaxDepth = 64,
        MonteCarloRounds = 0,
    };

    /// <summary>Per-step live recommendations: short budget and action-count-first ordering.</summary>
    public static SolverOptions ForLive() => new()
    {
        TimeBudget = TimeSpan.FromMilliseconds(1000),
        BeamWidth = 24,
        MaxExpandedNodes = 60_000,
        MaxDepth = 64,
        RiskProfile = RiskProfile.Conservative,
        AllowStochastic = false,
        MonteCarloRounds = 0,
        PreferCompletionMargin = true,
        EnableLiveRecovery = true,
    };

    /// <summary>
    /// High-budget teacher-data search profile. This only describes solver budgets; it does not
    /// generate data or start model training.
    /// </summary>
    public static SolverOptions ForTraining() => new()
    {
        TimeBudget = TimeSpan.FromSeconds(30),
        BeamWidth = 128,
        MaxDepth = 80,
        MaxExpandedNodes = 2_000_000,
        RiskProfile = RiskProfile.Conservative,
        AllowStochastic = true,
        PreferProbabilityAnalysis = true,
        ProbabilityCutoff = 0d,
        MonteCarloRounds = 0,
        PreferCompletionMargin = true,
        ExpertTreeMaxDepth = 24,
        ExpertTreeMaxNodes = 10_000,
    };
}

/// <summary>Terminal status of a solver result.</summary>
public enum SolverStatus
{
    /// <summary>A complete plan was found and verified.</summary>
    Solved,

    /// <summary>A usable partial result was produced (budget/tree cap hit).</summary>
    Partial,

    /// <summary>The ruleset cannot model this recipe; no result is fabricated.</summary>
    Unsupported,

    /// <summary>The goal is provably unreachable from this state.</summary>
    Infeasible,

    /// <summary>The time/node budget expired without a complete plan.</summary>
    TimedOut,

    /// <summary>The solve was cancelled.</summary>
    Cancelled,
}
