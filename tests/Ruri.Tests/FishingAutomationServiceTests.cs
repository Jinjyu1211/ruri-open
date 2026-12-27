using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Adapters.Dalamud;
using Xunit;

namespace Ruri.Tests;

public sealed class FishingAutomationServiceTests
{
    [Fact]
    public void CoreExposesLiveInventoryItemCounterContract()
    {
        var contract = typeof(IInventoryProvider).Assembly.GetType(
            "Ruri.Core.Interfaces.ILiveInventoryItemCounter");

        Assert.NotNull(contract);
    }

    [Fact]
    public async Task MissingWorldPosition_IsRejectedWithoutFishing()
    {
        var inventory = new MutableInventoryProvider((500u, 10, 0));
        var provider = new FakeFishingProvider();
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot([])));
        var navigator = new FakeNavigator();
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, null, null, new NullLogger());

        var result = await service.ExecuteFishingOrderAsync(
            900, 2, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(0, navigator.TravelCalls);
        Assert.Equal(0, provider.ExecuteCount);
    }

    [Fact]
    public async Task FisherReceivesInitialBaitAndNeverASpotId()
    {
        var inventory = new MutableInventoryProvider((500u, 10, 0));
        var provider = new FakeFishingProvider
        {
            ExecuteHandler = (itemId, quantity, options, _) =>
            {
                inventory.Add(itemId, quantity);
                return Task.FromResult(ExternalRunResult.Completed("provider idle"));
            },
        };
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot([
            new FishingWorldPosition(1, 2, 3, 0, "test"),
        ], baitId: 500)));
        using var service = new FishingAutomationService(
            data, new FakeNavigator(), provider, inventory, null, null, new NullLogger());

        var result = await service.ExecuteFishingOrderAsync(
            900, 2, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(500u, provider.LastOptions?.InitialBaitId);
        Assert.Equal(0u, provider.LastOptions?.FishingSpotId);
    }

    [Fact]
    public async Task OnTheOceanBoat_FishesInPlaceWithoutTravelOrBaitPurchase()
    {
        var inventory = new MutableInventoryProvider();
        var purchase = new CountingPurchaseService();
        var provider = new FakeFishingProvider
        {
            ExecuteHandler = (itemId, quantity, _, _) =>
            {
                inventory.Add(itemId, quantity);
                return Task.FromResult(ExternalRunResult.Completed("idle"));
            },
        };
        var data = new FakeDataProvider(FishLocationResult.Unavailable("ocean fish has no land spot"));
        var navigator = new FakeNavigator();
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, purchase, null, new NullLogger(),
            isInOceanFishing: _ => Task.FromResult(true));

        var result = await service.ExecuteFishingOrderAsync(900, 2, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(0, navigator.TravelCalls);
        Assert.Equal(0, purchase.ExecuteCount);
        Assert.Equal(1, provider.ExecuteCount);
    }

    [Fact]
    public async Task MapMarkerSpot_IsSnappedToShoreAndWalkedToBeforeFishing()
    {
        var inventory = new MutableInventoryProvider((500u, 10, 0));
        var inner = new FakeFishingProvider
        {
            ExecuteHandler = (itemId, quantity, _, _) =>
            {
                inventory.Add(itemId, quantity);
                return Task.FromResult(ExternalRunResult.Completed("idle"));
            },
        };
        var shore = new System.Numerics.Vector3(12, 5, 22);
        var provider = new PositionAwareProvider(inner) { Snap = shore, Player = shore };
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot([
            new FishingWorldPosition(10, 0, 20, 0, "鱼类数据 map marker"),
        ], baitId: 500)));
        var navigator = new FakeNavigator();
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, null, null, new NullLogger());

        var result = await service.ExecuteFishingOrderAsync(900, 2, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(1, provider.SnapCalls);
        Assert.Equal(1, navigator.TravelCalls); // zone travel; the player already stands at the snapped shore
        Assert.Equal(1, inner.ExecuteCount);
    }

    [Fact]
    public async Task NavigationThatDidNotArrive_IsRejectedWithoutFishing()
    {
        // The 2026-10-22 黄金鳗 failure: teleport succeeded, the local path failed, the navigator
        // still reported success, and fishing started hundreds of yalms from the water.
        var inventory = new MutableInventoryProvider((500u, 10, 0));
        var inner = new FakeFishingProvider();
        var provider = new PositionAwareProvider(inner)
        {
            Snap = new System.Numerics.Vector3(12, 5, 22),
            Player = new System.Numerics.Vector3(-229, 31, 127),
        };
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot([
            new FishingWorldPosition(10, 0, 20, 0, "鱼类数据 map marker"),
        ], baitId: 500)));
        using var service = new FishingAutomationService(
            data, new FakeNavigator(), provider, inventory, null, null, new NullLogger());

        var result = await service.ExecuteFishingOrderAsync(900, 2, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("没到钓场", result.Detail);
        Assert.Equal(0, inner.ExecuteCount);
    }

    [Fact]
    public async Task MapMarkerWithoutAnyNavmeshPoint_IsRejected()
    {
        var inventory = new MutableInventoryProvider((500u, 10, 0));
        var inner = new FakeFishingProvider();
        var provider = new PositionAwareProvider(inner) { Snap = null };
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot([
            new FishingWorldPosition(10, 0, 20, 0, "鱼类数据 map marker"),
        ], baitId: 500)));
        using var service = new FishingAutomationService(
            data, new FakeNavigator(), provider, inventory, null, null, new NullLogger());

        var result = await service.ExecuteFishingOrderAsync(900, 2, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(0, inner.ExecuteCount);
    }

    [Fact]
    public async Task BaitShortage_IsRejectedBeforeNavigationOrFishing()
    {
        var inventory = new MutableInventoryProvider();
        var provider = new FakeFishingProvider();
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot([
            new FishingWorldPosition(1, 2, 3, 0, "test"),
        ], baitId: 500)));
        var navigator = new FakeNavigator();
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, null, null, new NullLogger());

        var result = await service.ExecuteFishingOrderAsync(
            900, 2, new FishingExecutionOptions("Preset A"));

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(0, navigator.TravelCalls);
        Assert.Equal(0, provider.ExecuteCount);
    }

    [Fact]
    public async Task LiveBaitCount_PreventsPurchaseWhenSnapshotMissesExistingBait()
    {
        var inventory = new MutableInventoryProvider();
        inventory.SetLiveCount(500, 415, 0);
        var purchase = new CountingPurchaseService();
        var provider = new FakeFishingProvider
        {
            ExecuteHandler = (itemId, quantity, _, _) =>
            {
                inventory.Add(itemId, quantity);
                return Task.FromResult(ExternalRunResult.Completed("idle"));
            },
        };
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot([
            new FishingWorldPosition(1, 2, 3, 0, "test"),
        ], baitId: 500)));
        using var service = new FishingAutomationService(
            data, new FakeNavigator(), provider, inventory, purchase, null, new NullLogger());

        var result = await service.ExecuteFishingOrderAsync(
            900, 12, new FishingExecutionOptions("Preset A"));

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(0, purchase.ExecuteCount);
        Assert.Equal(1, provider.ExecuteCount);
    }

    [Fact]
    public async Task SuccessfulFishing_RequiresInventoryIncrease()
    {
        var inventory = new MutableInventoryProvider((500u, 3, 0));
        var provider = new FakeFishingProvider
        {
            ExecuteHandler = (itemId, quantity, _, _) =>
            {
                inventory.Add(itemId, quantity);
                return Task.FromResult(ExternalRunResult.Completed("idle"));
            },
        };
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot([
            new FishingWorldPosition(1, 2, 3, 0, "test"),
        ], baitId: 500)));
        var navigator = new FakeNavigator();
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, null, null, new NullLogger());

        var result = await service.ExecuteFishingOrderAsync(
            900, 2, new FishingExecutionOptions("Preset A"));

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(1, navigator.TravelCalls);
        Assert.Equal(1, provider.ExecuteCount);
    }

    [Fact]
    public async Task PartialCatchThenIdle_RelocatesAndRetriesForSpotAlert()
    {
        // The fisher stops after one of three fish (spot alert); the catch must be counted
        // from a fresh snapshot so the relocate-and-retry path actually runs.
        var inventory = new MutableInventoryProvider((500u, 3, 0));
        var provider = new FakeFishingProvider
        {
            ExecuteHandler = (itemId, quantity, _, _) =>
            {
                inventory.Add(itemId, quantity == 3 ? 1 : quantity);
                return Task.FromResult(quantity == 3
                    ? ExternalRunResult.Indeterminate("钓鱼停止：无法抛竿：附近的鱼已经有所警惕了。最好换个位置试试。")
                    : ExternalRunResult.Completed("idle"));
            },
        };
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot([
            new FishingWorldPosition(1, 2, 3, 0, "test"),
        ], baitId: 500)));
        var navigator = new FakeNavigator();
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, null, null, new NullLogger())
        {
            InventoryVerificationTimeout = TimeSpan.FromMilliseconds(100),
            SpotAlertSettleDelay = TimeSpan.Zero,
        };

        var result = await service.ExecuteFishingOrderAsync(
            900, 3, new FishingExecutionOptions("Preset A"));

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(2, provider.ExecuteCount);
        Assert.Equal(2, navigator.TravelCalls); // initial travel + one relocation
    }

    [Fact]
    public async Task IdleWithoutAnyCatch_IsNotTreatedAsSpotAlert()
    {
        var inventory = new MutableInventoryProvider((500u, 3, 0));
        var provider = new FakeFishingProvider
        {
            ExecuteHandler = (_, _, _, _) => Task.FromResult(ExternalRunResult.Completed("idle")),
        };
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot([
            new FishingWorldPosition(1, 2, 3, 0, "test"),
        ], baitId: 500)));
        var navigator = new FakeNavigator();
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, null, null, new NullLogger())
        {
            InventoryVerificationTimeout = TimeSpan.FromMilliseconds(100),
            SpotAlertSettleDelay = TimeSpan.Zero,
        };

        var result = await service.ExecuteFishingOrderAsync(
            900, 3, new FishingExecutionOptions("Preset A"));

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Equal(1, provider.ExecuteCount);
        Assert.Equal(1, navigator.TravelCalls);
    }

    [Fact]
    public async Task FishingUsesGatherBuddyClosestAetheryteBeforeLocalNavigation()
    {
        var inventory = new MutableInventoryProvider((500u, 3, 0));
        var provider = new FakeFishingProvider
        {
            ExecuteHandler = (itemId, quantity, _, _) =>
            {
                inventory.Add(itemId, quantity);
                return Task.FromResult(ExternalRunResult.Completed("idle"));
            },
        };
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot([
            new FishingWorldPosition(1, 2, 3, 0, "test"),
        ], baitId: 500)));
        var navigator = new FakeNavigator();
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, null, null, new NullLogger());

        var result = await service.ExecuteFishingOrderAsync(
            900, 2, new FishingExecutionOptions("Preset A"));

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(1, navigator.AetheryteTravelCalls);
        Assert.Equal(30u, navigator.LastAetheryteId);
        Assert.Equal("Aetheryte", navigator.LastAetheryteName);
        Assert.Equal(10u, navigator.LastAetheryteTerritoryId);
    }

    [Fact]
    public async Task FishingSwitchesToFisherBeforePreparingBaitOrDispatch()
    {
        var inventory = new MutableInventoryProvider((500u, 3, 0));
        var events = new List<string>();
        var provider = new FakeFishingProvider
        {
            ExecuteHandler = (itemId, quantity, _, _) =>
            {
                events.Add("provider");
                inventory.Add(itemId, quantity);
                return Task.FromResult(ExternalRunResult.Completed("idle"));
            },
        };
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot(
        [
            new FishingWorldPosition(1, 2, 3, 0, "test"),
        ], baitId: 500)));
        var navigator = new FakeNavigator();
        var jobSwitcher = new FakeFishingJobSwitcher(events);
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, null, null, new NullLogger(), jobSwitcher);

        var result = await service.ExecuteFishingOrderAsync(
            900, 2, new FishingExecutionOptions("Preset A"));

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(18u, jobSwitcher.LastRequestedJob);
        Assert.Equal(["switch:18", "provider"], events);
    }

    [Fact]
    public async Task FishingDoesNotPrepareBaitOrDispatchWhenFisherSwitchIsNotConfirmed()
    {
        var inventory = new MutableInventoryProvider((500u, 3, 0));
        var provider = new FakeFishingProvider();
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot(
        [new FishingWorldPosition(1, 2, 3, 0, "test")], baitId: 500)));
        var navigator = new FakeNavigator();
        var jobSwitcher = new FakeFishingJobSwitcher([]) { Result = false };
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, null, null, new NullLogger(), jobSwitcher);

        var result = await service.ExecuteFishingOrderAsync(
            900, 2, new FishingExecutionOptions("Preset A"));

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("自动切换职业", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, navigator.TravelCalls);
        Assert.Equal(0, provider.ExecuteCount);
    }

    [Fact]
    public async Task StopWhilePreparingBait_StopsPurchaseProviderAndFishingProvider()
    {
        var inventory = new MutableInventoryProvider();
        var provider = new FakeFishingProvider();
        var purchase = new BlockingPurchaseService();
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot(
            [new FishingWorldPosition(1, 2, 3, 0, "test")], baitId: 500)));
        var navigator = new FakeNavigator();
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, purchase, null, new NullLogger());
        var execution = service.ExecuteFishingOrderAsync(
            900, 2, new FishingExecutionOptions("Preset A"));
        await purchase.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));

        var stopped = await service.StopAsync();
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, purchase.StopCount);
        Assert.Equal(1, provider.StopCount);
        Assert.Equal(1, navigator.StopCalls);
        Assert.Equal(ExternalRunDisposition.Indeterminate, stopped.Disposition);
        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
    }

    [Fact]
    public async Task StopWhenFishingIsIdle_DoesNotStopFisherOrNavigation()
    {
        var inventory = new MutableInventoryProvider((500u, 3, 0));
        var provider = new FakeFishingProvider();
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot(
            [new FishingWorldPosition(1, 2, 3, 0, "test")], baitId: 500)));
        var navigator = new FakeNavigator();
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, null, null, new NullLogger());

        var stopped = await service.StopAsync();

        Assert.Equal(ExternalRunDisposition.Cancelled, stopped.Disposition);
        Assert.Equal(0, provider.StopCount);
        Assert.Equal(0, navigator.StopCalls);
    }

    [Fact]
    public async Task StopCancelsNavigationOwnedByTheFishingWorkflow()
    {
        var inventory = new MutableInventoryProvider((500u, 3, 0));
        var provider = new FakeFishingProvider();
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot(
            [new FishingWorldPosition(1, 2, 3, 0, "test")], baitId: 500)));
        var navigator = new BlockingNavigator();
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, null, null, new NullLogger());
        var execution = service.ExecuteFishingOrderAsync(
            900, 2, new FishingExecutionOptions("Preset A"));
        await navigator.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));

        await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(1));
        await navigator.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(1));
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(1, navigator.StopCalls);
        Assert.Equal(0, provider.ExecuteCount);
        Assert.Equal(ExternalRunDisposition.Cancelled, result.Disposition);
    }

    [Fact]
    public async Task ParentCancellationWhileProviderIsRunning_StopsFisher()
    {
        var inventory = new MutableInventoryProvider((500u, 3, 0));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new FakeFishingProvider
        {
            ExecuteHandler = async (_, _, _, cancellationToken) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return ExternalRunResult.Completed();
            },
        };
        var data = new FakeDataProvider(FishLocationResult.Available(CreateSnapshot(
            [new FishingWorldPosition(1, 2, 3, 0, "test")], baitId: 500)));
        var navigator = new FakeNavigator();
        using var cancellation = new CancellationTokenSource();
        using var service = new FishingAutomationService(
            data, navigator, provider, inventory, null, null, new NullLogger());

        var execution = service.ExecuteFishingOrderAsync(
            900, 2, new FishingExecutionOptions("Preset A"), cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        cancellation.Cancel();

        var result = await execution.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(ExternalRunDisposition.Cancelled, result.Disposition);
        Assert.Equal(1, provider.StopCount);
        Assert.Equal(1, navigator.StopCalls);
    }

    private static FishLocationSnapshot CreateSnapshot(
        IReadOnlyList<FishingWorldPosition> positions,
        uint baitId = 500)
        => new(
            900,
            "Test Fish",
            baitId,
            "Test Bait",
            new FishSpotSnapshot(
                42,
                "Test Spot",
                10,
                20,
                1,
                2,
                5,
                30,
                "Aetheryte",
                positions,
                null),
            []);

    private sealed class FakeDataProvider(FishLocationResult result) : IFishingDataProvider
    {
        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(IntegrationStatus.Available("data", false));
        public IntegrationStatus GetStatus() => IntegrationStatus.Available("data", false);
        public Task<FishLocationResult> GetFishLocationAsync(FishLocationQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(result);
        public void Dispose() { }
    }

    private sealed class FakeFishingProvider : IExternalFishingService
    {
        public int ExecuteCount { get; private set; }
        public int StopCount { get; private set; }
        public FishingExecutionOptions? LastOptions { get; private set; }
        public Func<uint, int, FishingExecutionOptions, CancellationToken, Task<ExternalRunResult>> ExecuteHandler { get; init; }
            = (_, _, _, _) => Task.FromResult(ExternalRunResult.Completed());
        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(IntegrationStatus.Available("fisher", false));
        public IntegrationStatus GetStatus() => IntegrationStatus.Available("fisher", false);
        public Task<ExternalRunResult> ExecuteFishingAsync(uint itemId, int quantity, FishingExecutionOptions options, CancellationToken cancellationToken = default)
        {
            ExecuteCount++;
            LastOptions = options;
            return ExecuteHandler(itemId, quantity, options, cancellationToken);
        }
        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            return Task.FromResult(ExternalRunResult.Cancelled());
        }
        public void Dispose() { }
    }

    /// <summary>Fisher that also answers position questions (the built-in fisher does).</summary>
    private sealed class PositionAwareProvider(FakeFishingProvider inner) : IExternalFishingService, IFishingPositionService
    {
        public System.Numerics.Vector3? Snap { get; init; }
        public System.Numerics.Vector3? Player { get; set; }
        public int SnapCalls { get; private set; }

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default) => inner.ProbeAsync(cancellationToken);
        public IntegrationStatus GetStatus() => inner.GetStatus();
        public Task<ExternalRunResult> ExecuteFishingAsync(uint itemId, int quantity, FishingExecutionOptions options, CancellationToken cancellationToken = default)
            => inner.ExecuteFishingAsync(itemId, quantity, options, cancellationToken);
        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default) => inner.StopAsync(cancellationToken);
        public void Dispose() { }

        public Task<System.Numerics.Vector3?> ResolveStandPointAsync(System.Numerics.Vector3 marker, float radius, CancellationToken cancellationToken = default)
        {
            SnapCalls++;
            return Task.FromResult(Snap);
        }

        public Task<System.Numerics.Vector3?> GetPlayerPositionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Player);

        public Task<string?> PrepareToFishAsync(uint itemId, float? rotation, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);

        public Task RememberStandPointAsync(uint spotId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> MoveToAsync(System.Numerics.Vector3 target, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public IReadOnlyList<uint> PlanBaits(uint itemId) => [];
    }

    private sealed class FakeFishingJobSwitcher(List<string> events) : IClassJobSwitcher
    {
        public uint LastRequestedJob { get; private set; }
        public bool Result { get; init; } = true;

        public Task<bool> EnsureClassJobAsync(uint classJobId, CancellationToken cancellationToken = default)
        {
            LastRequestedJob = classJobId;
            events.Add($"switch:{classJobId}");
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeNavigator : Ruri.Core.Interfaces.INavigator
    {
        public int TravelCalls { get; private set; }
        public int AetheryteTravelCalls { get; private set; }
        public int StopCalls { get; private set; }
        public uint LastAetheryteId { get; private set; }
        public string? LastAetheryteName { get; private set; }
        public uint LastAetheryteTerritoryId { get; private set; }
        public bool IsNavigating => false;
        public Task<bool> TravelTo(System.Numerics.Vector3 position, bool skipLanding = false, CancellationToken cancellationToken = default)
        {
            TravelCalls++;
            return Task.FromResult(true);
        }
        public Task<bool> TravelToArea(string areaName, System.Numerics.Vector3 position, bool skipLanding = false, CancellationToken cancellationToken = default)
            => TravelTo(position, skipLanding, cancellationToken);
        public Task<bool> TravelViaAetheryte(
            uint aetheryteId,
            string aetheryteName,
            uint territoryId,
            System.Numerics.Vector3 position,
            bool skipLanding = false,
            CancellationToken cancellationToken = default)
        {
            AetheryteTravelCalls++;
            LastAetheryteId = aetheryteId;
            LastAetheryteName = aetheryteName;
            LastAetheryteTerritoryId = territoryId;
            return TravelTo(position, skipLanding, cancellationToken);
        }
        public void Stop() => StopCalls++;
    }

    private sealed class BlockingPurchaseService : IExternalPurchaseService
    {
        private readonly TaskCompletionSource<ExternalRunResult> _completion = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Started { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public int StopCount { get; private set; }

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(IntegrationStatus.Available("purchase", false));

        public IntegrationStatus GetStatus() => IntegrationStatus.Available("purchase", false);

        public Task<ExternalRunResult> ExecutePurchaseAsync(
            uint itemId,
            int quantity,
            MaterialSourceType source,
            bool isHq,
            int maxUnitPrice,
            CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            return _completion.Task;
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            var result = ExternalRunResult.Indeterminate("Bait purchase cancellation dispatched.");
            _completion.TrySetResult(result);
            return Task.FromResult(result);
        }

        public void Dispose() { }
    }

    private sealed class BlockingNavigator : Ruri.Core.Interfaces.INavigator
    {
        public TaskCompletionSource Started { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        public int StopCalls { get; private set; }
        public bool IsNavigating => !CancellationObserved.Task.IsCompleted;

        public Task<bool> TravelTo(
            System.Numerics.Vector3 position,
            bool skipLanding = false,
            CancellationToken cancellationToken = default)
            => BlockAsync(cancellationToken);

        public Task<bool> TravelToArea(
            string areaName,
            System.Numerics.Vector3 position,
            bool skipLanding = false,
            CancellationToken cancellationToken = default)
            => BlockAsync(cancellationToken);

        public Task<bool> TravelViaAetheryte(
            uint aetheryteId,
            string aetheryteName,
            uint territoryId,
            System.Numerics.Vector3 position,
            bool skipLanding = false,
            CancellationToken cancellationToken = default)
            => BlockAsync(cancellationToken);

        public void Stop() => StopCalls++;

        private async Task<bool> BlockAsync(CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancellationObserved.TrySetResult();
                return false;
            }
        }
    }

    private sealed class CountingPurchaseService : IExternalPurchaseService
    {
        public int ExecuteCount { get; private set; }

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(IntegrationStatus.Available("purchase", false));

        public IntegrationStatus GetStatus() => IntegrationStatus.Available("purchase", false);

        public Task<ExternalRunResult> ExecutePurchaseAsync(
            uint itemId,
            int quantity,
            MaterialSourceType source,
            bool isHq,
            int maxUnitPrice,
            CancellationToken cancellationToken = default)
        {
            ExecuteCount++;
            return Task.FromResult(ExternalRunResult.Completed());
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ExternalRunResult.Cancelled());

        public void Dispose() { }
    }

    private sealed class MutableInventoryProvider : IInventoryProvider, ILiveInventoryItemCounter
    {
        private readonly Dictionary<uint, (int Total, int Hq)> _items = [];
        private readonly Dictionary<uint, (int Total, int Hq)> _liveItems = [];
        public MutableInventoryProvider(params (uint ItemId, int Total, int Hq)[] items)
        {
            foreach (var item in items)
                _items[item.ItemId] = (item.Total, item.Hq);
        }
        public void Add(uint itemId, int total)
        {
            _items.TryGetValue(itemId, out var current);
            _items[itemId] = (current.Total + total, current.Hq);
        }
        public void SetLiveCount(uint itemId, int total, int hq)
            => _liveItems[itemId] = (total, hq);
        public bool TryGetLiveItemCount(uint itemId, out (int Total, int Hq) count)
            => _liveItems.TryGetValue(itemId, out count);
        public InventorySnapshot GetSnapshot() => new() { Items = _items.ToDictionary(x => x.Key, x => x.Value), EmptySlots = 100 };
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
