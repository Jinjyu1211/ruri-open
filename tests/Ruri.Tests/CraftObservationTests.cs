using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Xunit;

namespace Ruri.Tests;

public sealed class CraftObservationTests
{
    [Fact]
    public void InitialStateIsUnavailableAtRevisionZero()
    {
        var machine = new CraftObservationStateMachine();

        Assert.False(machine.Current.IsAvailable);
        Assert.Equal(0, machine.Current.Revision);
        Assert.Null(machine.Current.Step);
    }

    [Fact]
    public void FirstIdleFrameGetsRevisionOneAndDuplicateIsStable()
    {
        var machine = new CraftObservationStateMachine();
        var idle = IdleFrame();

        var first = machine.Apply(idle);
        var duplicate = machine.Apply(idle);

        Assert.True(first.IsAvailable);
        Assert.False(first.IsCrafting);
        Assert.Equal(1, first.Revision);
        Assert.Same(first, duplicate);
    }

    [Fact]
    public void ActiveFrameMapsBoundsStepBuffsAndCompleteness()
    {
        var snapshot = new CraftObservationStateMachine().Apply(ActiveFrame());

        Assert.True(snapshot.IsAvailable);
        Assert.True(snapshot.IsCrafting);
        Assert.Equal(1, snapshot.SessionId);
        Assert.Equal(123u, snapshot.RecipeId);
        Assert.Equal(8u, snapshot.ClassJobId);
        Assert.Equal(Bounds(), snapshot.Bounds);
        Assert.False(snapshot.HasObservedPreviousAction);
        Assert.False(snapshot.HasCompleteActionResourceState);
        Assert.NotNull(snapshot.Step);
        Assert.Equal(2, snapshot.Step!.InnerQuietStacks);
        Assert.Equal(4, snapshot.Step.WasteNotSteps);
        Assert.True(snapshot.Step.HasHeartAndSoul);
        Assert.False(snapshot.Step.TrainedPerfectionAvailable);
    }

    [Fact]
    public void ObservedQuickInnovationAvailability_ChangesRevisionAndNeverDefaultsToAvailable()
    {
        var machine = new CraftObservationStateMachine();
        var frame = ActiveFrame();
        Assert.False(machine.Apply(frame).Step!.QuickInnovationAvailable);
        var available = machine.Apply(frame with { Step = frame.Step! with { QuickInnovationAvailable = true } });
        var consumed = machine.Apply(frame with { Step = frame.Step! with
        { QuickInnovationAvailable = false, InnovationSteps = 1 } });
        Assert.True(available.Step!.QuickInnovationAvailable);
        Assert.False(consumed.Step!.QuickInnovationAvailable);
        Assert.True(consumed.Revision > available.Revision);
    }

    [Theory]
    [InlineData(CraftObservationSourceState.LoggedOut, "未登录")]
    [InlineData(CraftObservationSourceState.BetweenAreas, "切换区域")]
    [InlineData(CraftObservationSourceState.Unloading, "正在卸载")]
    public void HardSourceFailuresFailClosedAndClearSessionData(
        CraftObservationSourceState sourceState,
        string expectedReason)
    {
        var machine = new CraftObservationStateMachine();
        machine.Apply(ActiveFrame());

        var snapshot = machine.Apply(IdleFrame() with
        {
            SourceState = sourceState,
        });

        Assert.False(snapshot.IsAvailable);
        Assert.Null(snapshot.RecipeId);
        Assert.Null(snapshot.ClassJobId);
        Assert.Null(snapshot.Bounds);
        Assert.Null(snapshot.Step);
        Assert.Contains(expectedReason, snapshot.ErrorMessage!);
    }

    [Fact]
    public void ReadFailureDuringActiveSessionRequiresIdleBoundaryBeforeRecovery()
    {
        var machine = new CraftObservationStateMachine();
        machine.Apply(ActiveFrame());

        var failedRead = machine.Apply(IdleFrame() with
        {
            SourceState = CraftObservationSourceState.ReadFailed,
            ErrorCode = "native-read",
        });
        var prematureRecovery = machine.Apply(ActiveFrame() with { RecipeId = 124 });
        var idleBoundary = machine.Apply(IdleFrame());
        var nextSession = machine.Apply(ActiveFrame() with { RecipeId = 124 });

        Assert.False(failedRead.IsAvailable);
        Assert.False(prematureRecovery.IsAvailable);
        Assert.Contains("读取中断", prematureRecovery.ErrorMessage!);
        Assert.False(idleBoundary.IsAvailable);
        Assert.True(nextSession.IsAvailable);
        Assert.Equal(124u, nextSession.RecipeId);
    }

