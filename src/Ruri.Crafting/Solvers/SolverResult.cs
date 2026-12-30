using System;
using System.Collections.Generic;
using Ruri.Core.Crafting;

namespace Ruri.Crafting.Solvers;

/// <summary>Predicted outcome metrics of a plan.</summary>
public sealed record SolverMetrics
{
    public double CompletionProbability { get; init; } = 1d;
    public double ThresholdProbability { get; init; } = 1d;
    public double HqProbability { get; init; }
    public double ExpectedQuality { get; init; }
    public int MinQuality { get; init; }
    public int MaxQuality { get; init; }
    public double ExpectedSteps { get; init; }
    public int ExpectedRemainingCp { get; init; }
    public int ExpectedRemainingDurability { get; init; }
}

/// <summary>Diagnostics of one solve run; identical inputs must produce identical summaries.</summary>
public sealed record SolverTrace
{
    public required string Algorithm { get; init; }

    public int ExpandedNodes { get; init; }

    public int PrunedNodes { get; init; }

    public int DominanceHits { get; init; }

    public int CacheHits { get; init; }

    public int CacheMisses { get; init; }

    public double ElapsedMilliseconds { get; init; }

    public required string RulesetFingerprint { get; init; }

    public required string RuleVersion { get; init; }

    public required string AlgorithmVersion { get; init; }

    public bool ExceededSeed { get; init; }

    public string? TruncationReason { get; init; }

    /// <summary>Probability mass merged into OtherOutcome by the probability cutoff.</summary>
    public double TruncatedProbability { get; init; }

    /// <summary>Upper bound of the value that may have been lost to truncation.</summary>
    public double TruncatedBound { get; init; }

    public string? FailureReason { get; init; }
}

/// <summary>Validation provenance of a result; solver output is always offline simulation.</summary>
public sealed record SolverValidation
{
    public required bool OfflineSimulation { get; init; }

    public required string RuleVersion { get; init; }

    public required string Fingerprint { get; init; }

    public required IReadOnlyList<string> PendingValidationFields { get; init; }

    public string Note { get; init; } =
        "Offline model result; not validated against the live game client and never used to send actions.";
}

/// <summary>A node of a conditional policy tree (expert recipes).</summary>
public sealed record PolicyNode
{
    public required CraftStateKeySummary State { get; init; }

    /// <summary>Condition set this node applies to (normally exactly one condition).</summary>
    public required CraftCondition Condition { get; init; }

    public required CraftAction RecommendedAction { get; init; }

    public string? ActionReason { get; init; }

    public CraftAction FallbackAction { get; init; } = CraftAction.None;

    public double Probability { get; init; } = 1d;

    public SolverMetrics Metrics { get; init; } = new();

    public IReadOnlyList<PolicyNode> Children { get; init; } = Array.Empty<PolicyNode>();

    public int LegalActionCount { get; init; }
}

/// <summary>Compact, stable state summary used by policy nodes.</summary>
public sealed record CraftStateKeySummary(
    int Index,
    int Durability,
    int Progress,
    int Quality,
    int RemainingCp,
    CraftCondition Condition);

/// <summary>Top-level policy tree with provenance.</summary>
public sealed record PolicyTree(
    CraftStateKeySummary Root,
    IReadOnlyList<PolicyNode> Children,
    int TotalNodes,
    bool Truncated,
    string? TruncationReason);

/// <summary>Human-readable explanation for a recommended next action.</summary>
public sealed record SolverExplanation
{
    public int ProgressMissing { get; init; }
    public int QualityMissing { get; init; }
    public int ReservedDurability { get; init; }
    public int ReservedCp { get; init; }
    public string? WhyNotHighValueAction { get; init; }
    public string? ConservativeFinishPath { get; init; }
    public string? Reason { get; init; }
}

