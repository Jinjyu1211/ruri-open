using Ruri.Crafting.Solvers;
using Ruri.Core.Crafting;
using Ruri.Crafting;
using Xunit;

namespace Ruri.Tests;

public class SimulatorFormulaTests
{
    /// <summary>
    /// Create a realistic crafting state for a level 80 recipe.
    /// </summary>
    private static CraftState CreateLevel80Craft() => new()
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

    [Fact]
    public void CreateInitial_SetsCorrectDurabilityAndCP()
    {
        var craft = CreateLevel80Craft();
        var step = Simulator.CreateInitial(craft);

        Assert.Equal(70, step.Durability);
        Assert.Equal(541, step.RemainingCP);
        Assert.Equal(CraftCondition.Normal, step.Condition);
    }

    [Fact]
    public void BasicSynthesis_AdvancesProgress()
    {
        var craft = CreateLevel80Craft();
        var step = Simulator.CreateInitial(craft);
        var next = Simulator.SimulateAction(craft, step, CraftAction.BasicSynthesis);

        Assert.Equal(231, next.Progress);
        // Basic Synthesis costs 0 CP
        Assert.Equal(step.RemainingCP, next.RemainingCP);
        // Durability should decrease by 10
        Assert.Equal(60, next.Durability);
    }

    [Fact]
    public void CarefulSynthesis_AdvancesProgressAndCostsCP()
    {
        var craft = CreateLevel80Craft();
        var step = Simulator.CreateInitial(craft);
        var next = Simulator.SimulateAction(craft, step, CraftAction.CarefulSynthesis);

        Assert.Equal(289, next.Progress);
        Assert.Equal(step.RemainingCP - 7, next.RemainingCP);
        Assert.Equal(60, next.Durability);
    }

    [Fact]
    public void BasicTouch_AdvancesQualityAndCostsCP()
    {
        var craft = CreateLevel80Craft();
        // First make some progress so we can use quality actions
        var step = Simulator.CreateInitial(craft);
        var next = Simulator.SimulateAction(craft, step, CraftAction.BasicTouch);

        Assert.Equal(204, next.Quality);
        Assert.Equal(step.RemainingCP - 18, next.RemainingCP);
        Assert.Equal(60, next.Durability);
    }

    [Fact]
    public void MastersMend_RestoresDurability()
    {
        var craft = CreateLevel80Craft();
        var step = Simulator.CreateInitial(craft) with { Durability = 20 };
        var next = Simulator.SimulateAction(craft, step, CraftAction.MastersMend);

        Assert.Equal(50, next.Durability);
        Assert.Equal(step.RemainingCP - 88, next.RemainingCP);
    }

    [Fact]
    public void SimulateAction_SequenceCompletesCraft()
    {
        // Simulate a sequence of actions for a simple craft
        var craft = new CraftState
        {
            ItemId = 1,
            RecipeId = 1,
            StatCraftsmanship = 4000,
            StatControl = 3000,
            StatCP = 600,
            StatLevel = 90,
            UnlockedManipulation = true,
            Specialist = false,
            CraftLevel = 80,
            CraftDurability = 60,
            CraftProgress = 2000,
            CraftQualityMax = 5000,
            CraftProgressDivider = 100,
            CraftProgressModifier = 100,
            CraftQualityDivider = 100,
            CraftQualityModifier = 100,
            CanHq = true,
            IsExpert = false,
        };

        var step = Simulator.CreateInitial(craft);
        var actions = new[]
        {
            CraftAction.BasicSynthesis,
            CraftAction.BasicSynthesis,
            CraftAction.BasicSynthesis,
        };

        foreach (var action in actions)
        {
            step = Simulator.SimulateAction(craft, step, action);
        }

        Assert.Equal(1446, step.Progress);
        Assert.Equal(4, step.Index);
    }

    [Fact]
    public void CannotUseAction_WhenCPInsufficient()
    {
        var craft = CreateLevel80Craft();
        var step = Simulator.CreateInitial(craft) with { RemainingCP = 5 };

        // Careful Synthesis costs 7 CP
        Assert.False(Simulator.CanUseAction(craft, step, CraftAction.CarefulSynthesis));
        // Basic Synthesis costs 0 CP
        Assert.True(Simulator.CanUseAction(craft, step, CraftAction.BasicSynthesis));
    }