    [Theory]
    [InlineData(SynthesisAddonState.Missing, "不见了")]
    [InlineData(SynthesisAddonState.NotReady, "还没就绪")]
    public void ActiveCraftRequiresReadyAddon(
        SynthesisAddonState addonState,
        string expectedReason)
    {
        var snapshot = new CraftObservationStateMachine().Apply(
            ActiveFrame() with { AddonState = addonState });

        Assert.False(snapshot.IsAvailable);
        Assert.Contains(expectedReason, snapshot.ErrorMessage!);
    }

    [Theory]
    [InlineData("addon")]
    [InlineData("identity")]
    [InlineData("regression")]
    [InlineData("invalid")]
    public void AnyObservationGapDuringActiveSessionRequiresIdleBoundary(string failure)
    {
        var machine = new CraftObservationStateMachine();
        var first = machine.Apply(ActiveFrame());
        var invalid = failure switch
        {
            "addon" => ActiveFrame() with { AddonState = SynthesisAddonState.Missing },
            "identity" => ActiveFrame() with { RecipeId = 124 },
            "regression" => ActiveFrame() with { Step = Step() with { Progress = 9 } },
            "invalid" => ActiveFrame() with { Step = Step() with { RemainingCP = 401 } },
            _ => throw new ArgumentOutOfRangeException(nameof(failure)),
        };

        var rejected = machine.Apply(invalid);
        var prematureRecovery = machine.Apply(ActiveFrame());
        var idleBoundary = machine.Apply(IdleFrame());
        var nextSession = machine.Apply(ActiveFrame());

        Assert.False(rejected.IsAvailable);
        Assert.False(prematureRecovery.IsAvailable);
        Assert.Contains("读取中断", prematureRecovery.ErrorMessage!);
        Assert.False(idleBoundary.IsAvailable);
        Assert.True(nextSession.IsAvailable);
        Assert.True(nextSession.SessionId > first.SessionId);
    }

    [Fact]
    public void ActiveCraftRequiresIdentityBoundsStepAndExecutionFlags()
    {
        var invalidFrames = new[]
        {
            ActiveFrame() with { RecipeId = null },
            ActiveFrame() with { ClassJobId = null },
            ActiveFrame() with { Bounds = null },
            ActiveFrame() with { Step = null },
            ActiveFrame() with { IsActionExecuting = null },
            ActiveFrame() with { IsOccupied = null },
            ActiveFrame() with { CanExecuteAction = null },
        };

        foreach (var frame in invalidFrames)
        {
            var snapshot = new CraftObservationStateMachine().Apply(frame);
            Assert.False(snapshot.IsAvailable);
            Assert.Null(snapshot.Step);
        }
    }

    [Fact]
    public void InvalidRangesAndEnumsFailClosed()
    {
        var defaultFrame = new CraftObservationStateMachine().Apply(
            new CraftObservationFrame());
        var unknownIdleAddon = new CraftObservationStateMachine().Apply(
            IdleFrame() with { AddonState = SynthesisAddonState.Unknown });
        var invalidSteps = new[]
        {
            Step() with { Index = 0 },
            Step() with { Durability = 41 },
            Step() with { Progress = 101 },
            Step() with { Quality = 1001 },
            Step() with { RemainingCP = 401 },
            Step() with { Condition = (CraftCondition)99 },
            Step() with { PreviousAction = (CraftAction)9999 },
            Step() with { InnerQuietStacks = 11 },
            Step() with { CarefulObservationLeft = 4 },
        };

        Assert.False(defaultFrame.IsAvailable);
        Assert.False(unknownIdleAddon.IsAvailable);

        foreach (var step in invalidSteps)
        {
            var snapshot = new CraftObservationStateMachine().Apply(
                ActiveFrame() with { Step = step });
            Assert.False(snapshot.IsAvailable);
        }
    }

