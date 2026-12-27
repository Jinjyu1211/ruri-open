using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Crafting;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Freeze/hang audit regressions for provider waits: long but progressing work must not be
/// aborted by an absolute limit, a stuck provider must fail closed promptly, and an external
/// purchase that Ruri stops waiting for must be cancelled instead of left running.
/// </summary>
public sealed class AdapterStallTests
{
    private const uint GatherItemId = 43981;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Vnavmesh_RunningPathWithoutMovementIsStoppedAsStuck()
    {
        using var harness = new VnavHarness(noMovementTimeout: TimeSpan.FromMilliseconds(300));
        harness.Position = new Vector3(10, 0, 10);

        var arrived = await harness.Navigator.TravelTo(new Vector3(100, 0, 100)).WaitAsync(TestTimeout);

        Assert.False(arrived);
        Assert.True(harness.StopCalls >= 1);
        Assert.False(harness.Navigator.IsNavigating);
    }

    [Fact]
    public async Task Vnavmesh_RunStillActiveAtUnload_UnwindsWithoutObjectDisposedException()
    {
        // Plugin unload disposes the adapter while a navigation run is still in flight. The run
        // must end through the cancelled unload token and release its gate; disposing the gate or
        // the token source used to turn that into an ObjectDisposedException in the leftover task.
        var harness = new VnavHarness(noMovementTimeout: TimeSpan.FromSeconds(30));
        var position = 0f;
        harness.PositionReader = () => new Vector3(position += 2f, 0, 0);
        var travel = harness.Navigator.TravelTo(new Vector3(100, 0, 100));
        await Task.Delay(200);
        Assert.False(travel.IsCompleted);

        harness.Dispose();

        var outcome = await Record.ExceptionAsync(() => travel.WaitAsync(TestTimeout));
        Assert.True(
            outcome is null or OperationCanceledException,
            $"Leftover run ended with {outcome?.GetType().Name}: {outcome?.Message}");
    }

    [Fact]
    public async Task Vnavmesh_MovingPlayerIsNeverTreatedAsStuck()
    {
        using var harness = new VnavHarness(noMovementTimeout: TimeSpan.FromMilliseconds(300));
        var position = 0f;
        harness.PositionReader = () => new Vector3(position += 2f, 0, 0);
        var travel = harness.Navigator.TravelTo(new Vector3(100, 0, 100));

        await Task.Delay(800);
        Assert.False(travel.IsCompleted);
        harness.PositionReader = () => new Vector3(99, 0, 98);
        harness.PathRunning = false;

        Assert.True(await travel.WaitAsync(TestTimeout));
        Assert.Equal(0, harness.StopCalls);
    }

    [Fact]
    public async Task Vnavmesh_PathThatEndsFarFromTheDestinationIsNotArrival()
    {
        // 2026-10-22 黄金鳗: vnavmesh logged "no reachable polygon", went idle, and the idle
        // boundary was reported as arrival while the player still stood at the aetheryte.
        using var harness = new VnavHarness(noMovementTimeout: TimeSpan.FromSeconds(30));
        harness.Position = new Vector3(-229, 31, 127);
        var travel = harness.Navigator.TravelTo(new Vector3(1, 0, 537));
        await Task.Delay(300);
        harness.PathRunning = false;

        Assert.False(await travel.WaitAsync(TestTimeout));
    }

    [Fact]
    public async Task ConsumableRestock_WaitsWhileOmniReportsTheTripRunning()
    {
        var inventory = new MutableInventory();
        var bridge = new ScriptedNpcBridge
        {
            // Omni keeps the request Running while it teleports and walks; the old loop
            // declared failure after ~0.5 s and left Omni running.
            StateAt = lookup => lookup >= 7 ? OmniOperationState.Succeeded : OmniOperationState.Running,
            OnLookup = lookup =>
            {
                if (lookup == 7)
                    inventory.Set(43857, 5);
            },
        };
        using var service = new CraftingConsumablePurchaseService(
            bridge,
            inventory,
            new NullLogger(),
            purchaseTimeout: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromMilliseconds(20));

        var outcome = await service.TryRestockAsync(CraftingConsumableKind.Food).WaitAsync(TestTimeout);

        Assert.Equal(ConsumablePurchaseStatus.Purchased, outcome.Status);
        Assert.Equal(1, bridge.Requests);
        Assert.Equal(0, bridge.Cancels);
    }

    [Fact]
    public async Task ConsumableRestock_TimeoutCancelsTheStillRunningOmniPurchase()
    {
        var bridge = new ScriptedNpcBridge { StateAt = _ => OmniOperationState.Running };
        using var service = new CraftingConsumablePurchaseService(
            bridge,
            new MutableInventory(),
            new NullLogger(),
            purchaseTimeout: TimeSpan.FromMilliseconds(300),
            pollInterval: TimeSpan.FromMilliseconds(20));

        var outcome = await service.TryRestockAsync(CraftingConsumableKind.Food).WaitAsync(TestTimeout);

        Assert.Equal(ConsumablePurchaseStatus.Failed, outcome.Status);
        Assert.Equal(["npc-1"], bridge.CancelledIds);
    }

