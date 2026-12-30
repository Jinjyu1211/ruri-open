namespace Ruri.Core.Crafting;

/// <summary>
/// Logical crafting actions used by the limited offline simulator. Enum values are not game
/// action IDs. Live mapping is intentionally unavailable until current-client validation.
/// </summary>
public enum CraftAction
{
    None = 0,

    // Progress actions
    BasicSynthesis = 1,
    CarefulSynthesis = 2,
    RapidSynthesis = 3,
    MuscleMemory = 4,
    CarefulSynthesis2 = 5,
    Groundwork = 6,
    IntensiveSynthesis = 7,
    CarefulSynthesis3 = 8,
    Groundwork2 = 9,
    PrudentSynthesis = 10,
    FocusedSynthesis = 11,
    DelicateSynthesis = 12,

    // Quality actions
    BasicTouch = 100,
    StandardTouch = 101,
    AdvancedTouch = 102,
    HastyTouch = 103,
    ByregotsBlessing = 104,
    PreciseTouch = 105,
    PatientTouch = 106,
    PrudentTouch = 107,
    FocusedTouch = 108,
    TrainedFinesse = 109,
    Reflect = 110,
    PreparatoryTouch = 111,
    TrainedEye = 112,
    RefinedTouch = 113,
    DaringTouch = 114,

    // CP recovery
    TricksOfTheTrade = 200,

    // Durability actions
    MastersMend = 300,
    WasteNot = 301,
    WasteNot2 = 302,
    Manipulation = 303,
    ImmaculateMend = 304,

    // Buff actions
    InnerQuiet = 400,
    Veneration = 401,
    Innovation = 402,
    GreatStrides = 403,
    QuickInnovation = 404,

    // Observation
    Observe = 500,
    FocusedObserve = 501,

    // Specialist
    HeartAndSoul = 600,
    CarefulObservation = 601,
    TrainedPerfection = 602,

    // Other
    FinalAppraisal = 700,
    RemoveFinalAppraisal = 701,
    SteadyHand = 800,
    MaterialMiracle = 801,
}