    [Fact]
    public void DefinedUnknownPhaseFailsClosedAndInterruptsActiveSession()
    {
        var machine = new CraftObservationStateMachine();
        machine.Apply(ActiveFrame());

        var unknown = machine.Apply(ActiveFrame() with
        {
            SessionPhase = CraftSessionPhase.Unknown,
        });
        var recoveredWithoutIdle = machine.Apply(ActiveFrame());

        Assert.False(unknown.IsAvailable);
        Assert.Contains("制作阶段未知", unknown.ErrorMessage!);
        Assert.False(recoveredWithoutIdle.IsAvailable);
        Assert.Contains("读取中断", recoveredWithoutIdle.ErrorMessage!);
    }

    [Theory]
    [InlineData("preparing")]
    [InlineData("complete-progress")]
    [InlineData("zero-durability")]
    public void ContradictoryActiveFramesFailClosed(string state)
    {
        var frame = state switch
        {
            "preparing" => ActiveFrame() with { IsPreparingToCraft = true },
            "complete-progress" => ActiveFrame() with
            {
                Step = Step() with { Progress = 100 },
            },
            "zero-durability" => ActiveFrame() with
            {
                Step = Step() with { Durability = 0 },
            },
            _ => throw new ArgumentOutOfRangeException(nameof(state)),
        };

        var snapshot = new CraftObservationStateMachine().Apply(frame);

        Assert.False(snapshot.IsAvailable);
        Assert.False(snapshot.CanExecuteAction);
    }

    [Fact]
    public void IdenticalInvalidFrameDoesNotAdvanceRevisionRepeatedly()
    {
        var machine = new CraftObservationStateMachine();
        var invalid = ActiveFrame() with { RecipeId = null };

        var first = machine.Apply(invalid);
        var second = machine.Apply(invalid);

        Assert.Equal(1, first.Revision);
        Assert.Same(first, second);
    }

    [Fact]
    public void SingleSemanticChangesAdvanceRevisionExactlyOnce()
    {
        var machine = new CraftObservationStateMachine();
        var first = machine.Apply(ActiveFrame());
        var executing = machine.Apply(ActiveFrame() with
        {
            IsActionExecuting = true,
            CanExecuteAction = false,
        });
        var duplicate = machine.Apply(ActiveFrame() with
        {
            IsActionExecuting = true,
            CanExecuteAction = false,
        });
        var buffChange = machine.Apply(ActiveFrame() with
        {
            IsActionExecuting = true,
            CanExecuteAction = false,
            Step = Step() with { InnovationSteps = 4 },
        });

        Assert.Equal(first.Revision + 1, executing.Revision);
        Assert.Equal(first.SessionId, executing.SessionId);
        Assert.Same(executing, duplicate);
        Assert.Equal(executing.Revision + 1, buffChange.Revision);
    }

    [Fact]
    public void ActiveSessionRejectsIdentityAndBoundsChanges()
    {
        var machine = new CraftObservationStateMachine();
        machine.Apply(ActiveFrame());

        var recipeChange = machine.Apply(ActiveFrame() with { RecipeId = 124 });
        var jobChange = machine.Apply(ActiveFrame() with { ClassJobId = 9 });
        var boundsChange = machine.Apply(ActiveFrame() with
        {
            Bounds = Bounds() with { MaxProgress = 120 },
        });

        Assert.False(recipeChange.IsAvailable);
        Assert.False(jobChange.IsAvailable);
        Assert.False(boundsChange.IsAvailable);
    }

    [Fact]
    public void ActiveSessionRejectsStepProgressAndQualityRegression()
    {
        var machine = new CraftObservationStateMachine();
        machine.Apply(ActiveFrame() with
        {
            Step = Step() with { Index = 3, Progress = 30, Quality = 200 },
        });

        Assert.False(machine.Apply(ActiveFrame() with
        {
            Step = Step() with { Index = 2, Progress = 30, Quality = 200 },
        }).IsAvailable);
        Assert.False(machine.Apply(ActiveFrame() with
        {
            Step = Step() with { Index = 3, Progress = 29, Quality = 200 },
        }).IsAvailable);
        Assert.False(machine.Apply(ActiveFrame() with
        {
            Step = Step() with { Index = 3, Progress = 30, Quality = 199 },
        }).IsAvailable);
    }

