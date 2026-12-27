using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Crafting.Execution;
using Xunit;

namespace Ruri.Tests;

public sealed class AtomicCraftActionCoordinatorTests
{
    [Fact]
    public async Task ValidRequestDispatchesCaptureResolveStatusAndSingleSendInOrder()
    {
        var events = new List<string>();
        var gate = new FakeGate(true);
        var fixture = Fixture(gate: gate, events: events);
        fixture.Backend.SendLeaseProbe = () => gate.IsLeaseHeld;

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Sent, result.Disposition);
        Assert.Equal(["dispatch", "capture", "resolve", "status", "send"], events);
        Assert.Equal(1, fixture.Backend.SendCount);
        Assert.Equal(CraftAction.BasicSynthesis, fixture.Resolver.LastLogicalAction);
        Assert.Equal((uint)8, fixture.Resolver.LastClassJobId);
        Assert.Equal(Resolution().Action, fixture.Backend.LastStatusAction);
        Assert.Equal(Resolution().Action, fixture.Backend.LastSentAction);
        Assert.True(fixture.Backend.LeaseHeldAtSend);
        Assert.False(gate.IsLeaseHeld);
        Assert.Equal(1, gate.AcquireCount);
    }

    [Fact]
    public async Task DisabledGateShortCircuitsEveryDependency()
    {
        var fixture = Fixture(gate: new FakeGate(false, "disabled"));

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Rejected, result.Disposition);
        Assert.Contains("disabled", result.Reason!);
        Assert.Equal(0, fixture.Dispatcher.CallCount);
        Assert.Equal(0, fixture.Backend.CaptureCount);
        Assert.Equal(0, fixture.Resolver.ResolveCount);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task GateClosingInsideDispatchRejectsBeforeCapture()
    {
        var fixture = Fixture(gate: new SequenceGate(true, false));

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Rejected, result.Disposition);
        Assert.Equal(1, fixture.Dispatcher.CallCount);
        Assert.Equal(0, fixture.Backend.CaptureCount);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task GateClosingAfterStatusRejectsBeforeSend()
    {
        var fixture = Fixture(gate: new SequenceGate(true, true, false));

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Rejected, result.Disposition);
        Assert.Equal(1, fixture.Backend.StatusCount);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    [Theory]
    [InlineData("recipe")]
    [InlineData("job")]
    [InlineData("session")]
    [InlineData("revision")]
    [InlineData("step")]
    [InlineData("condition")]
    [InlineData("cp")]
    [InlineData("previous")]
    [InlineData("state-fingerprint")]
    public async Task FreshContextMismatchRejectsBeforeResolution(string field)
    {
        var snapshot = Snapshot();
        snapshot = field switch
        {
            "recipe" => snapshot with { RecipeId = 2 },
            "job" => snapshot with { ClassJobId = 9 },
            "session" => snapshot with { SessionId = 12 },
            "revision" => snapshot with { Revision = 8 },
            "step" => snapshot with { Step = snapshot.Step! with { Index = 4 } },
            "condition" => snapshot with
            {
                Step = snapshot.Step! with { Condition = CraftCondition.Excellent },
            },
            "cp" => snapshot with { Step = snapshot.Step! with { RemainingCP = 119 } },
            "previous" => snapshot with
            {
                Step = snapshot.Step! with { PreviousAction = CraftAction.Observe },
            },
            "state-fingerprint" => snapshot with
            {
                Step = snapshot.Step! with { Quality = 201 },
            },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        var fixture = Fixture(snapshot: snapshot);

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Rejected, result.Disposition);
        Assert.Equal(0, fixture.Resolver.ResolveCount);
        Assert.Equal(0, fixture.Backend.StatusCount);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("preparing")]
    [InlineData("idle")]
    [InlineData("terminal")]
    [InlineData("executing")]
    [InlineData("occupied")]
    [InlineData("not-executable")]
    [InlineData("resources")]
    [InlineData("history")]
    [InlineData("bounds")]
    [InlineData("session")]
    [InlineData("complete-progress")]
    [InlineData("zero-durability")]
    public async Task UnsafeFreshSnapshotRejectsBeforeResolution(string state)
    {
        var snapshot = Snapshot();
        snapshot = state switch
        {
            "unavailable" => CraftSnapshot.Unavailable("read failed", snapshot.Revision),
            "preparing" => snapshot with { IsPreparingToCraft = true },
            "idle" => snapshot with { IsCrafting = false },
            "terminal" => snapshot with { IsCrafting = false, IsComplete = true },
            "executing" => snapshot with { IsActionExecuting = true },
            "occupied" => snapshot with { IsOccupied = true },
            "not-executable" => snapshot with { CanExecuteAction = false },
            "resources" => snapshot with { HasCompleteActionResourceState = false },
            "history" => snapshot with { HasObservedPreviousAction = false },
            "bounds" => snapshot with
            {
                Step = snapshot.Step! with { RemainingCP = 401 },
            },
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
        var fixture = Fixture(snapshot: snapshot);

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Rejected, result.Disposition);
        Assert.Equal(0, fixture.Resolver.ResolveCount);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    [Theory]
    [InlineData("fingerprint")]
    [InlineData("level")]
    [InlineData("action")]
    [InlineData("condition")]
    [InlineData("previous")]
    [InlineData("session")]
    [InlineData("state-fingerprint")]
    public async Task InvalidRequestMetadataRejectsBeforeResolution(string field)
    {
        var request = field switch
        {
            "fingerprint" => Request() with { ExpectedMappingFingerprint = "" },
            "level" => Request() with { PlayerClassJobLevel = 0 },
            "action" => Request() with { Action = CraftAction.None },
            "condition" => Request() with { ExpectedCondition = (CraftCondition)99 },
            "previous" => Request() with { ExpectedPreviousAction = (CraftAction)9999 },
            "session" => Request() with { ExpectedSessionId = 0 },
            "state-fingerprint" => Request() with { ExpectedActionStateFingerprint = "" },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        var fixture = Fixture();

        var result = await fixture.Coordinator.ExecuteAsync(request);

        Assert.Equal(CraftActionDisposition.Rejected, result.Disposition);
        Assert.Equal(0, fixture.Resolver.ResolveCount);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task MappingFingerprintChangeRejectsBeforeStatusCheck()
    {
        var resolver = new FakeResolver
        {
            Resolution = Resolution() with { MappingFingerprint = "map-v2" },
        };
        var fixture = Fixture(resolver: resolver);

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Rejected, result.Disposition);
        Assert.Contains("对照表在规划后发生了变化", result.Reason!, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Backend.StatusCount);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task MissingMappingRejectsBeforeStatusCheck()
    {
        var resolver = new FakeResolver { CanResolve = false };
        var fixture = Fixture(resolver: resolver);

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Rejected, result.Disposition);
        Assert.Equal(1, resolver.ResolveCount);
        Assert.Equal(0, fixture.Backend.StatusCount);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("level")]
    [InlineData("kind")]
    [InlineData("wrong-kind")]
    [InlineData("resource")]
    [InlineData("craft-resource")]
    [InlineData("cp-cost")]
    [InlineData("untyped-cost")]
    public async Task InvalidResolvedMetadataRejectsBeforeStatusCheck(string field)
    {
        var action = Resolution().Action;
        action = field switch
        {
            "id" => action with { ActionId = 0 },
            "level" => action with { ClassJobLevel = 101 },
            "kind" => action with { Kind = (GameCraftActionKind)99 },
            "wrong-kind" => action with { Kind = GameCraftActionKind.Action },
            "resource" => action with { ResourceCostType = (GameCraftActionResourceType)99 },
            "craft-resource" => action with
            {
                ResourceCostType = GameCraftActionResourceType.None,
            },
            "cp-cost" => action with { ResourceCostValue = 121 },
            "untyped-cost" => action with
            {
                Kind = GameCraftActionKind.Action,
                ResourceCostType = GameCraftActionResourceType.None,
                ResourceCostValue = 10,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        var fixture = Fixture(resolver: new FakeResolver
        {
            Resolution = new ResolvedCraftActionSnapshot("map-v1", action),
        });

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Rejected, result.Disposition);
        Assert.Equal(0, fixture.Backend.StatusCount);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task NonzeroActionStatusRejectsWithoutSend()
    {
        var fixture = Fixture();
        fixture.Backend.Status = 7;

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Rejected, result.Disposition);
        Assert.Contains("状态码 7", result.Reason!);
        Assert.Equal(1, fixture.Backend.StatusCount);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task StatusExceptionRejectsWithoutSend()
    {
        var fixture = Fixture();
        fixture.Backend.StatusException = new InvalidOperationException("status failed");

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Rejected, result.Disposition);
        Assert.Contains("发送技能前", result.Reason!, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task SendFalseIsIndeterminateAndNeverRetried()
    {
        var fixture = Fixture();
        fixture.Backend.SendResult = false;

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Indeterminate, result.Disposition);
        Assert.Equal(1, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task SendExceptionIsIndeterminateAndNeverRetried()
    {
        var fixture = Fixture();
        fixture.Backend.SendException = new InvalidOperationException("send failed");

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Indeterminate, result.Disposition);
        Assert.Contains("InvalidOperationException", result.Reason!);
        Assert.Equal(1, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task DispatcherFailureBeforeCallbackIsRejectedWithoutSend()
    {
        var dispatcher = new FakeDispatcher { ThrowBeforeCallback = true };
        var fixture = Fixture(dispatcher: dispatcher);

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Rejected, result.Disposition);
        Assert.Equal(0, fixture.Backend.CaptureCount);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task LostDispatcherResultAfterSendIsIndeterminate()
    {
        var dispatcher = new FakeDispatcher { LoseResultAfterCallback = true };
        var fixture = Fixture(dispatcher: dispatcher);

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Indeterminate, result.Disposition);
        Assert.Contains("结果丢失", result.Reason!, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task DuplicateDispatcherCallbackCannotSendTwice()
    {
        var dispatcher = new FakeDispatcher { InvokeCallbackTwice = true };
        var fixture = Fixture(dispatcher: dispatcher);

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Indeterminate, result.Disposition);
        Assert.Contains("重复", result.Reason!, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task ParallelDispatcherCallbacksCannotSendTwice()
    {
        var fixture = Fixture(dispatcher: new ParallelCallbackDispatcher());

        var result = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Contains(result.Disposition, new[]
        {
            CraftActionDisposition.Sent,
            CraftActionDisposition.Indeterminate,
        });
        Assert.Equal(1, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task SentStateCannotBeSubmittedAgain()
    {
        var fixture = Fixture();

        var first = await fixture.Coordinator.ExecuteAsync(Request());
        var second = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Sent, first.Disposition);
        Assert.Equal(CraftActionDisposition.Rejected, second.Disposition);
        Assert.Contains("已经发过技能", second.Reason!, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Dispatcher.CallCount);
        Assert.Equal(1, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task IndeterminateStateCannotBeSubmittedAgain()
    {
        var fixture = Fixture();
        fixture.Backend.SendResult = false;

        var first = await fixture.Coordinator.ExecuteAsync(Request());
        var second = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Indeterminate, first.Disposition);
        Assert.Equal(CraftActionDisposition.Rejected, second.Disposition);
        Assert.Contains("已经发过技能", second.Reason!, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Dispatcher.CallCount);
        Assert.Equal(1, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task IndeterminateStateCannotBeResubmittedWithNewRevisionInSameSessionStep()
    {
        var fixture = Fixture();
        fixture.Backend.SendResult = false;

        var first = await fixture.Coordinator.ExecuteAsync(Request());
        fixture.Backend.Snapshot = Snapshot() with { Revision = 8 };
        var second = await fixture.Coordinator.ExecuteAsync(
            Request() with { ExpectedRevision = 8 });

        Assert.Equal(CraftActionDisposition.Indeterminate, first.Disposition);
        Assert.Equal(CraftActionDisposition.Rejected, second.Disposition);
        Assert.Contains("已经发过技能", second.Reason!, StringComparison.Ordinal);
        Assert.Equal(1, fixture.Dispatcher.CallCount);
        Assert.Equal(1, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task SameRecipeAndStepCanSendAgainInNewObservedSession()
    {
        var fixture = Fixture();

        var first = await fixture.Coordinator.ExecuteAsync(Request());
        fixture.Backend.Snapshot = Snapshot() with { SessionId = 12, Revision = 8 };
        var second = await fixture.Coordinator.ExecuteAsync(Request() with
        {
            ExpectedSessionId = 12,
            ExpectedRevision = 8,
        });

        Assert.Equal(CraftActionDisposition.Sent, first.Disposition);
        Assert.Equal(CraftActionDisposition.Sent, second.Disposition);
        Assert.Equal(2, fixture.Dispatcher.CallCount);
        Assert.Equal(2, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task ConfirmedActionStateChangeCanSendAgainAtSameSessionStep()
    {
        var fixture = Fixture();

        var first = await fixture.Coordinator.ExecuteAsync(Request());
        var changedStep = Snapshot().Step! with
        {
            RemainingCP = 119,
            PreviousAction = CraftAction.BasicSynthesis,
            HeartAndSoulAvailable = false,
            HasHeartAndSoul = true,
        };
        fixture.Backend.Snapshot = Snapshot() with
        {
            Revision = 8,
            Step = changedStep,
        };
        var second = await fixture.Coordinator.ExecuteAsync(Request() with
        {
            ExpectedRevision = 8,
            ExpectedRemainingCP = 119,
            ExpectedPreviousAction = CraftAction.BasicSynthesis,
            ExpectedActionStateFingerprint = CraftActionStateFingerprint.Compute(changedStep),
        });

        Assert.Equal(CraftActionDisposition.Sent, first.Disposition);
        Assert.Equal(CraftActionDisposition.Sent, second.Disposition);
        Assert.Equal(2, fixture.Dispatcher.CallCount);
        Assert.Equal(2, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task RejectionBeforeSendReleasesStateForLaterSubmission()
    {
        var fixture = Fixture();
        fixture.Backend.Status = 7;

        var first = await fixture.Coordinator.ExecuteAsync(Request());
        fixture.Backend.Status = 0;
        var second = await fixture.Coordinator.ExecuteAsync(Request());

        Assert.Equal(CraftActionDisposition.Rejected, first.Disposition);
        Assert.Equal(CraftActionDisposition.Sent, second.Disposition);
        Assert.Equal(2, fixture.Dispatcher.CallCount);
        Assert.Equal(2, fixture.Backend.StatusCount);
        Assert.Equal(1, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task ConcurrentSubmissionOfSameStateIsRejectedWhileFirstIsInFlight()
    {
        var dispatcher = new BlockingDispatcher();
        var fixture = Fixture(dispatcher: dispatcher);

        var firstTask = fixture.Coordinator.ExecuteAsync(Request());
        await dispatcher.WaitUntilEnteredAsync();
        var second = await fixture.Coordinator.ExecuteAsync(Request());
        dispatcher.Release();
        var first = await firstTask;

        Assert.Equal(CraftActionDisposition.Sent, first.Disposition);
        Assert.Equal(CraftActionDisposition.Rejected, second.Disposition);
        Assert.Contains("在发送中", second.Reason!, StringComparison.Ordinal);
        Assert.Equal(1, dispatcher.CallCount);
        Assert.Equal(1, fixture.Backend.SendCount);
    }

    [Fact]
    public async Task SendLeasePreventsGateDisableFromInterleavingWithPrimitive()
    {
        var gate = new BlockingDisableGate();
        var sendEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseSend = new ManualResetEventSlim();
        var backend = new FakeBackend
        {
            Snapshot = Snapshot(),
            SendEntered = sendEntered,
            SendBlocker = releaseSend,
            SendLeaseProbe = gate.IsLeaseHeldByCurrentThread,
        };
        var fixture = Fixture(
            gate: gate,
            dispatcher: new TaskRunDispatcher(),
            backend: backend);

        var executeTask = fixture.Coordinator.ExecuteAsync(Request());
        await sendEntered.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var disableTask = Task.Run(gate.Disable);
        await Task.Delay(25);

        Assert.False(disableTask.IsCompleted);
        releaseSend.Set();
        var result = await executeTask;
        await disableTask;

        Assert.Equal(CraftActionDisposition.Sent, result.Disposition);
        Assert.True(backend.LeaseHeldAtSend);
        Assert.False(gate.IsEnabled);
        Assert.Equal(1, backend.SendCount);
    }

    [Fact]
    public async Task CancellationBeforeDispatchThrowsWithoutTouchingDependencies()
    {
        var fixture = Fixture();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Coordinator.ExecuteAsync(Request(), cts.Token));

        Assert.Equal(0, fixture.Dispatcher.CallCount);
        Assert.Equal(0, fixture.Backend.CaptureCount);
        Assert.Equal(0, fixture.Backend.SendCount);
    }

    private static TestFixture Fixture(
        ILiveCraftExecutionGate? gate = null,
        ICountingDispatcher? dispatcher = null,
        FakeBackend? backend = null,
        FakeResolver? resolver = null,
        CraftSnapshot? snapshot = null,
        List<string>? events = null)
    {
        events ??= [];
        dispatcher ??= new FakeDispatcher(events);
        backend ??= new FakeBackend(events) { Snapshot = snapshot ?? Snapshot() };
        resolver ??= new FakeResolver(events);
        gate ??= new FakeGate(true);
        return new TestFixture(
            new AtomicCraftActionCoordinator(gate, dispatcher, backend, resolver),
            dispatcher,
            backend,
            resolver);
    }

    private static CraftActionRequest Request() => new(
        CraftAction.BasicSynthesis,
        1,
        8,
        11,
        7,
        3,
        CraftCondition.Good,
        120,
        CraftAction.BasicTouch,
        100,
        CraftActionStateFingerprint.Compute(Snapshot().Step!),
        "map-v1");

    private static CraftSnapshot Snapshot() => new()
    {
        IsAvailable = true,
        IsCrafting = true,
        CanExecuteAction = true,
        RecipeId = 1,
        ClassJobId = 8,
        SessionId = 11,
        Revision = 7,
        Bounds = new CraftObservationBounds
        {
            MaxDurability = 40,
            MaxProgress = 100,
            MaxQuality = 1000,
            MaxCP = 400,
        },
        HasObservedPreviousAction = true,
        HasCompleteActionResourceState = true,
        Step = new StepState
        {
            Index = 3,
            Durability = 30,
            Progress = 25,
            Quality = 200,
            RemainingCP = 120,
            Condition = CraftCondition.Good,
            PreviousAction = CraftAction.BasicTouch,
        },
    };

    private static ResolvedCraftActionSnapshot Resolution() => new(
        "map-v1",
        new ResolvedCraftAction(
            100001,
            GameCraftActionKind.CraftAction,
            1,
            GameCraftActionResourceType.CraftingPoints,
            0));

    private sealed record TestFixture(
        AtomicCraftActionCoordinator Coordinator,
        ICountingDispatcher Dispatcher,
        FakeBackend Backend,
        FakeResolver Resolver);

    private sealed class FakeGate : ILiveCraftExecutionGate
    {
        private int _activeLeases;
        private int _acquireCount;

        public FakeGate(bool enabled, string? reason = null)
        {
            IsEnabled = enabled;
            DisabledReason = reason;
        }

        public bool IsEnabled { get; }
        public string? DisabledReason { get; }
        public bool IsLeaseHeld => Volatile.Read(ref _activeLeases) > 0;
        public int AcquireCount => Volatile.Read(ref _acquireCount);

        public bool TryAcquireSendLease(out ILiveCraftExecutionLease? lease)
        {
            if (!IsEnabled)
            {
                lease = null;
                return false;
            }

            Interlocked.Increment(ref _acquireCount);
            Interlocked.Increment(ref _activeLeases);
            lease = new CallbackLease(() => Interlocked.Decrement(ref _activeLeases));
            return true;
        }
    }

    private sealed class SequenceGate : ILiveCraftExecutionGate
    {
        private readonly Queue<bool> _values;

        public SequenceGate(params bool[] values) => _values = new Queue<bool>(values);

        public bool IsEnabled => _values.Count > 0 && _values.Dequeue();
        public string? DisabledReason => "disabled during dispatch";

        public bool TryAcquireSendLease(out ILiveCraftExecutionLease? lease)
        {
            if (!IsEnabled)
            {
                lease = null;
                return false;
            }

            lease = new CallbackLease(null);
            return true;
        }
    }

    private sealed class BlockingDisableGate : ILiveCraftExecutionGate
    {
        private readonly object _sync = new();
        private bool _enabled = true;

        public bool IsEnabled
        {
            get
            {
                lock (_sync)
                    return _enabled;
            }
        }

        public string? DisabledReason => "disabled concurrently";

        public bool TryAcquireSendLease(out ILiveCraftExecutionLease? lease)
        {
            Monitor.Enter(_sync);
            if (!_enabled)
            {
                Monitor.Exit(_sync);
                lease = null;
                return false;
            }

            lease = new CallbackLease(() => Monitor.Exit(_sync));
            return true;
        }

        public bool IsLeaseHeldByCurrentThread() => Monitor.IsEntered(_sync);

        public void Disable()
        {
            lock (_sync)
                _enabled = false;
        }
    }

    private sealed class CallbackLease(Action? onDispose) : ILiveCraftExecutionLease
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }

    private interface ICountingDispatcher : ICraftActionExecutionDispatcher
    {
        int CallCount { get; }
    }

    private sealed class FakeDispatcher : ICountingDispatcher
    {
        private readonly List<string> _events;

        public FakeDispatcher(List<string>? events = null) => _events = events ?? [];

        public bool ThrowBeforeCallback { get; init; }
        public bool LoseResultAfterCallback { get; init; }
        public bool InvokeCallbackTwice { get; init; }
        public int CallCount { get; private set; }

        public Task<T> InvokeAsync<T>(Func<T> operation, CancellationToken ct = default)
        {
            CallCount++;
            _events.Add("dispatch");
            ct.ThrowIfCancellationRequested();
            if (ThrowBeforeCallback)
                throw new InvalidOperationException("dispatch failed");

            var result = operation();
            if (InvokeCallbackTwice)
                result = operation();
            if (LoseResultAfterCallback)
                throw new InvalidOperationException("result lost");
            return Task.FromResult(result);
        }
    }

    private sealed class BlockingDispatcher : ICountingDispatcher
    {
        private readonly TaskCompletionSource _entered = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public int CallCount { get; private set; }

        public async Task<T> InvokeAsync<T>(Func<T> operation, CancellationToken ct = default)
        {
            CallCount++;
            _entered.TrySetResult();
            await _release.Task.WaitAsync(ct);
            return operation();
        }

        public Task WaitUntilEnteredAsync() => _entered.Task;

        public void Release() => _release.TrySetResult();
    }

    private sealed class TaskRunDispatcher : ICountingDispatcher
    {
        public int CallCount { get; private set; }

        public Task<T> InvokeAsync<T>(Func<T> operation, CancellationToken ct = default)
        {
            CallCount++;
            return Task.Run(operation, ct);
        }
    }

    private sealed class ParallelCallbackDispatcher : ICountingDispatcher
    {
        public int CallCount { get; private set; }

        public async Task<T> InvokeAsync<T>(Func<T> operation, CancellationToken ct = default)
        {
            CallCount++;
            var results = await Task.WhenAll(
                Task.Run(operation, ct),
                Task.Run(operation, ct));
            return results[0];
        }
    }

    private sealed class FakeBackend : ICraftActionExecutionBackend
    {
        private readonly List<string> _events;

        public FakeBackend(List<string>? events = null) => _events = events ?? [];

        public CraftSnapshot Snapshot { get; set; } = CraftSnapshot.Unavailable("not configured");
        public uint Status { get; set; }
        public bool SendResult { get; set; } = true;
        public Exception? StatusException { get; set; }
        public Exception? SendException { get; set; }
        public int CaptureCount { get; private set; }
        public int StatusCount { get; private set; }
        public int SendCount { get; private set; }
        public ResolvedCraftAction? LastStatusAction { get; private set; }
        public ResolvedCraftAction? LastSentAction { get; private set; }
        public Func<bool>? SendLeaseProbe { get; set; }
        public bool? LeaseHeldAtSend { get; private set; }
        public TaskCompletionSource? SendEntered { get; set; }
        public ManualResetEventSlim? SendBlocker { get; set; }

        public CraftSnapshot CaptureCurrentState()
        {
            lock (_events)
            {
                CaptureCount++;
                _events.Add("capture");
            }
            return Snapshot;
        }

        public uint GetActionStatus(ResolvedCraftAction action)
        {
            lock (_events)
            {
                LastStatusAction = action;
                StatusCount++;
                _events.Add("status");
            }
            if (StatusException != null)
                throw StatusException;
            return Status;
        }

        public bool TrySend(ResolvedCraftAction action)
        {
            lock (_events)
            {
                LastSentAction = action;
                LeaseHeldAtSend = SendLeaseProbe?.Invoke();
                SendCount++;
                _events.Add("send");
            }
            SendEntered?.TrySetResult();
            SendBlocker?.Wait();
            if (SendException != null)
                throw SendException;
            return SendResult;
        }
    }

    private sealed class FakeResolver : ICraftActionResolver
    {
        private readonly List<string> _events;

        public FakeResolver(List<string>? events = null) => _events = events ?? [];

        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public int SupportedLogicalActionCount => 1;
        public string? MappingFingerprint => Resolution.MappingFingerprint;
        public bool CanResolve { get; init; } = true;
        public ResolvedCraftActionSnapshot Resolution { get; init; }
            = AtomicCraftActionCoordinatorTests.Resolution();
        public int ResolveCount { get; private set; }
        public CraftAction? LastLogicalAction { get; private set; }
        public uint? LastClassJobId { get; private set; }

        public bool TryResolve(
            CraftAction action,
            uint classJobId,
            out ResolvedCraftAction resolved)
        {
            _ = action;
            _ = classJobId;
            resolved = Resolution.Action;
            return CanResolve;
        }

        public bool TryResolveWithFingerprint(
            CraftAction action,
            uint classJobId,
            out ResolvedCraftActionSnapshot snapshot)
        {
            lock (_events)
            {
                LastLogicalAction = action;
                LastClassJobId = classJobId;
                ResolveCount++;
                _events.Add("resolve");
            }
            snapshot = Resolution;
            return CanResolve;
        }

        public bool TryResolveLogical(uint actionId, out CraftAction action)
        {
            _ = actionId;
            action = CraftAction.BasicSynthesis;
            return true;
        }
    }
}
