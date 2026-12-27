using System;
using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Xunit;

namespace Ruri.Tests;

public sealed class CraftOutcomeEnumerationTests
{
    private static CraftState CreateCraft() => new()
    {
        ItemId = 1,
        RecipeId = 1,
        StatCraftsmanship = 2484,
        StatControl = 2208,
        StatCP = 541,
        StatLevel = 80,
        UnlockedManipulation = true,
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
        RequiredQuality = 0,
    };

    [Fact]
    public void DeterministicAction_ProbabilitiesSumToOne()
    {
        var simulator = new CraftSimulator(CraftContext.CreateDefault(CreateCraft()));
        var state = simulator.CreateInitial();
        var outcomes = simulator.EnumerateOutcomes(state, CraftAction.BasicSynthesis);

        Assert.All(outcomes, outcome => Assert.Equal(TransitionStatus.Applied, outcome.Status));
        Assert.Equal(1d, outcomes.Sum(outcome => outcome.Probability), 9);
        Assert.Equal(3, outcomes.Count(outcome => outcome.State.Progress > state.Progress));
    }

    [Fact]
    public void StochasticAction_SuccessAndFailure_SumToOne()
    {
        var simulator = new CraftSimulator(CraftContext.CreateDefault(CreateCraft()));
        var state = simulator.CreateInitial() with { RemainingCP = 500 };
        var outcomes = simulator.EnumerateOutcomes(state, CraftAction.RapidSynthesis);

        Assert.Equal(1d, outcomes.Sum(outcome => outcome.Probability), 9);
        Assert.Contains(outcomes, outcome => outcome.Status == TransitionStatus.Applied && outcome.State.Progress > state.Progress);
        Assert.Contains(outcomes, outcome => outcome.Status == TransitionStatus.Failed && outcome.State.Progress == state.Progress);
        // Both branches consume durability and advance the step.
        Assert.All(outcomes, outcome => Assert.Equal(state.Durability - 10, outcome.State.Durability));
        Assert.All(outcomes, outcome => Assert.Equal(state.Index + 1, outcome.State.Index));
    }

    [Fact]
    public void Centered_AddsTwentyFivePercentagePointsAndClampsAtOne()
    {
        var craft = CreateCraft() with
        {
            StatLevel = 100,
            IsExpert = true,
            ConditionFlags = 1491,
        };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var centered = simulator.CreateInitial() with { Condition = CraftCondition.Centered };

        var rapid = simulator.EnumerateOutcomes(centered, CraftAction.RapidSynthesis);
        Assert.Equal(
            0.75d,
            rapid.Where(outcome => outcome.Status == TransitionStatus.Applied).Sum(outcome => outcome.Probability),
            9);
        Assert.Equal(
            0.25d,
            rapid.Where(outcome => outcome.Status == TransitionStatus.Failed).Sum(outcome => outcome.Probability),
            9);

        var deterministic = simulator.EnumerateOutcomes(centered, CraftAction.BasicSynthesis);
        Assert.Equal(1d, deterministic.Sum(outcome => outcome.Probability), 9);
        Assert.All(deterministic, outcome => Assert.Equal(TransitionStatus.Applied, outcome.Status));
    }

    [Fact]
    public void Level96HastyTouch_GrantsExpedienceOnlyOnSuccess()
    {
        var craft = CreateCraft() with { StatLevel = 100 };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var outcomes = simulator.EnumerateOutcomes(simulator.CreateInitial(), CraftAction.HastyTouch);

        var successes = outcomes.Where(outcome => outcome.Status == TransitionStatus.Applied).ToArray();
        var failures = outcomes.Where(outcome => outcome.Status == TransitionStatus.Failed).ToArray();
        Assert.NotEmpty(successes);
        Assert.NotEmpty(failures);
        Assert.All(successes, outcome => Assert.Equal(1, outcome.State.ExpedienceSteps));
        Assert.All(failures, outcome => Assert.Equal(0, outcome.State.ExpedienceSteps));
    }

    [Fact]
    public void DaringTouch_RequiresAndConsumesExpedienceOnEveryOutcome()
    {
        var craft = CreateCraft() with { StatLevel = 100 };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var initial = simulator.CreateInitial();

        Assert.False(simulator.CanUseAction(initial, CraftAction.DaringTouch));
        var withExpedience = initial with { ExpedienceSteps = 1 };
        Assert.False(simulator.CanUseAction(withExpedience, CraftAction.HastyTouch));
        Assert.True(simulator.CanUseAction(withExpedience, CraftAction.DaringTouch));

        var outcomes = simulator.EnumerateOutcomes(withExpedience, CraftAction.DaringTouch);
        Assert.Contains(outcomes, outcome => outcome.Status == TransitionStatus.Applied);
        Assert.Contains(outcomes, outcome => outcome.Status == TransitionStatus.Failed);
        Assert.All(outcomes, outcome => Assert.Equal(0, outcome.State.ExpedienceSteps));
    }