    [Fact]
    public void DurabilityAndCpMayIncreaseBetweenObservations()
    {
        var machine = new CraftObservationStateMachine();
        machine.Apply(ActiveFrame() with
        {
            Step = Step() with { Durability = 10, RemainingCP = 200 },
        });

        var restored = machine.Apply(ActiveFrame() with
        {
            Step = Step() with { Index = 2, Durability = 40, RemainingCP = 220 },
        });

        Assert.True(restored.IsAvailable);
        Assert.Equal(40, restored.Step!.Durability);
        Assert.Equal(220, restored.Step.RemainingCP);
    }

    [Fact]
    public void SuccessRequiresFullProgressAndLatchesAcrossIdle()
    {
        var machine = new CraftObservationStateMachine();
        machine.Apply(ActiveFrame());
        var terminal = machine.Apply(ActiveFrame() with
        {
            SessionPhase = CraftSessionPhase.Succeeded,
            IsActionExecuting = true,
            CanExecuteAction = false,
            Step = Step() with { Index = 2, Progress = 100 },
        });
        var afterAddonCloses = machine.Apply(IdleFrame());

        Assert.True(terminal.IsComplete);
        Assert.False(terminal.IsCrafting);
        Assert.NotNull(terminal.Step);
        Assert.Same(terminal, afterAddonCloses);
    }

    [Fact]
    public void DuplicateTerminalFrameKeepsRevisionAndSessionStableUntilIdle()
    {
        var machine = new CraftObservationStateMachine();
        machine.Apply(ActiveFrame());
        var terminalFrame = ActiveFrame() with
        {
            SessionPhase = CraftSessionPhase.Succeeded,
            CanExecuteAction = false,
            Step = Step() with { Index = 2, Progress = 100 },
        };

        var terminal = machine.Apply(terminalFrame);
        var duplicate = machine.Apply(terminalFrame);
        var idle = machine.Apply(IdleFrame());

        Assert.Same(terminal, duplicate);
        Assert.Same(terminal, idle);
        Assert.Equal(terminal.SessionId, idle.SessionId);
    }

    [Fact]
    public void LatchedTerminalCannotBecomeActiveBeforeIdleBoundary()
    {
        var machine = new CraftObservationStateMachine();
        var terminal = machine.Apply(ActiveFrame() with
        {
            SessionPhase = CraftSessionPhase.Succeeded,
            CanExecuteAction = false,
            Step = Step() with { Index = 2, Progress = 100 },
        });

        var invalidActive = machine.Apply(ActiveFrame());
        var idle = machine.Apply(IdleFrame());
        var next = machine.Apply(ActiveFrame());

        Assert.False(invalidActive.IsAvailable);
        Assert.Contains("已结束", invalidActive.ErrorMessage!, StringComparison.Ordinal);
        Assert.Equal(terminal.SessionId, idle.SessionId);
        Assert.True(next.SessionId > terminal.SessionId);
    }

    [Fact]
    public void IncompleteSuccessFailsClosed()
    {
        var snapshot = new CraftObservationStateMachine().Apply(ActiveFrame() with
        {
            SessionPhase = CraftSessionPhase.Succeeded,
            CanExecuteAction = false,
        });

        Assert.False(snapshot.IsAvailable);
        Assert.Contains("进展没满", snapshot.ErrorMessage!);
    }

    [Fact]
    public void FailureAndAbortRemainDistinctTerminalStates()
    {
        var failed = new CraftObservationStateMachine().Apply(ActiveFrame() with
        {
            SessionPhase = CraftSessionPhase.Failed,
            CanExecuteAction = false,
            Step = Step() with { Durability = 0 },
        });
        var aborted = new CraftObservationStateMachine().Apply(ActiveFrame() with
        {
            SessionPhase = CraftSessionPhase.Aborted,
            CanExecuteAction = false,
        });

        Assert.True(failed.IsFailed);
        Assert.False(failed.IsAborted);
        Assert.True(aborted.IsAborted);
        Assert.False(aborted.IsFailed);
    }

