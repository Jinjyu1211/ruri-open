using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Xunit;

namespace Ruri.Tests;

public sealed class CraftSimulatorTransitionTests
{
    private static CraftState CreateCraft() => new()
    {
        ItemId = 1,
        RecipeId = 1,
        StatCraftsmanship = 2484,
        StatControl = 2208,
        StatCP = 541,
        StatLevel = 80,
        UnlockedManipulation = true,
        Specialist = false,
        CraftLevel = 80,
        CraftDurability = 70,
        CraftProgress = 6141,
        CraftQualityMax = 10526,
        CraftProgressDivider = 130,
        CraftProgressModifier = 100,
        CraftQualityDivider = 130,
        CraftQualityModifier = 100,
        CanHq = true,
        IsExpert = false,
        IsCollectable = false,
        RequiredQuality = 0,
        InitialQuality = 0,
    };

    private static readonly CraftAction[] DeterministicActions =
    [
        CraftAction.BasicSynthesis,
        CraftAction.CarefulSynthesis,
        CraftAction.MuscleMemory,
        CraftAction.Groundwork,
        CraftAction.Groundwork2,
        CraftAction.PrudentSynthesis,
        CraftAction.FocusedSynthesis,
        CraftAction.IntensiveSynthesis,
        CraftAction.BasicTouch,
        CraftAction.StandardTouch,
        CraftAction.AdvancedTouch,
        CraftAction.ByregotsBlessing,
        CraftAction.PreciseTouch,
        CraftAction.PrudentTouch,
        CraftAction.FocusedTouch,
        CraftAction.TrainedFinesse,
        CraftAction.TricksOfTheTrade,
        CraftAction.MastersMend,
        CraftAction.WasteNot,
        CraftAction.WasteNot2,
        CraftAction.Manipulation,
        CraftAction.Veneration,
        CraftAction.Innovation,
        CraftAction.GreatStrides,
        CraftAction.Observe,
        CraftAction.FinalAppraisal,
        CraftAction.RemoveFinalAppraisal,
        CraftAction.HeartAndSoul,
        CraftAction.CarefulObservation,
        CraftAction.TrainedPerfection,
    ];

    private static IEnumerable<StepState> SampleStates(CraftState craft)
    {
        var baseState = new CraftSimulator(CraftContext.CreateDefault(craft)).CreateInitial();
        yield return baseState;
        yield return baseState with { Condition = CraftCondition.Good };
        yield return baseState with { Condition = CraftCondition.Excellent };
        yield return baseState with { Condition = CraftCondition.Poor };
        yield return baseState with { InnerQuietStacks = 5, InnovationSteps = 2, GreatStridesSteps = 2 };
        yield return baseState with { VenerationSteps = 2, MuscleMemorySteps = 3, Index = 2 };
        yield return baseState with
        {
            WasteNotSteps = 3,
            ManipulationSteps = 5,
            Durability = 40,
            RemainingCP = 400,
            PreviousAction = CraftAction.BasicTouch,
        };
        yield return baseState with
        {
            PreviousAction = CraftAction.StandardTouch,
            Durability = 25,
            RemainingCP = 300,
        };
        yield return baseState with
        {
            HasHeartAndSoul = true,
            Condition = CraftCondition.Normal,
            Durability = 30,
            RemainingCP = 200,
        };
        yield return baseState with
        {
            HasTrainedPerfection = true,
            Durability = 50,
            RemainingCP = 500,
        };
        yield return baseState with { FinalAppraisalSteps = 3, Progress = craft.CraftProgress - 50 };
    }

    [Fact]
    public void ReflectPreparatoryAndRefinedTouch_ApplyTwoInnerQuietStacksAndComboRules()
    {
        var craft = CreateCraft() with { StatLevel = 100, CraftLevel = 100, StatCP = 700 };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var initial = simulator.CreateInitial();

        var reflected = simulator.SimulateDeterministic(initial, CraftAction.Reflect).State;
        Assert.Equal(2, reflected.InnerQuietStacks);
        Assert.True(reflected.Quality > initial.Quality);
        Assert.False(simulator.CanUseAction(reflected, CraftAction.Reflect));

        var prepared = simulator.SimulateDeterministic(initial, CraftAction.PreparatoryTouch).State;
        Assert.Equal(2, prepared.InnerQuietStacks);

        Assert.False(simulator.CanUseAction(initial, CraftAction.RefinedTouch));
        var basic = simulator.SimulateDeterministic(initial, CraftAction.BasicTouch).State;
        Assert.True(simulator.CanUseAction(basic, CraftAction.RefinedTouch));
        var refined = simulator.SimulateDeterministic(basic, CraftAction.RefinedTouch).State;
        Assert.Equal(3, refined.InnerQuietStacks);
    }

