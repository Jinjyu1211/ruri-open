using System;
using Ruri.Core.Crafting;
using Ruri.Crafting.Solvers;

namespace Ruri.Crafting;

/// <summary>
/// Deterministic offline crafting model for supported non-expert actions. Random-success
/// actions are rejected instead of being treated as guaranteed successes. Live execution
/// never uses this model as game state.
/// </summary>
public static class Simulator
{
    public static StepState CreateInitial(CraftState craft, int startingQuality = 0) => new()
    {
        Index = 1,
        Durability = craft.CraftDurability,
        Progress = 0,
        Quality = Math.Clamp(startingQuality, 0, Math.Max(0, craft.CraftQualityMax)),
        RemainingCP = craft.StatCP,
        CarefulObservationLeft = craft.Specialist ? 3 : 0,
        HeartAndSoulAvailable = craft.Specialist,
        TrainedPerfectionAvailable = craft.StatLevel >= 100,
        Condition = CraftCondition.Normal,
    };

    /// <summary>
    /// Physical game terminal: progress full means the craft window closes, regardless of any
    /// order-level quality goal. Whether an HQ/collectable threshold is met is a solver-goal
    /// question, never a game-state question.
    /// </summary>
    public static CraftResult GetResult(CraftState craft, StepState step)
    {
        if (step.Progress >= craft.CraftProgress)
        {
            if (step.Quality >= craft.CraftQualityMax)
                return CraftResult.SucceededMaxQuality;
            return step.Quality > 0
                ? CraftResult.SucceededSomeQuality
                : CraftResult.SucceededNoQualityReq;
        }

        return step.Durability <= 0
            ? CraftResult.FailedDurability
            : CraftResult.InProgress;
    }

    public static bool CanUseAction(CraftState craft, StepState step, CraftAction action)
    {
        if (GetResult(craft, step) != CraftResult.InProgress
            || !IsSupportedAction(action)
            || !CraftActionCatalog.IsSupported(action)
            || CraftActionCatalog.IsExplicitlyNonSendable(action))
            return false;
        if (step.StaticallyTooLow(craft, action))
            return false;

        // A deterministic dry-run cannot honestly choose a random-success action.
        if (action is CraftAction.RapidSynthesis or CraftAction.HastyTouch or CraftAction.PatientTouch)
            return false;

        var cpCost = GetCPCost(action, step);
        if (step.RemainingCP < cpCost)
            return false;

        var durabilityCost = GetDurabilityCost(action, step);
        if (durabilityCost > 0 && step.Durability <= 0)
            return false;

        var favorable = step.Condition is CraftCondition.Good or CraftCondition.Excellent;
        return action switch
        {
            CraftAction.MuscleMemory => step.Index == 1,
            CraftAction.IntensiveSynthesis or CraftAction.PreciseTouch
                => favorable || step.HasHeartAndSoul,
            CraftAction.TricksOfTheTrade => favorable || step.HasHeartAndSoul,
            CraftAction.PrudentSynthesis or CraftAction.PrudentTouch => !step.HasWasteNot,
            CraftAction.FocusedSynthesis or CraftAction.FocusedTouch
                => step.PreviousAction == CraftAction.Observe,
            CraftAction.ByregotsBlessing => step.InnerQuietStacks > 0,
            CraftAction.TrainedFinesse => step.InnerQuietStacks >= 10,
            CraftAction.Manipulation => craft.UnlockedManipulation,
            CraftAction.HeartAndSoul => step.HeartAndSoulAvailable && !step.HasHeartAndSoul,
            CraftAction.CarefulObservation => step.CarefulObservationLeft > 0,
            CraftAction.TrainedPerfection
                => step.TrainedPerfectionAvailable && !step.HasTrainedPerfection,
            CraftAction.FinalAppraisal => !step.HasFinalAppraisal,
            CraftAction.RemoveFinalAppraisal => step.HasFinalAppraisal,
            _ => true,
        };
    }

