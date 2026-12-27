using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Differential lock between the compiled (allocation-free) deterministic model and the
/// reference <see cref="CraftSimulator"/>: legality and every resulting field must match for
/// random walks over several real and synthetic recipes, conditions and buff states.
/// </summary>
public sealed class CompiledCraftModelTests
{
    public static IEnumerable<object[]> Crafts()
    {
        yield return [SolverFixtures.LowLevelNormalRecipe];
        yield return [SolverFixtures.HighLevelBuffRecipe];
        yield return [SolverFixtures.HighLevelBuffRecipe with { RequireHq = true, StatLevel = 100, CraftLevel = 100 }];
        foreach (var recipe in RealRecipeFixtures.All)
            yield return [recipe.Craft];
        yield return [SolverFixtures.LowLevelNormalRecipe with { StatLevel = 90, CraftLevel = 50, UnlockedManipulation = true, StatCP = 600 }];
        yield return [SolverFixtures.LowLevelNormalRecipe with { StatLevel = 30, CraftLevel = 25, StatCP = 250 }];
    }

    [Theory]
    [MemberData(nameof(Crafts))]
    public void RandomWalks_MatchReferenceSimulatorFieldByField(CraftState craft)
    {
        var context = CraftContext.CreateDefault(craft);
        Assert.Null(CompiledCraftModel.WhyUnsupported(context));
        var model = CompiledCraftModel.Compile(context);
        var simulator = new CraftSimulator(context);
        var random = new Random(12345 + (int)craft.RecipeId);
        var checkedTransitions = 0;
        for (var walk = 0; walk < 160; walk++)
        {
            var state = RandomStart(simulator, random);
            for (var step = 0; step < 40 && simulator.GetResult(state) == CraftResult.InProgress; step++)
            {
                var packed = model.Pack(state);
                var referenceLegal = simulator.GetLegalActions(state, includeStochastic: false)
                    .Where(action => action != CraftAction.Groundwork2)
                    // Expert models deliberately omit actions a Primed extension could invalidate.
                    .Where(action => !craft.IsExpert || action is not (CraftAction.FinalAppraisal
                        or CraftAction.RemoveFinalAppraisal or CraftAction.PrudentTouch or CraftAction.PrudentSynthesis))
                    .ToHashSet();
                for (var index = 0; index < model.ActionCount; index++)
                {
                    var action = model.ActionAt(index);
                    Assert.Equal(referenceLegal.Contains(action), model.CanUse(packed, index));
                    if (!referenceLegal.Contains(action))
                        continue;
                    Assert.True(model.TryApply(packed, index, out var next));
                    var expected = simulator.SimulateDeterministic(state, action).State;
                    AssertEqual(model.Pack(expected), next, action);
                    checkedTransitions++;
                }

                // Every legal deterministic reference action is represented by the compiled set.
                foreach (var action in referenceLegal)
                    Assert.True(model.IndexOf(action) >= 0, $"{action} missing from compiled model");

                var choices = referenceLegal.ToArray();
                if (choices.Length == 0)
                    break;
                var chosen = choices[random.Next(choices.Length)];
                state = simulator.SimulateDeterministic(state, chosen).State;
                if (random.Next(5) == 0 && state.Condition == CraftCondition.Normal)
                    state = state with { Condition = random.Next(3) == 0 ? CraftCondition.Excellent : CraftCondition.Good };
            }
        }

        Assert.True(checkedTransitions > 1000, $"only {checkedTransitions} transitions checked");
    }

    [Fact]
    public void UnsupportedContexts_AreReportedNotGuessed()
    {
        Assert.NotNull(CompiledCraftModel.WhyUnsupported(CraftContext.CreateDefault(SolverFixtures.ExpertConditionRecipe)));
        Assert.NotNull(CompiledCraftModel.WhyUnsupported(CraftContext.CreateDefault(
            SolverFixtures.HighLevelBuffRecipe with { Specialist = true })));
        var model = CompiledCraftModel.Compile(CraftContext.CreateDefault(SolverFixtures.HighLevelBuffRecipe));
        Assert.Null(model.WhyUnsupported(new StepState { Durability = 70, RemainingCP = 100, Condition = CraftCondition.Sturdy }));
        Assert.NotNull(model.WhyUnsupported(new StepState { Durability = 70, RemainingCP = 100, Condition = (CraftCondition)42 }));
        Assert.NotNull(model.WhyUnsupported(new StepState { Durability = 70, RemainingCP = 100, HasHeartAndSoul = true }));
        Assert.Null(model.WhyUnsupported(new StepState { Durability = 70, RemainingCP = 100, Condition = CraftCondition.Excellent }));
    }

