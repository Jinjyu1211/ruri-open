using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class SirenCraftMacroTests
{
    [Theory]
    [InlineData(5865, 5577, 776, false, 10)]
    [InlineData(5823, 5548, 649, true, 12000)]
    public async System.Threading.Tasks.Task PartialSearchFallsBackToCompleteMacro(
        int craftsmanship, int control, int cp, bool useSiren, int nodes)
    {
        var craft = RealRecipeFixtures.Get("r37825 audit Hq0").Craft with { StatCraftsmanship = craftsmanship, StatControl = control, StatCP = cp, RequireHq = false };
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var state = simulator.CreateInitial(0);
        var result = await new SolverRouter(useSirenCraft: useSiren).SolveMacroAsync(context, state,
            SolverOptions.ForUi() with { AllowStochastic = true, MaxExpandedNodes = nodes, MonteCarloRounds = 600 },
            default);

        Assert.Equal(SolverStatus.Solved, result.Status);
        var actions = SirenCraftCraftSolver.ParseMacroText(SirenCraftCraftSolver.ToMacroText(result.PrimaryPlan));
        Assert.Equal(SirenCraftCraftSolver.ToMacroText(result.PrimaryPlan), SirenCraftCraftSolver.ToMacroText(actions));
        Assert.Equal((double)actions.Count, result.Metrics.ExpectedSteps);
        Assert.NotNull(result.MonteCarlo);
        Assert.Equal(600, result.MonteCarlo.Rounds);
        Assert.Equal(1d, result.MonteCarlo.CompletionRate);
        Assert.Equal((double)actions.Count, result.MonteCarlo.AvgSteps);
        foreach (var action in actions)
            state = simulator.SimulateDeterministic(state, action).State;
        Assert.True(state.Progress >= craft.CraftProgress);
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(2, 0, 0, 7066)]
    [InlineData(2, 1, 1, 10600)]
    public async System.Threading.Tasks.Task PopcornHqUsesWeightedIngredients(int oil, int sugar, int butter, int expected)
    {
        var recipe = new Ruri.Core.Models.CraftRecipe
        {
            RecipeId = 37825, CraftQualityMax = 21200, MaterialQualityFactor = 50,
            IngredientQuality = [new(49229, 1, false, 770), new(43976, 2, true, 660),
                new(36080, 1, true, 530), new(36255, 1, false, 525),
                new(12895, 1, true, 130), new(46246, 1, false, 730)],
        };
        var initial = Ruri.Crafting.Execution.CraftStartingQualityCalculator.Calculate(recipe,
            id => id switch { 43976 => oil, 36080 => sugar, 12895 => butter, _ => 0 });
        Assert.Equal(expected, initial);
        var craft = RealRecipeFixtures.Get("r37825 audit Hq0").Craft with
        {
            StatCraftsmanship = 5823, StatControl = 5726, StatCP = 749, InitialQuality = initial, RequireHq = false,
        };
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var state = simulator.CreateInitial(initial);
        var options = SolverOptions.ForUi() with
        {
            Goal = new SolverGoal(SolverGoalKind.MaximizeHqQuality, 21200),
            AllowStochastic = true, MonteCarloRounds = 600,
        };
        var result = await new SolverRouter().SolveMacroAsync(context, state, options, default);
        if (initial == 0)
        {
            Assert.True(result.NominalQualityUpperBound < 21200,
                $"bound={result.NominalQualityUpperBound}, status={result.Status}, algo={result.Trace.Algorithm}, reason={result.Reason}, replay={result.ReplayedQuality}");
            Assert.InRange(result.ReplayedQuality!.Value, 1, result.NominalQualityUpperBound!.Value);
        }
        Assert.Equal(SolverStatus.Solved, result.Status);
        var macro = SirenCraftCraftSolver.ToMacroText(result.PrimaryPlan);
        foreach (var action in SirenCraftCraftSolver.ParseMacroText(macro))
        {
            Assert.True(simulator.CanUseAction(state, action));
            state = simulator.SimulateDeterministic(state, action).State;
        }
        Assert.Equal(10040, state.Progress);
        Assert.Equal(state.Progress, result.ReplayedProgress);
        if (initial != 0)
            Assert.Equal(21200, state.Quality);
        Assert.Equal(state.Quality, result.ReplayedQuality);
        Assert.Equal(1d, result.MonteCarlo!.CompletionRate);
    }

    [Fact]
    public async System.Threading.Tasks.Task CosmicParasol_ExportsFinishedMacroDespiteMissingMaxQuality()
    {
        var craft = RealRecipeFixtures.Get("r37825 audit Hq0").Craft with
        {
            RecipeId = 38104, ItemId = 52478, ClassJobId = 12, IsCollectable = true,
            StatCraftsmanship = 5823, StatControl = 5548, StatCP = 649, RequireHq = false,
            CraftDurability = 55, CraftProgress = 7600, CraftQualityMax = 21100,
        };
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var state = simulator.CreateInitial(0);
        var options = SolverOptions.ForUi() with
        {
            Goal = new SolverGoal(SolverGoalKind.MaximizeHqQuality, craft.CraftQualityMax),
            MonteCarloRounds = 600,
        };
        var result = await new SolverRouter().SolveMacroAsync(context, state, options, default);
        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.Equal(7600, result.ReplayedProgress);
        Assert.InRange(result.ReplayedQuality!.Value, 1, 21099);
        Assert.Equal(0d, result.Metrics.ThresholdProbability);
        Assert.Equal(1d, result.MonteCarlo!.CompletionRate);
        var macro = SirenCraftCraftSolver.ToMacroText(result.PrimaryPlan);
        foreach (var action in SirenCraftCraftSolver.ParseMacroText(macro))
        {
            Assert.True(simulator.CanUseAction(state, action));
            state = simulator.SimulateDeterministic(state, action).State;
        }
        Assert.Equal(result.ReplayedQuality, state.Quality);
        Assert.Equal(result.ReplayedProgress, state.Progress);
    }

    [Fact]
    public void MacroText_RoundTripsThroughParser()
    {
        var plan = new[]
        {
            CraftAction.MuscleMemory,
            CraftAction.Innovation,
            CraftAction.BasicTouch,
            CraftAction.MastersMend,
            CraftAction.CarefulSynthesis,
        };

        var text = SirenCraftCraftSolver.ToMacroText(plan);
        Assert.Contains("/ac \"坚信\" <wait.3>", text);
        Assert.Contains("/ac \"改革\" <wait.2>", text);
        Assert.Equal(plan, SirenCraftCraftSolver.ParseMacroText(text));
    }

    [Fact]
    public void MacroText_SplitsIntoFifteenLineChunks()
    {
        var plan = Enumerable.Repeat(CraftAction.BasicTouch, 34).ToArray();
        var chunks = SirenCraftCraftSolver.ToMacroChunks(plan);
        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, chunk => Assert.True(chunk.Split('\n').Length <= SirenCraftCraftSolver.MacroLineLimit));
        Assert.Equal(plan, SirenCraftCraftSolver.ParseMacroText(string.Join("\n", chunks)));
    }

    [Fact]
    public void ParseMacroText_AcceptsActionAliasAndIgnoresComments()
    {
        const string text = "# 这是一行注释\n/action \"加工\" <wait.3>\n/ac 崇敬 <wait.2>\n/echo 其他指令";
        Assert.Equal(new[] { CraftAction.BasicTouch, CraftAction.Veneration },
            SirenCraftCraftSolver.ParseMacroText(text));
    }

    [Fact]
    public void ClearCache_DropsCachedSolverResults()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var context = CraftContext.CreateDefault(craft);
        var initial = new CraftSimulator(context).CreateInitial();
        var options = SolverOptions.ForDryRun();
        var router = new SolverRouter();

        var first = router.Solve(context, initial, options);
        Assert.Equal(SolverStatus.Solved, first.Status);
        Assert.True(router.CacheCount > 0);

        router.ClearCache();
        Assert.Equal(0, router.CacheCount);
    }
}
