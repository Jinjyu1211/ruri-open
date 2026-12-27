using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Safety;
using Ruri.Crafting;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Regression tests for the HQ planning contract:
/// 1. the live path must solve with <see cref="SolverGoal.FromCraft"/> (HQ as a hard goal),
/// 2. the simulator's GetResult is the physical game terminal — order quality goals belong to
///    the solver goal layer,
/// 3. progress feasibility must not be poisoned by HQ requirements,
/// 4. the live CraftState must carry capability flags.
/// </summary>
public sealed class HqSolverRegressionTests
{
    #region SolverGoal mapping

    [Fact]
    public void SolverGoal_FromCraft_HqOrderIsMaximizeHqQualityWithMaxThreshold()
    {
        var craft = HqCraft();
        var goal = SolverGoal.FromCraft(craft);

        Assert.Equal(SolverGoalKind.MaximizeHqQuality, goal.Kind);
        Assert.Equal(craft.CraftQualityMax, goal.QualityThreshold);
    }

    [Fact]
    public void SolverGoal_FromCraft_CollectableUsesRequiredQualityThreshold()
    {
        var craft = HqCraft() with { RequireHq = false, IsCollectable = true, RequiredQuality = 3000 };
        var goal = SolverGoal.FromCraft(craft);

        Assert.Equal(SolverGoalKind.MeetCollectableThreshold, goal.Kind);
        Assert.Equal(3000, goal.QualityThreshold);
    }

    [Fact]
    public void SolverGoal_FromCraft_PlainOrderIsCompleteOnly()
    {
        var craft = HqCraft() with { RequireHq = false, RequiredQuality = 0, IsCollectable = false };
        Assert.Equal(SolverGoalKind.CompleteOnly, SolverGoal.FromCraft(craft).Kind);
    }

    #endregion

    #region Live executor goal: HQ must be planned as a hard goal

    [Fact]
    public async Task ExecuteLive_HqOrder_StartsWithQualitySetup_NotProgress()
    {
        // HQ orders route to the condition-aware expectimax; the very first live action must
        // pursue the HQ hard goal (quality setup), never a progress-only plan.
        var craft = HqCraft(); // RequireHq = true
        var executor = new CraftingExecutor(new SolverRouter(), new NullLogger());
        var fake = new SimulatedExecutor(craft);

        var result = await executor.ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.NotEmpty(fake.SentActions);
        // Any quality action or quality buff is quality setup. (ruri-solver-3: the exact search
        // opens with Reflect here, a first-step quality action the old hand-written list omitted.)
        var first = fake.SentActions[0];
        Assert.True(
            first is CraftAction.InnerQuiet or CraftAction.Innovation or CraftAction.GreatStrides
                || CraftRuleset.Current.TryGet(first, out var definition) && definition.IsQuality,
            $"first live action was {first}");
        Assert.True(
            result.Result is CraftResult.SucceededMaxQuality or CraftResult.FailedMinQuality,
            $"unexpected result {result.Result}");
    }

    [Fact]
    public async Task ExecuteLive_NqOrder_StartsWithProgressFinish()
    {
        var craft = HqCraft() with { RequireHq = false, RequiredQuality = 0 };
        var executor = new CraftingExecutor(new SolverRouter(), new NullLogger());
        var fake = new SimulatedExecutor(craft);

        var result = await executor.ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.True(result.Success, result.ErrorMessage ?? result.Result.ToString());
        Assert.Equal(CraftResult.SucceededNoQualityReq, result.Result);
        Assert.NotEmpty(fake.SentActions);
        // The first action is a one-step progress completion (margin-first), never a quality
        // action — the plan must be a single progress finish.
        Assert.Contains(
            fake.SentActions[0],
            new[]
            {
                CraftAction.BasicSynthesis,
                CraftAction.PrudentSynthesis,
                CraftAction.CarefulSynthesis,
                CraftAction.Groundwork,
                CraftAction.MuscleMemory,
            });
        Assert.Single(fake.SentActions);
    }

    [Fact]
    public async Task ExecuteLive_HqOrder_QualityZeroCompletion_IsFailedMinQuality()
    {
        // The order-level classification must still fail closed: a physically completed craft
        // that misses the HQ threshold is a FailedMinQuality order outcome.
        var craft = HqCraft();
        var after = ActiveStep() with { Progress = 14, Quality = 0 }; // complete but NQ
        var fake = new ScriptedExecutor(
            Snapshot(ActiveStep()),
            Snapshot(after) with
            {
                IsComplete = true,
                Step = after with { PreviousAction = CraftAction.BasicSynthesis },
            });

        var result = await Macro(CraftAction.BasicSynthesis).ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.False(result.Success);
        Assert.Equal(CraftResult.FailedMinQuality, result.Result);
        Assert.Equal(1, fake.SendCount);
    }

    #endregion

    #region HQ goal rejects quality-zero completion

    [Fact]
    public void GoalSatisfied_HqGoal_RejectsQualityZeroCompletion()
    {
        var goal = SolverGoal.FromCraft(HqCraft());
        var done = ActiveStep() with { Progress = 14, Quality = 0 };

        Assert.False(HeuristicScorer.GoalSatisfied(done, goal));
        Assert.True(HeuristicScorer.GoalSatisfied(done with { Quality = 100 }, goal));
    }

