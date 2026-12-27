using System;
using System.Collections.Generic;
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

/// <summary>
/// An HQ goal that becomes unreachable mid-craft is finished as NQ along a verified completion
/// route instead of abandoning the synthesis (which destroys the materials it consumed).
/// </summary>
public sealed class NqFinishTests
{
    [Fact]
    public async Task UnreachableHqGoal_FinishesAsNqInsteadOfAbandoningTheMaterials()
    {
        var craft = Craft(requireHq: true);
        var executor = new CraftingExecutor(new SolverRouter(), new NullLogger());
        var game = new SimulatedExecutor(craft);

        var result = await executor.ExecuteLiveAsync(craft, 0, game, new EmergencyStop(new NullLogger()));

        Assert.NotEmpty(game.SentActions);
        Assert.True(game.Completed, "the NQ finish must complete the synthesis");
        Assert.False(result.Success);
        Assert.Equal(CraftResult.FailedMinQuality, result.Result);
        Assert.Contains("已按 NQ 做完", result.ErrorMessage);
    }

    [Fact]
    public async Task UnreachableCollectableThreshold_StillFailsClosedWithoutActions()
    {
        // Collectables keep failing closed: a below-threshold collectable is indistinguishable in
        // the inventory and could later be counted toward the order.
        var craft = Craft(requireHq: false) with { IsCollectable = true, RequiredQuality = 9_000_000 };
        var executor = new CraftingExecutor(new SolverRouter(), new NullLogger());
        var game = new SimulatedExecutor(craft);

        var result = await executor.ExecuteLiveAsync(craft, 0, game, new EmergencyStop(new NullLogger()));

        Assert.Empty(game.SentActions);
        Assert.False(game.Completed);
        Assert.False(result.Success);
        Assert.NotEqual(CraftResult.FailedMinQuality, result.Result);
    }

    [Fact]
    public async Task StatusCountersPublishedAFrameLate_AreWaitedForBeforePlanning()
    {
        // 2026-10-20 in game: after Delicate Synthesis the first snapshot carried the new
        // progress/quality but the old Inner Quiet / Innovation; planning from it dropped the HQ goal.
        var craft = Craft(requireHq: true) with { CraftQualityMax = 4000, CraftDurability = 70 };
        var executor = new CraftingExecutor(new SolverRouter(), new NullLogger());
        var game = new SimulatedExecutor(craft) { PublishStaleCountersFirst = true };

        var result = await executor.ExecuteLiveAsync(craft, 0, game, new EmergencyStop(new NullLogger()));

        Assert.True(game.Completed);
        Assert.True(game.StaleSnapshotsPublished > 0);
        Assert.Equal(0, game.RequestsPlannedFromStaleState);
        Assert.True(result.Success, result.ErrorMessage);
    }

    [Theory]
    [InlineData(SolverGoalKind.MaximizeHqQuality, SolverStatus.Infeasible, true)]
    [InlineData(SolverGoalKind.MaximizeHqQuality, SolverStatus.TimedOut, true)]
    [InlineData(SolverGoalKind.MaximizeHqQuality, SolverStatus.Partial, true)]
    [InlineData(SolverGoalKind.MaximizeHqQuality, SolverStatus.Unsupported, false)]
    [InlineData(SolverGoalKind.MaximizeHqQuality, SolverStatus.Cancelled, false)]
    [InlineData(SolverGoalKind.MeetCollectableThreshold, SolverStatus.Infeasible, false)]
    [InlineData(SolverGoalKind.CompleteOnly, SolverStatus.Infeasible, false)]
    public void NqFinishOnlyFollowsAnHqGoalThatCouldNotBeMet(SolverGoalKind kind, SolverStatus status, bool expected)
        => Assert.Equal(expected, CraftingExecutor.CanFinishAsNq(new SolverGoal(kind, 1000), status));

