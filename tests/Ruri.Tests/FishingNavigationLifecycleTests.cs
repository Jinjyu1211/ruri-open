using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Travel;
using Xunit;

namespace Ruri.Tests;

public sealed class FishingNavigationLifecycleTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task LocalTravel_ClaimsOnlyAnIdleVnavmeshPath_AndStopsOnCancellation()
    {
        using var harness = new NavigationHarness();
        await harness.Vnavmesh.ProbeAsync();
        harness.SimpleMoveInProgress = true;

        Assert.False(await harness.Vnavmesh.TravelTo(new Vector3(1, 2, 3)));
        Assert.Equal(0, harness.PathfindCalls);

        harness.SimpleMoveInProgress = false;
        using var cancellation = new CancellationTokenSource();
        var travel = harness.Vnavmesh.TravelTo(
            new Vector3(1, 2, 3),
            cancellationToken: cancellation.Token);
        await harness.PathfindEntered.Task.WaitAsync(TestTimeout);

        cancellation.Cancel();
        var cancelled = await travel.WaitAsync(TestTimeout);

        Assert.False(cancelled);
        Assert.True(harness.StopCalls > 0);
    }

    [Fact]
    public async Task CrossAreaTravel_RejectsWhenNativeAetheryteIsUnavailable()
    {
        using var harness = new NavigationHarness();
        await harness.Lifestream.ProbeAsync();

        var result = await harness.Lifestream.TravelToArea("Limsa Lominsa", new Vector3(4, 5, 6));

        Assert.False(result);
        Assert.Equal(0, harness.LifestreamCommands);
        Assert.Equal(0, harness.PathfindCalls);
    }

    [Fact]
    public async Task MissingLifestream_RejectsCrossAreaTravelWithoutDispatch()
    {
        using var harness = new NavigationHarness(includeLifestream: false);
        var result = await harness.Lifestream.TravelToArea("Limsa Lominsa", new Vector3(4, 5, 6));

        Assert.False(result);
        Assert.Equal(0, harness.LifestreamCommands);
        Assert.Equal(0, harness.PathfindCalls);
    }

    [Fact]
    public async Task AetheryteTravel_UsesTeleportIdBeforeStartingLocalPath()
    {
        using var harness = new NavigationHarness
        {
            AutoCompleteVnavmesh = true,
            TeleportArrivalTerritory = 10,
        };
        harness.CurrentLocation = LocationAt(
            territoryId: 10,
            new ReturnLocationPoint(400, 0, 400));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        var result = await harness.Lifestream.TravelViaAetheryte(
            30,
            "Aetheryte",
            10,
            new Vector3(1, 2, 3),
            cancellationToken: timeout.Token);

        Assert.True(result);
        Assert.Equal(1, harness.TeleportCalls);
        Assert.Equal(30u, harness.LastTeleportAetheryteId);
        Assert.Equal(1, harness.PathfindCalls);
    }

    private static CityCrystal Crystal(uint id, uint territory) => new(id, territory, default, 1, true, true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CityWalk_GoesOnAfterTheAethernetWhateverItDid(bool throws)
    {
        using var harness = new NavigationHarness { AutoCompleteVnavmesh = true };
        var city = new FakeCity { Throws = throws };
        harness.Vnavmesh.City = city;

        Assert.True(await harness.Vnavmesh.TravelTo(new Vector3(1, 2, 3)).WaitAsync(TestTimeout));
        Assert.Equal((1, 1), (city.Shortened, harness.PathfindCalls));
    }

    [Fact]
    public async Task CityWalk_StopEndsTheRideAndTheTrip()
    {
        using var harness = new NavigationHarness { AutoCompleteVnavmesh = true };
        var city = new FakeCity { Hangs = true };
        harness.Vnavmesh.City = city;

        var travel = harness.Vnavmesh.TravelTo(new Vector3(1, 2, 3));
        await city.Entered.Task.WaitAsync(TestTimeout);
        Assert.True(harness.Vnavmesh.IsNavigating);
        harness.Vnavmesh.Stop();

        Assert.False(await travel.WaitAsync(TestTimeout));
        Assert.Equal(0, harness.PathfindCalls);
    }

    [Fact]
    public async Task CityTravel_ReplacesTheTeleportWhenTheAethernetIsFaster()
    {
        using var harness = new NavigationHarness { AutoCompleteVnavmesh = true };
        var city = new FakeCity { Route = new CityRoute(null, Crystal(41, 128), Crystal(8, 129), 20) };
        harness.Vnavmesh.City = harness.Lifestream.City = city;

        Assert.True(await harness.Lifestream.TravelViaAetheryte(8, "City", 129, new Vector3(1, 2, 3)).WaitAsync(TestTimeout));
        Assert.Equal((1, 0, 1), (city.Rides, harness.TeleportCalls, harness.PathfindCalls));
    }

    [Fact]
    public async Task CityTravel_FailedRideTeleportsAsBefore()
    {
        using var harness = new NavigationHarness { AutoCompleteVnavmesh = true, TeleportArrivalTerritory = 129 };
        harness.CurrentLocation = LocationAt(territoryId: 128, new ReturnLocationPoint(400, 0, 400));
        var city = new FakeCity { Route = new CityRoute(null, Crystal(41, 128), Crystal(8, 129), 20), RideWorks = false };
        harness.Lifestream.City = city;

        Assert.True(await harness.Lifestream.TravelViaAetheryte(8, "City", 129, new Vector3(1, 2, 3)).WaitAsync(TestTimeout));
        Assert.Equal((1, 1, 8u), (city.Rides, harness.TeleportCalls, harness.LastTeleportAetheryteId));
    }

    [Fact]
    public async Task CityTravel_TeleportsToThePlannedCrystalAndRides()
    {
        using var harness = new NavigationHarness { AutoCompleteVnavmesh = true, TeleportArrivalTerritory = 129 };
        harness.CurrentLocation = LocationAt(territoryId: 10, new ReturnLocationPoint(400, 0, 400));
        var city = new FakeCity { Route = new CityRoute(Crystal(8, 129), Crystal(8, 129), Crystal(48, 128), 30) };
        harness.Lifestream.City = city;

        Assert.True(await harness.Lifestream.TravelInCity(128, new Vector3(1, 2, 3)).WaitAsync(TestTimeout));
        Assert.Equal((1, 1, 1), (harness.TeleportCalls, city.Rides, harness.PathfindCalls));
        Assert.Equal(8u, harness.LastTeleportAetheryteId);
    }

    [Fact]
    public async Task CityTravel_OtherZonesAreNotItsBusiness()
    {
        using var harness = new NavigationHarness { AutoCompleteVnavmesh = true };
        harness.Lifestream.City = new FakeCity();
        Assert.Null(await harness.Lifestream.TravelInCity(128, new Vector3(1, 2, 3)).WaitAsync(TestTimeout));
        harness.Lifestream.City = new FakeCity { Throws = true };
        Assert.Null(await harness.Lifestream.TravelInCity(128, new Vector3(1, 2, 3)).WaitAsync(TestTimeout));
        Assert.Equal(0, harness.TeleportCalls + harness.PathfindCalls);
    }

    private sealed class FakeCity : ICityTravel
    {
        public CityRoute? Route { get; init; }

        public bool RideWorks { get; init; } = true;

        public bool Throws { get; init; }

        public bool Hangs { get; init; }

        public int Rides { get; private set; }

        public int Shortened { get; private set; }

        public TaskCompletionSource Entered { get; } = new();

        public Task<CityRoute?> PlanAsync(uint territory, Vector3? destination, CancellationToken cancellationToken)
            => Throws ? throw new InvalidOperationException("x") : Task.FromResult(Route);

        public Task<bool> RideAsync(CityRoute route, Vector3? destination, CancellationToken cancellationToken)
        {
            Rides++;
            return Task.FromResult(RideWorks);
        }

        public async Task<bool> ShortenAsync(Vector3 destination, CancellationToken cancellationToken)
        {
            Shortened++;
            Entered.TrySetResult();
            if (Hangs)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return Throws ? throw new InvalidOperationException("x") : false;
        }
    }

    [Fact]
    public async Task PostGatherReturn_UsesValidatedInnShortcutAndWaitsForCompletion()
    {
        using var harness = new NavigationHarness();

        var travel = harness.Lifestream.ReturnAfterGatherAsync(GatherCompletionDestination.Inn);
        await harness.LifestreamCommandEntered.Task.WaitAsync(TestTimeout);

        Assert.Equal("inn", harness.LastLifestreamCommand);
        await harness.LifestreamBusyObserved.Task.WaitAsync(TestTimeout);
        harness.LifestreamBusy = false;

        var result = await travel.WaitAsync(TestTimeout);
        Assert.True(result.Success);
        Assert.True(result.WasRequested);
        Assert.Contains("旅馆", result.Detail, StringComparison.Ordinal);
        Assert.Equal(0, harness.PathfindCalls);
    }

    [Fact]
    public async Task PostGatherReturn_NoneDoesNotDispatch()
    {
        using var harness = new NavigationHarness();

        var result = await harness.Lifestream.ReturnAfterGatherAsync(GatherCompletionDestination.None);

        Assert.True(result.Success);
        Assert.False(result.WasRequested);
        Assert.Equal(0, harness.LifestreamCommands);
    }

    [Fact]
    public async Task PostGatherReturn_SkipsHomeWhenTheOwnedPlotIsAlreadyCurrent()
    {
        using var harness = new NavigationHarness();
        var owned = new ReturnHouseLocation(339, 21, 4, 17, 0x1001);
        harness.CurrentLocation = LifestreamReturnLocationSnapshot.Known(
            owned,
            owned,
            isInsideHouse: false,
            isInsideInn: false);

        var result = await harness.Lifestream.ReturnAfterGatherAsync(
            GatherCompletionDestination.PrivateEstate);

        Assert.True(result.Success);
        Assert.False(result.WasRequested);
        Assert.Equal(0, harness.LifestreamCommands);
    }

    [Fact]
    public async Task PostGatherReturn_SkipsHomeNearOwnedEntranceWhenCurrentPlotIsSentinel()
    {
        using var harness = new NavigationHarness();
        var owned = new ReturnHouseLocation(339, 1172, 26, 44, 0x4940153001A002C);
        var sentinel = new ReturnHouseLocation(339, 1172, 26, 127, 0x4940153001A00FF);
        harness.CurrentLocation = LifestreamReturnLocationSnapshot.Known(
                sentinel,
                owned,
                isInsideHouse: false,
                isInsideInn: false)
            with
            {
                CurrentPosition = new ReturnLocationPoint(105.0f, 3.0f, -42.0f),
            };
        harness.PlotEntrance = new Vector3(110.0f, 3.0f, -42.0f);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var result = await harness.Lifestream.ReturnAfterGatherAsync(
            GatherCompletionDestination.PrivateEstate,
            timeout.Token);

        Assert.True(result.Success);
        Assert.False(result.WasRequested);
        Assert.Equal(1, harness.PlotEntranceCalls);
        Assert.Equal(0, harness.LifestreamCommands);
    }

    [Fact]
    public async Task PostGatherReturn_SkipsInnWhenAlreadyInsideAnInn()
    {
        using var harness = new NavigationHarness();
        harness.CurrentLocation = LifestreamReturnLocationSnapshot.Known(
            current: null,
            owned: null,
            isInsideHouse: false,
            isInsideInn: true);

        var result = await harness.Lifestream.ReturnAfterGatherAsync(
            GatherCompletionDestination.Inn);

        Assert.True(result.Success);
        Assert.False(result.WasRequested);
        Assert.Equal(0, harness.LifestreamCommands);
    }

    [Fact]
    public async Task ChangeWorld_WaitsForClientReadinessAfterWorldNameAndIpcBecomeIdle()
    {
        using var harness = new NavigationHarness(enableNativeWorldTravel: true);
        harness.CurrentWorld = "白银乡";
        harness.WorldReady = false;

        var travel = harness.Lifestream.ChangeWorldAsync("旅人栈桥");
        await Task.Delay(TimeSpan.FromMilliseconds(50));
        Assert.False(travel.IsCompleted);

        harness.WorldReady = true;
        var result = await travel.WaitAsync(TestTimeout);

        Assert.True(result.Success);
        Assert.Equal("旅人栈桥", harness.CurrentWorld);
    }

    [Fact]
    public async Task ChangeWorld_PrefersNativeAgentDispatchWithoutCallingLifestream()
    {
        using var harness = new NavigationHarness(enableNativeWorldTravel: true);
        harness.CurrentWorld = "白银乡";
        harness.NativeTargetWorld = "旅人栈桥";

        var result = await harness.Lifestream.ChangeWorldAsync("旅人栈桥");

        Assert.True(result.Success, result.Detail);
        Assert.Equal(1, harness.NativeWorldTravelCalls);
        Assert.Equal(0, harness.LifestreamWorldChangeCalls);
        Assert.Equal("旅人栈桥", harness.CurrentWorld);
    }

    [Fact]
    public async Task ChangeWorld_WhenUiChainIsAvailable_SkipsRejectedFastAgentPath()
    {
        using var harness = new NavigationHarness(
            enableNativeWorldTravel: true,
            enableUiWorldVisit: true);
        harness.CurrentWorld = "白银乡";
        harness.NativeTargetWorld = "旅人栈桥";

        var result = await harness.Lifestream.ChangeWorldAsync("旅人栈桥");

        Assert.True(result.Success, result.Detail);
        Assert.Equal(1, harness.UiWorldVisitCalls);
        Assert.Equal(0, harness.NativeWorldTravelCalls);
        Assert.Equal(0, harness.LifestreamWorldChangeCalls);
        Assert.Equal("旅人栈桥", harness.CurrentWorld);
    }

    [Fact]
    public async Task ChangeWorld_WhenUiChainRejects_DoesNotTryFastAgentPath()
    {
        using var harness = new NavigationHarness(
            enableNativeWorldTravel: true,
            enableUiWorldVisit: true,
            acceptUiWorldVisit: false);
        harness.CurrentWorld = "白银乡";

        var result = await harness.Lifestream.ChangeWorldAsync("旅人栈桥");

        Assert.False(result.Success);
        Assert.Equal(1, harness.UiWorldVisitCalls);
        Assert.Equal(0, harness.NativeWorldTravelCalls);
        Assert.Equal(0, harness.LifestreamWorldChangeCalls);
        Assert.Equal("白银乡", harness.CurrentWorld);
    }

    [Fact]
    public async Task ChangeWorld_RejectsWhenNativeAgentRejectsWithoutLifestreamFallback()
    {
        using var harness = new NavigationHarness(
            enableNativeWorldTravel: true,
            acceptNativeWorldTravel: false);
        harness.CurrentWorld = "白银乡";

        var travel = harness.Lifestream.ChangeWorldAsync("旅人栈桥");
        var result = await travel.WaitAsync(TestTimeout);

        Assert.False(result.Success, result.Detail);
        Assert.Equal(1, harness.NativeWorldTravelCalls);
        Assert.Equal(0, harness.LifestreamWorldChangeCalls);
        Assert.Equal("白银乡", harness.CurrentWorld);
    }

    [Fact]
    public async Task ChangeWorld_RejectsWhenNativeRequestIsAcceptedButNeverStarts()
    {
        using var harness = new NavigationHarness(
            enableNativeWorldTravel: true,
            acceptNativeWorldTravel: true,
            nativeChangesWorld: false);
        harness.CurrentWorld = "白银乡";

        var travel = harness.Lifestream.ChangeWorldAsync("旅人栈桥");
        // The startup window is 8s; wait beyond it so the fail-closed path settles.
        var result = await travel.WaitAsync(TimeSpan.FromSeconds(12));

        Assert.False(result.Success, result.Detail);
        Assert.Equal(1, harness.NativeWorldTravelCalls);
        Assert.Equal(0, harness.LifestreamWorldChangeCalls);
        Assert.Equal("白银乡", harness.CurrentWorld);
    }

    private sealed class NavigationHarness : IDisposable
    {
        public NavigationHarness(
            bool includeLifestream = true,
            bool enableNativeWorldTravel = false,
            bool acceptNativeWorldTravel = true,
            bool nativeChangesWorld = true,
            bool enableUiWorldVisit = false,
            bool acceptUiWorldVisit = true)
        {
            var plugin = new FakePluginInterface();
            plugin.Plugins.Add(new InstalledPluginState
            {
                InternalName = "vnavmesh",
                Version = new Version(0, 0, 0, 54),
                IsLoaded = true,
            });
            if (includeLifestream)
            {
                plugin.Plugins.Add(new InstalledPluginState
                {
                    InternalName = "Lifestream",
                    Version = new Version(1, 0),
                    IsLoaded = true,
                });
            }

            plugin.Register("vnavmesh.Nav.IsReady", new FuncCallGate<bool>(() => true));
            plugin.Register("vnavmesh.Path.IsRunning", new FuncCallGate<bool>(() => PathRunning));
            plugin.Register("vnavmesh.Path.GetMovementAllowed", new FuncCallGate<bool>(() => true));
            plugin.Register("vnavmesh.SimpleMove.PathfindInProgress", new FuncCallGate<bool>(() =>
            {
                var busy = SimpleMoveInProgress;
                if (busy)
                    VnavmeshBusyObserved.TrySetResult();
                return busy;
            }));
            plugin.Register("vnavmesh.SimpleMove.PathfindAndMoveTo", new BinaryCallGate<Vector3, bool, bool>(
                function: (_, _) =>
                {
                    PathfindCalls++;
                    SimpleMoveInProgress = true;
                    PathfindEntered.TrySetResult();
                    VnavmeshProbeAndDispatch.TrySetResult();
                    if (AutoCompleteVnavmesh)
                    {
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(25);
                            SimpleMoveInProgress = false;
                        });
                    }
                    return true;
                }));
            plugin.Register("vnavmesh.Path.Stop", new FuncCallGate<object>(action: () =>
            {
                StopCalls++;
                PathRunning = false;
                SimpleMoveInProgress = false;
            }));
            plugin.Register("Lifestream.IsBusy", new FuncCallGate<bool>(() =>
            {
                var busy = LifestreamBusy;
                if (busy)
                    LifestreamBusyObserved.TrySetResult();
                return busy;
            }));
            plugin.Register("Lifestream.ExecuteCommand", new UnaryCallGate<string, object>(action: command =>
            {
                LifestreamCommands++;
                LastLifestreamCommand = command;
                LifestreamCommandEntered.TrySetResult();
                LifestreamBusy = true;
            }));
            plugin.Register("Lifestream.Abort", new FuncCallGate<object>(action: () => LifestreamBusy = false));
            plugin.Register("Lifestream.Teleport", new BinaryCallGate<uint, byte, bool>(
                function: (aetheryteId, _) =>
                {
                    TeleportCalls++;
                    LastTeleportAetheryteId = aetheryteId;
                    CurrentLocation = LocationAt(
                        TeleportArrivalTerritory,
                        new ReturnLocationPoint(5, 0, 5));
                    return true;
                }));
            // Native Telepo is now the primary dispatch path; route the test mock
            // through the same handler so the harness can verify teleport calls.
            NativeTelepo.TeleportHandler = (aetheryteId, _) =>
            {
                TeleportCalls++;
                LastTeleportAetheryteId = aetheryteId;
                CurrentLocation = LocationAt(
                    TeleportArrivalTerritory,
                    new ReturnLocationPoint(5, 0, 5));
                return true;
            };
            plugin.Register("Lifestream.GetPlotEntrance", new BinaryCallGate<uint, int, Vector3?>(
                function: (_, _) =>
                {
                    PlotEntranceCalls++;
                    return PlotEntrance;
                }));
            plugin.Register("Lifestream.CanVisitSameDC", new UnaryCallGate<string, bool>(function: _ => true));
            plugin.Register("Lifestream.ChangeWorld", new UnaryCallGate<string, bool>(function: world =>
            {
                LifestreamWorldChangeCalls++;
                CurrentWorld = world;
                LifestreamBusy = true;
                WorldChangeEntered.TrySetResult();
                return true;
            }));

            Vnavmesh = new VnavmeshIpcNavigator(plugin, Framework, new NullLogger());
            Lifestream = new LifestreamIpcNavigator(
                plugin,
                Framework,
                Vnavmesh,
                new NullLogger(),
                () => CurrentWorld,
                () => WorldReady,
                () => CurrentLocation,
                resolveNativeWorldId: enableNativeWorldTravel ? _ => 1172u : null,
                dispatchNativeWorldTravel: enableNativeWorldTravel
                    ? (_, _) =>
                    {
                        NativeWorldTravelCalls++;
                        if (acceptNativeWorldTravel && nativeChangesWorld)
                            CurrentWorld = NativeTargetWorld;
                        return acceptNativeWorldTravel;
                    }
                    : null,
                readNativeCurrentWorldId: enableNativeWorldTravel ? () => (ushort)21 : null,
                uiWorldVisit: enableUiWorldVisit
                    ? (world, _) =>
                    {
                        UiWorldVisitCalls++;
                        if (acceptUiWorldVisit)
                            CurrentWorld = world;
                        return Task.FromResult(acceptUiWorldVisit);
                    }
                    : null);
        }

        public FakeFramework Framework { get; } = new();
        public VnavmeshIpcNavigator Vnavmesh { get; }
        public LifestreamIpcNavigator Lifestream { get; }
        public bool PathRunning { get; set; }
        public bool SimpleMoveInProgress { get; set; }
        public bool LifestreamBusy { get; set; }
        public bool WorldReady { get; set; } = true;
        public bool AutoCompleteVnavmesh { get; set; }
        public uint TeleportArrivalTerritory { get; set; }
        public LifestreamReturnLocationSnapshot CurrentLocation { get; set; }
        public string CurrentWorld { get; set; } = "白银乡";
        public int PathfindCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int LifestreamCommands { get; private set; }
        public int PlotEntranceCalls { get; private set; }
        public int TeleportCalls { get; private set; }
        public int NativeWorldTravelCalls { get; private set; }
        public int UiWorldVisitCalls { get; private set; }
        public int LifestreamWorldChangeCalls { get; private set; }
        public uint LastTeleportAetheryteId { get; private set; }
        public string NativeTargetWorld { get; set; } = "旅人栈桥";
        public Vector3? PlotEntrance { get; set; }
        public string? LastLifestreamCommand { get; private set; }
        public TaskCompletionSource PathfindEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PathfindRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LifestreamCommandEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LifestreamBusyObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WorldChangeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource VnavmeshProbeAndDispatch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource VnavmeshBusyObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose()
        {
            Lifestream.Dispose();
            Vnavmesh.Dispose();
        }
    }

    private static LifestreamReturnLocationSnapshot LocationAt(
        uint territoryId,
        ReturnLocationPoint position)
        => new(
            IsKnown: true,
            CurrentTerritoryId: territoryId,
            CurrentWorldId: 21,
            HasCurrentResidentialPlot: false,
            CurrentWard: 0,
            CurrentPlot: 0,
            IsInsideHouse: false,
            IsInsideInn: false,
            CurrentHouse: null,
            PrivateEstate: null)
        {
            CurrentPosition = position,
        };

    private sealed class NullLogger : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception ex, string message) { }
    }
}
