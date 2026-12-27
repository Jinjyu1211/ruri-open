using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class ExpectimaxSolverTests
{
    /// <summary>Small recipe: one synthesis completes progress; terminals are reachable within a few depth levels.</summary>
    private static CraftState TinyRecipe => new()
    {
        ItemId = 50,
        RecipeId = 1,
        ClassJobId = 15,
        StatCraftsmanship = 100,
        StatControl = 100,
        StatCP = 300,
        StatLevel = 80,
        UnlockedManipulation = false,
        Specialist = false,
        CraftLevel = 1,
        CraftDurability = 40,
        CraftProgress = 12,
        CraftQualityMax = 500,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
        CanHq = true,
        RequireHq = false,
        IsExpert = false,
        IsCollectable = false,
        RequiredQuality = 0,
        InitialQuality = 0,
    };

    private static SolverResult Solve(
        CraftState craft,
        RiskProfile risk,
        bool allowStochastic = true,
        SolverOptions? baseOptions = null)
    {
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var options = (baseOptions ?? new SolverOptions
        {
            Goal = SolverGoal.FromCraft(craft),
            RiskProfile = risk,
            AllowStochastic = allowStochastic,
            MaxDepth = 10,
            MaxExpandedNodes = 40_000,
            TimeBudget = System.TimeSpan.FromSeconds(3),
        }) with { RiskProfile = risk, AllowStochastic = allowStochastic };
        return new StochasticExpectimaxSolver().Solve(context, simulator.CreateInitial(), options);
    }

    [Fact]
    public void Conservative_KeepsGuaranteedCompletion()
    {
        var result = Solve(TinyRecipe, RiskProfile.Conservative);

        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.NotEqual(CraftAction.None, result.RecommendedAction);
        Assert.True(result.Metrics.CompletionProbability >= 0.95d,
            $"Completion probability {result.Metrics.CompletionProbability:0.000} dropped below 0.95");
    }

    [Fact]
    public void Balanced_KeepsHighCompletionProbability()
    {
        var result = Solve(TinyRecipe, RiskProfile.Balanced);

        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.True(result.Metrics.CompletionProbability >= 0.9d);
    }

    [Fact]
    public void Aggressive_RespectsCompletionFloor()
    {
        var result = Solve(TinyRecipe, RiskProfile.Aggressive);

        Assert.Equal(SolverStatus.Solved, result.Status);
        var floor = new SolverOptions().AggressiveCompletionFloor;
        Assert.True(result.Metrics.CompletionProbability >= floor - 0.05d,
            $"Aggressive completion {result.Metrics.CompletionProbability:0.000} dropped below floor {floor}");
    }

    [Fact]
    public void Conservative_DoesNotChooseRandomActionWhenItRisksCompletion()
    {
        // A durability-tight state: Rapid Synthesis failure leaves no durability to finish.
        // Conservative play must pick the deterministic synthesis whose failure branch does
        // not exist.
        var craft = TinyRecipe with
        {
            CraftDurability = 10,
            CraftProgress = 12,
            CraftQualityMax = 200,
        };
        var result = Solve(craft, RiskProfile.Conservative);

        Assert.Equal(SolverStatus.Solved, result.Status);
        var definition = CraftRuleset.Current.Actions[result.RecommendedAction];
        Assert.False(definition.IsStochastic,
            $"Conservative selected stochastic {result.RecommendedAction} on a durability-tight craft");
        Assert.True(result.Metrics.CompletionProbability >= 0.95d);
    }

    [Fact]
    public void DeterministicOnly_StillSolves()
    {
        var result = Solve(SolverFixtures.LowLevelNormalRecipe, RiskProfile.Balanced, allowStochastic: false);

        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.NotEmpty(result.PrimaryPlan);
        Assert.All(result.PrimaryPlan, action =>
            Assert.False(CraftRuleset.Current.Actions[action].IsStochastic));
    }

    [Fact]
    public void ActionCountPrimary_ChoosesAOneActionCompletionPath()
    {
        var result = Solve(
            TinyRecipe,
            RiskProfile.Conservative,
            allowStochastic: false,
            baseOptions: new SolverOptions
            {
                Goal = new SolverGoal(SolverGoalKind.CompleteOnly),
                RiskProfile = RiskProfile.Conservative,
                AllowStochastic = false,
                PreferCompletionMargin = true,
                MaxDepth = 6,
                MaxExpandedNodes = 10_000,
                TimeBudget = System.TimeSpan.FromSeconds(1),
            });

        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.Contains(
            result.RecommendedAction,
            new[] { CraftAction.BasicSynthesis, CraftAction.DelicateSynthesis });
        Assert.Equal(1d, result.Metrics.ExpectedSteps, 9);
    }

    [Fact]
    public void MonteCarloVerification_MatchesPredictionsWithinTolerance()
    {
        var result = Solve(
            TinyRecipe,
            RiskProfile.Balanced,
            baseOptions: new SolverOptions
            {
                Goal = SolverGoal.FromCraft(TinyRecipe),
                RiskProfile = RiskProfile.Balanced,
                AllowStochastic = true,
                MaxDepth = 8,
                MaxExpandedNodes = 40_000,
                MonteCarloRounds = 200,
                Seed = 42,
            });

        Assert.NotNull(result.MonteCarlo);
        var report = result.MonteCarlo!;
        Assert.Equal(200, report.Rounds);
        Assert.False(report.Flagged,
            $"Monte Carlo drifted: completion delta {report.CompletionDelta:0.000}, quality delta {report.QualityDelta:0}");
        Assert.True(report.CompletionRate >= 0.9d, $"MC completion {report.CompletionRate:0.000} too low");
    }

    [Fact]
    public void IncompleteCompletionEstimateIsNotSolved()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var result = Solve(craft, RiskProfile.Conservative, false, new SolverOptions
        {
            Goal = new SolverGoal(SolverGoalKind.CompleteOnly), MaxDepth = 1,
            MaxExpandedNodes = 1, TimeBudget = System.TimeSpan.FromSeconds(1),
        });
        Assert.NotEqual(SolverStatus.Solved, result.Status);
        Assert.NotEqual(SolverStatus.Infeasible, result.Status);
    }

    [Fact]
    public void ShallowPassFindsLateHqActionBeforeDeepBranchesConsumeBudget()
    {
        var result = Solve(TinyRecipe, RiskProfile.Conservative, false, new SolverOptions
        {
            Goal = new SolverGoal(SolverGoalKind.MaximizeHqQuality, 500), MaxDepth = 10,
            MaxExpandedNodes = 2000, TimeBudget = System.TimeSpan.FromSeconds(3),
        });
        Assert.Equal(SolverStatus.Solved, result.Status);
        Assert.Equal(CraftAction.TrainedEye, result.RecommendedAction);
        Assert.Equal(result.RecommendedAction, result.PrimaryPlan[0]);
        Assert.Equal(500, result.Metrics.MinQuality);
    }

    [Fact]
    public void HardQualitySearchDoesNotPreferImmediateKnownGoalFailure()
    {
        var craft = TinyRecipe with { StatLevel = 20, CraftQualityMax = 5000 };
        var result = Solve(craft, RiskProfile.Conservative, false, new SolverOptions
        {
            Goal = new SolverGoal(SolverGoalKind.MaximizeHqQuality, 5000), MaxDepth = 1,
            MaxExpandedNodes = 500, TimeBudget = System.TimeSpan.FromSeconds(1),
        });
        Assert.Equal(SolverStatus.Partial, result.Status);
        Assert.True(result.Metrics.ExpectedQuality > 0);
        Assert.Contains("heuristic", result.Reason);
    }
}
