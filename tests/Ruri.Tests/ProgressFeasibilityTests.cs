using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using System;
using System.Linq;
using System.Threading;
using Xunit;

namespace Ruri.Tests;

public sealed class ProgressFeasibilityTests
{
    private static (CraftSimulator Simulator, ProgressFeasibilitySolver Feasibility) Create(CraftState craft)
    {
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        return (simulator, new ProgressFeasibilitySolver(simulator));
    }

    [Fact]
    public void ActiveManipulationAndWasteNot_AreNotPrunedAfterCpIsSpent()
    {
        var craft = SolverFixtures.HighLevelBuffRecipe with
        {
            StatCraftsmanship = 5865, StatLevel = 100, CraftLevel = 100,
            CraftProgressDivider = 170, CraftProgressModifier = 90, CraftProgress = 2800,
        };
        var (simulator, feasibility) = Create(craft);
        var initial = simulator.CreateInitial() with
        { Index = 10, RemainingCP = 0, Durability = 10, ManipulationSteps = 6, WasteNotSteps = 7 };
        var witness = initial;
        for (var index = 0; index < 8 && witness.Progress < craft.CraftProgress; index++)
            witness = simulator.SimulateDeterministic(witness, CraftAction.BasicSynthesis).State;
        Assert.True(witness.Progress >= craft.CraftProgress, "Concrete legal route proves this state is feasible");
        Assert.True(feasibility.CanPossiblyFinish(initial));
        Assert.Equal(craft.CraftProgress, feasibility.OptimisticProgressMax(initial));
        var finish = feasibility.FindShortestReliableFinish(initial);
        Assert.True(finish.Feasible, finish.Reason);
    }

    [Fact]
    public void RandomSuccessActions_AreNotDeclaredImpossibleByDeterministicProgressBound()
    {
        var craft = SolverFixtures.HighLevelBuffRecipe with
        { CraftProgress = 1000, StatLevel = 100, CraftDurability = 10 };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var state = simulator.CreateInitial() with { Index = 2, RemainingCP = 0 };
        var witness = simulator.EnumerateOutcomes(state, CraftAction.RapidSynthesis)
            .OrderByDescending(x => x.State.Progress).First().State;
        Assert.True(witness.Progress >= craft.CraftProgress);
        Assert.True(new ProgressFeasibilitySolver(simulator, allowStochastic: true).CanPossiblyFinish(state));
    }

    [Fact]
    public void DeadState_IsInfeasible()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var (simulator, feasibility) = Create(craft);
        var dead = simulator.CreateInitial() with { Durability = 0, RemainingCP = 0 };