    public static StepState SimulateAction(CraftState craft, StepState step, CraftAction action)
    {
        if (!CanUseAction(craft, step, action))
            return step;

        var progress = step.Progress;
        var quality = step.Quality;
        var durability = step.Durability;
        var cp = step.RemainingCP - GetCPCost(action, step);
        var carefulObservation = step.CarefulObservationLeft;
        var heartAndSoulAvailable = step.HeartAndSoulAvailable;
        var hasHeartAndSoul = step.HasHeartAndSoul;
        var trainedPerfectionAvailable = step.TrainedPerfectionAvailable;
        var hasTrainedPerfection = step.HasTrainedPerfection;

        var skipsUpdates = SkipsStepUpdates(action);
        var wasteNot = UpdateDuration(step.WasteNotSteps, skipsUpdates);
        var manipulation = UpdateDuration(step.ManipulationSteps, skipsUpdates);
        var veneration = UpdateDuration(step.VenerationSteps, skipsUpdates);
        var innovation = UpdateDuration(step.InnovationSteps, skipsUpdates);
        var innerQuiet = step.InnerQuietStacks;
        var greatStrides = UpdateDuration(step.GreatStridesSteps, skipsUpdates);
        var finalAppraisal = UpdateDuration(step.FinalAppraisalSteps, skipsUpdates);
        var muscleMemory = UpdateDuration(step.MuscleMemorySteps, skipsUpdates);

        var durabilityCost = GetDurabilityCost(action, step);
        if (hasTrainedPerfection && HasDurabilityCost(action))
        {
            hasTrainedPerfection = false;
        }
        durability -= durabilityCost;

        var isProgressAction = IsProgressAction(action);

        var progressPotency = action switch
        {
            CraftAction.BasicSynthesis => craft.StatLevel >= 31 ? 120 : 100,
            CraftAction.CarefulSynthesis => craft.StatLevel >= 82 ? 180 : 150,
            CraftAction.MuscleMemory => 300,
            CraftAction.Groundwork or CraftAction.Groundwork2
                => step.Durability >= durabilityCost
                    ? craft.StatLevel >= 86 ? 360 : 300
                    : craft.StatLevel >= 86 ? 180 : 150,
            CraftAction.PrudentSynthesis => 180,
            CraftAction.FocusedSynthesis => 200,
            CraftAction.IntensiveSynthesis => 400,
            _ => 0,
        };

        if (progressPotency > 0)
        {
            var multiplier = 1d
                + (step.HasVeneration ? 0.5d : 0d)
                + (step.HasMuscleMemory && action != CraftAction.MuscleMemory ? 1d : 0d);
            if (step.HasMuscleMemory && action != CraftAction.MuscleMemory)
                muscleMemory = 0;
            if (step.Condition == CraftCondition.Malleable)
                multiplier *= 1.5d;

            progress += CalcProgress(craft, progressPotency * multiplier);
        }

        var qualityPotency = action switch
        {
            CraftAction.BasicTouch => 100,
            CraftAction.StandardTouch => 125,
            CraftAction.AdvancedTouch => 150,
            CraftAction.ByregotsBlessing => 100 + 20 * innerQuiet,
            CraftAction.PreciseTouch => 150,
            CraftAction.PrudentTouch => 100,
            CraftAction.FocusedTouch => 150,
            CraftAction.TrainedFinesse => 100,
            _ => 0,
        };

        if (qualityPotency > 0)
        {
            var hadGreatStrides = step.HasGreatStrides;
            var buffMultiplier = 1d
                + (step.HasInnovation ? 0.5d : 0d)
                + (hadGreatStrides ? 1d : 0d);
            var multiplier = ConditionQualityMultiplier(craft, step.Condition)
                * (1d + 0.1d * innerQuiet)
                * buffMultiplier;
            if (hadGreatStrides)
                greatStrides = 0;

            quality += CalcQuality(craft, qualityPotency * multiplier);
        }

        // Inner Quiet stack updates are not nested under the quality block: the Inner Quiet
        // action itself (zero quality potency) must still add a stack.
        if (qualityPotency > 0 || action == CraftAction.InnerQuiet)
        {
            innerQuiet = action switch
            {
                CraftAction.ByregotsBlessing => 0,
                CraftAction.PreciseTouch => Math.Min(10, innerQuiet + 2),
                _ => Math.Min(10, innerQuiet + 1),
            };
        }

        switch (action)
        {
            case CraftAction.TricksOfTheTrade:
                cp += 20;
                break;
            case CraftAction.MastersMend:
                durability += 30;
                break;
            case CraftAction.WasteNot:
                wasteNot = NewDuration(step, 4);
                break;
            case CraftAction.WasteNot2:
                wasteNot = NewDuration(step, 8);
                break;
            case CraftAction.Manipulation:
                manipulation = NewDuration(step, 8);
                break;
            case CraftAction.Veneration:
                veneration = NewDuration(step, 4);
                break;
            case CraftAction.Innovation:
                innovation = NewDuration(step, 4);
                break;
            case CraftAction.GreatStrides:
                greatStrides = NewDuration(step, 3);
                break;
            case CraftAction.MuscleMemory:
                muscleMemory = NewDuration(step, 5);
                break;
            case CraftAction.FinalAppraisal:
                finalAppraisal = NewDuration(step, 5);
                break;
            case CraftAction.RemoveFinalAppraisal:
                finalAppraisal = 0;
                break;
            case CraftAction.HeartAndSoul:
                heartAndSoulAvailable = false;
                hasHeartAndSoul = true;
                break;
            case CraftAction.CarefulObservation:
                carefulObservation--;
                break;
            case CraftAction.TrainedPerfection:
                trainedPerfectionAvailable = false;
                hasTrainedPerfection = true;
                break;
        }

        if (isProgressAction && step.HasFinalAppraisal && progress >= craft.CraftProgress)
        {
            progress = Math.Max(0, craft.CraftProgress - 1);
            finalAppraisal = 0;
        }

        if (step.HasManipulation && action != CraftAction.Manipulation && !skipsUpdates
            && progress < craft.CraftProgress && durability > 0)
        {
            durability += 5;
        }

        if ((action is CraftAction.IntensiveSynthesis or CraftAction.PreciseTouch
             or CraftAction.TricksOfTheTrade) && step.HasHeartAndSoul
            && step.Condition is not (CraftCondition.Good or CraftCondition.Excellent))
        {
            hasHeartAndSoul = false;
        }

        return new StepState
        {
            Index = skipsUpdates ? step.Index : step.Index + 1,
            Progress = Math.Clamp(progress, 0, craft.CraftProgress),
            Quality = Math.Clamp(quality, 0, craft.CraftQualityMax),
            Durability = Math.Clamp(durability, 0, craft.CraftDurability),
            RemainingCP = Math.Clamp(cp, 0, craft.StatCP),
            Condition = GetNextCondition(craft, step, action),
            PreviousAction = action,
            CarefulObservationLeft = carefulObservation,
            HeartAndSoulAvailable = heartAndSoulAvailable,
            HasHeartAndSoul = hasHeartAndSoul,
            TrainedPerfectionAvailable = trainedPerfectionAvailable,
            HasTrainedPerfection = hasTrainedPerfection,
            WasteNotSteps = wasteNot,
            ManipulationSteps = manipulation,
            InnerQuietStacks = innerQuiet,
            VenerationSteps = veneration,
            InnovationSteps = innovation,
            GreatStridesSteps = greatStrides,
            FinalAppraisalSteps = finalAppraisal,
            MuscleMemorySteps = muscleMemory,
        };
    }