    private static StepState RandomStart(CraftSimulator simulator, Random random)
    {
        var craft = simulator.Context.Craft;
        var initial = simulator.CreateInitial(random.Next(3) == 0 ? random.Next(0, Math.Max(1, craft.CraftQualityMax)) : 0);
        if (random.Next(3) == 0)
            return initial;
        // Ordinary recipes may also show special conditions (e.g. ConditionsFlag 995 recipes).
        var conditions = Enum.GetValues<CraftCondition>();
        return initial with
        {
            Index = random.Next(1, 4),
            Durability = 5 * random.Next(1, craft.CraftDurability / 5 + 1),
            RemainingCP = random.Next(0, craft.StatCP + 1),
            Progress = random.Next(0, craft.CraftProgress),
            Condition = conditions[random.Next(conditions.Length)],
            InnerQuietStacks = random.Next(0, 11),
            WasteNotSteps = random.Next(3) == 0 ? random.Next(1, 9) : 0,
            ManipulationSteps = random.Next(3) == 0 && craft.UnlockedManipulation ? random.Next(1, 9) : 0,
            VenerationSteps = random.Next(3) == 0 ? random.Next(1, 5) : 0,
            InnovationSteps = random.Next(3) == 0 ? random.Next(1, 5) : 0,
            GreatStridesSteps = random.Next(3) == 0 ? random.Next(1, 4) : 0,
            MuscleMemorySteps = random.Next(4) == 0 ? random.Next(1, 6) : 0,
            FinalAppraisalSteps = random.Next(6) == 0 ? random.Next(1, 6) : 0,
            PreviousAction = random.Next(4) switch
            {
                0 => CraftAction.BasicTouch,
                1 => CraftAction.StandardTouch,
                2 => CraftAction.Observe,
                _ => CraftAction.None,
            },
            TrainedPerfectionAvailable = initial.TrainedPerfectionAvailable && random.Next(2) == 0,
            HasTrainedPerfection = random.Next(8) == 0,
        };
    }

    private static void AssertEqual(PackedCraftState expected, PackedCraftState actual, CraftAction action)
    {
        Assert.True(expected.Progress == actual.Progress, $"{action}: progress {expected.Progress} != {actual.Progress}");
        Assert.True(expected.Quality == actual.Quality, $"{action}: quality {expected.Quality} != {actual.Quality}");
        Assert.True(expected.Durability == actual.Durability, $"{action}: durability {expected.Durability} != {actual.Durability}");
        Assert.True(expected.Cp == actual.Cp, $"{action}: cp {expected.Cp} != {actual.Cp}");
        Assert.True(expected.InnerQuiet == actual.InnerQuiet, $"{action}: iq");
        Assert.True(expected.WasteNot == actual.WasteNot, $"{action}: waste not");
        Assert.True(expected.Manipulation == actual.Manipulation, $"{action}: manipulation");
        Assert.True(expected.Veneration == actual.Veneration, $"{action}: veneration");
        Assert.True(expected.Innovation == actual.Innovation, $"{action}: innovation");
        Assert.True(expected.GreatStrides == actual.GreatStrides, $"{action}: great strides");
        Assert.True(expected.MuscleMemory == actual.MuscleMemory, $"{action}: muscle memory");
        Assert.True(expected.FinalAppraisal == actual.FinalAppraisal, $"{action}: final appraisal");
        Assert.True(expected.Flags == actual.Flags, $"{action}: flags {expected.Flags} != {actual.Flags}");
        Assert.True(expected.Combo == actual.Combo, $"{action}: combo");
        Assert.True(expected.Condition == actual.Condition, $"{action}: condition");
        Assert.Equal(CompiledCraftModel.Key(expected), CompiledCraftModel.Key(actual));
    }
}
