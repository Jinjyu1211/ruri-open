using System.Collections.Generic;
using Ruri.Core.Crafting;

namespace Ruri.Crafting.Simulation;

/// <summary>Status of one simulated transition.</summary>
public enum TransitionStatus
{
    /// <summary>The action was applied and produced the listed state.</summary>
    Applied,

    /// <summary>The action failed its random success roll; costs still apply.</summary>
    Failed,

    /// <summary>The action is not usable in this state (illegal).</summary>
    Unsupported,

    /// <summary>The ruleset cannot model this transition; no fabricated state is returned.</summary>
    UnknownRules,
}

/// <summary>
/// One possible outcome of applying an action, with its probability. Probabilities of all
/// outcomes for one (state, action) pair sum to 1 within tolerance, or the enumeration is
/// reported as <see cref="TransitionStatus.UnknownRules"/>.
/// </summary>
public sealed record TransitionOutcome(
    double Probability,
    StepState State,
    TransitionStatus Status,
    IReadOnlyList<string> AppliedEffects,
    string? Notes)
{
    public static TransitionOutcome Unsupported(StepState state, string reason) =>
        new(1d, state, TransitionStatus.Unsupported, [], reason);

    public static TransitionOutcome UnknownRules(StepState state, string reason) =>
        new(1d, state, TransitionStatus.UnknownRules, [], reason);
}

/// <summary>
/// Result of a deterministic transition: the exact next state plus the ordered applied
/// effects, suitable for solver traces and test comparisons.
/// </summary>
public sealed record CraftTransition(StepState State, IReadOnlyList<string> AppliedEffects)
{
    public static CraftTransition Unsupported(StepState state, string reason)
        => new(state, [reason]);
}