    private static int CalcProgress(CraftState craft, double potency)
    {
        var divider = Math.Max(1, craft.CraftProgressDivider);
        var modifier = craft.CraftProgressModifier > 0 ? craft.CraftProgressModifier : 100;
        var baseValue = craft.StatCraftsmanship * 10d / divider + 2d;
        if (craft.StatLevel <= craft.CraftLevel)
            baseValue *= modifier / 100d;
        baseValue = Math.Floor(baseValue);
        return Math.Max(1, (int)Math.Floor(baseValue * potency / 100d));
    }

    private static int CalcQuality(CraftState craft, double potency)
    {
        var divider = Math.Max(1, craft.CraftQualityDivider);
        var modifier = craft.CraftQualityModifier > 0 ? craft.CraftQualityModifier : 100;
        var baseValue = craft.StatControl * 10d / divider + 35d;
        if (craft.StatLevel <= craft.CraftLevel)
            baseValue *= modifier / 100d;
        baseValue = Math.Floor(baseValue);
        return Math.Max(1, (int)Math.Floor(baseValue * potency / 100d));
    }

    internal static int GetCPCost(CraftAction action, StepState step)
    {
        var cost = action switch
        {
            CraftAction.CarefulSynthesis => 7,
            CraftAction.MuscleMemory => 6,
            CraftAction.Groundwork or CraftAction.Groundwork2 => 18,
            CraftAction.PrudentSynthesis => 18,
            CraftAction.FocusedSynthesis => 5,
            CraftAction.IntensiveSynthesis => 6,
            CraftAction.BasicTouch => 18,
            CraftAction.StandardTouch => step.PreviousAction == CraftAction.BasicTouch ? 18 : 32,
            CraftAction.AdvancedTouch => step.PreviousAction is CraftAction.StandardTouch or CraftAction.Observe ? 18 : 46,
            CraftAction.ByregotsBlessing => 24,
            CraftAction.PreciseTouch => 18,
            CraftAction.PrudentTouch => 25,
            CraftAction.FocusedTouch => 18,
            CraftAction.TrainedFinesse => 32,
            CraftAction.MastersMend => 88,
            CraftAction.WasteNot => 56,
            CraftAction.WasteNot2 => 98,
            CraftAction.Manipulation => 96,
            CraftAction.InnerQuiet or CraftAction.Veneration or CraftAction.Innovation => 18,
            CraftAction.GreatStrides => 32,
            CraftAction.Observe => 7,
            CraftAction.FocusedObserve => 12,
            CraftAction.FinalAppraisal => 1,
            _ => 0,
        };

        return step.Condition == CraftCondition.Pliant ? (cost + 1) / 2 : cost;
    }

