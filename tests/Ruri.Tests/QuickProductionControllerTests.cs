using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Modes;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class QuickProductionControllerTests
{
    [Fact]
    public void QuickExecutionAlwaysRoutesToOrdersRegardlessOfConfiguredMode()
    {
        Assert.Equal(
            OperationMode.Orders,
            ExecutionModeRouting.Resolve(
                ExecutionEntryPoint.QuickOrder,
                OperationMode.Leveling));
        Assert.Equal(
            OperationMode.Leveling,
            ExecutionModeRouting.Resolve(
                ExecutionEntryPoint.ConfiguredMode,
            OperationMode.Leveling));
    }

    [Fact]
    public void FishDefaultsToFisherAndCannotUseLandGathering()
    {
        var fish = new ItemCatalogEntry(
            46188,
            "黄金鳗",
            0,
            IsCraftable: false,
            IsGatherable: true,
            IsFish: true);

        Assert.Equal(OrderSourceIntent.Fisher, QuickSourceSelectionPolicy.GetDefault(fish));
        Assert.True(QuickSourceSelectionPolicy.CanUse(OrderSourceIntent.Fisher, fish));
        Assert.False(QuickSourceSelectionPolicy.CanUse(OrderSourceIntent.Gather, fish));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ValidAutomatedItemDispatchesOneAdditionalProductionOrder(
        bool craftable,
        bool gatherable)
    {
        var operations = new PluginOperationController();
        var controller = new QuickProductionController(operations);
        OrderImport? dispatched = null;
        var dispatches = 0;

        var result = controller.TryStart(
            new ItemCatalogEntry(42, "Test Item", 0, craftable, gatherable, false),
            7,
            targetInventory: false,
            hq: false,
            collectable: false,
            preferredRecipeId: craftable ? 123u : null,
            dataReady: true,
            dataError: null,
            (request, _) =>
            {
                Interlocked.Increment(ref dispatches);
                dispatched = request;
                return Task.CompletedTask;
            });

        await WaitUntilAsync(() => !operations.IsRunning);
        Assert.True(result.Started, result.ErrorMessage);
        Assert.Equal(1, dispatches);
        Assert.NotNull(dispatched);
        Assert.Equal(42u, dispatched.ItemId);
        Assert.Equal(7, dispatched.Quantity);
        Assert.False(dispatched.SkipIfEnough);
        Assert.False(dispatched.QuickSynth);
        Assert.Equal(craftable ? 123u : null, dispatched.PreferredRecipeId);
    }

    [Fact]
    public async Task TargetInventoryModeIsExplicitlyPreserved()
    {
        var operations = new PluginOperationController();
        var controller = new QuickProductionController(operations);
        OrderImport? dispatched = null;

        var result = controller.TryStart(
            new ItemCatalogEntry(9, "Restock", 0, true, false, false),
            20,
            targetInventory: true,
            hq: true,
            collectable: false,
            preferredRecipeId: 77,
            dataReady: true,
            dataError: null,
            (request, _) =>
            {
                dispatched = request;
                return Task.CompletedTask;
            });

        await WaitUntilAsync(() => !operations.IsRunning);
        Assert.True(result.Started);
        Assert.NotNull(dispatched);
        Assert.True(dispatched.SkipIfEnough);
        Assert.True(dispatched.Hq);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void GatherOnlyItemWithRequestedQualityNeverDispatches(
        bool hq,
        bool collectable)
    {
        var controller = new QuickProductionController(new PluginOperationController());
        var dispatches = 0;

        var result = controller.TryStart(
            new ItemCatalogEntry(10, "Gathered Item", 0, false, true, false),
            3,
            targetInventory: false,
            hq,
            collectable,
            preferredRecipeId: null,
            dataReady: true,
            dataError: null,
            (_, _) =>
            {
                dispatches++;
                return Task.CompletedTask;
            });

        Assert.False(result.Started);
        Assert.Null(result.Request);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        Assert.Equal(0, dispatches);
    }

    [Fact]
    public async Task CollectableGatheringItemDispatchesExplicitGatherOrder()
    {
        var operations = new PluginOperationController();
        var controller = new QuickProductionController(operations);
        OrderImport? dispatched = null;

        var result = controller.TryStart(
            new ItemCatalogEntry(
                12,
                "Collectable Herb",
                0,
                IsCraftable: false,
                IsGatherable: true,
                IsFish: false,
                IsCollectable: true),
            3,
            targetInventory: false,
            hq: false,
            collectable: true,
            preferredRecipeId: null,
            dataReady: true,
            dataError: null,
            (request, _) =>
            {
                dispatched = request;
                return Task.CompletedTask;
            },
            sourceIntent: OrderSourceIntent.Gather);

        await WaitUntilAsync(() => !operations.IsRunning);
        Assert.True(result.Started, result.ErrorMessage);
        Assert.NotNull(dispatched);
        Assert.True(dispatched.Collectable);
        Assert.Equal(OrderSourceIntent.Gather, dispatched.SourceIntent);
    }

    [Fact]
    public void CollectableTargetInventoryModeNeverDispatches()
    {
        var controller = new QuickProductionController(new PluginOperationController());
        var dispatches = 0;

        var result = controller.TryStart(
            new ItemCatalogEntry(11, "Crafted Collectable", 0, true, false, false),
            3,
            targetInventory: true,
            hq: false,
            collectable: true,
            preferredRecipeId: 123,
            dataReady: true,
            dataError: null,
            (_, _) =>
            {
                dispatches++;
                return Task.CompletedTask;
            });

        Assert.False(result.Started);
        Assert.Null(result.Request);
        Assert.False(string.IsNullOrEmpty(result.ErrorMessage));
        Assert.Equal(0, dispatches);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1_000_000)]
    public void InvalidQuantityNeverDispatches(int quantity)
    {
        var controller = new QuickProductionController(new PluginOperationController());
        var dispatches = 0;

        var result = controller.TryStart(
            new ItemCatalogEntry(1, "Item", 0, true, false, false),
            quantity,
            false,
            false,
            false,
            null,
            true,
            null,
            (_, _) =>
            {
                dispatches++;
                return Task.CompletedTask;
            });

        Assert.False(result.Started);
        Assert.Equal(0, dispatches);
        Assert.Contains("数量", result.ErrorMessage);
    }

    [Fact]
    public void UnsupportedItemAndUnavailableDataNeverDispatch()
    {
        var controller = new QuickProductionController(new PluginOperationController());
        var dispatches = 0;
        Task Execute(OrderImport _, CancellationToken __)
        {
            dispatches++;
            return Task.CompletedTask;
        }

        var unsupported = controller.TryStart(
            new ItemCatalogEntry(1, "Unsupported", 0, false, false, false),
            1, false, false, false, null, true, null, Execute);
        var unavailable = controller.TryStart(
            new ItemCatalogEntry(2, "Craftable", 0, true, false, false),
            1, false, false, false, null, false, "load failed", Execute);

        Assert.False(unsupported.Started);
        Assert.False(unavailable.Started);
        Assert.Equal("load failed", unavailable.ErrorMessage);
        Assert.Equal(0, dispatches);
    }

    [Fact]
    public async Task ExistingOperationPreventsSecondDispatch()
    {
        var operations = new PluginOperationController();
        var controller = new QuickProductionController(operations);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new ItemCatalogEntry(1, "Item", 0, true, false, false);

        var first = controller.TryStart(
            item, 1, false, false, false, null, true, null,
            (_, _) => release.Task);
        var second = controller.TryStart(
            item, 1, false, false, false, null, true, null,
            (_, _) => Task.CompletedTask);

        Assert.True(first.Started);
        Assert.False(second.Started);
        release.SetResult();
        await WaitUntilAsync(() => !operations.IsRunning);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (!predicate())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for controller state.");
            await Task.Delay(10);
        }
    }
}
