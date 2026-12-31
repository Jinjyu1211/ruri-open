using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Safety;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;

namespace Ruri.Tests;

public sealed class LiveExecutionTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(11394)]
    public async Task CosmicMission1448_ObservedStepTen_OffersSteadyHand(int floor)
    {
        var craft = SolverFixtures.ExpertConditionRecipe with
        {
            RecipeId = 38044, IsExpert = false, ConditionFlags = 15, IsCollectable = true,
            StatCraftsmanship = 5843, StatControl = 5683, StatCP = 764, HasEnhancedGoodCondition = true, Specialist = false,
            CraftLevel = 100, CraftProgress = 7600, CraftQualityMax = 21100, CraftDurability = 55,
            CraftProgressDivider = 170, CraftQualityDivider = 150, CraftProgressModifier = 90, CraftQualityModifier = 75,
            LiveQualityTarget = 21100, RequiredQuality = floor,
        };
        var context = CraftContext.CreateDefault(craft);
        var sim = new CraftSimulator(context);
        var step = sim.CreateInitial() with
        {
            Index = 10, Progress = 2332, Quality = 1789, RemainingCP = 533, Durability = 40,
            PreviousAction = CraftAction.PrudentTouch, ManipulationSteps = 3, InnerQuietStacks = 4,
            VenerationSteps = 2, InnovationSteps = 3, SteadyHandLeft = 2,
        };
        var options = SolverOptions.ForLive() with { Goal = SolverGoal.FromCraft(craft) };
        var result = new SolverRouter().Solve(context, step, options);
        Assert.True(SirenCraftCraftSolver.IsLiveKernelStep(result), result.Reason);
        Assert.Equal(CraftAction.SteadyHand, result.RecommendedAction);
        var buff = sim.SimulateDeterministic(step, CraftAction.SteadyHand).State;
        Assert.Equal(3, buff.SteadyHandSteps);
        Assert.Equal(1, buff.SteadyHandLeft);
        Assert.Equal(11, buff.Index);
        Assert.False(sim.CanUseAction(buff, CraftAction.SteadyHand));
        Assert.All(sim.EnumerateOutcomes(buff, CraftAction.RapidSynthesis), x => Assert.True(x.State.Progress > buff.Progress));
        var snapshot = ActiveSnapshot() with
        {
            RecipeId = craft.RecipeId, ClassJobId = craft.ClassJobId, Step = step,
            Bounds = new CraftObservationBounds { MaxProgress = 7600, MaxQuality = 21100, MaxDurability = 55, MaxCP = 764 },
        };
        var next = snapshot with { Revision = 2, Step = buff };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true, Snapshot = snapshot, NextSnapshot = next,
            SnapshotsAfterAttempts = [next],
            Attempts = [CraftActionAttempt.Sent(), CraftActionAttempt.Rejected("stop after second recommendation")],
        };
        var live = await new CraftingExecutor(new SolverRouter(), new NullLogger())
            .ExecuteLiveAsync(craft, 0, adapter, EmergencyStop());
        Assert.True(adapter.Requests.Count == 2, live.ErrorMessage);
        Assert.Equal(CraftAction.SteadyHand, adapter.Requests[0].Action);
        Assert.NotEqual(CraftAction.SteadyHand, adapter.Requests[1].Action);
        Assert.Equal(11, adapter.Requests[1].ExpectedStepIndex);
        var empty = step with { SteadyHandLeft = 0 };
        Assert.DoesNotContain(new SolverRouter().Solve(context, empty, options).LiveChoices, x => x.Action == CraftAction.SteadyHand);
        Assert.False(sim.CanUseAction(empty, CraftAction.SteadyHand));
        var miracle = sim.EnumerateOutcomes(empty with { MaterialMiracleLeft = 1 }, CraftAction.MaterialMiracle);
        Assert.Equal(6, miracle.Count);
        Assert.All(miracle, x =>
        {
            Assert.Equal(step.Index, x.State.Index);
            Assert.Equal(45000, x.State.MaterialMiracleMs);
            Assert.Equal(0, x.State.MaterialMiracleLeft);
        });
    }

    [Fact]
    public async Task Takeover_RejectsReplacementSessionEvenForSameRecipe()
    {
        var adapter = new FakeExecutor { IsLiveExecutionAvailable = true, Snapshot = ActiveSnapshot() };
        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop(), requestedSessionId: 2);
        Assert.False(result.Success);
        Assert.Contains("取消接管", result.ErrorMessage);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_WhenCapabilityUnavailable_SendsNoAction()
    {
        var adapter = new FakeExecutor { IsLiveExecutionAvailable = false };
        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("不能实机制作", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_WhenSendNotAcknowledged_DoesNotRetry()
    {
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = ActiveSnapshot(),
            SendDisposition = CraftActionDisposition.Rejected,
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Equal(1, adapter.SendCount);
        Assert.Empty(result.ActionLog);
    }

    [Fact]
    public async Task ExecuteLive_WhenRejectedAfterSameStepSnapshotRefresh_ReplansFromFreshRevision()
    {
        var active = ActiveSnapshot();
        var refreshed = active with
        {
            Revision = 2,
            Step = active.Step! with { VenerationSteps = 2 },
        };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            Attempts =
            [
                CraftActionAttempt.Rejected("Observed revision 2 does not match expected 1"),
                CraftActionAttempt.Sent(),
            ],
            SnapshotsAfterAttempts = [refreshed],
            NextSnapshot = refreshed with
            {
                Revision = 3,
                IsCrafting = false,
                IsComplete = true,
                CanExecuteAction = false,
                Step = refreshed.Step! with
                {
                    Progress = 100,
                    PreviousAction = CraftAction.BasicSynthesis,
                },
            },
        };

        var result = await Executor(CraftAction.BasicSynthesis, CraftAction.BasicSynthesis)
            .ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(2, adapter.SendCount);
        Assert.Single(result.ActionLog);
        Assert.Equal(2, adapter.Requests[1].ExpectedRevision);
        Assert.Equal(
            CraftActionStateFingerprint.Compute(refreshed.Step!),
            adapter.Requests[1].ExpectedActionStateFingerprint);
    }

    [Fact]
    public async Task ExecuteLive_WhenRejectedSnapshotRefreshAdvancedStep_DoesNotReplan()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            Attempts =
            [
                CraftActionAttempt.Rejected("Observed revision 2 does not match expected 1"),
                CraftActionAttempt.Sent(),
            ],
            SnapshotsAfterAttempts =
            [
                active with
                {
                    Revision = 2,
                    Step = active.Step! with
                    {
                        Index = 2,
                        PreviousAction = CraftAction.BasicSynthesis,
                    },
                },
            ],
        };

        var result = await Executor(CraftAction.BasicSynthesis, CraftAction.BasicSynthesis)
            .ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("不会重试", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
        Assert.Empty(result.ActionLog);
    }

    [Fact]
    public async Task ExecuteLive_AfterExecutorTempAction_ReplansFromTheAdvancedStep()
    {
        // Cosmic exploration's temporary action used one game step without progress: the loop
        // must re-plan from step 2 instead of abandoning the craft (2026-11-22 in-game stall).
        var active = ActiveSnapshot();
        var advanced = active with
        {
            Revision = 2,
            Step = active.Step! with { Index = active.Step!.Index + 1 },
        };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            Attempts =
            [
                CraftActionAttempt.ReplanAfterTempAction("已使用宇宙探索临时技能"),
                CraftActionAttempt.Sent(),
            ],
            SnapshotsAfterAttempts = [advanced],
            NextSnapshot = advanced with
            {
                Revision = 3,
                IsCrafting = false,
                IsComplete = true,
                CanExecuteAction = false,
                Step = advanced.Step! with { Progress = 100, PreviousAction = CraftAction.BasicSynthesis },
            },
        };

        var result = await Executor(CraftAction.BasicSynthesis, CraftAction.BasicSynthesis)
            .ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(2, adapter.SendCount);
        Assert.Equal(advanced.Step!.Index, adapter.Requests[1].ExpectedStepIndex);
        Assert.Equal(2, adapter.Requests[1].ExpectedRevision);
    }

    [Fact]
    public async Task ExecuteLive_AfterExecutorTempAction_WithProgressChange_DoesNotReplan()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            Attempts = [CraftActionAttempt.ReplanAfterTempAction("已使用宇宙探索临时技能")],
            SnapshotsAfterAttempts =
            [
                active with
                {
                    Revision = 2,
                    Step = active.Step! with { Index = active.Step!.Index + 1, Progress = active.Step!.Progress + 50 },
                },
            ],
        };

        var result = await Executor(CraftAction.BasicSynthesis, CraftAction.BasicSynthesis)
            .ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_WhenSendIsIndeterminate_DoesNotRetry()
    {
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = ActiveSnapshot(),
            SendDisposition = CraftActionDisposition.Indeterminate,
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("结果无法确认", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
        Assert.Empty(result.ActionLog);
    }

    [Fact]
    public async Task ExecuteLive_WhenActionAlreadyExecuting_SendsNoAction()
    {
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = ActiveSnapshot() with { IsActionExecuting = true },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("还在执行", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, adapter.SendCount);
    }

    [Theory]
    [InlineData("preparing")]
    [InlineData("occupied")]
    [InlineData("session")]
    [InlineData("complete-progress")]
    [InlineData("zero-durability")]
    public async Task ExecuteLive_ContradictoryActiveSnapshotSendsNoAction(string state)
    {
        var snapshot = ActiveSnapshot();
        snapshot = state switch
        {
            "preparing" => snapshot with { IsPreparingToCraft = true },
            "occupied" => snapshot with { IsOccupied = true },
            "session" => snapshot with { SessionId = 0 },
            "complete-progress" => snapshot with
            {
                Step = snapshot.Step! with { Progress = 100 },
            },
            "zero-durability" => snapshot with
            {
                Step = snapshot.Step! with { Durability = 0 },
            },
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = snapshot,
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_UnusableRecommendation_SendsNoAction()
    {
        var active = ActiveSnapshot() with
        {
            Step = ActiveSnapshot().Step! with { RemainingCP = 0 },
        };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
        };

        var result = await Executor(CraftAction.BasicTouch)
            .ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("不能用的技能", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_TerminalSnapshotWithoutStep_FailsClosed()
    {
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = new CraftSnapshot
            {
                IsAvailable = true,
                IsComplete = true,
                RecipeId = 1,
                ClassJobId = 8,
                SessionId = 1,
                Bounds = Bounds(),
                HasCompleteActionResourceState = true,
                Revision = 2,
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("缺少最后一步", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_ConditionOnlyIntermediate_DoesNotConfirmAction()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshots =
            [
                active with
                {
                    Revision = 2,
                    Step = active.Step! with { Condition = CraftCondition.Good },
                },
                active with
                {
                    Revision = 3,
                    Step = active.Step! with
                    {
                        Index = 2,
                        PreviousAction = CraftAction.BasicSynthesis,
                        Condition = CraftCondition.Good,
                    },
                },
            ],
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("Solver exhausted", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(result.ActionLog);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_ActionRequestCarriesExpectedAtomicContext()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                Revision = 2,
                Step = active.Step! with
                {
                    Index = 2,
                    PreviousAction = CraftAction.BasicSynthesis,
                },
            },
        };

        await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        var request = Assert.IsType<CraftActionRequest>(adapter.LastRequest);
        Assert.Equal(CraftAction.BasicSynthesis, request.Action);
        Assert.Equal(1u, request.RecipeId);
        Assert.Equal(8u, request.ClassJobId);
        Assert.Equal(1, request.ExpectedSessionId);
        Assert.Equal(1, request.ExpectedRevision);
        Assert.Equal(1, request.ExpectedStepIndex);
        Assert.Equal(CraftCondition.Normal, request.ExpectedCondition);
        Assert.Equal(180, request.ExpectedRemainingCP);
        Assert.Equal(CraftAction.None, request.ExpectedPreviousAction);
        Assert.Equal(100, request.PlayerClassJobLevel);
        Assert.Equal(
            CraftActionStateFingerprint.Compute(active.Step!),
            request.ExpectedActionStateFingerprint);
        Assert.Equal("test-map", request.ExpectedMappingFingerprint);
    }

    [Fact]
    public async Task ExecuteLive_SessionChangeAfterSendFailsClosed()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                SessionId = 2,
                Revision = 2,
                Step = active.Step! with
                {
                    Index = 2,
                    PreviousAction = CraftAction.BasicSynthesis,
                },
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("会话发生了变化", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_UnexpectedPreviousAction_FailsClosed()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                Revision = 2,
                Step = active.Step! with
                {
                    Index = 2,
                    PreviousAction = CraftAction.BasicTouch,
                    VenerationSteps = 3,
                },
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("和发出的 BasicSynthesis 不一致", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(result.ActionLog);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_ProgressRegressionAfterAction_FailsClosed()
    {
        var active = ActiveSnapshot() with
        {
            Step = ActiveSnapshot().Step! with { Progress = 10 },
        };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                Revision = 2,
                Step = active.Step! with
                {
                    Index = 2,
                    Progress = 5,
                    PreviousAction = CraftAction.BasicSynthesis,
                },
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("进展倒退", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_QualityRegressionAfterAction_FailsClosed()
    {
        var active = ActiveSnapshot() with
        {
            Step = ActiveSnapshot().Step! with { Quality = 10 },
        };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                Revision = 2,
                Step = active.Step! with
                {
                    Index = 2,
                    Quality = 5,
                    PreviousAction = CraftAction.BasicSynthesis,
                },
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("品质倒退", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(result.ActionLog);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_UnexpectedCpIncreaseAfterAction_FailsClosed()
    {
        var active = ActiveSnapshot() with
        {
            Step = ActiveSnapshot().Step! with { RemainingCP = 100 },
        };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                Revision = 2,
                Step = active.Step! with
                {
                    Index = 2,
                    RemainingCP = 110,
                    PreviousAction = CraftAction.BasicSynthesis,
                },
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("制作力反而增加", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_TricksCpIncreaseAboveTwenty_FailsClosed()
    {
        var active = ActiveSnapshot() with
        {
            Step = ActiveSnapshot().Step! with
            {
                RemainingCP = 100,
                Condition = CraftCondition.Good,
            },
        };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                Revision = 2,
                Step = active.Step! with
                {
                    Index = 2,
                    RemainingCP = 121,
                    Condition = CraftCondition.Normal,
                    PreviousAction = CraftAction.TricksOfTheTrade,
                },
            },
        };

        var result = await Executor(CraftAction.TricksOfTheTrade)
            .ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("超过了秘诀", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(result.ActionLog);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_NoStepAction_RequiresItsSpecificStateChange()
    {
        var active = ActiveSnapshot() with
        {
            Step = ActiveSnapshot().Step! with { HeartAndSoulAvailable = true },
        };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                Revision = 2,
                Step = active.Step! with
                {
                    PreviousAction = CraftAction.HeartAndSoul,
                    Condition = CraftCondition.Good,
                },
            },
        };

        var result = await Executor(CraftAction.HeartAndSoul)
            .ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("没看到应有的效果", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(result.ActionLog);
        Assert.Equal(1, adapter.SendCount);
    }

    [Theory]
    [InlineData(CraftAction.CarefulObservation)]
    [InlineData(CraftAction.FinalAppraisal)]
    [InlineData(CraftAction.HeartAndSoul)]
    public async Task ExecuteLive_NoStepAction_WithSpecificStateChange_IsConfirmed(CraftAction action)
    {
        var (before, after) = NoStepTransition(action);
        var active = ActiveSnapshot() with
        {
            Step = before,
        };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                Revision = 2,
                Step = after with { PreviousAction = action },
            },
        };

        var result = await Executor(action)
            .ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("Solver exhausted", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(result.ActionLog);
        Assert.Equal(1, adapter.SendCount);
    }

    [Theory]
    [InlineData(CraftAction.CarefulObservation)]
    [InlineData(CraftAction.FinalAppraisal)]
    [InlineData(CraftAction.HeartAndSoul)]
    [InlineData(CraftAction.QuickInnovation)]
    public async Task ExecuteLive_NativeNoStepEffectWithoutActionHistory_IsConfirmed(CraftAction action)
    {
        var (before, after) = NoStepTransition(action);
        var active = ActiveSnapshot() with { Step = before, HasObservedPreviousAction = false };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            // Ignore a duplicate and an unrelated observer pulse before the actual effect.
            NextSnapshots = [active, active with { Revision = 2, Step = before with { Condition = CraftCondition.Good } }],
            NextSnapshot = active with
            {
                Revision = 3,
                Step = after with
                {
                    PreviousAction = CraftAction.None,
                    RemainingCP = before.RemainingCP - Ruri.Crafting.Simulator.GetCPCost(action, before),
                },
            },
        };

        var result = await Executor(action).ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());
        Assert.Contains("Solver exhausted", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Single(result.ActionLog);
        Assert.Equal(1, adapter.SendCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteLive_NoStepEffect_DoesNotBypassCostOrAuthoritativeHistory(bool strict)
    {
        var active = ActiveSnapshot() with { HasObservedPreviousAction = strict };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                Revision = 2,
                // Same previous action and CP: effect alone must still fail validation.
                Step = active.Step! with { FinalAppraisalSteps = 5 },
            },
        };
        var result = await Executor(CraftAction.FinalAppraisal)
            .ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());
        Assert.False(result.Success);
        Assert.Contains(strict ? "不一致" : "减少得比消耗少",
            result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_NativeNoStepWithoutSpecificEffect_DoesNotAcknowledgeOrResend()
    {
        var active = ActiveSnapshot() with { HasObservedPreviousAction = false };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshots = [active with
            {
                Revision = 2,
                Step = active.Step! with { RemainingCP = 179, Condition = CraftCondition.Good },
            }],
            // Fake reports observer exhaustion after the unrelated pulse; no wall-clock timeout.
        };
        var result = await Executor(CraftAction.FinalAppraisal)
            .ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());
        Assert.Contains("A state wait was not expected", result.ErrorMessage);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_TerminalSnapshotForDifferentRecipe_FailsClosed()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                Revision = 2,
                RecipeId = 2,
                IsCrafting = false,
                IsComplete = true,
                Step = active.Step! with { Progress = 100 },
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("不一致", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_OutOfRangeSnapshot_FailsBeforeSending()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active with { Step = active.Step! with { InnerQuietStacks = 11 } },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("内静", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_BackwardsStepIndex_FailsClosed()
    {
        var active = ActiveSnapshot() with { Step = ActiveSnapshot().Step! with { Index = 2 } };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                Revision = 2,
                Step = active.Step! with { Index = 1, Condition = CraftCondition.Good },
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("倒退", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_UnknownCondition_FailsBeforeSending()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active with
            {
                Step = active.Step! with { Condition = (CraftCondition)999 },
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("未知的制作状态", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_ImpossibleBuffDuration_FailsBeforeSending()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active with
            {
                Step = active.Step! with { WasteNotSteps = int.MaxValue },
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("增益剩余步数", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_CompletedAtZeroDurability_IsAccepted()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active with
            {
                IsComplete = true,
                Step = active.Step! with { Progress = 100, Durability = 0 },
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(CraftResult.SucceededNoQualityReq, result.Result);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_CompletedAfterFinalAction_DoesNotRequireActionResources()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active,
            NextSnapshot = active with
            {
                IsCrafting = false,
                IsComplete = true,
                CanExecuteAction = false,
                HasCompleteActionResourceState = false,
                Revision = 2,
                Step = active.Step! with
                {
                    Progress = 100,
                    PreviousAction = CraftAction.BasicSynthesis,
                },
            },
        };

        var result = await Executor(CraftAction.BasicSynthesis)
            .ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(CraftResult.SucceededNoQualityReq, result.Result);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_WrongObservedJob_FailsBeforeSending()
    {
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = ActiveSnapshot() with { ClassJobId = 9 },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("游戏里的职业", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_MismatchedObservedBounds_FailsBeforeSending()
    {
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = ActiveSnapshot() with
            {
                Bounds = Bounds() with { MaxProgress = 101 },
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("配方数值", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_IncompleteActionResources_FailsBeforeSending()
    {
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = ActiveSnapshot() with { HasCompleteActionResourceState = false },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("限次技能", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_NotExecutable_FailsBeforeSending()
    {
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = ActiveSnapshot() with { CanExecuteAction = false },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("不能执行技能", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_AbortIsDistinctTerminalFailure()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true,
            Snapshot = active with
            {
                IsCrafting = false,
                IsAborted = true,
                CanExecuteAction = false,
                ErrorMessage = "Observed abort",
            },
        };

        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("abort", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, adapter.SendCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteLive_ActionEffectBeforeAnimationSettles_WaitsWithoutResending(bool noStep)
    {
        var action = noStep ? CraftAction.FinalAppraisal : CraftAction.BasicSynthesis;
        var active = ActiveSnapshot() with { HasObservedPreviousAction = false };
        var after = noStep
            ? active.Step! with { FinalAppraisalSteps = 5, RemainingCP = 179 }
            : active.Step! with { Index = 2, Progress = 10, Durability = 30 };
        var ready = active with { Revision = 4, Step = after };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true, Snapshot = active,
            NextSnapshots =
            [
                ready with { Revision = 2, IsActionExecuting = true, CanExecuteAction = false,
                    HasCompleteActionResourceState = false },
                ready with { Revision = 3, IsOccupied = true, CanExecuteAction = false },
                ready,
            ],
        };
        var result = await Executor(action).ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());
        Assert.Contains("Solver exhausted", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteLive_ObserveTimeout_UsesConfirmedStepWithoutResending(bool lateFrame)
    {
        var active = ActiveSnapshot() with { HasObservedPreviousAction = false };
        var ready = active with
        {
            Revision = 394,
            Step = active.Step! with { Index = 2, RemainingCP = 173, VenerationSteps = 2 },
        };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true, Snapshot = active,
            SnapshotsAfterAttempts = [ready],
            NextSnapshots = lateFrame ? [] : [ready],
            TimeoutWhenEmpty = true,
        };
        var result = await Executor(CraftAction.Observe).ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());
        Assert.Contains("Solver exhausted", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
        Assert.Equal(2, result.FinalStep?.Index);
    }

    [Fact]
    public async Task ExecuteLive_TimeoutWithoutAdvance_StopsAfterSingleSend()
    {
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true, Snapshot = ActiveSnapshot(), TimeoutWhenEmpty = true,
        };
        var result = await Executor(CraftAction.Observe).ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());
        Assert.Equal("no update", result.ErrorMessage);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_SessionChangesDuringAnimation_DoesNotWaitForAnotherSession()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true, Snapshot = active,
            NextSnapshots = [active with { Revision = 2, SessionId = 999, IsActionExecuting = true }],
        };
        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());
        Assert.Contains("会话发生了变化", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_ModernSkillUnderpaidCp_IsRejectedByCurrentRules()
    {
        var active = ActiveSnapshot() with { HasObservedPreviousAction = false };
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true, Snapshot = active,
            NextSnapshots = [active with { Revision = 2, Step = active.Step! with
            { Index = 2, RemainingCP = 160, Quality = 1, Durability = 20 } }],
        };
        var result = await Executor(CraftAction.PreparatoryTouch)
            .ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop());
        Assert.Contains("减少得比消耗少", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_CancelDuringSettling_DoesNotResend()
    {
        var active = ActiveSnapshot();
        var adapter = new FakeExecutor
        {
            IsLiveExecutionAvailable = true, Snapshot = active,
            NextSnapshot = active with { Revision = 2, IsActionExecuting = true, CanExecuteAction = false,
                Step = active.Step! with { Index = 2, Progress = 10 } },
        };
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var result = await Executor().ExecuteLiveAsync(Craft(), 0, adapter, EmergencyStop(), cancel.Token);
        Assert.Contains("已取消", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, adapter.SendCount);
    }

    private static CraftingExecutor Executor(params CraftAction[] actions)
        => new(new MacroSolver(
            "test",
            actions.Length == 0 ? [CraftAction.BasicSynthesis] : actions));

    private static CraftState Craft() => new()
    {
        ItemId = 10,
        RecipeId = 1,
        ClassJobId = 8,
        StatCraftsmanship = 100,
        StatControl = 100,
        StatCP = 180,
        StatLevel = 100,
        Specialist = true,
        CraftDurability = 40,
        CraftProgress = 100,
        CraftQualityMax = 100,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
    };

    private static CraftSnapshot ActiveSnapshot() => new()
    {
        IsAvailable = true,
        IsCrafting = true,
        CanExecuteAction = true,
        RecipeId = 1,
        ClassJobId = 8,
        SessionId = 1,
        Bounds = Bounds(),
        HasObservedPreviousAction = true,
        HasCompleteActionResourceState = true,
        Revision = 1,
        Step = new StepState
        {
            Index = 1,
            Durability = 40,
            RemainingCP = 180,
            Condition = CraftCondition.Normal,
        },
    };

    private static CraftObservationBounds Bounds() => new()
    {
        MaxDurability = 40,
        MaxProgress = 100,
        MaxQuality = 100,
        MaxCP = 180,
    };

    private static (StepState Before, StepState After) NoStepTransition(CraftAction action)
    {
        var step = ActiveSnapshot().Step!;
        return action switch
        {
            CraftAction.CarefulObservation =>
                (step with { CarefulObservationLeft = 3 },
                 step with { CarefulObservationLeft = 2, Condition = CraftCondition.Good }),
            CraftAction.FinalAppraisal =>
                (step, step with { FinalAppraisalSteps = 5 }),
            CraftAction.RemoveFinalAppraisal =>
                (step with { FinalAppraisalSteps = 5 }, step),
            CraftAction.HeartAndSoul =>
                (step with { HeartAndSoulAvailable = true },
                 step with { HeartAndSoulAvailable = false, HasHeartAndSoul = true }),
            CraftAction.QuickInnovation =>
                (step with { QuickInnovationAvailable = true },
                 step with { QuickInnovationAvailable = false, InnovationSteps = 1 }),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
        };
    }

    private static EmergencyStop EmergencyStop() => new(new NullLogger());

    private sealed class FakeExecutor : ICraftActionExecutor
    {
        public bool IsLiveExecutionAvailable { get; init; }
        public void SetLiveExecutionEnabled(bool enabled) { }
        public string? ActionMappingFingerprint { get; init; } = "test-map";
        public bool IsCraftSessionActive => Snapshot.IsCrafting;
        public CraftSnapshot Snapshot { get; init; } = CraftSnapshot.Unavailable("not configured");
        public CraftSnapshot? NextSnapshot { get; init; }
        public CraftSnapshot[] NextSnapshots { get; init; } = [];
        public CraftActionDisposition SendDisposition { get; init; } = CraftActionDisposition.Sent;
        public CraftActionAttempt[] Attempts { get; init; } = [];
        public CraftSnapshot[] SnapshotsAfterAttempts { get; init; } = [];
        public int SendCount { get; private set; }
        public CraftActionRequest? LastRequest { get; private set; }
        public System.Collections.Generic.List<CraftActionRequest> Requests { get; } = [];
        public bool TimeoutWhenEmpty { get; init; }
        private int _nextSnapshotIndex;
        private CraftSnapshot? _currentSnapshot;

        public Task<bool> OpenCraftSessionAsync(uint recipeId, bool preferHqMaterials = false, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<CraftActionAttempt> ExecuteActionAsync(
            CraftActionRequest request,
            CancellationToken ct = default)
        {
            SendCount++;
            LastRequest = request;
            Requests.Add(request);
            var attemptIndex = SendCount - 1;
            if (attemptIndex < SnapshotsAfterAttempts.Length)
                _currentSnapshot = SnapshotsAfterAttempts[attemptIndex];
            return Task.FromResult(attemptIndex < Attempts.Length
                ? Attempts[attemptIndex]
                : new CraftActionAttempt(SendDisposition, "configured fake result"));
        }

        public Task CloseCraftSessionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task WaitForActionCompletionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public CraftSnapshot GetCurrentState() => _currentSnapshot ?? Snapshot;
        public Task<CraftSnapshot> WaitForStateChangeAsync(long previousRevision, TimeSpan timeout, CancellationToken ct = default)
        {
            if (_nextSnapshotIndex < NextSnapshots.Length)
                return Task.FromResult(NextSnapshots[_nextSnapshotIndex++]);
            if (TimeoutWhenEmpty)
                throw new TimeoutException("no update");
            return NextSnapshot != null
                ? Task.FromResult(NextSnapshot)
                : throw new InvalidOperationException("A state wait was not expected in this test");
        }
    }

    private sealed class NullLogger : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception ex, string message) { }
    }
}