    /// <summary>Easy to complete, impossible to max: quality ceiling far above any reachable value.</summary>
    private static CraftState Craft(bool requireHq) => new()
    {
        ItemId = 10,
        RecipeId = 1,
        ClassJobId = 8,
        StatCraftsmanship = 3000,
        StatControl = 3000,
        StatCP = 500,
        StatLevel = 100,
        UnlockedManipulation = true,
        Specialist = false,
        CraftLevel = 100,
        CraftDurability = 40,
        CraftProgress = 2000,
        CraftQualityMax = 9_000_000,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
        CanHq = true,
        RequireHq = requireHq,
        IsExpert = false,
        IsCollectable = false,
        RequiredQuality = 0,
    };

    /// <summary>Applies sent actions with the same ruleset simulator the solver uses.</summary>
    private sealed class SimulatedExecutor : ICraftActionExecutor
    {
        private readonly CraftState _craft;
        private readonly CraftSimulator _simulator;
        private StepState _step;
        private CraftSnapshot _current;
        private long _revision;

        public SimulatedExecutor(CraftState craft)
        {
            _craft = craft;
            _simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
            _step = _simulator.CreateInitial(0);
            _current = SnapshotOf(_step);
        }

        public List<CraftAction> SentActions { get; } = [];
        public bool Completed => _current.IsComplete;

        public bool IsLiveExecutionAvailable => true;
        public string? ActionMappingFingerprint => "test-map";
        public bool IsCraftSessionActive => _current.IsCrafting;
        public void SetLiveExecutionEnabled(bool enabled) { }

        public Task<bool> OpenCraftSessionAsync(uint recipeId, bool preferHqMaterials = false, CancellationToken ct = default)
            => Task.FromResult(true);

        public Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken ct = default)
            => Task.FromResult(true);

        /// <summary>Publish each new step first with the previous step's status counters, then the real one.</summary>
        public bool PublishStaleCountersFirst { get; init; }
        public int StaleSnapshotsPublished { get; private set; }
        public int RequestsPlannedFromStaleState { get; private set; }

        private StepState? _pendingTrueStep;

        public Task<CraftActionAttempt> ExecuteActionAsync(CraftActionRequest request, CancellationToken ct = default)
        {
            if (request.ExpectedActionStateFingerprint != CraftActionStateFingerprint.Compute(_step))
                RequestsPlannedFromStaleState++;
            SentActions.Add(request.Action);
            var previous = _step;
            _step = _simulator.SimulateDeterministic(_step, request.Action).State;
            var complete = _step.Progress >= _craft.CraftProgress;
            if (PublishStaleCountersFirst && !complete && _step.Durability > 0)
            {
                StaleSnapshotsPublished++;
                _pendingTrueStep = _step;
                _current = SnapshotOf(_step with
                {
                    InnerQuietStacks = previous.InnerQuietStacks,
                    InnovationSteps = previous.InnovationSteps,
                    VenerationSteps = previous.VenerationSteps,
                    WasteNotSteps = previous.WasteNotSteps,
                    ManipulationSteps = previous.ManipulationSteps,
                    GreatStridesSteps = previous.GreatStridesSteps,
                });
                return Task.FromResult(CraftActionAttempt.Sent());
            }

            _current = SnapshotOf(_step) with
            {
                IsComplete = complete,
                IsFailed = !complete && _step.Durability <= 0,
            };
            return Task.FromResult(CraftActionAttempt.Sent());
        }

        public Task CloseCraftSessionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task WaitForActionCompletionAsync(CancellationToken ct = default) => Task.CompletedTask;
        public CraftSnapshot GetCurrentState() => _current;

        public Task<CraftSnapshot> WaitForStateChangeAsync(long previousRevision, TimeSpan timeout, CancellationToken ct = default)
        {
            if (!PublishStaleCountersFirst)
                return Task.FromResult(_current with { Revision = previousRevision + 1 });
            if (_current.Revision > previousRevision)
                return Task.FromResult(_current);
            if (_pendingTrueStep is { } trueStep)
            {
                _pendingTrueStep = null;
                _current = SnapshotOf(trueStep);
            }

            return Task.FromResult(_current);
        }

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