    [Fact]
    public void RemovedPatientTouch_IsRejectedInsteadOfEnteringALivePlan()
    {
        var simulator = new CraftSimulator(CraftContext.CreateDefault(CreateCraft()));
        var state = simulator.CreateInitial() with { InnerQuietStacks = 3, RemainingCP = 500 };
        var outcomes = simulator.EnumerateOutcomes(state, CraftAction.PatientTouch);

        var unsupported = Assert.Single(outcomes);
        Assert.Equal(TransitionStatus.Unsupported, unsupported.Status);
        Assert.Equal(state, unsupported.State);
    }

    [Fact]
    public void NormalCondition_BranchesOverModeledConditionRow()
    {
        var simulator = new CraftSimulator(CraftContext.CreateDefault(CreateCraft()));
        var state = simulator.CreateInitial();
        var outcomes = simulator.EnumerateOutcomes(state, CraftAction.BasicSynthesis);

        var conditions = outcomes.Select(outcome => outcome.State.Condition).Distinct().OrderBy(condition => (int)condition).ToList();
        Assert.Contains(CraftCondition.Normal, conditions);
        Assert.Contains(CraftCondition.Good, conditions);
        Assert.Contains(CraftCondition.Excellent, conditions);
    }

    [Fact]
    public void GoodCondition_TransitionsDeterministicallyToNormal()
    {
        var simulator = new CraftSimulator(CraftContext.CreateDefault(CreateCraft()));
        var state = simulator.CreateInitial() with { Condition = CraftCondition.Good };
        var outcomes = simulator.EnumerateOutcomes(state, CraftAction.BasicSynthesis);

        Assert.Single(outcomes);
        Assert.Equal(CraftCondition.Normal, outcomes[0].State.Condition);
    }

    [Fact]
    public void NoStepActions_KeepConditionAndDoNotAdvance()
    {
        var simulator = new CraftSimulator(CraftContext.CreateDefault(CreateCraft()));
        var state = simulator.CreateInitial() with { Condition = CraftCondition.Excellent, RemainingCP = 500 };
        var outcomes = simulator.EnumerateOutcomes(state, CraftAction.FinalAppraisal);

        var outcome = Assert.Single(outcomes);
        Assert.Equal(CraftCondition.Excellent, outcome.State.Condition);
        Assert.Equal(state.Index, outcome.State.Index);
        Assert.Equal(state.Durability, outcome.State.Durability);
    }

    [Fact]
    public void IllegalAction_ReturnsUnsupportedOutcome()
    {
        var simulator = new CraftSimulator(CraftContext.CreateDefault(CreateCraft()));
        var state = simulator.CreateInitial();
        var outcomes = simulator.EnumerateOutcomes(state, CraftAction.ByregotsBlessing);

        var outcome = Assert.Single(outcomes);
        Assert.Equal(TransitionStatus.Unsupported, outcome.Status);
    }

    [Fact]
    public void UnknownConditionModel_FailsClosedWithUnknownRules()
    {
        var ruleset = CraftRuleset.Current with
        {
            ConditionTransitions = ConditionTransitionModel.Unavailable(),
        };
        var simulator = new CraftSimulator(new CraftContext(CreateCraft(), ruleset));
        var state = simulator.CreateInitial();
        var outcomes = simulator.EnumerateOutcomes(state, CraftAction.BasicSynthesis);

        var outcome = Assert.Single(outcomes);
        Assert.Equal(TransitionStatus.UnknownRules, outcome.Status);
    }

    [Fact]
    public void ExpertModeledMatrix_IsUsedForExpertContexts()
    {
        var expertCraft = CreateCraft() with { IsExpert = true, CraftDurability = 60 };
        var ruleset = CraftRuleset.Current with { ConditionTransitions = ConditionTransitionModel.ExpertModeled() };
        var simulator = new CraftSimulator(new CraftContext(expertCraft, ruleset));
        var state = simulator.CreateInitial();

        var outcomes = simulator.EnumerateOutcomes(state, CraftAction.BasicSynthesis);
        Assert.Equal(1d, outcomes.Sum(outcome => outcome.Probability), 9);
        Assert.True(outcomes.Count > 1, "Expert condition matrix must branch");
    }

    [Fact]
    public void UnknownExpertConditionsFlag_ReturnsUnknownRulesWithoutFabricatingAState()
    {
        var craft = CreateCraft() with
        {
            IsExpert = true,
            ConditionFlags = ushort.MaxValue,
        };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var state = simulator.CreateInitial();

        var outcome = Assert.Single(simulator.EnumerateOutcomes(state, CraftAction.BasicSynthesis));
        Assert.Equal(TransitionStatus.UnknownRules, outcome.Status);
        Assert.Equal(state, outcome.State);
    }
}