/// <summary>Monte Carlo verification report comparing simulated playouts to solver predictions.</summary>
public sealed record MonteCarloReport
{
    public int Rounds { get; init; }
    public double CompletionRate { get; init; }
    public double ThresholdRate { get; init; }
    public double HqRate { get; init; }
    public double AvgQuality { get; init; }
    public double P10Quality { get; init; }
    public double P50Quality { get; init; }
    public double P90Quality { get; init; }
    public double AvgSteps { get; init; }
    public IReadOnlyDictionary<string, int> FailureDistribution { get; init; } =
        new Dictionary<string, int>();

    /// <summary>Completion-rate delta between the Monte Carlo playouts and the solver prediction.</summary>
    public double CompletionDelta { get; init; }

    /// <summary>Quality delta between the Monte Carlo playouts and the solver prediction.</summary>
    public double QualityDelta { get; init; }

    /// <summary>True when the deltas exceed the acceptable drift and the model needs investigation.</summary>
    public bool Flagged { get; init; }
}

public readonly record struct LiveActionEstimate(CraftAction Action, double Chance, double Seconds);

/// <summary>Full solver output: next action, primary plan, policy tree, metrics, trace, validation.</summary>
public sealed record SolverResult
{
    public int? NominalQualityUpperBound { get; init; }
    public int? LiveGoalQuality { get; init; }
    public IReadOnlyList<LiveActionEstimate> LiveChoices { get; init; } = [];
    public int? ReplayedProgress { get; init; }
    public int? ReplayedQuality { get; init; }
    public required SolverStatus Status { get; init; }

    /// <summary>The single next action for the current snapshot; None when unsafe/unsupported.</summary>
    public CraftAction RecommendedAction { get; init; } = CraftAction.None;

    /// <summary>Candidate main path (actions from the current state to completion).</summary>
    public IReadOnlyList<CraftAction> PrimaryPlan { get; init; } = Array.Empty<CraftAction>();

    /// <summary>Top-N candidate plans (conservative/balanced/high-quality) when available.</summary>
    public IReadOnlyList<IReadOnlyList<CraftAction>> CandidatePlans { get; init; } = Array.Empty<IReadOnlyList<CraftAction>>();

    public PolicyTree? PolicyTree { get; init; }

    public SolverMetrics Metrics { get; init; } = new();

    public MonteCarloReport? MonteCarlo { get; init; }

    public required SolverTrace Trace { get; init; }

    public required SolverValidation Validation { get; init; }

    public SolverExplanation? Explanation { get; init; }

    public string? Reason { get; init; }

    public static SolverResult Unsupported(string reason, CraftContextSummary summary, string algorithm = "Router")
        => new()
        {
            Status = SolverStatus.Unsupported,
            Trace = summary.CreateTrace(algorithm, reason),
            Validation = summary.CreateValidation(),
            Reason = reason,
        };

    public static SolverResult Infeasible(string reason, CraftContextSummary summary, string algorithm)
        => new()
        {
            Status = SolverStatus.Infeasible,
            Trace = summary.CreateTrace(algorithm, reason),
            Validation = summary.CreateValidation(),
            Reason = reason,
        };
}

/// <summary>Read-only snapshot of the context used to build traces/validation without holding a context.</summary>
public sealed record CraftContextSummary(
    string RuleVersion,
    string Fingerprint,
    string AlgorithmVersion,
    IReadOnlyList<string> PendingValidationFields)
{
    public SolverTrace CreateTrace(string algorithm, string? failureReason = null) => new()
    {
        Algorithm = algorithm,
        RulesetFingerprint = Fingerprint,
        RuleVersion = RuleVersion,
        AlgorithmVersion = AlgorithmVersion,
        FailureReason = failureReason,
    };

    public SolverValidation CreateValidation() => new()
    {
        OfflineSimulation = true,
        RuleVersion = RuleVersion,
        Fingerprint = Fingerprint,
        PendingValidationFields = PendingValidationFields,
    };
}