    [Fact]
    public void CannotUseTricksOfTheTrade_OnNormalCondition()
    {
        var craft = CreateLevel80Craft();
        var step = Simulator.CreateInitial(craft);

        Assert.False(Simulator.CanUseAction(craft, step, CraftAction.TricksOfTheTrade));
    }

    [Fact]
    public void CanUseTricksOfTheTrade_OnGoodCondition()
    {
        var craft = CreateLevel80Craft();
        var step = Simulator.CreateInitial(craft) with { Condition = CraftCondition.Good };

        Assert.True(Simulator.CanUseAction(craft, step, CraftAction.TricksOfTheTrade));
    }

    [Fact]
    public void StandardSolver_CanSolveNonExpert()
    {
        var solver = new StandardSolver();
        var craft = CreateLevel80Craft();
        Assert.True(solver.CanSolve(craft));
    }

    [Fact]
    public void StandardSolver_CannotSolveExpert()
    {
        var solver = new StandardSolver();
        var craft = CreateLevel80Craft() with { IsExpert = true };
        Assert.False(solver.CanSolve(craft));
    }

    [Fact]
    public void StandardSolver_ReachesRequiredQualityBeforeProgress()
    {
        var solver = new StandardSolver();
        var craft = CreateLevel80Craft() with
        {
            CraftDurability = 60,
            CraftProgress = 1000,
            CraftQualityMax = 1000,
            RequiredQuality = 350,
        };
        var step = Simulator.CreateInitial(craft);

        while (step.Progress == 0)
        {
            var recommendation = solver.Solve(craft, step);
            Assert.True(recommendation.IsValid);

            if (recommendation.Action is CraftAction.BasicSynthesis or CraftAction.CarefulSynthesis)
            {
                Assert.True(step.Quality >= craft.RequiredQuality,
                    $"Progress was selected at quality {step.Quality}/{craft.RequiredQuality}");
                break;
            }

            step = Simulator.SimulateAction(craft, step, recommendation.Action);
        }
    }

    [Fact]
    public void TrainedPerfection_ActivatesOnlyAfterActionAndIsConsumedByDurabilityAction()
    {
        var craft = CreateLevel80Craft() with { StatLevel = 100 };
        var initial = Simulator.CreateInitial(craft);

        Assert.True(initial.TrainedPerfectionAvailable);
        Assert.False(initial.HasTrainedPerfection);

        var activated = Simulator.SimulateAction(craft, initial, CraftAction.TrainedPerfection);
        Assert.False(activated.TrainedPerfectionAvailable);
        Assert.True(activated.HasTrainedPerfection);
        Assert.Equal(initial.Durability, activated.Durability);

        var protectedStep = Simulator.SimulateAction(craft, activated, CraftAction.BasicSynthesis);
        Assert.False(protectedStep.HasTrainedPerfection);
        Assert.Equal(activated.Durability, protectedStep.Durability);

        var unprotectedStep = Simulator.SimulateAction(craft, protectedStep, CraftAction.BasicSynthesis);
        Assert.Equal(protectedStep.Durability - 10, unprotectedStep.Durability);
    }

    [Fact]
    public void PrimedAndStackedDurabilityReductions_AreModeled()
    {
        var craft = CreateLevel80Craft();
        var primed = Simulator.CreateInitial(craft) with { Condition = CraftCondition.Primed };
        var innovation = Simulator.SimulateAction(craft, primed, CraftAction.Innovation);
        Assert.Equal(6, innovation.InnovationSteps);

        var protectedStep = Simulator.CreateInitial(craft) with
        {
            Condition = CraftCondition.Sturdy,
            WasteNotSteps = 2,
        };
        var synthesis = Simulator.SimulateAction(craft, protectedStep, CraftAction.BasicSynthesis);
        Assert.Equal(protectedStep.Durability - 3, synthesis.Durability);
    }

    [Fact]
    public void InnovationAndGreatStrides_AreAdditiveBeforeInnerQuiet()
    {
        var craft = CreateLevel80Craft();
        var step = Simulator.CreateInitial(craft) with
        {
            InnovationSteps = 1,
            GreatStridesSteps = 1,
        };

        var next = Simulator.SimulateAction(craft, step, CraftAction.BasicTouch);

        Assert.Equal(510, next.Quality);
        Assert.False(next.HasGreatStrides);
    }