    [Fact]
    public void DelicateSynthesis_AdvancesProgressAndQualityAtLevel94Plus()
    {
        var craft = CreateCraft() with { StatLevel = 100, CraftLevel = 100, StatCP = 700 };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var initial = simulator.CreateInitial();

        var next = simulator.SimulateDeterministic(initial, CraftAction.DelicateSynthesis).State;

        Assert.True(next.Progress > initial.Progress);
        Assert.True(next.Quality > initial.Quality);
        Assert.Equal(1, next.InnerQuietStacks);
        Assert.Equal(initial.RemainingCP - 32, next.RemainingCP);
        Assert.Equal(initial.Durability - 10, next.Durability);
    }

    [Fact]
    public void TrainedEye_RequiresTenLevelRecipeGapAndSetsMaxQuality()
    {
        var eligibleCraft = CreateCraft() with
        {
            StatLevel = 100,
            CraftLevel = 90,
            StatCP = 700,
            CraftQualityMax = 20000,
        };
        var eligible = new CraftSimulator(CraftContext.CreateDefault(eligibleCraft));
        var initial = eligible.CreateInitial(1234);

        var next = eligible.SimulateDeterministic(initial, CraftAction.TrainedEye).State;

        Assert.Equal(eligibleCraft.CraftQualityMax, next.Quality);
        Assert.Equal(initial.RemainingCP - 250, next.RemainingCP);
        Assert.Equal(initial.Durability - 10, next.Durability);

        var tooHigh = new CraftSimulator(CraftContext.CreateDefault(
            eligibleCraft with { CraftLevel = 91 }));
        Assert.False(tooHigh.CanUseAction(tooHigh.CreateInitial(), CraftAction.TrainedEye));

        var expert = new CraftSimulator(CraftContext.CreateDefault(
            eligibleCraft with { IsExpert = true }));
        Assert.False(expert.CanUseAction(expert.CreateInitial(), CraftAction.TrainedEye));
    }

    [Fact]
    public void QuickInnovation_IsSpecialistOneShotWithoutAdvancingStepOrCondition()
    {
        var craft = CreateCraft() with { StatLevel = 100, Specialist = true };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var initial = simulator.CreateInitial() with { Condition = CraftCondition.Good };

        Assert.True(simulator.CanUseAction(initial, CraftAction.QuickInnovation));
        var next = simulator.SimulateDeterministic(initial, CraftAction.QuickInnovation).State;

        Assert.Equal(initial.Index, next.Index);
        Assert.Equal(initial.Condition, next.Condition);
        Assert.Equal(1, next.InnovationSteps);
        Assert.False(simulator.CanUseAction(next, CraftAction.QuickInnovation));
    }

    [Fact]
    public void QuickInnovation_DoesNotConsumeExpedienceBecauseItDoesNotAdvanceTheStep()
    {
        var craft = CreateCraft() with { StatLevel = 100, Specialist = true };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var initial = simulator.CreateInitial() with { ExpedienceSteps = 1 };

        var next = simulator.SimulateDeterministic(initial, CraftAction.QuickInnovation).State;

        Assert.Equal(initial.Index, next.Index);
        Assert.Equal(1, next.ExpedienceSteps);
        Assert.True(simulator.CanUseAction(next, CraftAction.DaringTouch));
    }

    [Fact]
    public void ImmaculateMend_RestoresMaximumDurability()
    {
        var craft = CreateCraft() with { StatLevel = 100, StatCP = 700 };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var initial = simulator.CreateInitial() with { Durability = 5 };

        var next = simulator.SimulateDeterministic(initial, CraftAction.ImmaculateMend).State;

        Assert.Equal(craft.CraftDurability, next.Durability);
        Assert.Equal(initial.RemainingCP - 112, next.RemainingCP);
        Assert.Equal(initial.Index + 1, next.Index);
    }

