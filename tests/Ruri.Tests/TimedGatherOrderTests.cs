using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Models;
using Ruri.Planning.Execution;
using Xunit;

namespace Ruri.Tests;

/// <summary>Timed nodes inside a whole order, against a simulated gathering engine with its own clock.</summary>
public sealed partial class UnifiedOrderOrchestratorTests
{
    private static readonly TimeSpan PerItem = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Timed_UntimedItemIsInterruptedForTheWindowAndResumedForTheRest()
    {
        var inventory = new MutableInventoryProvider();
        // 100 is up from minute 10 to 18 (2 per window); 101 needs 20 minutes of gathering.
        var world = new TimedWorld(inventory) { Windows = { [100] = [(10, 18)] }, PerWindow = 2 };
        var orchestrator = CreateOrchestrator([GatherSubOrder(101, 60), GatherSubOrder(100, 2)], inventory);

        var result = await orchestrator.ProcessAsync("""{"ItemId":100,"Quantity":2}""", new PlanStepExecutorRegistry([world]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal([101u, 100u, 101u], world.Runs.Select(run => run.ItemId));
        Assert.Equal(60, world.Runs[0].Asked);
        Assert.Equal(60 - world.Runs[0].Gained, world.Runs[2].Asked);
        Assert.InRange(world.Runs[0].EndedAtMinute, 8.4, 8.6);
        Assert.Equal(60, inventory.GetSnapshot().GetItemCount(101).Total);
        Assert.Equal(2, inventory.GetSnapshot().GetItemCount(100).Total);
        // Only the 90 seconds before the window are idle.
        Assert.InRange(world.IdleMinutes, 1.4, 1.6);
        Assert.Contains(result.Timeline, entry => entry.Detail.Contains("等待限时采集点 物品 100（还有 10 分钟），先采 物品 101", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Timed_PartlyGatheredTimedItemIsLeftForOtherWorkUntilItsNextWindow()
    {
        // The reported case: 100 needs two windows; between them 101 is gathered instead of idling.
        var inventory = new MutableInventoryProvider();
        var world = new TimedWorld(inventory) { Windows = { [100] = [(0, 8), (35, 43)] }, PerWindow = 3 };
        var orchestrator = CreateOrchestrator([GatherSubOrder(100, 5), GatherSubOrder(101, 30)], inventory);

        var result = await orchestrator.ProcessAsync("""{"ItemId":100,"Quantity":5}""", new PlanStepExecutorRegistry([world]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal([(100u, 5), (101u, 30), (100u, 2)], world.Runs.Select(run => (run.ItemId, run.Asked)));
        Assert.Equal(5, inventory.GetSnapshot().GetItemCount(100).Total);
        Assert.Equal(30, inventory.GetSnapshot().GetItemCount(101).Total);
        Assert.Single(result.Plan.Steps, step => step.ItemId == 100 && step.Status == StepStatus.Completed);
    }

    [Fact]
    public async Task Timed_SeveralOrdersShareOneScheduleAndCraftsStillRunLast()
    {
        // Two orders: one needs the timed 100, the other the untimed 101 and 102.
        var inventory = new MutableInventoryProvider();
        var calls = new List<string>();
        var world = new TimedWorld(inventory) { Windows = { [100] = [(15, 23)] }, PerWindow = 5, Calls = calls };
        var first = CraftSubOrder(200, 700, 1, 1, [GatherSubOrder(100, 1)]);
        var second = CraftSubOrder(201, 701, 1, 1, [GatherSubOrder(101, 3), GatherSubOrder(102, 3)]);
        var recipes = new ListRecipeProvider(
            new CraftRecipe { RecipeId = 700, ItemResultId = 200, AmountResult = 1, Ingredients = [(100, 1)] },
            new CraftRecipe { RecipeId = 701, ItemResultId = 201, AmountResult = 1, Ingredients = [(101, 3), (102, 3)] });
        var orchestrator = CreateOrchestrator([first, second], inventory, recipes);

        var result = await orchestrator.ProcessAsync(
            """[{"ItemId":200,"Quantity":1},{"ItemId":201,"Quantity":1}]""",
            new PlanStepExecutorRegistry([world, new NamedCraftExecutor(calls, inventory)]));

        Assert.True(result.Success, result.ErrorMessage);
        // The second order's craft is ready while the first still waits, so it runs in the wait too.
        Assert.Equal(["gather 101", "gather 102", "craft 201", "gather 100", "craft 200"], calls);
    }

    [Fact]
    public async Task Timed_OpenNodeIsTakenBeforeTheUntimedItemListedFirst()
    {
        var inventory = new MutableInventoryProvider();
        var world = new TimedWorld(inventory) { Windows = { [100] = [(-3, 5)], [102] = [(-5, 3)] }, PerWindow = 5 };
        var orchestrator = CreateOrchestrator([GatherSubOrder(101, 60), GatherSubOrder(100, 2), GatherSubOrder(102, 2)], inventory);

        var result = await orchestrator.ProcessAsync("""{"ItemId":100,"Quantity":2}""", new PlanStepExecutorRegistry([world]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal([102u, 100u, 101u], world.Runs.Select(run => run.ItemId));
        Assert.Equal(0, world.IdleMinutes);
    }

    [Fact]
    public async Task Timed_CraftIsPulledInWhenAMidStepWaitGetsLong()
    {
        // Nothing to gather but 100 (three windows' worth over two windows); 200 only needs bag stock.
        var inventory = new MutableInventoryProvider();
        var calls = new List<string>();
        var world = new TimedWorld(inventory) { Windows = { [100] = [(0, 8), (35, 43)] }, PerWindow = 3, Calls = calls };
        var recipes = new ListRecipeProvider(
            new CraftRecipe { RecipeId = 701, ItemResultId = 300, AmountResult = 1, Ingredients = [(100, 5), (200, 1)] },
            new CraftRecipe { RecipeId = 702, ItemResultId = 200, AmountResult = 1, Ingredients = [(150, 1)] });
        var root = CraftSubOrder(300, 701, 1, 1, [GatherSubOrder(100, 5), CraftSubOrder(200, 702, 1, 1)]);
        var orchestrator = CreateOrchestrator([root], inventory, recipes);

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":300,"Quantity":1}""",
            new PlanStepExecutorRegistry([world, new NamedCraftExecutor(calls, inventory)]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["gather 100", "craft 200", "gather 100", "craft 300"], calls);
        Assert.Equal(5, inventory.GetSnapshot().GetItemCount(100).Total);
    }

    [Fact]
    public async Task Timed_FishingThatDoesNotFitWaitsForTheTimedNode()
    {
        var inventory = new MutableInventoryProvider();
        var calls = new List<StepType>();
        var world = new TimedWorld(inventory) { Windows = { [100] = [(10, 18)] }, PerWindow = 5 };
        var orchestrator = CreateOrchestrator([GatherSubOrder(100, 1), FishSubOrder(101, 20, "x")], inventory);

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":100,"Quantity":1}""",
            new PlanStepExecutorRegistry([world, new RecordingStepExecutor(StepType.Fisher, calls, inventory)]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Single(world.Runs);
        Assert.InRange(world.IdleMinutes, 9.9, 10.1);
        Assert.Equal([StepType.Fisher], calls);
    }

    [Fact]
    public async Task Timed_NoTimedNodeMeansNoScheduleAndPlanOrder()
    {
        var inventory = new MutableInventoryProvider();
        var world = new TimedWorld(inventory);
        var orchestrator = CreateOrchestrator([GatherSubOrder(101, 3), GatherSubOrder(100, 2), GatherSubOrder(102, 1)], inventory);

        var result = await orchestrator.ProcessAsync("""{"ItemId":100,"Quantity":2}""", new PlanStepExecutorRegistry([world]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal([101u, 100u, 102u], world.Runs.Select(run => run.ItemId));
        Assert.All(result.Plan.Steps, step => Assert.Null(step.GatherSchedule));
        Assert.DoesNotContain(result.Timeline, entry => entry.Phase == "GatherOrder");
    }

    [Fact]
    public async Task Timed_CancellationDuringAFillEndsTheRunAtOnce()
    {
        using var cancellation = new CancellationTokenSource();
        var inventory = new MutableInventoryProvider();
        var world = new TimedWorld(inventory) { Windows = { [100] = [(10, 18)] }, PerWindow = 2, OnRun = cancellation.Cancel };
        var orchestrator = CreateOrchestrator([GatherSubOrder(100, 2), GatherSubOrder(101, 60)], inventory);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => orchestrator.ProcessAsync(
            """{"ItemId":100,"Quantity":2}""", new PlanStepExecutorRegistry([world]), cancellation.Token));

        Assert.Equal([101u], world.Runs.Select(run => run.ItemId));
    }

    [Fact]
    public async Task Timed_AStepThatHandsBackForeverIsRunToTheEnd()
    {
        // The probe claims both are up, the engine waits every time: no endless hand-backs.
        var inventory = new MutableInventoryProvider();
        var gather = new StubbornExecutor(inventory);
        var orchestrator = CreateOrchestrator([GatherSubOrder(100, 1), GatherSubOrder(101, 1)], inventory);

        var result = await orchestrator.ProcessAsync("""{"ItemId":100,"Quantity":1}""", new PlanStepExecutorRegistry([gather]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.InRange(gather.Calls, 3, 30);
    }

    [Fact]
    public async Task Timed_FailureAfterAPartialRunStillFailsTheOrder()
    {
        var inventory = new MutableInventoryProvider();
        var world = new TimedWorld(inventory) { Windows = { [100] = [(10, 18)] }, PerWindow = 2, FailItem = 100 };
        var orchestrator = CreateOrchestrator([GatherSubOrder(101, 60), GatherSubOrder(100, 2)], inventory);

        var result = await orchestrator.ProcessAsync("""{"ItemId":100,"Quantity":2}""", new PlanStepExecutorRegistry([world]));

        Assert.False(result.Success);
        var partial = Assert.Single(result.Plan.Steps, step => step.ItemId == 101);
        Assert.Equal(StepStatus.Pending, partial.Status);
        Assert.Equal(inventory.GetSnapshot().GetItemCount(101).Total, partial.AlreadyGathered);
    }

    [Fact]
    public async Task Timed_PendingGathersArePreviewedTogether()
    {
        var inventory = new MutableInventoryProvider();
        var gather = new TogetherExecutor(inventory, expected: 3);
        var orchestrator = CreateOrchestrator([GatherSubOrder(100, 1), GatherSubOrder(101, 1), GatherSubOrder(102, 1)], inventory);

        var result = await orchestrator.ProcessAsync("""{"ItemId":100,"Quantity":1}""", new PlanStepExecutorRegistry([gather]))
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(3, gather.FirstRound);
    }

    /// <summary>Answers the first previews only once all of them have been asked.</summary>
    private sealed class TogetherExecutor(MutableInventoryProvider inventory, int expected) : IPlanStepExecutor, IGatherAvailabilityProbe
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _asked;

        public int FirstRound { get; private set; }
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Gather];

        public Task<TimeSpan?> TimeUntilAvailableAsync(PlanStep step, CancellationToken cancellationToken = default)
            => Task.FromResult<TimeSpan?>(TimeSpan.Zero);

        public async Task<GatherAvailability?> PreviewAsync(PlanStep step, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _asked) == expected)
            {
                FirstRound = expected;
                _all.TrySetResult();
            }

            await _all.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            return new GatherAvailability(TimeSpan.Zero, true, true);
        }

        public Task<PlanStepExecutionResult> ExecuteAsync(PlanStep step, CancellationToken cancellationToken = default)
        {
            inventory.Add(step.ItemId, step.Quantity);
            return Task.FromResult(PlanStepExecutionResult.Completed());
        }
    }

    private sealed class StubbornExecutor(MutableInventoryProvider inventory) : IPlanStepExecutor, IGatherAvailabilityProbe
    {
        public int Calls { get; private set; }

        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Gather];

        public Task<TimeSpan?> TimeUntilAvailableAsync(PlanStep step, CancellationToken cancellationToken = default)
            => Task.FromResult<TimeSpan?>(TimeSpan.Zero);

        public Task<GatherAvailability?> PreviewAsync(PlanStep step, CancellationToken cancellationToken = default)
            => Task.FromResult<GatherAvailability?>(new GatherAvailability(TimeSpan.Zero, false, false)
            {
                WindowEnd = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5),
            });

        public Task<PlanStepExecutionResult> ExecuteAsync(PlanStep step, CancellationToken cancellationToken = default)
        {
            Assert.True(++Calls < 100, "steps keep handing back");
            if (step.MayDefer)
                return Task.FromResult(PlanStepExecutionResult.Defer("waiting"));
            inventory.Add(step.ItemId, step.Quantity);
            return Task.FromResult(PlanStepExecutionResult.Completed());
        }
    }

    /// <summary>
    /// Gathers on a virtual clock (real time + <see cref="_offset"/>) with the adapter's own
    /// hand-back rules: 20 seconds per item, timed items give a few per window.
    /// </summary>
    private sealed class TimedWorld(MutableInventoryProvider inventory) : IPlanStepExecutor, IGatherAvailabilityProbe
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        private readonly Dictionary<(uint, int), int> _taken = [];
        private TimeSpan _offset;
        private TimeSpan _idle;

        public Dictionary<uint, (double From, double To)[]> Windows { get; } = [];
        public int PerWindow { get; init; } = 1;
        public List<string>? Calls { get; init; }
        public Action? OnRun { get; init; }
        public uint FailItem { get; init; }
        public List<(uint ItemId, int Asked, int Gained, double EndedAtMinute)> Runs { get; } = [];
        public double IdleMinutes => _idle.TotalMinutes;

        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Gather];

        private double Minute => (DateTimeOffset.UtcNow + _offset - _start).TotalMinutes;

        /// <summary>The window that still has something: (index, wait, end), or null for an always-up item.</summary>
        private (int Index, TimeSpan Wait, TimeSpan End)? Next(uint itemId)
        {
            if (!Windows.TryGetValue(itemId, out var windows))
                return null;
            for (var i = 0; i < windows.Length; i++)
            {
                if (windows[i].To <= Minute || _taken.GetValueOrDefault((itemId, i)) >= PerWindow)
                    continue;
                return (i, TimeSpan.FromMinutes(Math.Max(0, windows[i].From - Minute)), TimeSpan.FromMinutes(windows[i].To - Minute));
            }

            throw new InvalidOperationException($"item {itemId} has no window left at minute {Minute:0.0}");
        }

        public Task<TimeSpan?> TimeUntilAvailableAsync(PlanStep step, CancellationToken cancellationToken = default)
            => Task.FromResult<TimeSpan?>(Next(step.ItemId)?.Wait ?? TimeSpan.Zero);

        public Task<GatherAvailability?> PreviewAsync(PlanStep step, CancellationToken cancellationToken = default)
            => Task.FromResult<GatherAvailability?>(Next(step.ItemId) is { } next
                ? new GatherAvailability(next.Wait, true, true) { WindowEnd = DateTimeOffset.UtcNow + next.End }
                : new GatherAvailability(TimeSpan.Zero, true, true));

        public Task<PlanStepExecutionResult> ExecuteAsync(PlanStep step, CancellationToken cancellationToken = default)
        {
            Calls?.Add($"gather {step.ItemId}");
            var asked = step.Quantity - step.AlreadyGathered;
            var request = new GatherExecutionRequest(step.ItemId, asked)
            {
                MayDefer = step.MayDefer,
                OtherGatherReadyAt = step.OtherGatherReadyAt,
                Schedule = step.GatherSchedule,
            };
            // Times in the request are real; they pass on the virtual clock.
            var offsetAtStart = _offset;
            var gained = 0;
            PlanStepExecutionResult Finish(PlanStepExecutionResult result)
            {
                Runs.Add((step.ItemId, asked, gained, Minute));
                Assert.True(Runs.Count < 100, "endless run");
                OnRun?.Invoke();
                return result;
            }

            if (step.ItemId == FailItem)
                return Task.FromResult(Finish(PlanStepExecutionResult.Indeterminate("broken")));
            while (gained < asked)
            {
                var now = DateTimeOffset.UtcNow + (_offset - offsetAtStart);
                if (GatherHandBackPolicy.ShouldYield(request, GatherInterruptState.Free, now))
                    return Task.FromResult(Finish(PlanStepExecutionResult.Defer("yield")));
                if (Next(step.ItemId) is { } next)
                {
                    if (next.Wait > TimeSpan.Zero)
                    {
                        if (GatherHandBackPolicy.ShouldDefer(request, next.Wait, now))
                            return Task.FromResult(Finish(PlanStepExecutionResult.Defer("wait")));
                        _offset += next.Wait;
                        _idle += next.Wait;
                        continue;
                    }

                    _taken[(step.ItemId, next.Index)] = _taken.GetValueOrDefault((step.ItemId, next.Index)) + 1;
                }

                _offset += step.GatherSchedule?.YieldAt is { } yieldAt && yieldAt - now is var left && left > TimeSpan.Zero && left < PerItem
                    ? left
                    : PerItem;
                gained++;
                inventory.Add(step.ItemId, 1);
            }

            return Task.FromResult(Finish(PlanStepExecutionResult.Completed()));
        }
    }
}