    [Fact]
    public void GetResult_ProgressComplete_IsPhysicalCompletionRegardlessOfOrderGoal()
    {
        // GetResult describes the physical game terminal: progress full closes the craft
        // window. Whether an HQ order's quality goal is met is a solver-goal question
        // (HeuristicScorer.GoalSatisfied), never a GetResult concern.
        var craft = CreateLevel80Craft() with { RequireHq = true };
        var belowMaximum = Simulator.CreateInitial(craft) with
        {
            Progress = craft.CraftProgress,
            Quality = craft.CraftQualityMax - 1,
        };

        Assert.Equal(CraftResult.SucceededSomeQuality, Simulator.GetResult(craft, belowMaximum));
        Assert.Equal(
            CraftResult.SucceededMaxQuality,
            Simulator.GetResult(craft, belowMaximum with { Quality = craft.CraftQualityMax }));
    }

    [Fact]
    public void GreatStridesAndFinalAppraisal_ApplyOnTheirLastRemainingStep()
    {
        var craft = CreateLevel80Craft() with { CraftProgress = 200 };
        var qualityStep = Simulator.CreateInitial(craft) with { GreatStridesSteps = 1 };
        var qualityResult = Simulator.SimulateAction(craft, qualityStep, CraftAction.BasicTouch);
        Assert.Equal(408, qualityResult.Quality);

        var progressStep = Simulator.CreateInitial(craft) with { FinalAppraisalSteps = 1 };
        var progressResult = Simulator.SimulateAction(craft, progressStep, CraftAction.BasicSynthesis);
        Assert.Equal(craft.CraftProgress - 1, progressResult.Progress);
        Assert.False(progressResult.HasFinalAppraisal);
    }

    [Fact]
    public void StandardSolver_NqOrderPrioritizesProgress()
    {
        var craft = CreateLevel80Craft() with { RequireHq = false, RequiredQuality = 0 };
        var recommendation = new StandardSolver().Solve(craft, Simulator.CreateInitial(craft));

        Assert.Equal(CraftAction.CarefulSynthesis, recommendation.Action);
    }

    [Fact]
    public void StandardSolver_CollectableRequirementPrioritizesQualityEvenWhenCanHqIsFalse()
    {
        var craft = CreateLevel80Craft() with
        {
            CanHq = false,
            IsCollectable = true,
            RequiredQuality = 100,
        };
        var recommendation = new StandardSolver().Solve(craft, Simulator.CreateInitial(craft));

        Assert.Equal(CraftAction.BasicTouch, recommendation.Action);
    }

    [Fact]
    public void HeartAndSoul_IsConsumedOnlyWhenItEnablesAConditionAction()
    {
        var craft = CreateLevel80Craft() with { StatLevel = 100, Specialist = true };
        var activated = Simulator.SimulateAction(
            craft,
            Simulator.CreateInitial(craft),
            CraftAction.HeartAndSoul);
        Assert.True(activated.HasHeartAndSoul);

        var naturalGood = Simulator.SimulateAction(
            craft,
            activated with { Condition = CraftCondition.Good, RemainingCP = 400 },
            CraftAction.TricksOfTheTrade);
        Assert.True(naturalGood.HasHeartAndSoul);

        var enabledByBuff = Simulator.SimulateAction(
            craft,
            naturalGood with { Condition = CraftCondition.Normal, RemainingCP = 400 },
            CraftAction.TricksOfTheTrade);
        Assert.False(enabledByBuff.HasHeartAndSoul);
    }

    [Fact]
    public void MacroSolver_ExhaustsActions()
    {
        var solver = new MacroSolver("Test", [CraftAction.BasicSynthesis, CraftAction.BasicTouch]);
        var craft = CreateLevel80Craft();
        var step = Simulator.CreateInitial(craft);

        var rec1 = solver.Solve(craft, step);
        Assert.Equal(CraftAction.BasicSynthesis, rec1.Action);

        var rec2 = solver.Solve(craft, step);
        Assert.Equal(CraftAction.BasicTouch, rec2.Action);

        var rec3 = solver.Solve(craft, step);
        Assert.Equal(CraftAction.None, rec3.Action); // Exhausted
    }
}
