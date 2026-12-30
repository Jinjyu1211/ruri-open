using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

/// <summary>SirenCraft embedded production kernel contract and fail-closed behaviour.</summary>
public sealed class SirenCraftKernelTests
{
    [Fact]
    public void DefaultRouter_UsesSirenCraftAndEverySolvedPlanReplaysToGoal()
    {
        var fixtures = new[]
        {
            SolverFixtures.LowLevelNormalRecipe,
            SolverFixtures.HighLevelBuffRecipe,
            SolverFixtures.LowLevelNormalRecipe with { RequireHq = true },
            SolverFixtures.LowLevelNormalRecipe with { IsCollectable = true, RequiredQuality = 350 },
        };
        var solvedBySirenCraft = 0;
        var diagnostics = new System.Collections.Generic.List<string>();

        foreach (var craft in fixtures)
        {
            var context = CraftContext.CreateDefault(craft);
            var initial = new CraftSimulator(context).CreateInitial();
            var options = SolverOptions.ForDryRun() with { Goal = SolverGoal.FromCraft(craft) };
            var result = new SolverRouter().Solve(context, initial, options);
            var direct = new SirenCraftCraftSolver().Solve(context, initial, options);
            diagnostics.Add($"{craft.RecipeId}:{result.Status}/{result.Trace.Algorithm} | direct={direct.Status}/{direct.Reason}");
            if (result.Trace.Algorithm != SirenCraftCraftSolver.AlgorithmName)
                continue;
            solvedBySirenCraft++;
            Assert.Equal(SolverStatus.Solved, result.Status);
            Assert.NotEmpty(result.PrimaryPlan);

            var simulator = new CraftSimulator(context);
            var current = initial;
            foreach (var action in result.PrimaryPlan)
            {
                Assert.True(simulator.CanUseAction(current, action),
                    $"{craft.RecipeId}: {action} unusable at step {current.Index}");
                current = simulator.SimulateDeterministic(current, action).State;
            }
            Assert.True(current.Progress >= craft.CraftProgress,
                $"{craft.RecipeId}: replay progress {current.Progress}/{craft.CraftProgress}");
            Assert.True(HeuristicScorer.GoalSatisfied(current, options.Goal),
                $"{craft.RecipeId}: replay quality {current.Quality} misses goal");
        }

        Assert.True(solvedBySirenCraft > 0, "SirenCraft kernel did not solve any fixture: " + string.Join(" | ", diagnostics));
    }

    [Fact]
    public void UnknownCondition_IsUnsupportedNotFabricated()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var context = CraftContext.CreateDefault(craft);
        var initial = new CraftSimulator(context).CreateInitial() with { Condition = (CraftCondition)99 };

        var direct = new SirenCraftCraftSolver().Solve(context, initial, SolverOptions.ForDryRun());
        Assert.Equal(SolverStatus.Unsupported, direct.Status);
        Assert.NotNull(direct.Reason);
    }

    [Fact]
    public void DisabledKernel_RestoresLegacyAlgorithmSelection()
    {
        var context = CraftContext.CreateDefault(SolverFixtures.LowLevelNormalRecipe);
        var options = SolverOptions.ForDryRun();
        var router = new SolverRouter(useSirenCraft: false);

        Assert.Equal("DeterministicBeamSearch", router.SelectAlgorithm(context, options));
        Assert.Equal("DeterministicBeamSearch", router.Solve(context, new CraftSimulator(context).CreateInitial(), options).Trace.Algorithm);
    }
}
