namespace Ruri.Core.Crafting;

/// <summary>
/// Mutable step state — changes with each crafting action.
/// Includes buff tracking for WasteNot, Manipulation, InnerQuiet, Veneration,
/// Innovation, GreatStrides, and FinalAppraisal.
/// </summary>
public sealed record StepState
{
    public int Index { get; init; } = 1;
    public int Durability { get; init; }
    public int Progress { get; init; }
    public int Quality { get; init; }
    public int RemainingCP { get; init; }
    public CraftCondition Condition { get; init; } = CraftCondition.Normal;
    public int CarefulObservationLeft { get; init; }
    public bool HeartAndSoulAvailable { get; init; }
    public bool HasHeartAndSoul { get; init; }
    public bool TrainedPerfectionAvailable { get; init; }
    public bool HasTrainedPerfection { get; init; }
    public bool QuickInnovationAvailable { get; init; }
    public int SteadyHandSteps { get; init; }
    public int SteadyHandLeft { get; init; }
    public int MaterialMiracleLeft { get; init; }
    public int MaterialMiracleMs { get; init; }
    public int ExpedienceSteps { get; init; }
    public CraftAction PreviousAction { get; init; }

    // --- Buff tracking ---

    /// <summary>Remaining steps for Waste Not (4 steps) or Waste Not II (8 steps). 0 = inactive.</summary>
    public int WasteNotSteps { get; init; }

    /// <summary>Whether Waste Not or Waste Not II is currently active.</summary>
    public bool HasWasteNot => WasteNotSteps > 0;

    /// <summary>Remaining steps for Manipulation (regain 5 durability per step). 0 = inactive.</summary>
    public int ManipulationSteps { get; init; }

    /// <summary>Whether Manipulation is currently active.</summary>
    public bool HasManipulation => ManipulationSteps > 0;

    /// <summary>Current Inner Quiet stacks (0–10). 0 = inactive.</summary>
    public int InnerQuietStacks { get; init; }

    /// <summary>Remaining steps for Veneration (progress bonus). 0 = inactive.</summary>
    public int VenerationSteps { get; init; }

    /// <summary>Whether Veneration is currently active.</summary>
    public bool HasVeneration => VenerationSteps > 0;

    /// <summary>Remaining steps for Innovation (quality bonus). 0 = inactive.</summary>
    public int InnovationSteps { get; init; }

    /// <summary>Whether Innovation is currently active.</summary>
    public bool HasInnovation => InnovationSteps > 0;

    /// <summary>Remaining steps for Great Strides. 0 = inactive.</summary>
    public int GreatStridesSteps { get; init; }

    public bool HasGreatStrides => GreatStridesSteps > 0;

    /// <summary>Remaining steps for Final Appraisal. 0 = inactive.</summary>
    public int FinalAppraisalSteps { get; init; }

    public bool HasFinalAppraisal => FinalAppraisalSteps > 0;

    /// <summary>Remaining steps for Muscle Memory. 0 = inactive.</summary>
    public int MuscleMemorySteps { get; init; }

    public bool HasMuscleMemory => MuscleMemorySteps > 0;

    /// <summary>
    /// Remaining step for Expedience. A successful Hasty Touch grants one step and upgrades
    /// the next Hasty Touch into Daring Touch; no-step specialist actions do not consume it.
    /// </summary>
    public bool HasExpedience => ExpedienceSteps > 0;
}

public enum CraftCondition
{
    Normal,
    Good,
    Excellent,
    Poor,
    Centered,
    Sturdy,
    Pliant,
    Malleable,
    Primed,
    GoodOmen,
    Robust,
}