    [Fact]
    public async Task ConsumableRestock_EndedOperationWithoutInventoryFailsWithoutCancelling()
    {
        var bridge = new ScriptedNpcBridge { StateAt = _ => OmniOperationState.Failed };
        using var service = new CraftingConsumablePurchaseService(
            bridge,
            new MutableInventory(),
            new NullLogger(),
            purchaseTimeout: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromMilliseconds(20));

        var outcome = await service.TryRestockAsync(CraftingConsumableKind.Food).WaitAsync(TestTimeout);

        Assert.Equal(ConsumablePurchaseStatus.Failed, outcome.Status);
        Assert.Contains("Failed", outcome.Detail);
        Assert.Equal(1, bridge.Requests);
        Assert.Equal(0, bridge.Cancels);
    }

    [Fact]
    public async Task ConsumableRestock_RejectedRequestIsReportedWithOmniReason()
    {
        var bridge = new ScriptedNpcBridge { Reject = "Feature.NPCShop.Status.VendorUnavailable" };
        using var service = new CraftingConsumablePurchaseService(bridge, new MutableInventory(), new NullLogger());

        var outcome = await service.TryRestockAsync(CraftingConsumableKind.Food).WaitAsync(TestTimeout);

        Assert.Equal(ConsumablePurchaseStatus.Failed, outcome.Status);
        Assert.Contains("VendorUnavailable", outcome.Detail);
        Assert.Equal(0, bridge.Cancels);
    }

