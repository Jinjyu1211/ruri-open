using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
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
/// Tests for the local per-action automation policy (retry decisions, completion
/// confirmation), the mode selector defaults, and the router-driven live executor path
/// (including the relaxed state-advance acknowledgement when the current client exposes no
/// authoritative previous-action field).
/// </summary>
public sealed class LiveAutomationPolicyTests
{
    #region LiveAutomationDecisions policy

    [Fact]
    public void NeedsCompletionConfirmation_CompleteCraftWithUiVisible_IsTrue()
    {
        var snapshot = Snapshot() with { IsComplete = true };
        Assert.True(LiveAutomationDecisions.NeedsCompletionConfirmation(snapshot, synthesisUiVisible: true));
    }

    [Fact]
    public void NeedsCompletionConfirmation_FailedCraftWithUiVisible_IsTrue()
    {
        var snapshot = Snapshot() with { IsFailed = true };
        Assert.True(LiveAutomationDecisions.NeedsCompletionConfirmation(snapshot, synthesisUiVisible: true));
    }

    [Fact]
    public void NeedsCompletionConfirmation_CompleteCraftWithoutUi_False()
    {
        var snapshot = Snapshot() with { IsComplete = true };
        Assert.False(LiveAutomationDecisions.NeedsCompletionConfirmation(snapshot, synthesisUiVisible: false));
    }

    [Fact]
    public void NeedsCompletionConfirmation_InProgressCraft_IsFalse()
    {
        Assert.False(LiveAutomationDecisions.NeedsCompletionConfirmation(Snapshot(), synthesisUiVisible: true));
    }

    [Fact]
    public void NeedsCompletionConfirmation_UnavailableSnapshot_IsFalse()
    {
        Assert.False(LiveAutomationDecisions.NeedsCompletionConfirmation(
            CraftSnapshot.Unavailable("not configured"), synthesisUiVisible: true));
    }

    [Theory]
    [InlineData(CraftResult.FailedDurability, true)]
    [InlineData(CraftResult.Unsolvable, true)]
    [InlineData(CraftResult.FailedMinQuality, false)]
    [InlineData(CraftResult.Cancelled, false)]
    [InlineData(CraftResult.InProgress, false)]
    public void IsRetryable_OnlyDurabilityAndUnsolvableFailures(CraftResult result, bool expected)
        => Assert.Equal(expected, LiveAutomationDecisions.IsRetryable(success: false, result));

    [Fact]
    public void IsRetryable_Success_IsNeverRetryable()
    {
        Assert.False(LiveAutomationDecisions.IsRetryable(success: true, CraftResult.FailedDurability));
    }