    private static int GetDurabilityCost(CraftAction action, StepState step)
    {
        var cost = action switch
        {
            CraftAction.BasicSynthesis or CraftAction.CarefulSynthesis or CraftAction.MuscleMemory
                or CraftAction.FocusedSynthesis or CraftAction.IntensiveSynthesis
                or CraftAction.BasicTouch or CraftAction.StandardTouch or CraftAction.AdvancedTouch
                or CraftAction.ByregotsBlessing or CraftAction.PreciseTouch or CraftAction.FocusedTouch => 10,
            CraftAction.Groundwork or CraftAction.Groundwork2 => 20,
            CraftAction.PrudentSynthesis or CraftAction.PrudentTouch => 5,
            _ => 0,
        };

        if (cost > 0 && step.HasTrainedPerfection)
            return 0;
        if (cost > 0 && step.HasWasteNot)
            cost = (cost + 1) / 2;
        if (cost > 0 && step.Condition is CraftCondition.Sturdy or CraftCondition.Robust)
            cost = (cost + 1) / 2;
        return cost;
    }

    private static bool HasDurabilityCost(CraftAction action) => action is
        CraftAction.BasicSynthesis or CraftAction.CarefulSynthesis or CraftAction.MuscleMemory
        or CraftAction.FocusedSynthesis or CraftAction.IntensiveSynthesis
        or CraftAction.BasicTouch or CraftAction.StandardTouch or CraftAction.AdvancedTouch
        or CraftAction.ByregotsBlessing or CraftAction.PreciseTouch or CraftAction.FocusedTouch
        or CraftAction.Groundwork or CraftAction.Groundwork2
        or CraftAction.PrudentSynthesis or CraftAction.PrudentTouch;

    private static bool IsProgressAction(CraftAction action) => action is
        CraftAction.BasicSynthesis or CraftAction.CarefulSynthesis or CraftAction.MuscleMemory
        or CraftAction.Groundwork or CraftAction.Groundwork2 or CraftAction.PrudentSynthesis
        or CraftAction.FocusedSynthesis or CraftAction.IntensiveSynthesis;

