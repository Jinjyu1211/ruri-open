using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class SameDataCenterPurchaseServiceTests
{
    [Fact]
    public async Task PurchaseUsesNativeWorldTravelAndReturnsWithoutLifestreamIpc()
    {
        using var fixture = new Fixture(acceptNativeWorldTravel: true);

        var result = await fixture.Service.ExecutePurchaseAsync(
            itemId: 100,
            quantity: 2,
            MaterialSourceType.MarketBoard,
            isHq: false,
            maxUnitPrice: 500,
            fixture.Target);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(2, fixture.NativeTravelCalls);
        Assert.Equal(0, fixture.LifestreamTravelCalls);
        Assert.Equal(1, fixture.Purchase.Calls);
        Assert.Equal(fixture.OriginalWorld, fixture.CurrentWorld);
    }

    [Fact]
    public async Task PurchaseAfterWorldVisit_WaitsForTheArrivalSettleDelay()
    {
        using var fixture = new Fixture(acceptNativeWorldTravel: true, arrivalSettleDelay: TimeSpan.FromMilliseconds(150));
        long? purchasedAt = null;
        fixture.Purchase.OnPurchase = () => purchasedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        var result = await fixture.Service.ExecutePurchaseAsync(
            100, 1, MaterialSourceType.MarketBoard, false, 500, fixture.Target);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.NotNull(purchasedAt);
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(startedAt, purchasedAt!.Value) >= TimeSpan.FromMilliseconds(130));
    }

    [Fact]
    public async Task PurchaseRejectsWhenNativeAgentRejectsWithoutLifestreamFallback()
    {
        using var fixture = new Fixture(acceptNativeWorldTravel: false);

        var result = await fixture.Service.ExecutePurchaseAsync(
            itemId: 100,
            quantity: 2,
            MaterialSourceType.MarketBoard,
            isHq: false,
            maxUnitPrice: 500,
            fixture.Target);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(1, fixture.NativeTravelCalls);
        Assert.Equal(0, fixture.LifestreamTravelCalls);
        Assert.Equal(0, fixture.Purchase.Calls);
        Assert.Equal(fixture.OriginalWorld, fixture.CurrentWorld);
    }

    [Fact]
    public async Task PurchaseBatchVisitsGroupedWorldsOnceAndReturnsAfterCompletion()
    {
        using var fixture = new Fixture(acceptNativeWorldTravel: true);

        var begin = await fixture.Service.BeginPurchaseBatchAsync();
        var first = await fixture.Service.ExecutePurchaseAsync(
            100, 1, MaterialSourceType.MarketBoard, false, 500, fixture.TargetFor(100, "红玉海"));
        var second = await fixture.Service.ExecutePurchaseAsync(
            101, 1, MaterialSourceType.MarketBoard, false, 500, fixture.TargetFor(101, "红玉海"));
        var third = await fixture.Service.ExecutePurchaseAsync(
            102, 1, MaterialSourceType.MarketBoard, false, 500, fixture.TargetFor(102, "神意之地"));
        var complete = await fixture.Service.CompletePurchaseBatchAsync();

        Assert.All(
            new[] { begin, first, second, third, complete },
            result => Assert.Equal(ExternalRunDisposition.Completed, result.Disposition));
        Assert.Equal(3, fixture.NativeTravelCalls);
        Assert.Equal(3, fixture.Purchase.Calls);
        Assert.Equal(fixture.OriginalWorld, fixture.CurrentWorld);
    }

    [Fact]
    public async Task CancelledBatchCompletionSkipsReturnAndClearsBatchStateImmediately()
    {
        using var fixture = new Fixture(acceptNativeWorldTravel: true);

        var begin = await fixture.Service.BeginPurchaseBatchAsync();
        var purchase = await fixture.Service.ExecutePurchaseAsync(
            100, 1, MaterialSourceType.MarketBoard, false, 500, fixture.Target);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var stopwatch = Stopwatch.StartNew();

        var complete = await fixture.Service.CompletePurchaseBatchAsync(cancellation.Token);
        stopwatch.Stop();
        var nextBegin = await fixture.Service.BeginPurchaseBatchAsync();

        Assert.Equal(ExternalRunDisposition.Completed, begin.Disposition);
        Assert.Equal(ExternalRunDisposition.Completed, purchase.Disposition);
        Assert.Equal(ExternalRunDisposition.Cancelled, complete.Disposition);
        Assert.Equal(ExternalRunDisposition.Completed, nextBegin.Disposition);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), stopwatch.Elapsed.ToString());
        Assert.Equal(1, fixture.NativeTravelCalls);
        Assert.Equal("红玉海", fixture.CurrentWorld);
    }

    [Fact]
    public async Task CancelDuringAcceptedPurchase_DoesNotStartReturnTrip()
    {
        using var fixture = new Fixture(acceptNativeWorldTravel: true);
        using var cancellation = new CancellationTokenSource();
        fixture.Purchase.OnPurchase = () => cancellation.Cancel();
        var result = await fixture.Service.ExecutePurchaseAsync(
            100, 1, MaterialSourceType.MarketBoard, false, 500, fixture.Target, cancellation.Token);
        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Equal(1, fixture.Purchase.Calls);
        Assert.Equal(1, fixture.NativeTravelCalls);
        Assert.Equal("红玉海", fixture.CurrentWorld);
    }

    [Fact]
    public async Task CurrentWorldBatchWhileVisiting_ValidatesCurrentWorldRatherThanHomeAnchor()
    {
        using var fixture = new Fixture(true, MarketPurchaseScope.CurrentWorld, homeWorld: "神意之地");
        Assert.Equal(ExternalRunDisposition.Completed, (await fixture.Service.BeginPurchaseBatchAsync()).Disposition);
        var result = await fixture.Service.ExecutePurchaseAsync(
            100, 1, MaterialSourceType.MarketBoard, false, 500, fixture.TargetFor(100, fixture.CurrentWorld));
        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(1, fixture.Purchase.Calls);
        Assert.Equal(0, fixture.NativeTravelCalls);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly LifestreamIpcNavigator _lifestream;
        private readonly VnavmeshIpcNavigator _vnavmesh;
        private readonly bool _acceptNativeWorldTravel;
        private readonly Dictionary<string, uint> _worldIds = new(StringComparer.OrdinalIgnoreCase)
        {
            ["白银乡"] = 101,
            ["红玉海"] = 102,
            ["神意之地"] = 103,
        };
        private readonly Dictionary<uint, string> _worldNames = new()
        {
            [101] = "白银乡",
            [102] = "红玉海",
            [103] = "神意之地",
        };

        public Fixture(bool acceptNativeWorldTravel, MarketPurchaseScope scope = MarketPurchaseScope.SameDataCenter,
            string? homeWorld = null, TimeSpan? arrivalSettleDelay = null)
        {
            _acceptNativeWorldTravel = acceptNativeWorldTravel;
            var plugin = new FakePluginInterface();
            plugin.Plugins.Add(new InstalledPluginState
            {
                InternalName = "Lifestream",
                Version = new Version(1, 0),
                IsLoaded = true,
            });
            plugin.Plugins.Add(new InstalledPluginState
            {
                InternalName = "vnavmesh",
                Version = new Version(0, 0, 0, 54),
                IsLoaded = true,
            });
            plugin.Register("vnavmesh.Nav.IsReady", new FuncCallGate<bool>(() => true));
            plugin.Register("vnavmesh.Path.IsRunning", new FuncCallGate<bool>(() => false));
            plugin.Register("vnavmesh.Path.GetMovementAllowed", new FuncCallGate<bool>(() => true));
            plugin.Register("vnavmesh.SimpleMove.PathfindInProgress", new FuncCallGate<bool>(() => false));
            plugin.Register("vnavmesh.SimpleMove.PathfindAndMoveTo", new BinaryCallGate<Vector3, bool, bool>(
                function: (_, _) => false));
            plugin.Register("vnavmesh.Path.Stop", new FuncCallGate<object>(action: () => { }));
            plugin.Register("Lifestream.IsBusy", new FuncCallGate<bool>(() => false));
            plugin.Register("Lifestream.ExecuteCommand", new UnaryCallGate<string, object>(action: _ => { }));
            plugin.Register("Lifestream.Abort", new FuncCallGate<object>(action: () => { }));
            plugin.Register("Lifestream.GetPlotEntrance", new BinaryCallGate<uint, int, Vector3?>(
                function: (_, _) => null));
            plugin.Register("Lifestream.Teleport", new BinaryCallGate<uint, byte, bool>(
                function: (_, _) => false));
            plugin.Register("Lifestream.CanVisitSameDC", new UnaryCallGate<string, bool>(function: _ => true));
            plugin.Register("Lifestream.ChangeWorld", new UnaryCallGate<string, bool>(function: world =>
            {
                LifestreamTravelCalls++;
                CurrentWorld = world;
                return true;
            }));

            var framework = new FakeFramework();
            var logger = new NullLogger();
            _vnavmesh = new VnavmeshIpcNavigator(plugin, framework, logger);
            _lifestream = new LifestreamIpcNavigator(
                plugin,
                framework,
                _vnavmesh,
                logger,
                () => CurrentWorld,
                () => true,
                resolveNativeWorldId: world => _worldIds.GetValueOrDefault(world),
                dispatchNativeWorldTravel: (worldId, _) =>
                {
                    NativeTravelCalls++;
                    if (_acceptNativeWorldTravel)
                        CurrentWorld = _worldNames[worldId];
                    return _acceptNativeWorldTravel;
                },
                readNativeCurrentWorldId: () => (ushort)_worldIds[CurrentWorld]);
            Purchase = new RecordingPurchaseService();
            Service = new SameDataCenterPurchaseService(
                Purchase,
                _lifestream,
                _ => Task.FromResult<string?>(CurrentWorld),
                logger,
                () => scope,
                _ => Task.FromResult(homeWorld),
                arrivalSettleDelay ?? TimeSpan.Zero);
        }

        public string OriginalWorld { get; } = "白银乡";
        public string CurrentWorld { get; private set; } = "白银乡";
        public int NativeTravelCalls { get; private set; }
        public int LifestreamTravelCalls { get; private set; }
        public RecordingPurchaseService Purchase { get; }
        public SameDataCenterPurchaseService Service { get; }
        public MarketPurchaseTarget Target => TargetFor(100, "红玉海");

        public MarketPurchaseTarget TargetFor(uint itemId, string worldName)
            => new()
            {
                ItemId = itemId,
                WorldId = _worldIds[worldName],
                WorldName = worldName,
            };

        public void Dispose()
        {
            Service.Dispose();
            _lifestream.Dispose();
            _vnavmesh.Dispose();
        }
    }

    private sealed class RecordingPurchaseService : IExternalPurchaseService
    {
        public int Calls { get; private set; }
        public Action? OnPurchase { get; set; }

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(GetStatus());

        public IntegrationStatus GetStatus()
            => IntegrationStatus.Available("purchase", isBusy: false);

        public Task<ExternalRunResult> ExecutePurchaseAsync(
            uint itemId,
            int quantity,
            MaterialSourceType source,
            bool isHq,
            int maxUnitPrice,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            OnPurchase?.Invoke();
            return Task.FromResult(ExternalRunResult.Completed("purchased"));
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ExternalRunResult.Completed());

        public void Dispose() { }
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