        Assert.False(feasibility.CanPossiblyFinish(dead));
    }

    [Fact]
    public void NearlyDeadState_IsInfeasible()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var (simulator, feasibility) = Create(craft);
        // One action of durability and zero CP cannot finish 400 progress.
        var nearlyDead = simulator.CreateInitial() with { Durability = 10, RemainingCP = 0, Progress = 0 };

        Assert.False(feasibility.CanPossiblyFinish(nearlyDead));
    }

    [Fact]
    public void FinishedState_IsFeasible()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var (simulator, feasibility) = Create(craft);
        var done = simulator.CreateInitial() with { Progress = craft.CraftProgress, Durability = 10 };

        Assert.True(feasibility.CanPossiblyFinish(done));
        var finish = feasibility.FindShortestReliableFinish(done);
        Assert.True(finish.Feasible);
        Assert.Empty(finish.Path);
    }

    [Fact]
    public void LowLevelRecipe_HasReliableFinishPath()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var (simulator, feasibility) = Create(craft);
        var initial = simulator.CreateInitial();

        var finish = feasibility.FindShortestReliableFinish(initial);
        Assert.True(finish.Feasible, finish.Reason ?? "no reason");
        Assert.True(finish.MinimumSteps > 0);
        Assert.True(finish.FinalState.Progress >= craft.CraftProgress);

        // The path must actually complete the craft when simulated.
        var step = initial;
        foreach (var action in finish.Path)
        {
            Assert.True(simulator.CanUseAction(step, action), $"{action} unusable at {step.Index}");
            step = simulator.SimulateDeterministic(step, action).State;
        }

        Assert.True(step.Progress >= craft.CraftProgress);
    }

    [Fact]
    public void HighLevelRecipe_ReliableFinish_UsesDurabilityManagement()
    {
        var craft = SolverFixtures.HighLevelBuffRecipe;
        var (simulator, feasibility) = Create(craft);
        var initial = simulator.CreateInitial();

        var finish = feasibility.FindShortestReliableFinish(initial);
        Assert.True(finish.Feasible, finish.Reason ?? "no reason");
        Assert.Contains(finish.Path, action => action is CraftAction.WasteNot or CraftAction.WasteNot2 or CraftAction.Manipulation or CraftAction.MastersMend);
    }

    [Fact]
    public void FinishSearch_IsMemoizedAndStable()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var (simulator, feasibility) = Create(craft);
        var initial = simulator.CreateInitial();

        var first = feasibility.FindShortestReliableFinish(initial);
        var second = feasibility.FindShortestReliableFinish(initial);
        Assert.Equal(first.MinimumSteps, second.MinimumSteps);
        Assert.Equal(first.Path, second.Path);
    }

    [Fact]
    public void FinishSearch_StopsAtSharedBudgetWithoutClaimingProof()
    {
        var craft = SolverFixtures.LowLevelNormalRecipe;
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var feasibility = new ProgressFeasibilitySolver(
            simulator,
            TimeSpan.Zero);

        var finish = feasibility.FindShortestReliableFinish(simulator.CreateInitial());

        Assert.False(finish.Feasible);
        Assert.False(finish.Proven);
        Assert.Contains("budget", finish.Reason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FinishSearch_HonorsCancellationBeforeExpansion()
    {
        var simulator = new CraftSimulator(CraftContext.CreateDefault(SolverFixtures.LowLevelNormalRecipe));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var feasibility = new ProgressFeasibilitySolver(
            simulator,
            TimeSpan.FromSeconds(1),
            cancellation.Token);

        Assert.Throws<OperationCanceledException>(
            () => feasibility.FindShortestReliableFinish(simulator.CreateInitial()));
    }

    [Fact]
    public void FinishSearch_UsesProgressBuffsAfterQualityPhase()
    {
        var craft = new CraftState
        {
            ItemId = 49240,
            RecipeId = 37825,
            ClassJobId = 15,
            StatCraftsmanship = 5865,
            StatControl = 5462,
            StatCP = 664,
            StatLevel = 100,
            UnlockedManipulation = true,
            CraftLevel = 100,
            CraftDurability = 70,
            CraftProgress = 10040,
            CraftQualityMax = 21200,
            CraftProgressDivider = 170,
            CraftProgressModifier = 90,
            CraftQualityDivider = 150,
            CraftQualityModifier = 75,
            CanHq = true,
            RequireHq = true,
        };
        var (simulator, feasibility) = Create(craft);
        var qualityPhase = simulator.CreateInitial(9904) with
        {
            Index = 22,
            Durability = 25,
            Progress = 5894,
            Quality = 21200,
            RemainingCP = 66,
            PreviousAction = CraftAction.ByregotsBlessing,
            InnerQuietStacks = 0,
            TrainedPerfectionAvailable = true,
        };

        var finish = feasibility.FindShortestReliableFinish(qualityPhase);

        Assert.True(finish.Feasible, finish.Reason ?? "no finish path");
        var final = qualityPhase;
        foreach (var action in finish.Path)
        {
            Assert.True(simulator.CanUseAction(final, action), $"{action} unusable at {final.Index}");
            final = simulator.SimulateDeterministic(final, action).State;
        }

        Assert.True(final.Progress >= craft.CraftProgress);
        Assert.Contains(finish.Path, action => action is CraftAction.TrainedPerfection or CraftAction.Veneration);
    }
}