    private static bool IsSupportedAction(CraftAction action) => action is
        CraftAction.BasicSynthesis or CraftAction.CarefulSynthesis or CraftAction.MuscleMemory
        or CraftAction.Groundwork or CraftAction.Groundwork2 or CraftAction.PrudentSynthesis
        or CraftAction.FocusedSynthesis or CraftAction.IntensiveSynthesis
        or CraftAction.BasicTouch or CraftAction.StandardTouch or CraftAction.AdvancedTouch
        or CraftAction.ByregotsBlessing or CraftAction.PreciseTouch or CraftAction.PrudentTouch
        or CraftAction.FocusedTouch or CraftAction.TrainedFinesse or CraftAction.TricksOfTheTrade
        or CraftAction.MastersMend or CraftAction.WasteNot or CraftAction.WasteNot2
        or CraftAction.Manipulation or CraftAction.Veneration or CraftAction.Innovation
        or CraftAction.GreatStrides or CraftAction.Observe or CraftAction.FinalAppraisal
        or CraftAction.RemoveFinalAppraisal or CraftAction.HeartAndSoul
        or CraftAction.CarefulObservation or CraftAction.TrainedPerfection;

    private static double ConditionQualityMultiplier(CraftState craft, CraftCondition condition) => condition switch
    {
        CraftCondition.Good => craft.HasEnhancedGoodCondition ? 1.75d : 1.5d,
        CraftCondition.Excellent => 4d,
        CraftCondition.Poor => 0.5d,
        _ => 1d,
    };

    internal static bool SkipsStepUpdates(CraftAction action) => action is
        CraftAction.CarefulObservation or CraftAction.FinalAppraisal
        or CraftAction.RemoveFinalAppraisal or CraftAction.HeartAndSoul;

    private static int UpdateDuration(int value, bool skipUpdates)
        => value <= 0 || skipUpdates ? Math.Max(0, value) : value - 1;

    private static int NewDuration(StepState step, int baseDuration)
        => baseDuration + (step.Condition == CraftCondition.Primed ? 2 : 0);

    private static CraftCondition GetNextCondition(
        CraftState craft,
        StepState step,
        CraftAction action)
    {
        if (action is CraftAction.FinalAppraisal or CraftAction.RemoveFinalAppraisal
            or CraftAction.HeartAndSoul)
        {
            return step.Condition;
        }

        return step.Condition switch
        {
            CraftCondition.Excellent => CraftCondition.Poor,
            CraftCondition.Poor => CraftCondition.Normal,
            CraftCondition.Good when !craft.IsExpert => CraftCondition.Normal,
            CraftCondition.GoodOmen => CraftCondition.Good,
            CraftCondition.Robust => CraftCondition.Sturdy,
            _ => CraftCondition.Normal,
        };
    }

    private static bool StaticallyTooLow(this StepState _, CraftState craft, CraftAction action)
    {
        var minimumLevel = action switch
        {
            CraftAction.BasicSynthesis => 1,
            CraftAction.BasicTouch => 5,
            CraftAction.MastersMend => 7,
            CraftAction.Observe or CraftAction.TricksOfTheTrade => 13,
            CraftAction.WasteNot or CraftAction.Veneration => 15,
            CraftAction.StandardTouch => 18,
            CraftAction.GreatStrides => 21,
            CraftAction.Innovation => 26,
            CraftAction.FinalAppraisal or CraftAction.RemoveFinalAppraisal => 42,
            CraftAction.WasteNot2 => 47,
            CraftAction.ByregotsBlessing => 50,
            CraftAction.PreciseTouch => 53,
            CraftAction.MuscleMemory => 54,
            CraftAction.CarefulObservation => 55,
            CraftAction.CarefulSynthesis => 62,
            CraftAction.Manipulation => 65,
            CraftAction.PrudentTouch => 66,
            CraftAction.FocusedSynthesis or CraftAction.FocusedTouch => 67,
            CraftAction.AdvancedTouch => 68,
            CraftAction.Groundwork or CraftAction.Groundwork2 => 72,
            CraftAction.IntensiveSynthesis => 78,
            CraftAction.HeartAndSoul => 86,
            CraftAction.PrudentSynthesis => 88,
            CraftAction.TrainedFinesse => 90,
            CraftAction.TrainedPerfection => 100,
            _ => 1,
        };
        return craft.StatLevel < minimumLevel;
    }
}
