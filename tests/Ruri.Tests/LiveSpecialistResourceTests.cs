using Ruri.Core.Crafting;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

/// <summary>2026-11-23 live failure: cosmic recipe 38005 rejected at step 1 because the observed step carried specialist resources.</summary>
public sealed class LiveSpecialistResourceTests
{
    [Fact]
    public void NonSpecialistStepWithSpecialistResources_IsStillSolved()
    {
        var craft = new CraftState
        {
            StatCraftsmanship = 4103, StatControl = 4520, StatCP = 641, StatLevel = 100, UnlockedManipulation = true,
            ItemId = 52451, RecipeId = 38005, ClassJobId = 9, CraftLevel = 100, CraftDurability = 60, CraftProgress = 12300,
            CraftQualityMax = 2500, CraftProgressDivider = 170, CraftProgressModifier = 90, CraftQualityDivider = 150,
            CraftQualityModifier = 75, CanHq = true, ConditionFlags = 15,
        };
        var context = CraftContext.CreateDefault(craft);
        var observed = new CraftSimulator(context).CreateInitial(0) with { CarefulObservationLeft = 3, HeartAndSoulAvailable = true };
        var options = SolverOptions.ForLive() with { Goal = new SolverGoal(SolverGoalKind.CompleteOnly) };

        var simulator = new CraftSimulator(context);
        var router = new SolverRouter();
        for (var i = 0; i < options.MaxDepth && simulator.GetResult(observed) == CraftResult.InProgress; i++)
        {
            var state = CraftingExecutor.ForSolver(craft, observed);
            var result = router.Solve(context, state, options);
            Assert.True(LiveSolverDecision.CanExecute(result, options.Goal), result.Reason);
            Assert.True(simulator.CanUseAction(state, result.RecommendedAction));
            observed = simulator.SimulateDeterministic(state, result.RecommendedAction).State;
        }
        Assert.Equal(craft.CraftProgress, observed.Progress);
    }
}
