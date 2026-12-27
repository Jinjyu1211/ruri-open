using System;
using Ruri.Core.Crafting;

namespace Ruri.Crafting.Rules;

/// <summary>Flags describing an action's mechanical role; values are data, never inline numbers.</summary>
[Flags]
public enum CraftActionFlags
{
    None = 0,

    /// <summary>Advances progress.</summary>
    Progress = 1 << 0,

    /// <summary>Advances quality.</summary>
    Quality = 1 << 1,

    /// <summary>Consumes one craft step (false for no-step actions).</summary>
    ConsumesStep = 1 << 2,

    /// <summary>Random-success action; the deterministic simulator must reject it.</summary>
    Stochastic = 1 << 3,

    /// <summary>Requires the first step (Muscle Memory).</summary>
    RequiresFirstStep = 1 << 4,

    /// <summary>Requires Good/Excellent (Intensive Synthesis, Precise Touch, Tricks of the Trade).</summary>
    RequiresGoodOrExcellent = 1 << 5,

    /// <summary>Requires the previous action to be Observe (Focused Synthesis/Touch).</summary>
    RequiresObserve = 1 << 6,

    /// <summary>Requires Inner Quiet active (Byregot's Blessing).</summary>
    RequiresInnerQuiet = 1 << 7,

    /// <summary>Requires 10 Inner Quiet stacks (Trained Finesse).</summary>
    RequiresInnerQuiet10 = 1 << 8,

    /// <summary>Blocked while Waste Not is active (Prudent actions).</summary>
    RequiresNotWasteNot = 1 << 9,

    /// <summary>Consumes all Inner Quiet stacks (Byregot's Blessing).</summary>
    ConsumesInnerQuiet = 1 << 10,

    /// <summary>Adds one Inner Quiet stack on a successful quality action.</summary>
    AddsInnerQuiet = 1 << 11,

    /// <summary>Adds two Inner Quiet stacks on success (Precise Touch).</summary>
    AddsInnerQuiet2 = 1 << 12,

    /// <summary>Consumes Great Strides when used as a quality action.</summary>
    ConsumesGreatStrides = 1 << 13,

    /// <summary>Consumes Muscle Memory when used as a progress action.</summary>
    ConsumesMuscleMemory = 1 << 14,

    /// <summary>Clamps progress at max-1 while Final Appraisal is active, then clears it.</summary>
    ConsumesFinalAppraisal = 1 << 15,

    /// <summary>Requires Heart and Soul to be available and inactive (Heart and Soul).</summary>
    RequiresHeartAndSoulAvailable = 1 << 16,

    /// <summary>Activates Heart and Soul (one-shot).</summary>
    SetsHeartAndSoul = 1 << 17,

    /// <summary>Consumes Heart and Soul when it enables a Good/Excellent-only action.</summary>
    ConsumesHeartAndSoul = 1 << 18,

    /// <summary>Requires Careful Observation uses remaining; consumes one use.</summary>
    ConsumesCarefulObservation = 1 << 19,

    /// <summary>Requires Trained Perfection available and inactive; activates it.</summary>
    RequiresTrainedPerfectionAvailable = 1 << 20,

    /// <summary>Activates Trained Perfection (one-shot).</summary>
    SetsTrainedPerfection = 1 << 21,

    /// <summary>Consumes Trained Perfection on the first durability-costing action.</summary>
    ConsumesTrainedPerfection = 1 << 22,

    /// <summary>Requires Final Appraisal active (Remove Final Appraisal).</summary>
    RequiresFinalAppraisal = 1 << 23,

    /// <summary>Halves progress potency when remaining durability is below the action's durability cost (Groundwork).</summary>
    HalvesPotencyBelowDurabilityCost = 1 << 24,

    /// <summary>Requires the Manipulation action unlock (player trait).</summary>
    RequiresManipulationUnlock = 1 << 25,

    /// <summary>Requires the crafting specialist trait (Heart and Soul / Careful Observation / Trained Perfection).</summary>
    RequiresSpecialist = 1 << 26,

    /// <summary>Requires Final Appraisal to be inactive (Final Appraisal itself).</summary>
    RequiresFinalAppraisalInactive = 1 << 27,

    /// <summary>The action does not advance the condition (Final Appraisal family, Heart and Soul).</summary>
    KeepsCurrentCondition = 1 << 28,
}

/// <summary>Combo-discount condition that reduces the CP cost of Standard/Advanced Touch.</summary>
public enum ComboPrevious
{
    None,
    BasicTouch,
    StandardTouchOrObserve,
}