    [Theory]
    [InlineData(0, 2, true)]
    [InlineData(1, 2, true)]
    [InlineData(2, 2, false)]
    [InlineData(3, 2, false)]
    [InlineData(0, 0, false)]
    [InlineData(0, -1, false)]
    [InlineData(2, 1, false)]
    public void MayRetry_RespectsTheAttemptBudget(int completedAttempts, int maxAttempts, bool expected)
        => Assert.Equal(expected, LiveAutomationDecisions.MayRetry(completedAttempts, maxAttempts));

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("craft failed", false)]
    [InlineData("Live execution is unavailable for the current client version", true)]
    [InlineData("The observed craft state is not currently executable", true)]
    [InlineData("Observed craft session changed during execution", true)]
    [InlineData("Failed to open craft session", true)]
    public void IsNonRetryableSetupFailure_DetectsSetupKeywordFailures(string? error, bool expected)
        => Assert.Equal(expected, LiveAutomationDecisions.IsNonRetryableSetupFailure(error));

    #endregion

    #region Native crafting configuration

    [Fact]
    public void PluginConfiguration_DoesNotExposeCraftingBackendSelector()
    {
        Assert.Null(typeof(PluginConfiguration).GetProperty("CraftingMode"));
    }

    [Fact]
    public void PluginConfiguration_LegacyBackendValueDoesNotPreventLoading()
    {
        var config = JsonSerializer.Deserialize<PluginConfiguration>(
            """{"CraftingMode":0,"LiveCraftingEnabled":false}""");

        Assert.NotNull(config);
        Assert.False(config.LiveCraftingEnabled);
    }

    #endregion

    #region Router-driven live executor

    [Fact]
    public async Task ExecuteLive_Router_SolvesAndCompletesTheCraft()
    {
        var craft = Craft();
        var router = new SolverRouter();
        var executor = new CraftingExecutor(router, new NullLogger());
        var fake = new SimulatedExecutor(craft);

        var result = await executor.ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        var log = string.Join(" -> ", result.ActionLog.Select(e => $"{e.Action}@{e.Step}(dur{e.Durability},prog{e.Progress},cp{e.RemainingCP})"));
        Assert.True(result.Success, $"{result.ErrorMessage}; actions: {log}");
        Assert.True(
            result.Result is CraftResult.SucceededNoQualityReq
                or CraftResult.SucceededSomeQuality
                or CraftResult.SucceededMaxQuality
                or CraftResult.SucceededMetQualityReq,
            $"unexpected result {result.Result}");
        Assert.NotEmpty(result.ActionLog);
        Assert.True(fake.SendCount > 0, "the router-driven loop must have sent actions");
        Assert.All(result.ActionLog, entry => Assert.NotEqual(CraftAction.None, entry.Action));
    }

    [Fact]
    public async Task ExecuteLive_Router_ExpertRecipeFailsClosedWhenRulesetUnmodeled()
    {
        var craft = Craft() with { IsExpert = true, ConditionFlags = ushort.MaxValue };
        var executor = new CraftingExecutor(new SolverRouter(), new NullLogger());
        var fake = new SimulatedExecutor(craft);

        var result = await executor.ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("暂不支持", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(0, fake.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_RelaxedAck_CpDecreaseSmallerThanCost_FailsClosed()
    {
        // The router path must still verify the observed CP decrease against the action's
        // minimum cost even when the client exposes no authoritative previous-action field.
        var craft = Craft();
        var after = ActiveStep() with
        {
            Index = 2,
            RemainingCP = 175, // BasicTouch costs 18; a 5 CP decrease cannot acknowledge it
        };
        var fake = Scripted(after: Snapshot(after) with { HasObservedPreviousAction = false });

        var result = await Macro(CraftAction.BasicTouch).ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("减少得比消耗少", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(1, fake.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_RelaxedAck_CpIncreaseAfterNonTricksAction_FailsClosed()
    {
        // A free action may not increase CP (only Tricks of the Trade can), and the observed
        // value must stay inside the craft bounds for the check to be reached at all.
        var craft = Craft();
        var after = ActiveStep() with
        {
            Index = 2,
            Progress = 7,
            RemainingCP = 180, // BasicSynthesis is free; CP may not increase from 179
        };
        var before = ActiveStep() with { RemainingCP = 179 };
        var fake = new ScriptedExecutor(
            Snapshot(before) with { HasObservedPreviousAction = false },
            Snapshot(after) with { HasObservedPreviousAction = false });

        var result = await Macro(CraftAction.BasicSynthesis).ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("制作力反而增加", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(1, fake.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_RelaxedAck_NoStepAction_RequiresItsSpecificEffect()
    {
        var craft = Craft() with { Specialist = true };
        var before = ActiveStep() with { CarefulObservationLeft = 3 };
        var after = before with
        {
            Condition = CraftCondition.Good,
            PreviousAction = CraftAction.CarefulObservation,
        }; // no observation consumed
        var fake = new ScriptedExecutor(
            Snapshot(before) with { HasObservedPreviousAction = false },
            Snapshot(after) with { HasObservedPreviousAction = false });

        var result = await Macro(CraftAction.CarefulObservation)
            .ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("没看到应有的效果", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(1, fake.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_RelaxedAck_ExactStepAdvanceWithCost_IsConfirmed()
    {
        // A free action that advances exactly one step with unchanged CP and a progress gain
        // is a valid acknowledgement under the relaxed contract.
        var craft = Craft();
        var after = ActiveStep() with { Index = 2, Progress = 14, Durability = 30 };
        var fake = new ScriptedExecutor(
            Snapshot(ActiveStep()) with { HasObservedPreviousAction = false },
            Snapshot(after) with
            {
                HasObservedPreviousAction = false,
                IsComplete = true,
                Step = after with { PreviousAction = CraftAction.BasicSynthesis },
            });

        var result = await Macro(CraftAction.BasicSynthesis)
            .ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.True(result.Success, result.ErrorMessage ?? result.Result.ToString());
        Assert.Equal(CraftResult.SucceededNoQualityReq, result.Result);
        Assert.Equal(1, fake.SendCount);
        Assert.Contains(result.ActionLog, entry => entry.Action == CraftAction.BasicSynthesis);
    }

    [Fact]
    public async Task ExecuteLive_StrictAck_StillRequiresTheObservedPreviousActionToMatch()
    {
        // When the adapter does expose a previous-action field, the strict match stays in force.
        var craft = Craft();
        var after = ActiveStep() with
        {
            Index = 2,
            Progress = 7,
            PreviousAction = CraftAction.CarefulSynthesis, // wrong
        };
        var fake = Scripted(after: Snapshot(after) with { HasObservedPreviousAction = true });

        var result = await Macro(CraftAction.BasicSynthesis).ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.False(result.Success);
        Assert.Contains("不一致", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(1, fake.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_Router_WaitsForObserverReadyAtSessionStart()
    {
        // The synthesis UI loads a few frames after the craft condition turns on; the
        // executor must tolerate the transient "addon missing" startup reads instead of
        // failing the craft before the observer ever reports a usable step.
        var craft = Craft();
        var executor = new CraftingExecutor(new SolverRouter(), new NullLogger());
        var fake = new SimulatedExecutor(craft) { StartupUnavailableReads = 3 };

        var result = await executor.ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.True(result.Success, result.ErrorMessage ?? result.Result.ToString());
        Assert.Equal(3, fake.UnavailableReadCount);
        Assert.True(fake.SendCount > 0, "the action loop must run after the observer becomes ready");
    }

    [Fact]
    public void GreedyFinishAction_RepairsWhenDurabilityIsTooLowForProgress()
    {
        var step = ActiveStep() with { Durability = 4, RemainingCP = 100 };
        Assert.Equal(CraftAction.MastersMend, CraftingExecutor.GreedyFinishAction(Craft(), step));
    }

    [Fact]
    public void GreedyFinishAction_PrefersCheapestLegalProgressAction()
    {
        // 18 CP / 5 durability Prudent Synthesis beats 0-CP Basic Synthesis (10 durability).
        var step = ActiveStep() with { Durability = 10, RemainingCP = 18 };
        Assert.Equal(CraftAction.PrudentSynthesis, CraftingExecutor.GreedyFinishAction(Craft(), step));
    }

    [Fact]
    public void GreedyFinishAction_FallsBackToZeroCpSynthesis()
    {
        var step = ActiveStep() with { Durability = 30, RemainingCP = 0 };
        Assert.Equal(CraftAction.BasicSynthesis, CraftingExecutor.GreedyFinishAction(Craft(), step));
    }

    [Fact]
    public void GreedyFinishAction_LowDurability_LastDitchSynthesisIsStillSent()
    {
        // Basic Synthesis is legal at 4 durability (the ruleset only gates durability <= 0);
        // sending it can still complete the craft at zero durability, so the last-ditch path
        // must not refuse it.
        var step = ActiveStep() with { Durability = 4, RemainingCP = 0 };
        Assert.Equal(CraftAction.BasicSynthesis, CraftingExecutor.GreedyFinishAction(Craft(), step));
    }

    [Fact]
    public void GreedyFinishAction_FinishedOrDeadState_ReturnsNone()
    {
        Assert.Equal(CraftAction.None, CraftingExecutor.GreedyFinishAction(Craft(), ActiveStep() with { Progress = 14 }));
        Assert.Equal(CraftAction.None, CraftingExecutor.GreedyFinishAction(Craft(), ActiveStep() with { Durability = 0 }));
    }

    [Fact]
    public void ForLiveOptions_PreferCompletionMarginOverQuality()
    {
        Assert.True(SolverOptions.ForLive().PreferCompletionMargin);
    }

    [Fact]
    public void BeamSearch_MarginFirstPicksShortestCompletion_QualityFirstPicksQualityDetour()
    {
        // One Basic Synthesis completes the craft; a Basic Touch detour adds quality but
        // costs durability/CP. The live margin ordering must pick the plain finish, while the
        // default ordering keeps its quality-first behavior.
        var craft = Craft() with { CraftProgress = 140 };
        var state = ActiveStep() with
        {
            Progress = 126, // one Basic Synthesis (14) completes the craft
            Durability = 30,
            RemainingCP = 100,
            Quality = 0,
        };
        var context = CraftContext.CreateDefault(craft);
        var solver = new DeterministicBeamSearchSolver();

        var marginResult = solver.Solve(context, state, SolverOptions.ForLive());
        var defaultResult = solver.Solve(context, state, new SolverOptions());

        Assert.Equal(SolverStatus.Solved, marginResult.Status);
        Assert.Equal(SolverStatus.Solved, defaultResult.Status);
        // Margin-first: a one-step progress finish with the largest durability margin, never
        // the quality detour (a touch action would take two steps and burn 10 durability).
        Assert.Single(marginResult.PrimaryPlan);
        Assert.NotEqual(CraftAction.BasicTouch, marginResult.RecommendedAction);
        Assert.NotEqual(CraftAction.AdvancedTouch, marginResult.RecommendedAction);
        Assert.Contains(
            marginResult.RecommendedAction,
            new[]
            {
                CraftAction.BasicSynthesis,
                CraftAction.PrudentSynthesis,
                CraftAction.Groundwork,
                CraftAction.CarefulSynthesis,
                CraftAction.DelicateSynthesis,
            });
        // Default quality-first behavior remains available for preview/planning callers.
        Assert.True(defaultResult.PrimaryPlan.Count >= 2, "default plan must not be a plain 1-step finish");
        Assert.Contains(
            defaultResult.RecommendedAction,
            new[] { CraftAction.BasicTouch, CraftAction.AdvancedTouch });
    }

    [Fact]
    public async Task ExecuteLive_TerminalSnapshotWithoutStepAdvance_IsAccepted()
    {
        // The game does not advance the step counter on the final action (real client: the
        // craft completes with the step index unchanged). A completed observation must be
        // accepted instead of failing the step-advance contract.
        var craft = Craft();
        var after = ActiveStep() with { Progress = 14 }; // completes the craft, index stays 1
        var fake = new ScriptedExecutor(
            Snapshot(ActiveStep()) with { HasObservedPreviousAction = false },
            Snapshot(after) with
            {
                HasObservedPreviousAction = false,
                IsComplete = true,
                Step = after with { PreviousAction = CraftAction.BasicSynthesis },
            });

        var result = await Macro(CraftAction.BasicSynthesis).ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.True(result.Success, result.ErrorMessage ?? result.Result.ToString());
        Assert.Equal(CraftResult.SucceededNoQualityReq, result.Result);
        Assert.Equal(1, fake.SendCount);
    }

    [Fact]
    public async Task ExecuteLive_ProvenInfeasibleSolve_DoesNotWasteMaterialsOnGreedyActions()
    {
        // A target far beyond the available resources must not cause blind progress spam.
        var craft = Craft() with { CraftProgress = 100_000 };
        var executor = new CraftingExecutor(new SolverRouter(), new NullLogger());
        var fake = new SimulatedExecutor(craft);

        var result = await executor.ExecuteLiveAsync(craft, 0, fake, EmergencyStop());

        Assert.False(result.Success);
        Assert.DoesNotContain("unusable live action", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("None", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fake.SendCount);
    }

    #endregion

    #region Helpers

    private static CraftingExecutor Macro(params CraftAction[] actions)
        => new(new MacroSolver("test", actions.Length == 0 ? [CraftAction.BasicSynthesis] : actions));

    private static ScriptedExecutor Scripted(CraftSnapshot after)
        => new(Snapshot(ActiveStep()) with { HasObservedPreviousAction = false }, after);

    private static CraftState Craft() => new()
    {
        ItemId = 10,
        RecipeId = 1,
        ClassJobId = 8,
        StatCraftsmanship = 100,
        StatControl = 100,
        StatCP = 180,
        StatLevel = 100,
        CraftLevel = 100,
        CraftDurability = 40,
        CraftProgress = 14, // one BasicSynthesis at these stats reaches completion
        CraftQualityMax = 100,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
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

    private static StepState ActiveStep() => new()
    {
        Index = 1,
        Durability = 40,
        RemainingCP = 180,
        Progress = 0,
        Quality = 0,
        Condition = CraftCondition.Normal,
    };

    private static EmergencyStop EmergencyStop() => new(new NullLogger());

    private sealed class NullLogger : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception ex, string message) { }
    }

    /// <summary>
    /// Fake that answers every wait with a fixed post-send snapshot, one send per session.
    /// </summary>
    private sealed class ScriptedExecutor : ICraftActionExecutor
    {
        private readonly CraftSnapshot _initial;
        private readonly CraftSnapshot[] _nextSnapshots;
        private CraftSnapshot _current;
        private int _nextIndex;

        public ScriptedExecutor(CraftSnapshot initial, params CraftSnapshot[] next)
        {
            _initial = initial;
            _nextSnapshots = next;
            _current = initial;
        }

        public int SendCount { get; private set; }
        public int SessionsOpened { get; private set; }

        public bool IsLiveExecutionAvailable => true;
        public string? ActionMappingFingerprint => "test-map";
        public bool IsCraftSessionActive => true;
        public void SetLiveExecutionEnabled(bool enabled) { }

        public Task<bool> OpenCraftSessionAsync(uint recipeId, bool preferHqMaterials = false, CancellationToken ct = default)
        {
            SessionsOpened++;
            _current = _initial;
            _nextIndex = 0;
            return Task.FromResult(true);
        }

        public Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<CraftActionAttempt> ExecuteActionAsync(
            CraftActionRequest request,
            CancellationToken ct = default)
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
            if (_nextIndex >= _nextSnapshots.Length)
                throw new InvalidOperationException("A state wait was not expected in this test");
            _current = _nextSnapshots[_nextIndex++] with { Revision = previousRevision + 1 };
            return Task.FromResult(_current);
        }
    }

    /// <summary>
    /// Fake that applies each sent action with the same ruleset-driven simulator the solver
    /// uses (<see cref="CraftSimulator"/>) and reports the resulting step as the observed
    /// state, so the router-driven loop can run to completion without hand-scripting every
    /// transition.
    /// </summary>
    private sealed class SimulatedExecutor : ICraftActionExecutor
    {
        private readonly CraftState _craft;
        private readonly CraftSimulator _simulator;
        private CraftSnapshot _current;
        private long _revision;
        private int _startupUnavailableLeft;

        public SimulatedExecutor(CraftState craft)
        {
            _craft = craft;
            _simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
            _current = InitialSnapshot();
        }

        /// <summary>Number of initial GetCurrentState reads that report a missing addon.</summary>
        public int StartupUnavailableReads { get; init; }
        public int UnavailableReadCount { get; private set; }

        public bool IsLiveExecutionAvailable => true;
        public string? ActionMappingFingerprint => "test-map";
        public bool IsCraftSessionActive => _current.IsCrafting;
        public void SetLiveExecutionEnabled(bool enabled) { }
        public int SendCount { get; private set; }
        public int SessionsOpened { get; private set; }
        public CraftActionRequest? LastRequest { get; private set; }

        public Task<bool> OpenCraftSessionAsync(uint recipeId, bool preferHqMaterials = false, CancellationToken ct = default)
        {
            SessionsOpened++;
            _current = InitialSnapshot();
            return Task.FromResult(true);
        }

        public Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<CraftActionAttempt> ExecuteActionAsync(
            CraftActionRequest request,
            CancellationToken ct = default)
        {
            SendCount++;
            LastRequest = request;
            var step = _current.Step ?? InitialSnapshot().Step!;
            var simulated = _simulator.SimulateDeterministic(step, request.Action).State;
            var complete = simulated.Progress >= _craft.CraftProgress;
            var failed = !complete && simulated.Durability <= 0;
            _current = NextSnapshot(simulated, complete) with { IsFailed = failed };
            return Task.FromResult(CraftActionAttempt.Sent());
        }

        public Task CloseCraftSessionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task WaitForActionCompletionAsync(CancellationToken ct = default) => Task.CompletedTask;

        public CraftSnapshot GetCurrentState()
        {
            if (_startupUnavailableLeft < StartupUnavailableReads)
            {
                _startupUnavailableLeft++;
                UnavailableReadCount++;
                return CraftSnapshot.Unavailable("The Synthesis addon is missing during an active craft.");
            }

            return _current;
        }

        public Task<CraftSnapshot> WaitForStateChangeAsync(
            long previousRevision,
            TimeSpan timeout,
            CancellationToken ct = default)
            => Task.FromResult(_current with { Revision = previousRevision + 1 });

        private CraftSnapshot InitialSnapshot() => SnapshotOf(_simulator.CreateInitial());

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
            Step = step,
        };

        private CraftSnapshot NextSnapshot(StepState step, bool complete) => SnapshotOf(step) with
        {
            IsComplete = complete,
            HasObservedPreviousAction = false,
            Step = step,
        };
    }

    #endregion
}
