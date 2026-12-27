using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class DirectPurchaseControllerTests
{
    [Fact]
    public async Task ValidRequestDispatchesOneExactMarketPurchase()
    {
        var operations = new PluginOperationController();
        var purchase = new RecordingPurchaseService(
            ExternalRunResult.Completed("inventory confirmed"));
        var controller = new DirectPurchaseController(operations, purchase);
        var completion = new TaskCompletionSource<ExternalRunResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var started = controller.TryStart(
            new ItemCatalogEntry(44039, "风芹", 0, false, true, false),
            quantity: 6,
            hq: false,
            maxUnitPrice: 321,
            result =>
            {
                completion.TrySetResult(result);
            });

        var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => !operations.IsRunning);

        Assert.True(started.Started, started.ErrorMessage);
        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(
            (44039u, 6, MaterialSourceType.MarketBoard, false, 321),
            Assert.Single(purchase.Requests));
    }

    [Fact]
    public async Task ZeroMaximumUnitPriceDispatchesLowestPriceRequest()
    {
        var purchase = new RecordingPurchaseService(ExternalRunResult.Completed());
        var operations = new PluginOperationController();
        var controller = new DirectPurchaseController(operations, purchase);
        var completion = new TaskCompletionSource<ExternalRunResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var started = controller.TryStart(
            new ItemCatalogEntry(44039, "风芹", 0, false, true, false),
            quantity: 1,
            hq: false,
            maxUnitPrice: 0,
            result =>
            {
                completion.TrySetResult(result);
            });

        await completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => !operations.IsRunning);

        Assert.True(started.Started, started.ErrorMessage);
        Assert.Equal(
            (44039u, 1, MaterialSourceType.MarketBoard, false, 0),
            Assert.Single(purchase.Requests));
    }

    [Fact]
    public async Task ExistingOperationPreventsPurchaseDispatch()
    {
        var operations = new PluginOperationController();
        var release = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(operations.TryStart("existing operation", _ => release.Task));
        var purchase = new RecordingPurchaseService(ExternalRunResult.Completed());
        var controller = new DirectPurchaseController(operations, purchase);

        var started = controller.TryStart(
            new ItemCatalogEntry(44039, "风芹", 0, false, true, false),
            quantity: 1,
            hq: false,
            maxUnitPrice: 321,
            _ => { });

        Assert.False(started.Started);
        Assert.Contains("existing operation", started.ErrorMessage);
        Assert.Empty(purchase.Requests);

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

    private sealed class RecordingPurchaseService(ExternalRunResult result)
        : IExternalPurchaseService
    {
        public System.Collections.Generic.List<(
            uint ItemId,
            int Quantity,
            MaterialSourceType Source,
            bool Hq,
            int MaxUnitPrice)> Requests { get; } = [];

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(IntegrationStatus.Available("Omni Toolbox", false));

        public IntegrationStatus GetStatus()
            => IntegrationStatus.Available("Omni Toolbox", false);

        public Task<ExternalRunResult> ExecutePurchaseAsync(
            uint itemId,
            int quantity,
            MaterialSourceType source,
            bool isHq,
            int maxUnitPrice,
            CancellationToken cancellationToken = default)
        {
            Requests.Add((itemId, quantity, source, isHq, maxUnitPrice));
            return Task.FromResult(result);
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ExternalRunResult.Cancelled());

        public void Dispose()
        {
        }
    }
}