/// <summary>The non-numeric buff/resource effect an action applies on use.</summary>
public enum BuffEffectKind
{
    None,
    TricksOfTheTrade,
    MastersMend,
    WasteNot4,
    WasteNot8,
    Manipulation8,
    Veneration4,
    Innovation4,
    GreatStrides3,
    MuscleMemory5,
    FinalAppraisal5,
    RemoveFinalAppraisal,
    HeartAndSoul,
    CarefulObservation,
    TrainedPerfection,
    QuickInnovation1,
    ImmaculateMend,
    TrainedEye,
}

/// <summary>
/// Data-driven definition of one crafting action. Every numeric value (level, CP, durability,
/// potencies, success rate) lives here as versioned ruleset data; the transition engine only
/// reads these values and never hard-codes per-action numbers.
/// </summary>
public sealed record CraftActionDefinition
{
    public required CraftAction Action { get; init; }

    public required string Name { get; init; }

    public int MinimumLevel { get; init; }

    /// <summary>Base CP cost; Pliant halves it at transition time.</summary>
    public int CpCost { get; init; }

    /// <summary>Base durability cost; Waste Not / Sturdy / Robust / Trained Perfection modify it.</summary>
    public int DurabilityCost { get; init; }

    /// <summary>Base progress potency at the current level tier.</summary>
    public int ProgressPotency { get; init; }

    /// <summary>Potency the action upgrades to at <see cref="ProgressPotencyUpgradeLevel"/> and above.</summary>
    public int ProgressPotencyUpgraded { get; init; }

    public int ProgressPotencyUpgradeLevel { get; init; }

    /// <summary>Base quality potency; Byregot's Blessing adds <see cref="QualityPotencyPerInnerQuietStack"/> per stack.</summary>
    public int QualityPotency { get; init; }

    public int QualityPotencyPerInnerQuietStack { get; init; }

    /// <summary>Success probability in [0,1]; 1.0 = deterministic.</summary>
    public double SuccessRate { get; init; } = 1d;

    /// <summary>Success probability at <see cref="SuccessRateUpgradeLevel"/> and above (Hasty Touch trait).</summary>
    public double SuccessRateUpgraded { get; init; }

    public int SuccessRateUpgradeLevel { get; init; }

    /// <summary>On failure, this many Inner Quiet stacks are removed (Patient Touch).</summary>
    public int InnerQuietStacksLostOnFailure { get; init; }

    public CraftActionFlags Flags { get; init; }

    public BuffEffectKind Effect { get; init; }

    /// <summary>Combo discount condition for Standard/Advanced Touch CP cost.</summary>
    public ComboPrevious Combo { get; init; }

    /// <summary>Exact previous action required for a combo-only action such as Refined Touch.</summary>
    public CraftAction RequiredPreviousAction { get; init; }

    /// <summary>Minimum crafter-level advantage over the recipe, used by Trained Eye.</summary>
    public int MinimumRecipeLevelGap { get; init; }

    /// <summary>Whether the action is unavailable on expert recipes.</summary>
    public bool DisallowExpertRecipe { get; init; }

    /// <summary>Whether the action requires the one-use Quick Innovation resource.</summary>
    public bool RequiresQuickInnovationAvailable { get; init; }

    /// <summary>Whether an active Innovation buff blocks the action.</summary>
    public bool RequiresInnovationInactive { get; init; }

    public bool IsProgress => (Flags & CraftActionFlags.Progress) != 0;
    public bool IsQuality => (Flags & CraftActionFlags.Quality) != 0;
    public bool ConsumesStep => (Flags & CraftActionFlags.ConsumesStep) != 0;
    public bool IsStochastic => SuccessRate < 1d - 1e-9;
    public bool HalvesPotencyBelowDurabilityCost => (Flags & CraftActionFlags.HalvesPotencyBelowDurabilityCost) != 0;

    public int ProgressPotencyAtLevel(int statLevel)
        => ProgressPotencyUpgradeLevel > 0 && statLevel >= ProgressPotencyUpgradeLevel
            ? ProgressPotencyUpgraded
            : ProgressPotency;

    public double SuccessRateAtLevel(int statLevel)
        => SuccessRateUpgradeLevel > 0 && statLevel >= SuccessRateUpgradeLevel
            ? SuccessRateUpgraded
            : SuccessRate;

    public override string ToString() => $"{Action} ({Name})";
}
