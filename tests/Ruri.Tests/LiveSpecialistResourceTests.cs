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

        var result = new SolverRouter().Solve(context, CraftingExecutor.ForSolver(craft, observed), options);

        Assert.Equal(SolverStatus.Solved, result.Status);
    }
}