    [Fact]
    public void BeamSearch_HqGoal_DoesNotReportSolvedForQualityZeroCompletion()
    {
        var craft = HqCraft();
        var state = ActiveStep() with { Progress = 14, Quality = 0 };
        var options = SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) };
        var result = new DeterministicBeamSearchSolver().Solve(
            CraftContext.CreateDefault(craft), state, options);

        Assert.Equal(SolverStatus.Infeasible, result.Status);
        Assert.Contains("quality", result.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CraftAction.None, result.RecommendedAction);
    }

    #endregion

    #region Progress feasibility is not poisoned by the HQ order goal

    [Fact]
    public void ProgressFeasibility_HqOrderQualityZero_StillFindsProgressFinish()
    {
        // Real-client fixture: Recipe 37825 / Item 49240 at the observed starting state
        // (durability=70, progress=0/10040, cp=664, quality=0, RequireHq=true).
        var craft = Recipe37825Fixture();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var feasibility = new ProgressFeasibilitySolver(simulator);
        var initial = simulator.CreateInitial();

        var finish = feasibility.FindShortestReliableFinish(initial);

        Assert.True(finish.Feasible, finish.Reason ?? "no reason");
        Assert.True(finish.FinalState.Progress >= craft.CraftProgress);
        Assert.True(finish.Path.Count > 0);
    }

    [Fact]
    public void ProgressFeasibility_ObservedHqMidCraftState_StillFindsProgressFinish()
    {
        // Captured from the 2026-08-16 00:58 HQ run: the planner stopped before sending the
        // next quality action even though this state still has a legal progress finish path.
        var craft = Recipe37825LiveFixture();
        var state = ActiveStep() with
        {
            Durability = 40,
            RemainingCP = 528,
            Progress = 0,
            Quality = 12037,
            Condition = CraftCondition.Normal,
            InnerQuietStacks = 4,
            InnovationSteps = 1,
            GreatStridesSteps = 3,
        };

        var finish = new ProgressFeasibilitySolver(
            new CraftSimulator(CraftContext.CreateDefault(craft))).FindShortestReliableFinish(state);

        Assert.True(finish.Feasible, finish.Reason ?? "no reason");
        Assert.True(finish.FinalState.Progress >= craft.CraftProgress);

        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var afterQuality = simulator.SimulateDeterministic(state, CraftAction.BasicTouch).State;
        var afterQualityFinish = new ProgressFeasibilitySolver(simulator)
            .FindShortestReliableFinish(afterQuality);
        Assert.True(afterQualityFinish.Feasible, afterQualityFinish.Reason ?? "no finish after quality action");
    }

    [Fact]
    public void HeuristicHqPlanner_MidCraftState_DoesNotStopOnBoundedFinishSearchMiss()
    {
        var craft = Recipe37825LiveFixture();
        var state = ActiveStep() with
        {
            Durability = 40,
            RemainingCP = 528,
            Progress = 0,
            Quality = 12037,
            Condition = CraftCondition.Normal,
            InnerQuietStacks = 4,
            InnovationSteps = 1,
            GreatStridesSteps = 3,
        };

        var plan = HeuristicHqPlanner.TryPlan(
            CraftContext.CreateDefault(craft),
            state,
            SolverGoal.FromCraft(craft));

        Assert.NotNull(plan);
        Assert.NotEmpty(plan!.Actions);
        Assert.DoesNotContain("consume the provable finish reserve", plan.Reason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteLive_Recipe37825WithHqMaterials_ReachesMaxQualityAndCompletes()
    {
        var craft = Recipe37825LiveFixture();
        var fake = new SimulatedExecutor(craft, startingQuality: 9904);
        var executor = new CraftingExecutor(new SolverRouter(), new NullLogger());

        var result = await executor.ExecuteLiveAsync(craft, 9904, fake, EmergencyStop());
        var final = fake.GetCurrentState().Step;

        Assert.True(
            result.Success,
            $"{result.ErrorMessage ?? result.Result.ToString()}; actions={string.Join(" -> ", fake.SentActions)}; "
                + $"state=d{final?.Durability}/cp{final?.RemainingCP}/p{final?.Progress}/q{final?.Quality}/iq{final?.InnerQuietStacks}");
        Assert.Equal(CraftResult.SucceededMaxQuality, result.Result);
        Assert.NotEmpty(fake.SentActions);
    }

    [Fact]
    public void GlobalSolver_ObservedAfterReflectWithoutPreviousAction_DoesNotWasteImmaculateMend()
    {
        var craft = Recipe37825LiveFixture();
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var afterReflect = simulator
            .SimulateDeterministic(simulator.CreateInitial(9904), CraftAction.Reflect)
            .State with { PreviousAction = CraftAction.None };

        Assert.Equal(60, afterReflect.Durability);
        Assert.Equal(10801, afterReflect.Quality);
        Assert.Equal(658, afterReflect.RemainingCP);

        var result = new GlobalCraftSearchSolver().Solve(
            context,
            afterReflect,
            SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) });

        Assert.True(
            result.Status is SolverStatus.Solved or SolverStatus.Partial,
            $"{result.Status}: {result.Reason}; expanded={result.Trace.ExpandedNodes}");
        Assert.NotEqual(CraftAction.None, result.RecommendedAction);
        Assert.NotEqual(CraftAction.ImmaculateMend, result.RecommendedAction);
    }

    [Fact]
    public void GlobalSolver_ObservedAfterEarlyImmaculateMendWithoutPreviousAction_ReturnsLiveAction()
    {
        var craft = Recipe37825LiveFixture();
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var afterReflect = simulator
            .SimulateDeterministic(simulator.CreateInitial(9904), CraftAction.Reflect)
            .State;
        var observedStepThree = simulator
            .SimulateDeterministic(afterReflect, CraftAction.ImmaculateMend)
            .State with { PreviousAction = CraftAction.None };

        Assert.Equal(70, observedStepThree.Durability);
        Assert.Equal(10801, observedStepThree.Quality);
        Assert.Equal(546, observedStepThree.RemainingCP);

        var result = new GlobalCraftSearchSolver().Solve(
            context,
            observedStepThree,
            SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) });

        Assert.True(
            result.Status is SolverStatus.Solved or SolverStatus.Partial,
            $"{result.Status}: {result.Reason}; expanded={result.Trace.ExpandedNodes}");
        Assert.NotEqual(CraftAction.None, result.RecommendedAction);
    }

    [Fact]
    public async Task ExecuteLive_Recipe37825WithoutObservedPreviousAction_ReachesMaxQualityAndCompletes()
    {
        var craft = Recipe37825LiveFixture();
        var fake = new SimulatedExecutor(
            craft,
            startingQuality: 9904,
            observePreviousAction: false);
        var executor = new CraftingExecutor(new SolverRouter(), new NullLogger());

        var result = await executor.ExecuteLiveAsync(craft, 9904, fake, EmergencyStop());
        var final = fake.GetCurrentState().Step;

        Assert.True(
            result.Success,
            $"{result.ErrorMessage ?? result.Result.ToString()}; actions={string.Join(" -> ", fake.SentActions)}; "
                + $"state=d{final?.Durability}/cp{final?.RemainingCP}/p{final?.Progress}/q{final?.Quality}/iq{final?.InnerQuietStacks}");
        Assert.Equal(CraftResult.SucceededMaxQuality, result.Result);
    }

    [Fact]
    public void GlobalSolver_Recipe37825WithHqStart_FindsReplayableHqPlan()
    {
        var craft = Recipe37825LiveFixture();
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var initial = simulator.CreateInitial(9904);
        var result = new GlobalCraftSearchSolver().Solve(
            context,
            initial,
            SolverOptions.ForDryRun() with
            {
                Goal = SolverGoal.FromCraft(craft),
                TimeBudget = TimeSpan.FromSeconds(5),
                MaxExpandedNodes = 120_000,
                MaxDepth = 64,
            });

        Assert.True(
            result.Status == SolverStatus.Solved,
            $"{result.Status}: {result.Reason}; q={result.Metrics.ExpectedQuality}; "
                + $"p={result.Explanation?.ProgressMissing}; expanded={result.Trace.ExpandedNodes}; "
                + $"pruned={result.Trace.PrunedNodes}; plan={string.Join(" -> ", result.PrimaryPlan)}");
        Assert.NotEmpty(result.PrimaryPlan);
        Assert.DoesNotContain(result.PrimaryPlan, CraftActionCatalog.IsExplicitlyNonSendable);

        var replay = initial;
        foreach (var action in result.PrimaryPlan)
        {
            Assert.True(simulator.CanUseAction(replay, action), $"{action} is not legal at step {replay.Index}");
            replay = simulator.SimulateDeterministic(replay, action).State;
        }

        Assert.True(replay.Progress >= craft.CraftProgress);
        Assert.True(replay.Quality >= craft.CraftQualityMax);
    }

    [Fact]
    public async Task Router_37825InitialState_DoesNotReportNoReliableFinishPath()
    {
        var craft = Recipe37825Fixture();
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var initial = simulator.CreateInitial();
        var router = new SolverRouter();

        var result = await router.SolveAsync(
            CraftContext.CreateDefault(craft),
            initial,
            SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) },
            CancellationToken.None);

        // The deterministic progress-only reserve must never reject the HQ root, and a
        // budget-limited search must never claim the misleading conservative-path Infeasible.
        Assert.DoesNotContain(
            "No reliable finish path",
            result.Reason ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "conservative finish path",
            result.Reason ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
        if (result.Status == SolverStatus.Infeasible)
        {
            Assert.True(
                (result.Reason ?? string.Empty).Contains("quality", StringComparison.OrdinalIgnoreCase)
                || (result.Reason ?? string.Empty).Contains("No action improves", StringComparison.OrdinalIgnoreCase),
                $"unexplainable Infeasible reason: {result.Reason}");
        }

        if (result.Status == SolverStatus.Solved)
        {
            Assert.NotEqual(CraftAction.None, result.RecommendedAction);
            Assert.True(result.Metrics.HqProbability > 0d, "a solved HQ plan must carry HQ probability");
        }
    }

    #endregion

    #region HQ quality unreachable fails closed (no doomed action)

    [Fact]
    public void HeuristicHqPlanner_LowDurability_PrefersRepairOverSuicidalAction()
    {
        // Real-client scenario (22:26 run): durability 5, progress incomplete, quality below
        // the HQ threshold. The naive planner would pick PrudentTouch (5 durability) and end
        // the craft as FailedDurability. The planner must replace that suicidal action with
        // MastersMend and must never include an action whose deterministic transition is a
        // terminal failure. Progress is near-complete so the finish reserve stays provable
        // after the repair and the planner keeps building the quality ramp.
        var craft = Recipe37825Fixture();
        var state = ActiveStep() with
        {
            Durability = 5,
            RemainingCP = 400,
            Progress = 10000,
            Quality = 9904,
        };
        var goal = SolverGoal.FromCraft(craft);

        var plan = HeuristicHqPlanner.TryPlan(CraftContext.CreateDefault(craft), state, goal);

        Assert.NotNull(plan);
        Assert.Equal(CraftAction.MastersMend, plan!.Actions[0]);
        Assert.Contains(CraftAction.MastersMend, plan.Actions);
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var current = state;
        foreach (var action in plan.Actions)
        {
            var transition = simulator.SimulateDeterministic(current, action).State;
            Assert.NotEqual(CraftResult.FailedDurability, simulator.GetResult(transition));
            current = transition;
        }
    }

    [Fact]
    public void HeuristicHqPlanner_NoRepairAvailable_StopsWithoutSuicidalAction()
    {
        // Durability 5 with too little CP for MastersMend (88 CP): the only affordable
        // quality action would end the craft as a failure, so the planner must stop instead
        // of planning the doomed action.
        var craft = Recipe37825Fixture();
        var state = ActiveStep() with
        {
            Durability = 5,
            RemainingCP = 30,
            Progress = 0,
            Quality = 9904,
        };
        var goal = SolverGoal.FromCraft(craft);

        var plan = HeuristicHqPlanner.TryPlan(CraftContext.CreateDefault(craft), state, goal);

        Assert.True(
            plan == null || plan.Reason?.Contains("not reachable", StringComparison.OrdinalIgnoreCase) == true,
            plan?.Reason ?? "plan unexpectedly solvable");
    }

    [Fact]
    public void ValidateActionDoesNotEndCraft_ReturnsDiagnosticForSuicidalAction()
    {
        var craft = Recipe37825Fixture();
        var step = ActiveStep() with { Durability = 5, RemainingCP = 200, Progress = 0, Quality = 9904 };

        var diagnostic = CraftingExecutor.ValidateActionDoesNotEndCraft(craft, step, CraftAction.PrudentTouch);

        Assert.NotNull(diagnostic);
        Assert.Contains("把耐久用完", diagnostic, StringComparison.Ordinal);
        Assert.Contains("品质", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateActionDoesNotEndCraft_ReturnsNullForSafeAction()
    {
        var craft = Recipe37825Fixture();
        var step = ActiveStep() with { Durability = 40, RemainingCP = 200, Progress = 0, Quality = 9904 };

        Assert.Null(CraftingExecutor.ValidateActionDoesNotEndCraft(craft, step, CraftAction.BasicTouch));
        Assert.Null(CraftingExecutor.ValidateActionDoesNotEndCraft(craft, step, CraftAction.MastersMend));
    }

    [Fact]
    public async Task ExecuteLive_DoesNotSendActionThatEndsCraftAsFailure()
    {
        // The live loop must fail closed before sending an action whose deterministic
        // transition is durability-0 with progress incomplete (the observed 22:26 HQ failure
        // mode): no doomed send, explicit diagnostic, Unsolvable result.
        var craft = HqCraft();
        var lowDurability = ActiveStep() with { Durability = 5, Progress = 0, Quality = 0 };
        var fake = new ScriptedExecutor(Snapshot(lowDurability));

        var result = await Macro(CraftAction.PrudentTouch).ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.False(result.Success);
        Assert.Equal(CraftResult.Unsolvable, result.Result);
        Assert.Contains("把耐久用完", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, fake.SendCount);
    }

    #endregion

    #region HQ dead-end: quality grind exhausted the finish reserve (23:28 trace)

    [Fact]
    public void HeuristicHqPlanner_DeadEndState_ReturnsPlanWithUnreachableReason()
    {
        // 23:28 live trace: the quality grind ended at durability=5, cp=39, progress=0,
        // quality=18959 (threshold 21200). Every remaining action ends the craft as a
        // failure and MastersMend (88 CP) is unaffordable: the planner must report the
        // dead-end as a first-class result (empty plan + reason), never return null and let
        // the router fall through to another solver.
        var craft = Recipe37825LiveFixture();
        var state = ActiveStep() with { Durability = 5, RemainingCP = 39, Progress = 0, Quality = 18959 };
        var goal = SolverGoal.FromCraft(craft);

        var plan = HeuristicHqPlanner.TryPlan(CraftContext.CreateDefault(craft), state, goal);

        Assert.NotNull(plan);
        Assert.Empty(plan!.Actions);
        Assert.False(plan.GoalMet);
        Assert.Contains("not reachable", plan.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Router_DeadEndState_ReturnsInfeasibleNotExpectimaxFallback()
    {
        // The old router fell through to the bounded expectimax at dead ends, which
        // degenerated into no-step buff spam (Veneration / Final Appraisal) that stalled the
        // live observation loop. The router must report the heuristic's infeasibility.
        var craft = Recipe37825LiveFixture();
        var state = ActiveStep() with { Durability = 5, RemainingCP = 39, Progress = 0, Quality = 18959 };
        var router = new SolverRouter();

        var result = await router.SolveAsync(
            CraftContext.CreateDefault(craft),
            state,
            SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) },
            CancellationToken.None);

        Assert.Equal(SolverStatus.Infeasible, result.Status);
        Assert.Equal(CraftAction.None, result.RecommendedAction);
        Assert.Contains("not reachable", result.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateFinishStillPossible_DeadEndState_ReturnsDiagnostic()
    {
        var craft = Recipe37825LiveFixture();
        var state = ActiveStep() with { Durability = 5, RemainingCP = 39, Progress = 0, Quality = 18959 };

        var diagnostic = CraftingExecutor.ValidateFinishStillPossible(craft, state);

        Assert.NotNull(diagnostic);
        Assert.Contains("收尾方法", diagnostic, StringComparison.Ordinal);
        Assert.Contains("耐久 5", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateFinishStillPossible_RejectsDeadStateEvenWithFavorableCondition()
    {
        // The same dead end but observed on Good: Intensive Synthesis cannot complete 10040
        // progress from durability 5, so the gate must still reject the state.
        var craft = Recipe37825LiveFixture();
        var state = ActiveStep() with
        {
            Durability = 5,
            RemainingCP = 39,
            Progress = 0,
            Condition = CraftCondition.Good,
        };

        Assert.NotNull(CraftingExecutor.ValidateFinishStillPossible(craft, state));
    }

    [Fact]
    public void ValidateFinishStillPossible_AllowsInitialState()
    {
        var craft = Recipe37825LiveFixture();
        var state = new CraftSimulator(CraftContext.CreateDefault(craft)).CreateInitial();

        Assert.Null(CraftingExecutor.ValidateFinishStillPossible(craft, state));
    }

    [Fact]
    public void ValidateFinishStillPossible_AllowsStateWithRealFinishPath()
    {
        // Durability 50 / CP 500 still finishes the real recipe (Veneration + Prudent
        // Synthesis + Master's Mend chain, 394 CP / 90 durability-equivalent): the gate must
        // never reject a genuinely finishable state.
        var craft = Recipe37825LiveFixture();
        var state = ActiveStep() with { Durability = 50, RemainingCP = 500, Progress = 0, Quality = 18959 };

        var finish = new ProgressFeasibilitySolver(
            new CraftSimulator(CraftContext.CreateDefault(craft))).FindShortestReliableFinish(state);
        Assert.True(finish.Feasible, $"BFS: {finish.Reason ?? "no reason"} (path {finish.Path.Count} actions)");
        Assert.Null(CraftingExecutor.ValidateFinishStillPossible(craft, state));
    }

    [Fact]
    public void ValidateFinishStillPossible_AllowsIntensiveSynthesisEscapeOnGood()
    {
        // Durability 10 / CP 6 on Good: only Intensive Synthesis with the current condition
        // can complete the craft; the finish search is condition-aware and the gate passes.
        var craft = HqCraft();
        var step = ActiveStep() with
        {
            Durability = 10,
            RemainingCP = 6,
            Progress = 0,
            Condition = CraftCondition.Good,
        };

        Assert.Null(CraftingExecutor.ValidateFinishStillPossible(craft, step));
    }

    [Fact]
    public void GreedyFinishAction_PrefersIntensiveSynthesisOnFavorableCondition()
    {
        // The NQ greedy fallback must use the current Good/Excellent condition to complete a
        // durability-tight craft instead of failing closed.
        var craft = HqCraft();
        var step = ActiveStep() with
        {
            Durability = 10,
            RemainingCP = 6,
            Progress = 0,
            Condition = CraftCondition.Good,
        };

        Assert.Equal(CraftAction.IntensiveSynthesis, CraftingExecutor.GreedyFinishAction(craft, step));
    }

    [Fact]
    public async Task ExecuteLive_DeadEndState_FailsClosedWithoutSendingJunk()
    {
        // 23:28 failure mode: at durability=5 / cp=39 / progress=0 the router now reports
        // Infeasible and the live loop must fail closed with the honest reason — zero sends,
        // never a no-step buff that could stall the observation loop.
        var craft = Recipe37825LiveFixture();
        var deadEnd = ActiveStep() with { Durability = 5, RemainingCP = 39, Progress = 0, Quality = 18959 };
        var fake = new ScriptedExecutor(LiveSnapshot(craft, deadEnd));
        var executor = new CraftingExecutor(new SolverRouter(), new NullLogger());

        var result = await executor.ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.False(result.Success);
        Assert.Equal(0, fake.SendCount);
        Assert.Contains("求解失败", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("无法完成进展", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteLive_DuplicateObservationRevision_IsPolledUntilActionAdvances()
    {
        var craft = HqCraft() with { RequireHq = false };
        var initial = ActiveStep();
        var after = initial with
        {
            Index = initial.Index + 1,
            Progress = craft.CraftProgress,
            PreviousAction = CraftAction.BasicSynthesis,
        };
        var fake = new ScriptedExecutor(
            Snapshot(initial),
            duplicateRevisionOnce: true,
            Snapshot(after) with { IsComplete = true, Step = after });

        var result = await Macro(CraftAction.BasicSynthesis)
            .ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.True(result.Success, result.ErrorMessage ?? result.Result.ToString());
        Assert.Equal(1, fake.SendCount);
        Assert.Equal(2, fake.WaitCount);
    }

    #endregion

    #region Capability flags on the craft state

    [Fact]
    public void Manipulation_LegalOnlyWhenUnlocked()
    {
        var step = ActiveStep() with { RemainingCP = 200 };
        var locked = HqCraft() with { UnlockedManipulation = false };
        var unlocked = locked with { UnlockedManipulation = true };

        Assert.False(new CraftSimulator(CraftContext.CreateDefault(locked)).CanUseAction(step, CraftAction.Manipulation));
        Assert.True(new CraftSimulator(CraftContext.CreateDefault(unlocked)).CanUseAction(step, CraftAction.Manipulation));
    }

    [Fact]
    public void SpecialistActions_LegalOnlyWhenSpecialist()
    {
        var step = ActiveStep() with { HeartAndSoulAvailable = true, CarefulObservationLeft = 3, TrainedPerfectionAvailable = true };
        var nonSpecialist = HqCraft() with { Specialist = false };
        var specialist = nonSpecialist with { Specialist = true };

        Assert.False(new CraftSimulator(CraftContext.CreateDefault(nonSpecialist)).CanUseAction(step, CraftAction.HeartAndSoul));
        Assert.False(new CraftSimulator(CraftContext.CreateDefault(nonSpecialist)).CanUseAction(step, CraftAction.CarefulObservation));
        Assert.True(new CraftSimulator(CraftContext.CreateDefault(specialist)).CanUseAction(step, CraftAction.HeartAndSoul));
        Assert.True(new CraftSimulator(CraftContext.CreateDefault(specialist)).CanUseAction(step, CraftAction.CarefulObservation));
    }

    [Fact]
    public void GameState_DefaultCapabilities_AreFailClosed()
    {
        var state = new GameState();

        Assert.False(state.Specialist);
        Assert.False(state.UnlockedManipulation);
    }

    #endregion

    private static (string Status, int Expanded, string? Reason, StepState? Final, IReadOnlyList<CraftAction> Plan) FindDirectPlan(
        CraftContext context,
        StepState start,
        SolverGoal goal,
        int maxExpanded)
    {
        var simulator = new CraftSimulator(context);
        var queue = new PriorityQueue<(StepState State, IReadOnlyList<CraftAction> Plan), (int, int, int, int)>();
        var seen = new HashSet<StepState> { start };
        queue.Enqueue((start, Array.Empty<CraftAction>()), Priority(start, 0));
        var expanded = 0;
        while (queue.TryDequeue(out var node, out _))
        {
            if (++expanded > maxExpanded)
                return ("budget", expanded, "direct search budget exhausted", null, Array.Empty<CraftAction>());
            if (simulator.GetResult(node.State) is var result
                && result is CraftResult.SucceededMaxQuality or CraftResult.SucceededSomeQuality or CraftResult.SucceededNoQualityReq or CraftResult.SucceededMetQualityReq)
            {
                if (HeuristicScorer.GoalSatisfied(node.State, goal))
                    return ("found", expanded, null, node.State, node.Plan);
                continue;
            }
            if (node.Plan.Count >= 64)
                continue;

            var legal = simulator.GetLegalActions(node.State, includeStochastic: false);
            var moves = new List<IReadOnlyList<CraftAction>>();
            AddMove([CraftAction.BasicTouch, CraftAction.StandardTouch]);
            AddMove([CraftAction.BasicTouch, CraftAction.StandardTouch, CraftAction.AdvancedTouch]);
            AddMove([CraftAction.Observe, CraftAction.FocusedTouch]);
            foreach (var action in legal)
            {
                if (action is CraftAction.FinalAppraisal or CraftAction.RemoveFinalAppraisal)
                    continue;
                AddMove([action]);
            }

            foreach (var move in moves)
            {
                if (!TryApply(node.State, move, out var child))
                    continue;
                if (!new ProgressFeasibilitySolver(simulator).CanPossiblyFinish(child))
                    continue;
                if (!seen.Add(child))
                    continue;
                var plan = node.Plan.Concat(move).ToArray();
                queue.Enqueue((child, plan), Priority(child, plan.Length));
            }

            void AddMove(IReadOnlyList<CraftAction> move)
            {
                if (move.Count == 0 || move.Any(action => !legal.Contains(action)))
                    return;
                if (TryApply(node.State, move, out _))
                    moves.Add(move);
            }
        }

        return ("empty", expanded, "direct search exhausted", null, Array.Empty<CraftAction>());

        (int, int, int, int) Priority(StepState state, int depth)
        {
            var target = goal.RequiredQuality > 0 ? goal.RequiredQuality : context.Craft.CraftQualityMax;
            var slots = Math.Max(1, Math.Min(
                (state.Durability + 4) / 5,
                state.RemainingCP / 18 + 2));
            var upper = Math.Min(target, state.Quality + slots * 5000 + state.RemainingCP * 4);
            return (-upper, -state.Quality, -state.Progress, depth);
        }

        bool TryApply(StepState state, IReadOnlyList<CraftAction> move, out StepState result)
        {
            var current = state;
            foreach (var action in move)
            {
                if (!simulator.CanUseAction(current, action))
                {
                    result = state;
                    return false;
                }
                var transition = simulator.SimulateDeterministic(current, action);
                if (transition.State == current)
                {
                    result = state;
                    return false;
                }
                current = transition.State;
                if (simulator.GetResult(current) != CraftResult.InProgress && action != move[^1])
                {
                    result = state;
                    return false;
                }
            }
            result = current;
            return true;
        }
    }

    #region Fixtures and fakes

    private static CraftState HqCraft() => new()
    {
        ItemId = 10,
        RecipeId = 1,
        ClassJobId = 8,
        StatCraftsmanship = 100,
        StatControl = 100,
        StatCP = 180,
        StatLevel = 100,
        UnlockedManipulation = true,
        Specialist = false,
        CraftLevel = 100,
        CraftDurability = 40,
        CraftProgress = 14,
        CraftQualityMax = 100,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
        CanHq = true,
        RequireHq = true,
        IsExpert = false,
        IsCollectable = false,
        RequiredQuality = 0,
    };

    /// <summary>
    /// Recipe 37825 / Item 49240 with stats derived from the observed 14:45 client run
    /// (MuscleMemory +936 at 300 potency ⇒ progress base ≈ 312, i.e. craftsmanship 3100 @
    /// divider 100). Starting state matches the observed log: durability=70, progress=0/10040,
    /// cp=664, quality=0.
    /// </summary>
    private static CraftState Recipe37825Fixture() => new()
    {
        ItemId = 49240,
        RecipeId = 37825,
        ClassJobId = 8,
        StatCraftsmanship = 3100,
        StatControl = 3100,
        StatCP = 664,
        StatLevel = 100,
        UnlockedManipulation = true,
        Specialist = false,
        CraftLevel = 100,
        CraftDurability = 70,
        CraftProgress = 10040,
        CraftQualityMax = 12000,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
        CanHq = true,
        RequireHq = true,
        IsExpert = false,
        IsCollectable = false,
        RequiredQuality = 0,
    };

    /// <summary>
    /// Recipe 37825 / Item 49240 with the stats observed in the 23:28 client run (GSM
    /// craftsmanship=5865, control=5462, cp=664, HQ-material starting quality 9904) and the
    /// RecipeLevelTable row 770 dividers/modifiers (progress 170/90, quality 150/75, level
    /// 100, durability 70, difficulty 10040, quality 21200).
    /// </summary>
    private static CraftState Recipe37825LiveFixture() => new()
    {
        ItemId = 49240,
        RecipeId = 37825,
        ClassJobId = 15,
        StatCraftsmanship = 5865,
        StatControl = 5462,
        StatCP = 664,
        StatLevel = 100,
        UnlockedManipulation = true,
        Specialist = false,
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
        IsExpert = false,
        IsCollectable = false,
        RequiredQuality = 0,
    };

    private static StepState ActiveStep() => new()
    {
        Index = 1,
        Durability = 40,
        RemainingCP = 180,
        Progress = 0,
        Quality = 0,
        Condition = CraftCondition.Normal,
    };

    private static CraftSnapshot Snapshot(StepState? step = null) => new()
    {
        IsAvailable = true,
        IsCrafting = true,
        CanExecuteAction = true,
        RecipeId = 1,
        ClassJobId = 8,
        SessionId = 1,
        Bounds = new CraftObservationBounds
        {
            MaxDurability = 40,
            MaxProgress = 14,
            MaxQuality = 100,
            MaxCP = 180,
        },
        HasCompleteActionResourceState = true,
        Revision = 1,
        Step = step ?? ActiveStep(),
    };

    private static CraftSnapshot LiveSnapshot(CraftState craft, StepState step) => new()
    {
        IsAvailable = true,
        IsCrafting = true,
        CanExecuteAction = true,
        RecipeId = craft.RecipeId,
        ClassJobId = craft.ClassJobId,
        SessionId = 1,
        Bounds = new CraftObservationBounds
        {
            MaxDurability = craft.CraftDurability,
            MaxProgress = craft.CraftProgress,
            MaxQuality = craft.CraftQualityMax,
            MaxCP = craft.StatCP,
        },
        HasCompleteActionResourceState = true,
        Revision = 1,
        Step = step,
    };

    private static CraftingExecutor Macro(params CraftAction[] actions)
        => new(new MacroSolver("test", actions));

    private static EmergencyStop EmergencyStop() => new(new NullLogger());

    private sealed class NullLogger : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception ex, string message) { }
    }

    /// <summary>Fixed post-send snapshot, one send per session.</summary>
    private sealed class ScriptedExecutor : ICraftActionExecutor
    {
        private readonly CraftSnapshot _initial;
        private readonly CraftSnapshot[] _next;
        private readonly bool _duplicateRevisionOnce;
        private CraftSnapshot _current;
        private int _nextIndex;

        public ScriptedExecutor(CraftSnapshot initial, params CraftSnapshot[] next)
            : this(initial, false, next)
        {
        }

        public ScriptedExecutor(
            CraftSnapshot initial,
            bool duplicateRevisionOnce,
            params CraftSnapshot[] next)
        {
            _initial = initial;
            _next = next;
            _duplicateRevisionOnce = duplicateRevisionOnce;
            _current = initial;
            DuplicateRevisionPending = duplicateRevisionOnce;
        }

        public int SendCount { get; private set; }
        public int WaitCount { get; private set; }
        private bool DuplicateRevisionPending { get; set; }

        public bool IsLiveExecutionAvailable => true;
        public string? ActionMappingFingerprint => "test-map";
        public bool IsCraftSessionActive => true;
        public void SetLiveExecutionEnabled(bool enabled) { }

        public Task<bool> OpenCraftSessionAsync(uint recipeId, bool preferHqMaterials = false, CancellationToken ct = default)
        {
            _current = _initial;
            _nextIndex = 0;
            DuplicateRevisionPending = _duplicateRevisionOnce;
            return Task.FromResult(true);
        }

        public Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<CraftActionAttempt> ExecuteActionAsync(CraftActionRequest request, CancellationToken ct = default)
        {
            SendCount++;
            return Task.FromResult(CraftActionAttempt.Sent());
        }

        public Task CloseCraftSessionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task WaitForActionCompletionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public CraftSnapshot GetCurrentState() => _current;

        public Task<CraftSnapshot> WaitForStateChangeAsync(
            long previousRevision,
            TimeSpan timeout,
            CancellationToken ct = default)
        {
            WaitCount++;
            if (DuplicateRevisionPending)
            {
                DuplicateRevisionPending = false;
                return Task.FromResult(_current with { Revision = previousRevision });
            }

            _current = _next[_nextIndex++] with { Revision = previousRevision + 1 };
            return Task.FromResult(_current);
        }
    }

    /// <summary>Applies sent actions with the same ruleset simulator the solver uses.</summary>
    private sealed class SimulatedExecutor : ICraftActionExecutor
    {
        private readonly CraftState _craft;
        private readonly CraftSimulator _simulator;
        private readonly int _startingQuality;
        private readonly bool _observePreviousAction;
        private StepState _simulatedStep;
        private CraftSnapshot _current;
        private long _revision;

        public SimulatedExecutor(
            CraftState craft,
            int startingQuality = 0,
            bool observePreviousAction = true)
        {
            _craft = craft;
            _simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
            _startingQuality = startingQuality;
            _observePreviousAction = observePreviousAction;
            _simulatedStep = _simulator.CreateInitial(startingQuality);
            _current = SnapshotOf(_simulatedStep);
        }

        public List<CraftAction> SentActions { get; } = new();
        public int SendCount => SentActions.Count;

        public bool IsLiveExecutionAvailable => true;
        public string? ActionMappingFingerprint => "test-map";
        public bool IsCraftSessionActive => _current.IsCrafting;
        public void SetLiveExecutionEnabled(bool enabled) { }

        public Task<bool> OpenCraftSessionAsync(uint recipeId, bool preferHqMaterials = false, CancellationToken ct = default)
        {
            _simulatedStep = _simulator.CreateInitial(_startingQuality);
            _current = SnapshotOf(_simulatedStep);
            return Task.FromResult(true);
        }

        public Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<CraftActionAttempt> ExecuteActionAsync(CraftActionRequest request, CancellationToken ct = default)
        {
            SentActions.Add(request.Action);
            _simulatedStep = _simulator.SimulateDeterministic(_simulatedStep, request.Action).State;
            var complete = _simulatedStep.Progress >= _craft.CraftProgress;
            var failed = !complete && _simulatedStep.Durability <= 0;
            _current = SnapshotOf(_simulatedStep) with
            {
                IsComplete = complete,
                IsFailed = failed,
            };
            return Task.FromResult(CraftActionAttempt.Sent());
        }

        public Task CloseCraftSessionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task WaitForActionCompletionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public CraftSnapshot GetCurrentState() => _current;

        public Task<CraftSnapshot> WaitForStateChangeAsync(
            long previousRevision,
            TimeSpan timeout,
            CancellationToken ct = default)
            => Task.FromResult(_current with { Revision = previousRevision + 1 });

        private CraftSnapshot SnapshotOf(StepState step) => new()
        {
            IsAvailable = true,
            IsCrafting = true,
            CanExecuteAction = true,
            RecipeId = _craft.RecipeId,
            ClassJobId = _craft.ClassJobId,
            SessionId = 1,
            Bounds = new CraftObservationBounds
            {
                MaxDurability = _craft.CraftDurability,
                MaxProgress = _craft.CraftProgress,
                MaxQuality = _craft.CraftQualityMax,
                MaxCP = _craft.StatCP,
            },
            HasCompleteActionResourceState = true,
            Revision = ++_revision,
            Step = _observePreviousAction
                ? step
                : step with { PreviousAction = CraftAction.None },
        };
    }

    #endregion
}
