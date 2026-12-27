using System;
using System.Collections.Generic;

namespace Ruri.Core.Crafting;

/// <summary>
/// Pacing policy between live crafting actions: a user-tunable auto delay,
/// or macro-replica pacing (long-animation actions wait 3s, short ones 2s) mirruring how
/// in-game macros chain /wait commands.
/// </summary>
public static class CraftActionPacing
{
    public const int MacroLongDelayMs = 3000;
    public const int MacroShortDelayMs = 2000;
    public const int AutoDelayMaxMs = 1000;

    private static readonly HashSet<CraftAction> LengthyActions =
    [
        // Progress actions with full crafting animations.
        CraftAction.BasicSynthesis,
        CraftAction.CarefulSynthesis,
        CraftAction.CarefulSynthesis2,
        CraftAction.CarefulSynthesis3,
        CraftAction.RapidSynthesis,
        CraftAction.MuscleMemory,
        CraftAction.Groundwork,
        CraftAction.Groundwork2,
        CraftAction.IntensiveSynthesis,
        CraftAction.PrudentSynthesis,
        CraftAction.FocusedSynthesis,
        CraftAction.DelicateSynthesis,

        // Quality actions.
        CraftAction.BasicTouch,
        CraftAction.StandardTouch,
        CraftAction.AdvancedTouch,
        CraftAction.HastyTouch,
        CraftAction.DaringTouch,
        CraftAction.ByregotsBlessing,
        CraftAction.PreciseTouch,
        CraftAction.PatientTouch,
        CraftAction.PrudentTouch,
        CraftAction.FocusedTouch,
        CraftAction.TrainedFinesse,
        CraftAction.Reflect,
        CraftAction.PreparatoryTouch,
        CraftAction.TrainedEye,
        CraftAction.RefinedTouch,

        // Durability / CP actions with crafting animations.
        CraftAction.TricksOfTheTrade,
        CraftAction.MastersMend,
        CraftAction.ImmaculateMend,

        // Observation.
        CraftAction.Observe,
        CraftAction.FocusedObserve,
    ];

    /// <summary>
    /// True for actions whose in-game animation lock is the long (~2.5s) crafting cast;
    /// short buff actions (Veneration, Innovation, ...) only take the ~1.25s lock.
    /// </summary>
    public static bool IsLengthyAnimation(CraftAction action)
        => LengthyActions.Contains(action);

    /// <summary>
    /// Resolves the delay to insert before sending one action. Macro-replica mode uses the
    /// fixed in-game macro pacing; otherwise the user's auto delay applies (0..1000ms).
    /// </summary>
    public static int GetDelayMs(CraftAction action, int autoDelayMs, bool replicateMacroDelay)
    {
        if (replicateMacroDelay)
            return IsLengthyAnimation(action) ? MacroLongDelayMs : MacroShortDelayMs;

        return Math.Clamp(autoDelayMs, 0, AutoDelayMaxMs);
    }
}