    [Fact]
    public void ActiveToIdleWithoutTerminalEvidenceFailsClosedAndStaysLatched()
    {
        var machine = new CraftObservationStateMachine();
        machine.Apply(ActiveFrame());

        var ended = machine.Apply(IdleFrame());
        var repeated = machine.Apply(IdleFrame());

        Assert.False(ended.IsAvailable);
        Assert.Contains("没读到成功、失败或中止", ended.ErrorMessage!);
        Assert.Same(ended, repeated);
    }

    [Fact]
    public void NewSessionAfterTerminalEstablishesFreshIdentity()
    {
        var machine = new CraftObservationStateMachine();
        var terminal = machine.Apply(ActiveFrame() with
        {
            SessionPhase = CraftSessionPhase.Succeeded,
            CanExecuteAction = false,
            Step = Step() with { Progress = 100 },
        });
        machine.Apply(IdleFrame());

        var next = machine.Apply(ActiveFrame() with
        {
            RecipeId = 124,
            Step = Step() with { Index = 1, Progress = 0, Quality = 0 },
        });

        Assert.True(next.IsAvailable);
        Assert.True(next.IsCrafting);
        Assert.Equal(124u, next.RecipeId);
        Assert.True(next.Revision > terminal.Revision);
        Assert.True(next.SessionId > terminal.SessionId);
    }

    [Fact]
    public async Task MonitorWaiterCompletesOnlyAfterRevisionAdvances()
    {
        var monitor = new CraftObservationMonitor();
        var first = monitor.Apply(IdleFrame());
        var waiter = monitor.WaitForStateChangeAsync(
            first.Revision,
            TimeSpan.FromSeconds(1));

        monitor.Apply(IdleFrame());
        await Task.Delay(25);
        Assert.False(waiter.IsCompleted);

        var changed = monitor.Apply(IdleFrame() with { IsPreparingToCraft = true });
        var observed = await waiter;

        Assert.Equal(changed, observed);
    }

    [Fact]
    public async Task MonitorTimeoutDoesNotFabricateRevision()
    {
        var monitor = new CraftObservationMonitor();
        var current = monitor.Apply(IdleFrame());

        await Assert.ThrowsAsync<TimeoutException>(() => monitor.WaitForStateChangeAsync(
            current.Revision,
            TimeSpan.FromMilliseconds(25)));

        Assert.Equal(current, monitor.GetCurrentState());
    }

    [Fact]
    public async Task MonitorCancellationDoesNotFabricateRevision()
    {
        var monitor = new CraftObservationMonitor();
        var current = monitor.Apply(IdleFrame());
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            monitor.WaitForStateChangeAsync(
                current.Revision,
                TimeSpan.FromSeconds(1),
                cts.Token));

        Assert.Equal(current, monitor.GetCurrentState());
    }

    private static CraftObservationFrame IdleFrame() => new()
    {
        SourceState = CraftObservationSourceState.Ready,
        AddonState = SynthesisAddonState.Missing,
        SessionPhase = CraftSessionPhase.Idle,
    };

    private static CraftObservationFrame ActiveFrame() => new()
    {
        SourceState = CraftObservationSourceState.Ready,
        AddonState = SynthesisAddonState.Ready,
        SessionPhase = CraftSessionPhase.Active,
        RecipeId = 123,
        ClassJobId = 8,
        Bounds = Bounds(),
        Step = Step(),
        IsActionExecuting = false,
        IsOccupied = false,
        CanExecuteAction = true,
    };

    private static CraftObservationBounds Bounds() => new()
    {
        MaxDurability = 40,
        MaxProgress = 100,
        MaxQuality = 1000,
        MaxCP = 400,
    };

    private static CraftObservedStep Step() => new()
    {
        Index = 1,
        Durability = 40,
        Progress = 10,
        Quality = 100,
        RemainingCP = 300,
        Condition = CraftCondition.Normal,
        InnerQuietStacks = 2,
        WasteNotSteps = 4,
        ManipulationSteps = 3,
        VenerationSteps = 2,
        InnovationSteps = 1,
        GreatStridesSteps = 1,
        FinalAppraisalSteps = 1,
        MuscleMemorySteps = 1,
        CarefulObservationLeft = null,
        HeartAndSoulAvailable = true,
        HasHeartAndSoul = true,
        TrainedPerfectionAvailable = null,
        HasTrainedPerfection = false,
    };
}
