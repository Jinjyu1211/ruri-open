using System;
using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// 2026-10-18 beam changes in the exact search: candidates are ranked by primitive keys plus a
/// full tie order (progress, quality, CP, durability, Inner Quiet, generation order) instead of a
/// delegate sort, and the beams may use 85 % of the budget before the value-first dive. r36212
/// (level 100, 25 durability; audit stats) needs the 16 384-wide beam: HQ was unsolved within the
/// 5 s preflight before and is solved now.
/// </summary>
public sealed class ExactBeamSchedulingTests
{
    private static readonly CraftState HardRecipe = new()
    {
        StatCraftsmanship = 5865,
        StatControl = 5577,
        StatCP = 791,
        StatLevel = 100,
        UnlockedManipulation = true,
        ItemId = 48315,
        RecipeId = 36212,
        ClassJobId = 8,
        CraftLevel = 100,
        CraftDurability = 25,
        CraftProgress = 19800,
        CraftQualityMax = 1100,
        CraftProgressDivider = 170,
        CraftProgressModifier = 90,
        CraftQualityDivider = 150,
        CraftQualityModifier = 75,
        CanHq = true,
        RequireHq = true,
        ConditionFlags = 15,
    };

    [Fact]
    public void HardLevel100Hq_IsSolvedWithinANodeBudget()
    {
        var context = CraftContext.CreateDefault(HardRecipe);
        var simulator = new CraftSimulator(context);
        var initial = simulator.CreateInitial(0);
        // Node budget only (no improvement window, generous wall clock): machine load cannot
        // change the outcome.
        var options = SolverOptions.ForDryRun() with
        {
            Goal = SolverGoal.FromCraft(HardRecipe),
            AllowStochastic = false,
            TimeBudget = TimeSpan.FromSeconds(120),
            MaxExpandedNodes = 45_000,
        };

        var first = new ExactCraftSearchSolver { UseImprovementWindow = false }.Solve(context, initial, options);

        Assert.Equal(SolverStatus.Solved, first.Status);
        var current = initial;
        foreach (var action in first.PrimaryPlan)
        {
            Assert.True(simulator.CanUseAction(current, action));
            current = simulator.SimulateDeterministic(current, action).State;
        }

        Assert.True(current.Progress >= HardRecipe.CraftProgress);
        Assert.True(current.Quality >= HardRecipe.CraftQualityMax);
    }
}