    [Fact]
    public void TrainedPerfection_IsAvailableToLevel100NonSpecialists()
    {
        var craft = CreateCraft() with { StatLevel = 100, Specialist = false };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));

        Assert.True(simulator.CanUseAction(simulator.CreateInitial(), CraftAction.TrainedPerfection));
    }

    [Fact]
    public void LegalActionEnumeration_ExcludesActionsThatCannotBeSentLive()
    {
        var craft = CreateCraft() with { StatLevel = 100, Specialist = true };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var actions = simulator.GetLegalActions(simulator.CreateInitial(), includeStochastic: true);

        Assert.DoesNotContain(CraftAction.InnerQuiet, actions);
        Assert.DoesNotContain(CraftAction.PatientTouch, actions);
        Assert.DoesNotContain(CraftAction.FocusedSynthesis, actions);
        Assert.DoesNotContain(CraftAction.FocusedTouch, actions);
        Assert.DoesNotContain(CraftAction.FocusedObserve, actions);
        Assert.DoesNotContain(CraftAction.RemoveFinalAppraisal, actions);
    }

    [Fact]
    public void EveryExplicitlyNonSendableAction_IsRejectedByAllSimulatorEntryPoints()
    {
        var craft = CreateCraft() with { StatLevel = 100, Specialist = true };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var state = simulator.CreateInitial() with
        {
            InnerQuietStacks = 3,
            PreviousAction = CraftAction.Observe,
            FinalAppraisalSteps = 3,
        };
        var actions = Enum.GetValues<CraftAction>()
            .Where(CraftActionCatalog.IsExplicitlyNonSendable)
            .ToArray();

        Assert.NotEmpty(actions);
        foreach (var action in actions)
        {
            Assert.False(simulator.CanUseAction(state, action), $"{action} must not be usable");
            var outcome = Assert.Single(simulator.EnumerateOutcomes(state, action));
            Assert.Equal(TransitionStatus.Unsupported, outcome.Status);
            Assert.Equal(state, outcome.State);
        }
    }

    [Fact]
    public void HastyTouch_SuccessAddsInnerQuiet()
    {
        var craft = CreateCraft() with { StatLevel = 100 };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var successes = simulator
            .EnumerateOutcomes(simulator.CreateInitial(), CraftAction.HastyTouch)
            .Where(outcome => outcome.Status == TransitionStatus.Applied)
            .ToArray();

        Assert.NotEmpty(successes);
        Assert.All(successes, outcome => Assert.Equal(1, outcome.State.InnerQuietStacks));
    }

    [Fact]
    public void DeterministicTransitions_MatchLegacySimulator_OnSupportedStates()
    {
        var craft = CreateCraft();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var mismatches = new List<string>();

        foreach (var state in SampleStates(craft))
        {
            foreach (var action in DeterministicActions)
            {
                var legacyUsable = Simulator.CanUseAction(craft, state, action);
                var engineUsable = simulator.CanUseAction(state, action);
                if (legacyUsable != engineUsable)
                {
                    mismatches.Add($"{state.Condition}/{action}: usability legacy={legacyUsable} engine={engineUsable}");
                    continue;
                }

                if (!legacyUsable)
                    continue;

                var legacy = Simulator.SimulateAction(craft, state, action);
                var transition = simulator.SimulateDeterministic(state, action);
                if (transition.State != legacy)
                {
                    mismatches.Add(
                        $"{state.Condition}/{action}: legacy({Describe(legacy)}) != engine({Describe(transition.State)})");
                }
            }
        }

        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches.Take(20)));
    }

    [Fact]
    public void DeterministicTransition_RejectsStochasticActions()
    {
        var craft = CreateCraft();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var state = simulator.CreateInitial();
        var transition = simulator.SimulateDeterministic(state, CraftAction.RapidSynthesis);
        Assert.Equal(state, transition.State);
        Assert.Single(transition.AppliedEffects);
        Assert.Contains("stochastic", transition.AppliedEffects[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuffExpiryBoundaries_AreExact()
    {
        var craft = CreateCraft();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));

        // Waste Not: 4 steps of halved durability, then normal cost.
        var wasteNot = simulator.CreateInitial() with { WasteNotSteps = 1, Durability = 20 };
        var protectedStep = simulator.SimulateDeterministic(wasteNot, CraftAction.BasicSynthesis).State;
        Assert.Equal(15, protectedStep.Durability); // 10 -> 5 under Waste Not
        Assert.Equal(0, protectedStep.WasteNotSteps);

        var normalStep = simulator.SimulateDeterministic(protectedStep, CraftAction.BasicSynthesis).State;
        Assert.Equal(5, normalStep.Durability); // back to full cost

        // Manipulation heals only while active and only on step-consuming actions.
        var manipulation = simulator.CreateInitial() with
        {
            ManipulationSteps = 1,
            Durability = 20,
        };
        var healed = simulator.SimulateDeterministic(manipulation, CraftAction.BasicSynthesis).State;
        Assert.Equal(15, healed.Durability); // 20 - 10 + 5
        Assert.Equal(0, healed.ManipulationSteps);

        var afterExpiry = simulator.SimulateDeterministic(healed, CraftAction.BasicSynthesis).State;
        Assert.Equal(5, afterExpiry.Durability); // no heal

        // No-step actions do not tick buffs and do not heal.
        var finalAppraisal = simulator.CreateInitial() with { ManipulationSteps = 3, Durability = 20 };
        var noStep = simulator.SimulateDeterministic(finalAppraisal, CraftAction.FinalAppraisal).State;
        Assert.Equal(3, noStep.ManipulationSteps);
        Assert.Equal(20, noStep.Durability);
        Assert.Equal(finalAppraisal.Index, noStep.Index);
    }

    [Fact]
    public void GreatStrides_Innovation_Veneration_ExpireAndConsume()
    {
        var craft = CreateCraft();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));

        var withBuffs = simulator.CreateInitial() with
        {
            GreatStridesSteps = 1,
            InnovationSteps = 1,
            VenerationSteps = 1,
            InnerQuietStacks = 2,
        };
        var quality = simulator.SimulateDeterministic(withBuffs, CraftAction.BasicTouch).State;
        Assert.Equal(0, quality.GreatStridesSteps);
        Assert.Equal(0, quality.InnovationSteps);
        Assert.Equal(3, quality.InnerQuietStacks);

        var progress = simulator.SimulateDeterministic(withBuffs, CraftAction.BasicSynthesis).State;
        Assert.Equal(0, progress.VenerationSteps);
        Assert.True(progress.Progress > withBuffs.Progress);

        // Muscle Memory is consumed by a different progress action.
        var muscle = simulator.CreateInitial() with { MuscleMemorySteps = 2, Index = 2 };
        var consumed = simulator.SimulateDeterministic(muscle, CraftAction.BasicSynthesis).State;
        Assert.Equal(0, consumed.MuscleMemorySteps);

        // Final Appraisal clamps progress at max-1 and clears itself.
        var craftSmall = craft with { CraftProgress = 200 };
        var smallSimulator = new CraftSimulator(CraftContext.CreateDefault(craftSmall));
        var appraisal = smallSimulator.CreateInitial() with { FinalAppraisalSteps = 1 };
        var clamped = smallSimulator.SimulateDeterministic(appraisal, CraftAction.BasicSynthesis).State;
        Assert.Equal(craftSmall.CraftProgress - 1, clamped.Progress);
        Assert.Equal(0, clamped.FinalAppraisalSteps);
    }

    [Fact]
    public void LimitedUseResources_ConsumeExactly()
    {
        var craft = CreateCraft() with { StatLevel = 100, Specialist = true };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));

        var initial = simulator.CreateInitial();
        Assert.True(initial.HeartAndSoulAvailable);
        Assert.True(initial.TrainedPerfectionAvailable);
        Assert.Equal(3, initial.CarefulObservationLeft);

        var heartAndSoul = simulator.SimulateDeterministic(initial, CraftAction.HeartAndSoul).State;
        Assert.False(heartAndSoul.HeartAndSoulAvailable);
        Assert.True(heartAndSoul.HasHeartAndSoul);

        // Heart and Soul is consumed when it enables a Good/Excellent-only action.
        var consumed = simulator.SimulateDeterministic(
            heartAndSoul with { Condition = CraftCondition.Normal, RemainingCP = 400 },
            CraftAction.TricksOfTheTrade).State;
        Assert.False(consumed.HasHeartAndSoul);

        var observation = simulator.SimulateDeterministic(initial, CraftAction.CarefulObservation).State;
        Assert.Equal(2, observation.CarefulObservationLeft);
        Assert.Equal(1, observation.Index);

        var trainedPerfection = simulator.SimulateDeterministic(initial, CraftAction.TrainedPerfection).State;
        Assert.False(trainedPerfection.TrainedPerfectionAvailable);
        Assert.True(trainedPerfection.HasTrainedPerfection);
        var protectedStep = simulator.SimulateDeterministic(trainedPerfection, CraftAction.BasicSynthesis).State;
        Assert.False(protectedStep.HasTrainedPerfection);
        Assert.Equal(trainedPerfection.Durability, protectedStep.Durability);
        var unprotected = simulator.SimulateDeterministic(protectedStep, CraftAction.BasicSynthesis).State;
        Assert.Equal(protectedStep.Durability - 10, unprotected.Durability);
    }

    [Fact]
    public void RoundingOrder_IsLocked()
    {
        var craft = CreateCraft();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));

        // Base value floor, then potency multiplier floor: 2484 crafts -> 231 progress per Basic Synthesis.
        var basic = simulator.SimulateDeterministic(simulator.CreateInitial(), CraftAction.BasicSynthesis).State;
        Assert.Equal(231, basic.Progress);

        // Buff multipliers apply before the final floor.
        var buffed = simulator.CreateInitial() with { VenerationSteps = 2 };
        var veneration = simulator.SimulateDeterministic(buffed, CraftAction.CarefulSynthesis).State;
        Assert.Equal(434, veneration.Progress); // 289 * 1.5 floored per-step base

        // Condition multiplier on quality: Good = 1.5x.
        var good = simulator.CreateInitial() with { Condition = CraftCondition.Good };
        var touch = simulator.SimulateDeterministic(good, CraftAction.BasicTouch).State;
        Assert.Equal(306, touch.Quality); // 204 * 1.5
    }

    [Fact]
    public void PliantHalvesCp_SturdyHalvesDurability_MalleableBoostsProgress()
    {
        var craft = CreateCraft();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));

        var pliant = simulator.CreateInitial() with { Condition = CraftCondition.Pliant };
        var pliantStep = simulator.SimulateDeterministic(pliant, CraftAction.CarefulSynthesis).State;
        Assert.Equal(pliant.RemainingCP - 4, pliantStep.RemainingCP); // 7 CP -> 4

        var sturdy = simulator.CreateInitial() with { Condition = CraftCondition.Sturdy };
        var sturdyStep = simulator.SimulateDeterministic(sturdy, CraftAction.BasicSynthesis).State;
        Assert.Equal(sturdy.Durability - 5, sturdyStep.Durability);

        var malleable = simulator.CreateInitial() with { Condition = CraftCondition.Malleable };
        var malleableStep = simulator.SimulateDeterministic(malleable, CraftAction.BasicSynthesis).State;
        Assert.Equal(347, malleableStep.Progress); // 231 * 1.5
    }

    [Fact]
    public void GoodOmen_DoesNotBoostCurrentQualityAndForcesGoodNext()
    {
        var craft = CreateCraft() with
        {
            IsExpert = true,
            ConditionFlags = 1491,
        };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var initial = simulator.CreateInitial();

        var normal = simulator.SimulateDeterministic(initial, CraftAction.BasicTouch).State;
        var goodOmen = simulator.SimulateDeterministic(
            initial with { Condition = CraftCondition.GoodOmen },
            CraftAction.BasicTouch).State;

        Assert.Equal(normal.Quality, goodOmen.Quality);
        Assert.Equal(CraftCondition.Good, goodOmen.Condition);
    }

    [Fact]
    public void PrudentActions_BlockedUnderWasteNot()
    {
        var craft = CreateCraft();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var wasteNot = simulator.CreateInitial() with { WasteNotSteps = 3, RemainingCP = 400 };

        Assert.False(simulator.CanUseAction(wasteNot, CraftAction.PrudentSynthesis));
        Assert.False(simulator.CanUseAction(wasteNot, CraftAction.PrudentTouch));
        Assert.True(simulator.CanUseAction(wasteNot, CraftAction.BasicSynthesis));
    }

    [Fact]
    public void ComboDiscounts_ApplyToStandardAndAdvancedTouch()
    {
        var craft = CreateCraft();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));

        var afterBasicTouch = simulator.CreateInitial() with { RemainingCP = 400 };
        var basicTouch = simulator.SimulateDeterministic(afterBasicTouch, CraftAction.BasicTouch).State;
        var standard = simulator.SimulateDeterministic(basicTouch, CraftAction.StandardTouch).State;
        Assert.Equal(basicTouch.RemainingCP - 18, standard.RemainingCP); // combo discount

        var noCombo = simulator.SimulateDeterministic(afterBasicTouch, CraftAction.StandardTouch).State;
        Assert.Equal(afterBasicTouch.RemainingCP - 32, noCombo.RemainingCP);
    }

    [Fact]
    public void IllegalAction_ReturnsUnsupportedTransition()
    {
        var craft = CreateCraft();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var state = simulator.CreateInitial();

        var transition = simulator.SimulateDeterministic(state, CraftAction.ByregotsBlessing);
        Assert.Contains("Inner Quiet", transition.AppliedEffects[0]);
    }

    private static string Describe(StepState state)
        => $"i{state.Index} d{state.Durability} p{state.Progress} q{state.Quality} cp{state.RemainingCP} "
           + $"{state.Condition} wn{state.WasteNotSteps} mp{state.ManipulationSteps} iq{state.InnerQuietStacks} "
           + $"vn{state.VenerationSteps} in{state.InnovationSteps} gs{state.GreatStridesSteps} "
           + $"fa{state.FinalAppraisalSteps} mm{state.MuscleMemorySteps} prev{state.PreviousAction}";
}
