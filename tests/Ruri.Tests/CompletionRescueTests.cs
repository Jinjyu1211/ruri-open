using System;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// 2026-10-18: complete-only (NQ) goals fall back to the exact search when the reliable-finish
/// search and the deterministic beam both miss. Before, r36212 (level 100, 25 durability, 19 800
/// progress; audit stats) was rejected as "No reliable finish path exists" after 15 ms although a
/// verified 22-action route exists, so NQ orders for it could never start.
/// </summary>
public sealed class CompletionRescueTests
{
    // CN client 7.51 recipe 36212, audit stats (tools/Ruri.SolverBench fixtures --recipes 36212 --goals nq).
    private static readonly CraftState DurabilityStarved = new()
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
        RequireHq = false,
        ConditionFlags = 15,
    };

    [Fact]
    public void CompleteOnly_WhenTheBeamMisses_TheExactSearchFindsAVerifiedRoute()
    {
        var context = CraftContext.CreateDefault(DurabilityStarved);
        var simulator = new CraftSimulator(context);
        var initial = simulator.CreateInitial(0);
        // Node budget bounds the work; the long wall-clock ceiling only guards a loaded machine.
        var options = SolverOptions.ForDryRun() with
        {
            Goal = SolverGoal.FromCraft(DurabilityStarved),
            AllowStochastic = false,
            EnableLiveRecovery = true,
            TimeBudget = TimeSpan.FromSeconds(30),
        };

        var result = new SolverRouter(useSirenCraft: false).Solve(context, initial, options);

        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.Equal(ExactCraftSearchSolver.AlgorithmName, result.Trace.Algorithm);
        var current = initial;
        foreach (var action in result.PrimaryPlan)
        {
            Assert.True(simulator.CanUseAction(current, action), $"{action} unusable at step {current.Index}");
            current = simulator.SimulateDeterministic(current, action).State;
        }

        Assert.True(current.Progress >= DurabilityStarved.CraftProgress);
        Assert.Contains(simulator.GetResult(current), new[]
        {
            CraftResult.SucceededNoQualityReq, CraftResult.SucceededSomeQuality, CraftResult.SucceededMaxQuality,
            CraftResult.SucceededMetQualityReq,
        });
    }

    [Fact]
    public void CompleteOnly_ThatTheReferencePathSolves_IsNotRoutedThroughTheExactSearch()
    {
        var craft = DurabilityStarved with { CraftDurability = 80, CraftProgress = 3000 };
        var context = CraftContext.CreateDefault(craft);
        var initial = new CraftSimulator(context).CreateInitial(0);

        var result = new SolverRouter(useSirenCraft: false).Solve(context, initial, SolverOptions.ForDryRun() with
        {
            Goal = SolverGoal.FromCraft(craft),
            AllowStochastic = false,
            EnableLiveRecovery = true,
        });

        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.NotEqual(ExactCraftSearchSolver.AlgorithmName, result.Trace.Algorithm);
    }
}
