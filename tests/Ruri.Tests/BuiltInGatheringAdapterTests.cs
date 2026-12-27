using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class BuiltInGatheringAdapterTests
{
    private const uint ItemId = 5111;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Probe_ReadyEngine_IsAvailableAndIdle()
    {
        using var harness = new Harness();

        var status = await harness.Adapter.ProbeAsync().WaitAsync(TestTimeout);

        Assert.True(status.IsAvailable);
        Assert.False(status.IsBusy);
        Assert.Contains("GatherBuddyReborn", status.Version, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Probe_EngineCreationFailure_IsUnavailable()
    {
        using var harness = new Harness();
        harness.Engine.CreateError = "采集引擎初始化失败：boom";

        var status = await harness.Adapter.ProbeAsync().WaitAsync(TestTimeout);

        Assert.False(status.IsAvailable);
        Assert.Contains("boom", status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Probe_WithoutVnavmesh_IsUnavailable()
    {
        using var harness = new Harness();
        harness.Engine.NavigationAvailable = false;

        var status = await harness.Adapter.ProbeAsync().WaitAsync(TestTimeout);

        Assert.False(status.IsAvailable);
        Assert.Contains("vnavmesh", status.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Probe_ExternalGatherBuddyRunning_IsBusy()
    {
        using var harness = new Harness();
        harness.ExternalRunning = true;

        var status = await harness.Adapter.ProbeAsync().WaitAsync(TestTimeout);

        Assert.True(status.IsAvailable);
        Assert.True(status.IsBusy);
    }

    [Fact]
    public async Task Execute_WaitsUntilTheEngineLeftTheDuty()
    {
        using var harness = new Harness();
        harness.Engine.LeavesDutyBeforeEnding = true;

        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 5) { ReturnWhenDone = false });
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);
        harness.Inventory.Set(ItemId, 5);
        await Task.Delay(150);
        // Stopped now, the player would be left inside the Diadem.
        Assert.True(harness.Engine.IsEnabled);
        Assert.False(run.IsCompleted);

        harness.Engine.LeavesDutyBeforeEnding = false;
        Assert.Equal(ExternalRunDisposition.Completed, (await run.WaitAsync(TestTimeout)).Disposition);
    }

    [Fact]
    public async Task Execute_AlternativesCountTogether()
    {
        using var harness = new Harness(initialInventory: 3);
        harness.Inventory.Set(ItemId + 1, 4);

        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 5) { AlternativeItemIds = [ItemId + 1], StayInDuty = true });
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);
        Assert.Equal([ItemId + 1], harness.Engine.LastOptions!.AlternativeItemIds);
        Assert.True(harness.Engine.LastOptions.StayInDuty);
        harness.Inventory.Set(ItemId + 1, 7);
        await Task.Delay(100);
        Assert.False(run.IsCompleted);
        harness.Inventory.Set(ItemId, 5);

        var result = await run.WaitAsync(TestTimeout);
        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Contains("12/12", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_CompletesOnInventoryAndStopsEngine()
    {
        using var harness = new Harness(initialInventory: 3);

        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 5) { Collectable = true, MinimumCollectability = 600 });
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);
        Assert.Equal((ItemId, 5, 600), harness.Engine.LastStart);
        harness.Inventory.Set(ItemId, 8);

        var result = await run.WaitAsync(TestTimeout);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Contains("8/8", result.Detail, StringComparison.Ordinal);
        Assert.False(harness.Engine.IsEnabled);
        Assert.True(harness.Engine.StopCount >= 1);
    }

    [Fact]
    public async Task Execute_InventorySuccessReturnsToConfiguredDestination()
    {
        using var harness = new Harness(initialInventory: 0, returnDestination: GatherCompletionDestination.Inn);

        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 2));
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);
        harness.Inventory.Set(ItemId, 2);

        var result = await run.WaitAsync(TestTimeout);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(1, harness.ReturnCalls);
        Assert.Equal(GatherCompletionDestination.Inn, harness.LastReturnDestination);
    }

    [Fact]
    public async Task Execute_EngineStopsBelowTarget_IsIndeterminateWithEngineReason()
    {
        using var harness = new Harness(initialInventory: 1);

        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 5));
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);
        harness.Engine.StopOnItsOwn("背包物品已满");

        var result = await run.WaitAsync(TestTimeout);

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Contains("背包物品已满", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_EngineStopsInSameTickAsLastItem_IsCompleted()
    {
        using var harness = new Harness(initialInventory: 1);
        harness.InventoryLagsEngineStop = true;

        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 2));
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);
        harness.Engine.StopOnItsOwn(null);
        harness.PendingInventory = 3;

        var result = await run.WaitAsync(TestTimeout);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
    }

    [Fact]
    public async Task Execute_EngineRefusesToStart_IsRejected()
    {
        using var harness = new Harness();
        harness.Engine.StartRefusal = "鉴别力不足";

        var result = await harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 1)).WaitAsync(TestTimeout);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("鉴别力不足", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_FishingRequest_IsRejectedWithoutTouchingEngine()
    {
        using var harness = new Harness();

        var result = await harness.Adapter.ExecuteGatherAsync(
                new GatherExecutionRequest(ItemId, 1) { GatheringKind = GatheringSourceKind.Fisher })
            .WaitAsync(TestTimeout);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(0, harness.Engine.StartCount);
    }

    [Fact]
    public async Task Execute_ExternalGatherBuddyRunning_IsRejected()
    {
        using var harness = new Harness();
        harness.ExternalRunning = true;

        var result = await harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 1)).WaitAsync(TestTimeout);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(0, harness.Engine.StartCount);
    }

    [Fact]
    public async Task Execute_PartlyGatheredTimedItem_IsHandedBackWhenOtherGatheringIsReady()
    {
        using var harness = new Harness();

        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 5)
        {
            MayDefer = true,
            OtherGatherReadyAt = DateTimeOffset.UtcNow,
            Schedule = new GatherSchedule { DeferThreshold = TimeSpan.FromMinutes(4) },
        });
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);
        harness.Inventory.Set(ItemId, 3);
        harness.Engine.Wait = TimeSpan.FromMinutes(3);
        harness.Engine.IsWaiting = true;
        await Task.Delay(100);
        Assert.False(run.IsCompleted);

        harness.Engine.Wait = TimeSpan.FromMinutes(35);
        var result = await run.WaitAsync(TestTimeout);

        Assert.True(result.Deferred);
        Assert.False(harness.Engine.IsEnabled);
        Assert.Equal(0, harness.ReturnCalls);
    }

    [Fact]
    public async Task Execute_TimedNodeThatNeverAppeared_IsHandedBackWithTheReason()
    {
        using var harness = new Harness();
        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 2) { MayDefer = true });
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);
        harness.Engine.Wait = TimeSpan.FromMinutes(29);
        harness.Engine.UnavailableReason = "限时采集点没有出现";
        harness.Engine.IsWaiting = true;

        var result = await run.WaitAsync(TestTimeout);
        Assert.True(result.Deferred);
        Assert.StartsWith("限时采集点没有出现", result.Detail);
    }

    [Fact]
    public async Task Execute_TimedNodeThatNeverAppeared_StopsWhenNothingElseIsQueued()
    {
        using var harness = new Harness();
        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 2));
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);
        harness.Engine.Wait = TimeSpan.FromMinutes(5);
        harness.Engine.UnavailableReason = "限时采集点没有出现";
        harness.Engine.IsWaiting = true;
        await Task.Delay(100);
        Assert.False(run.IsCompleted); // a short wait for the next node is still sat out

        harness.Engine.Wait = TimeSpan.FromMinutes(29);
        var result = await run.WaitAsync(TestTimeout);
        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Contains("限时采集点没有出现，下次出现还要 29 分钟", result.Detail);
        Assert.False(harness.Engine.IsEnabled);
    }

    [Fact]
    public async Task Execute_WaitInsideARoutine_IsNotHandedBack()
    {
        using var harness = new Harness();
        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 5) { MayDefer = true });
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);
        harness.Engine.Wait = TimeSpan.FromMinutes(35);
        harness.Engine.InterruptState = GatherInterruptState.Busy;
        harness.Engine.IsWaiting = true;
        await Task.Delay(100);
        Assert.False(run.IsCompleted);

        harness.Inventory.Set(ItemId, 5);
        Assert.Equal(ExternalRunDisposition.Completed, (await run.WaitAsync(TestTimeout)).Disposition);
    }

    [Fact]
    public async Task Execute_TimeLimit_StopsBetweenNodesWithWhatItHas()
    {
        using var harness = new Harness(returnDestination: GatherCompletionDestination.Inn);

        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 50)
        {
            Schedule = new GatherSchedule { YieldAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1), WaitingForItemId = 9 },
        });
        harness.Engine.InterruptState = GatherInterruptState.AtNode;
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);
        harness.Inventory.Set(ItemId, 7);
        await Task.Delay(100);
        Assert.False(run.IsCompleted);

        harness.Engine.InterruptState = GatherInterruptState.Free;
        var result = await run.WaitAsync(TestTimeout);

        Assert.True(result.Deferred);
        Assert.Contains("7/50", result.Detail, StringComparison.Ordinal);
        Assert.False(harness.Engine.IsEnabled);
        Assert.Equal(0, harness.ReturnCalls);
    }

    [Fact]
    public async Task Execute_CancelDuringATimeLimitedRun_IsCancelledNotHandedBack()
    {
        using var harness = new Harness();
        using var cancellation = new System.Threading.CancellationTokenSource();
        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 50)
        {
            Schedule = new GatherSchedule { YieldAt = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(5) },
        }, cancellation.Token);
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);
        cancellation.Cancel();

        var result = await run.WaitAsync(TestTimeout);

        Assert.Equal(ExternalRunDisposition.Cancelled, result.Disposition);
        Assert.False(result.Deferred);
        Assert.False(harness.Engine.IsEnabled);
    }

    [Fact]
    public async Task Stop_CancelsRunAndStopsEngine()
    {
        using var harness = new Harness();

        var run = harness.Adapter.ExecuteGatherAsync(new GatherExecutionRequest(ItemId, 5));
        await harness.Engine.Started.Task.WaitAsync(TestTimeout);

        var stop = await harness.Adapter.StopAsync().WaitAsync(TestTimeout);
        var result = await run.WaitAsync(TestTimeout);

        Assert.Equal(ExternalRunDisposition.Cancelled, stop.Disposition);
        Assert.Equal(ExternalRunDisposition.Cancelled, result.Disposition);
        Assert.False(harness.Engine.IsEnabled);
    }

    [Fact]
    public async Task Stop_WithoutOwnedRun_IsRejected()
    {
        using var harness = new Harness();

        var stop = await harness.Adapter.StopAsync().WaitAsync(TestTimeout);

        Assert.Equal(ExternalRunDisposition.Rejected, stop.Disposition);
    }

    [Fact]
    public async Task Previews_AskedTogetherAreAnsweredInOneFrameworkRun()
    {
        using var harness = new Harness();
        harness.Engine.Wait = TimeSpan.FromMinutes(3);
        var pause = harness.Framework.PauseNextRun();
        // A second run would hang here instead of being answered by the first.
        harness.Framework.BlockNextRunUntilCancelled();

        var first = harness.Adapter.PreviewGatherAsync(1);
        await pause.Entered.Task.WaitAsync(TestTimeout);
        var asked = new[] { first, harness.Adapter.PreviewGatherAsync(2), harness.Adapter.PreviewGatherAsync(1), harness.Adapter.PreviewGatherAsync(3) };
        using var cancelled = new CancellationTokenSource();
        var left = harness.Adapter.PreviewGatherAsync(4, cancelled.Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => left);
        Assert.All(asked, task => Assert.False(task.IsCompleted));
        pause.Release.TrySetResult();

        var answers = await Task.WhenAll(asked).WaitAsync(TestTimeout);
        Assert.All(answers, answer => Assert.Equal(TimeSpan.FromMinutes(3), answer?.Wait));
    }

    [Fact]
    public async Task Previews_AFailingItemOnlyFailsItself()
    {
        using var harness = new Harness();
        harness.Engine.Wait = TimeSpan.Zero;
        harness.Engine.FailingPreview = 2;
        var pause = harness.Framework.PauseNextRun();
        var good = harness.Adapter.PreviewGatherAsync(1);
        var bad = harness.Adapter.PreviewGatherAsync(2);
        pause.Release.TrySetResult();

        Assert.NotNull(await good.WaitAsync(TestTimeout));
        await Assert.ThrowsAsync<InvalidOperationException>(() => bad.WaitAsync(TestTimeout));
        Assert.NotNull(await harness.Adapter.PreviewGatherAsync(1).WaitAsync(TestTimeout));
    }

    [Fact]
    public void Dispose_DisposesEngine()
    {
        var harness = new Harness();
        harness.Dispose();
        Assert.True(harness.Engine.Disposed);
    }

    private sealed class Harness : IDisposable
    {
        public Harness(int initialInventory = 0, GatherCompletionDestination returnDestination = GatherCompletionDestination.None)
        {
            Inventory = new FakeInventory(this);
            Inventory.Set(ItemId, initialInventory);
            Adapter = new BuiltInGatheringAdapter(
                Framework,
                Inventory,
                new NullPluginLog(),
                Engine,
                () => ExternalRunning,
                TimeSpan.FromMilliseconds(10),
                () => returnDestination,
                (destination, _) =>
                {
                    ReturnCalls++;
                    LastReturnDestination = destination;
                    return Task.FromResult(LifestreamReturnResult.Completed("已返回旅馆。"));
                });
        }

        public FakeFramework Framework { get; } = new();
        public FakeEngine Engine { get; } = new();
        public FakeInventory Inventory { get; }
        public BuiltInGatheringAdapter Adapter { get; }
        public bool ExternalRunning { get; set; }
        public int ReturnCalls { get; private set; }
        public GatherCompletionDestination? LastReturnDestination { get; private set; }

        /// <summary>Simulates the inventory update landing one poll after the engine stop.</summary>
        public bool InventoryLagsEngineStop { get; set; }
        public int? PendingInventory { get; set; }

        public void Dispose() => Adapter.Dispose();
    }

    private sealed class FakeInventory(Harness harness) : IInventoryProvider
    {
        private readonly Dictionary<uint, (int Total, int Hq)> _items = [];
        private bool _servedStaleOnce;

        public void Set(uint itemId, int total)
        {
            lock (_items)
                _items[itemId] = (total, 0);
        }

        public InventorySnapshot GetSnapshot()
        {
            lock (_items)
            {
                if (harness.InventoryLagsEngineStop && harness.PendingInventory is { } pending)
                {
                    if (_servedStaleOnce)
                    {
                        _items[ItemId] = (pending, 0);
                        harness.PendingInventory = null;
                    }
                    _servedStaleOnce = true;
                }

                return new InventorySnapshot
                {
                    IsAvailable = true,
                    Items = new Dictionary<uint, (int Total, int Hq)>(_items),
                    EmptySlots = 100,
                };
            }
        }
    }

    private sealed class FakeEngine : IBuiltInGatheringEngine
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? CreateError { get; set; }
        public bool NavigationAvailable { get; set; } = true;
        public string? StartRefusal { get; set; }
        public (uint ItemId, int Quantity, int Minimum)? LastStart { get; private set; }
        public int StartCount { get; private set; }
        public int StopCount { get; private set; }
        public bool Disposed { get; private set; }
        public bool IsEnabled { get; private set; }
        public bool IsWaiting { get; set; }
        public GatherInterruptState InterruptState { get; set; } = GatherInterruptState.Free;
        public TimeSpan? Wait { get; set; }
        public uint FailingPreview { get; set; }
        public TimeSpan? TimeUntilGatherable(uint itemId)
            => FailingPreview != 0 && itemId == FailingPreview ? throw new InvalidOperationException("broken item") : Wait;
        public string StatusText => IsEnabled ? "采集中..." : "空闲中...";
        public string? LastError { get; private set; }
        public string? UnavailableReason { get; set; }
        public bool IsNavigationAvailable => NavigationAvailable;

        public bool TryEnsureCreated(out string detail)
        {
            detail = CreateError ?? "已载入 测试 种可采集物品。";
            return CreateError == null;
        }

        public bool TryStart(uint itemId, int quantity, int minimumCollectability, out string detail)
        {
            StartCount++;
            if (StartRefusal != null)
            {
                detail = StartRefusal;
                return false;
            }

            LastStart = (itemId, quantity, minimumCollectability);
            IsEnabled = true;
            detail = "started";
            Started.TrySetResult();
            return true;
        }

        public bool LeavesDutyBeforeEnding { get; set; }
        public GatherStartOptions? LastOptions { get; private set; }

        public bool TryStart(uint itemId, int quantity, int minimumCollectability, GatherStartOptions options, out string detail)
        {
            LastOptions = options;
            return TryStart(itemId, quantity, minimumCollectability, out detail);
        }

        public void StopOnItsOwn(string? error)
        {
            LastError = error;
            IsEnabled = false;
        }

        public void Stop()
        {
            StopCount++;
            IsEnabled = false;
        }

        public FishLocationResult FishResult { get; set; } = FishLocationResult.Unavailable("no fish");
        public FishLocationQuery? LastFishQuery { get; private set; }

        public FishLocationResult GetFishLocation(FishLocationQuery query)
        {
            LastFishQuery = query;
            return FishResult;
        }

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task FishData_ReturnsEngineSnapshotWithoutGatherBuddy()
    {
        using var harness = new Harness();
        var spot = new FishSpotSnapshot(1, "钓场", 132, 2, 2100, 1800, 300, 2, "以太之光",
            [new FishingWorldPosition(10, 0, 20, 0, "test")], null);
        harness.Engine.FishResult = FishLocationResult.Available(
            new FishLocationSnapshot(4869, "鱼", 2585, "沙蚕", spot, [spot]));
        var provider = harness.Adapter.CreateFishingDataProvider();

        var status = await provider.ProbeAsync().WaitAsync(TestTimeout);
        var result = await provider.GetFishLocationAsync(new FishLocationQuery(4869)).WaitAsync(TestTimeout);

        Assert.True(status.IsAvailable);
        Assert.True(result.Success);
        Assert.Equal(2585u, result.Snapshot!.InitialBaitId);
        Assert.True(harness.Engine.LastFishQuery!.PreferBestCurrentWindow);
    }

    [Fact]
    public async Task FishData_EngineUnavailable_FailsClosed()
    {
        using var harness = new Harness();
        harness.Engine.CreateError = "初始化失败";
        var provider = harness.Adapter.CreateFishingDataProvider();

        var result = await provider.GetFishLocationAsync(new FishLocationQuery(4869)).WaitAsync(TestTimeout);

        Assert.False(result.Success);
        Assert.Contains("初始化失败", result.Detail, StringComparison.Ordinal);
        Assert.Null(harness.Engine.LastFishQuery);
    }

    [Fact]
    public void FishData_DisposeDoesNotDisposeSharedEngine()
    {
        using var harness = new Harness();
        harness.Adapter.CreateFishingDataProvider().Dispose();
        Assert.False(harness.Engine.Disposed);
    }
}