    [Fact]
    public async Task ConsumableRestock_CancellationStopsTheOmniPurchase()
    {
        var bridge = new ScriptedNpcBridge { StateAt = _ => OmniOperationState.Running };
        using var service = new CraftingConsumablePurchaseService(
            bridge,
            new MutableInventory(),
            new NullLogger(),
            purchaseTimeout: TimeSpan.FromSeconds(30),
            pollInterval: TimeSpan.FromMilliseconds(20));
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.TryRestockAsync(CraftingConsumableKind.Food, stop.Token).WaitAsync(TestTimeout));
        Assert.Equal(1, bridge.Cancels);
    }

    [Fact]
    public async Task ConsumableRestock_ChosenItemIsTheOnePurchased()
    {
        var inventory = new MutableInventory();
        var bridge = new ScriptedNpcBridge
        {
            StateAt = lookup => lookup >= 2 ? OmniOperationState.Succeeded : OmniOperationState.Running,
            OnLookup = lookup =>
            {
                if (lookup == 2)
                    inventory.Set(46253, 5);
            },
        };
        using var service = new CraftingConsumablePurchaseService(
            bridge,
            inventory,
            new NullLogger(),
            purchaseTimeout: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromMilliseconds(20));

        var outcome = await service.TryRestockAsync(CraftingConsumableKind.Food, 46253).WaitAsync(TestTimeout);

        Assert.Equal(ConsumablePurchaseStatus.Purchased, outcome.Status);
        Assert.Equal(46253u, bridge.LastItemId);
    }

    [Fact]
    public async Task ConsumableRestock_ChosenItemWithoutVendorNeverDispatches()
    {
        var bridge = new ScriptedNpcBridge();
        using var service = new CraftingConsumablePurchaseService(bridge, new MutableInventory(), new NullLogger());

        var outcome = await service.TryRestockAsync(CraftingConsumableKind.Food, 99999).WaitAsync(TestTimeout);

        Assert.Equal(ConsumablePurchaseStatus.NoRoute, outcome.Status);
        Assert.Equal(0, bridge.Requests);
    }

    [Fact]
    public async Task ConsumableRestock_UnreadableInventoryNeverDispatches()
    {
        var bridge = new ScriptedNpcBridge();
        using var service = new CraftingConsumablePurchaseService(
            bridge,
            new MutableInventory { Available = false },
            new NullLogger());

        var outcome = await service.TryRestockAsync(CraftingConsumableKind.Food).WaitAsync(TestTimeout);

        Assert.Equal(ConsumablePurchaseStatus.Unavailable, outcome.Status);
        Assert.Equal(0, bridge.Requests);
    }

    [Fact]
    public async Task DirectPurchase_ProviderExceptionStillCompletesTheUiCallback()
    {
        var operations = new PluginOperationController();
        var controller = new DirectPurchaseController(operations, new ThrowingPurchaseService());
        var completion = new TaskCompletionSource<ExternalRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var started = controller.TryStart(
            new ItemCatalogEntry(44039, "风芹", 0, false, true, false),
            quantity: 1,
            hq: false,
            maxUnitPrice: 0,
            result => completion.TrySetResult(result));

        Assert.True(started.Started);
        var result = await completion.Task.WaitAsync(TestTimeout);
        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        var deadline = DateTime.UtcNow + TestTimeout;
        while (operations.IsRunning)
        {
            Assert.True(DateTime.UtcNow < deadline);
            await Task.Delay(10);
        }
    }

    private sealed class VnavHarness : IDisposable
    {
        private int _stopCalls;

        public VnavHarness(TimeSpan noMovementTimeout)
        {
            PositionReader = () => Position;
            var plugin = new FakePluginInterface();
            plugin.Plugins.Add(new InstalledPluginState
            {
                InternalName = "vnavmesh",
                Version = new Version(0, 0, 0, 54),
                IsLoaded = true,
            });
            plugin.Register("vnavmesh.Nav.IsReady", new FuncCallGate<bool>(() => true));
            plugin.Register("vnavmesh.Path.IsRunning", new FuncCallGate<bool>(() => PathRunning && Dispatched));
            plugin.Register("vnavmesh.Path.GetMovementAllowed", new FuncCallGate<bool>(() => true));
            plugin.Register(
                "vnavmesh.SimpleMove.PathfindAndMoveTo",
                new BinaryCallGate<Vector3, bool, bool>(function: (_, _) =>
                {
                    Dispatched = true;
                    return true;
                }));
            plugin.Register("vnavmesh.SimpleMove.PathfindInProgress", new FuncCallGate<bool>(() => false));
            plugin.Register(
                "vnavmesh.Path.Stop",
                new FuncCallGate<object>(action: () =>
                {
                    Interlocked.Increment(ref _stopCalls);
                    PathRunning = false;
                }));

            Navigator = new VnavmeshIpcNavigator(
                plugin,
                new FakeFramework(),
                new NullLogger(),
                readPlayerPosition: () => PositionReader(),
                noMovementTimeout: noMovementTimeout);
        }

        public VnavmeshIpcNavigator Navigator { get; }
        public volatile bool PathRunning = true;
        public volatile bool Dispatched;
        public Vector3 Position { get; set; }
        public Func<Vector3?> PositionReader { get; set; }
        public int StopCalls => Volatile.Read(ref _stopCalls);

        public void Dispose() => Navigator.Dispose();
    }

    private sealed class MutableInventory : IInventoryProvider
    {
        private readonly ConcurrentDictionary<uint, int> _items = new();

        public bool Available { get; init; } = true;

        public void Set(uint itemId, int total) => _items[itemId] = total;

        public InventorySnapshot GetSnapshot()
        {
            if (!Available)
                return new InventorySnapshot { IsAvailable = false, UnavailableReason = "not loaded" };
            var items = new Dictionary<uint, (int Total, int Hq)>();
            foreach (var pair in _items)
                items[pair.Key] = (pair.Value, 0);
            return new InventorySnapshot { IsAvailable = true, Items = items, EmptySlots = 100 };
        }
    }

    private sealed class ScriptedNpcBridge : IOmniNpcPurchaseBridge
    {
        private int _lookups;
        private int _requests;
        private readonly List<string> _cancelled = [];

        /// <summary>Operation state for the Nth lookup (1-based); cancelled requests report Cancelled.</summary>
        public Func<int, OmniOperationState> StateAt { get; init; } = _ => OmniOperationState.Running;
        public Action<int>? OnLookup { get; init; }
        public string? Reject { get; init; }
        public int Requests => Volatile.Read(ref _requests);
        public uint LastItemId { get; private set; }
        public int Cancels { get { lock (_cancelled) return _cancelled.Count; } }
        public IReadOnlyList<string> CancelledIds { get { lock (_cancelled) return _cancelled.ToArray(); } }

        public Task<OmniNpcPurchaseSnapshot> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new OmniNpcPurchaseSnapshot(true, true, true, false, "Idle", "1.0", "test"));

        public Task<OmniOperationRequest> RequestPurchaseAsync(
            uint itemId, uint quantity, uint vendorId = 0, CancellationToken cancellationToken = default)
        {
            LastItemId = itemId;
            var request = Interlocked.Increment(ref _requests);
            return Task.FromResult(Reject is null
                ? OmniOperationRequest.Started($"npc-{request}")
                : OmniOperationRequest.Rejected(Reject));
        }

        public Task<OmniOperationSnapshot?> GetOperationAsync(
            string operationId, CancellationToken cancellationToken = default)
        {
            var lookup = Interlocked.Increment(ref _lookups);
            OnLookup?.Invoke(lookup);
            bool cancelled;
            lock (_cancelled)
                cancelled = _cancelled.Contains(operationId);
            var state = cancelled ? OmniOperationState.Cancelled : StateAt(lookup);
            return Task.FromResult<OmniOperationSnapshot?>(new OmniOperationSnapshot(operationId, state));
        }

        public Task<bool> CancelAsync(string operationId, CancellationToken cancellationToken = default)
        {
            lock (_cancelled)
                _cancelled.Add(operationId);
            return Task.FromResult(true);
        }

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingPurchaseService : IExternalPurchaseService
    {
        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(IntegrationStatus.Available("Omni Toolbox", false));

        public IntegrationStatus GetStatus() => IntegrationStatus.Available("Omni Toolbox", false);

        public Task<ExternalRunResult> ExecutePurchaseAsync(
            uint itemId,
            int quantity,
            MaterialSourceType source,
            bool isHq,
            int maxUnitPrice,
            CancellationToken cancellationToken = default)
            => throw new ObjectDisposedException("OmniToolboxPurchaseAdapter");

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ExternalRunResult.Cancelled());

        public void Dispose()
        {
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
