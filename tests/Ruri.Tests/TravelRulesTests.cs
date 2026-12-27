using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Interfaces;
using Ruri.Gathering.Data;
using Ruri.Gathering.Runtime;
using Xunit;

namespace Ruri.Tests;

/// <summary>2026-11-23: fly/walk choices, and timed nodes that never show up.</summary>
public sealed class TravelRulesTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private static readonly DateTimeOffset Now = new(2026, 11, 23, 11, 43, 20, TimeSpan.Zero);

    private static TravelSituation Hop(float flat) => new(
        UseFlight: true, ZoneAllowsFlight: true, Mounted: true, InFlight: true, FinalApproach: false,
        Flat: flat, Distance: flat, MountDistance: 25f, FlightFailedHere: false);

    [Theory]
    // The hops the owner saw walked: 22 and 25 y between recorded positions, while flying.
    [InlineData(12f)]
    [InlineData(22.7f)]
    [InlineData(25.6f)]
    public void Hop_StaysInTheAir(float flat)
        => Assert.True(TravelRules.Choose(Hop(flat)).Fly);

    [Theory]
    [InlineData(19f, false)]
    [InlineData(21f, true)]
    public void FinalApproach_GoesOnTheGroundOnlyUnderTwentyYalms(float flat, bool fly)
        => Assert.Equal(fly, TravelRules.Choose(Hop(flat) with { FinalApproach = true }).Fly);

    [Fact]
    public void FinalApproach_HoveringHighAboveACloseNode_IsNotFar()
        => Assert.False(TravelRules.Choose(Hop(5f) with { FinalApproach = true, Distance = 60f }).Fly);

    [Theory]
    [InlineData(24f, 24f, false)]
    [InlineData(26f, 26f, true)]
    [InlineData(20f, 30f, true)] // up a cliff: the ground path is far longer than 25 y
    public void MountedOnTheGround_RidesOnlyShortPaths(float flat, float distance, bool fly)
        => Assert.Equal(fly, TravelRules.Choose(Hop(flat) with { InFlight = false, Distance = distance }).Fly);

    [Fact]
    public void MountedOnTheGround_ALargeMountDistanceDoesNotMeanRiding()
        => Assert.True(TravelRules.Choose(Hop(60f) with { InFlight = false, MountDistance = 200f }).Fly);

    [Fact]
    public void NeverFlies_OnFoot_WithoutFlight_OrWhereAFlightFailed()
    {
        Assert.False(TravelRules.Choose(Hop(100f) with { Mounted = false, InFlight = false }).Fly);
        Assert.False(TravelRules.Choose(Hop(100f) with { UseFlight = false }).Fly);
        Assert.False(TravelRules.Choose(Hop(100f) with { ZoneAllowsFlight = false }).Fly);
        Assert.False(TravelRules.Choose(Hop(100f) with { FlightFailedHere = true }).Fly);
    }

    [Theory]
    [InlineData(1, 30, 30, false)]
    [InlineData(1, 45, 45, true)]
    [InlineData(1, 300, 15, false)] // arrived late: one quick lap is not enough
    [InlineData(2, 300, 15, true)]
    [InlineData(2, 15, 15, false)] // it may still be about to appear
    [InlineData(2, 300, 4, false)] // single recorded position, over in a moment
    [InlineData(0, 300, 300, false)]
    public void TimedNode_IsGivenUpAfterTwoLapsOrFortySeconds(int laps, int openSeconds, int lookedSeconds, bool giveUp)
        => Assert.Equal(giveUp, TimedNodeWatch.ShouldGiveUp(laps, TimeSpan.FromSeconds(openSeconds), TimeSpan.FromSeconds(lookedSeconds)));

    [Theory]
    [InlineData(NodeKind.Regular, false)]
    [InlineData(NodeKind.Clouded, false)]
    [InlineData(NodeKind.Ephemeral, true)]
    [InlineData(NodeKind.Unspoiled, true)]
    [InlineData(NodeKind.Legendary, true)]
    public void RevealBuff_IsNeededForEveryTimedNode(NodeKind kind, bool needed)
        => Assert.Equal(needed, TimedNodeWatch.NeedsReveal(kind));

    [Fact]
    public void Reason_SaysWhatHappened()
    {
        Assert.Contains("没有出现（3 个已知位置都看过了）", TimedNodeWatch.Reason("艾休凯亚尼荒原", 3, seen: false, revealed: true, "山岳之相"));
        Assert.Contains("山岳之相没能开启", TimedNodeWatch.Reason("艾休凯亚尼荒原", 3, seen: false, revealed: false, "山岳之相"));
        Assert.Contains("看到了", TimedNodeWatch.Reason("艾休凯亚尼荒原", 3, seen: true, revealed: true, "山岳之相"));
    }

    [Fact]
    public void NodeMemory_AnUnavailableNodeIsSkippedForItsWindowOnly()
    {
        var memory = new TimedNodeMemory();
        memory.SetCharacter(1);
        var end = Now + TimeSpan.FromSeconds(350);
        memory.RecordUnavailable(1023, end, "没出现");

        Assert.Contains(1023u, memory.ExhaustedFor(43921, Now));
        Assert.Contains(1023u, memory.ExhaustedFor(1, Now));
        Assert.Equal("没出现", memory.UnavailableReason(1023, Now));
        Assert.Empty(memory.ExhaustedFor(43921, end));
        Assert.Null(memory.UnavailableReason(1023, end));
        memory.SetCharacter(2);
        Assert.Null(memory.UnavailableReason(1023, Now));
    }

    [Fact]
    public void Planner_SkipsTheUnavailableWindowAndPlansTheNext()
    {
        var territory = new TerritoryInfo
        {
            Id = 1190, Name = "夏劳尼荒野", MapId = 1, SizeFactor = 1, MapOffsetX = 0, MapOffsetY = 0, AetherCurrentSet = 29, WeatherRateId = 0,
        };
        // GatheringRarePopTimeTable 132: ET 8:00 and 20:00, two hours each.
        var node = new NodeInfo
        {
            BaseId = 1023, Job = GatherJob.Miner, Level = 100, Kind = NodeKind.Unspoiled,
            Uptime = HourMask.FromHhmm(800, 1000).Union(HourMask.FromHhmm(2000, 2200)),
            Territory = territory, PlaceName = "艾休凯亚尼荒原", PointIds = [34983], Center = null, Radius = 10,
        };
        var item = new GatherItemInfo
        {
            ItemId = 43921, GatheringItemId = 10192, Name = "收藏用菱镁矿", Level = 100,
            Hidden = false, Collectable = true, Crystal = false, TreasureMap = false,
        };
        item.Nodes.Add(node);
        var memory = new TimedNodeMemory();
        var first = NodePlanner.Choose(item, Now, 1190, 16, _ => 100, memory.ExhaustedFor(item.ItemId, Now), true, out _)!;
        Assert.True(first.IsUp(Now));

        memory.RecordUnavailable(1023, first.Window.End, "没出现");
        var next = NodePlanner.Choose(item, Now, 1190, 16, _ => 100, memory.ExhaustedFor(item.ItemId, Now), true, out _)!;
        Assert.False(next.IsUp(Now));
        Assert.Equal(Now + TimeSpan.FromSeconds(12 * 175), next.Window.Start);
    }

    private static readonly FlightTravelState Field = new(
        ZoneAllowsFlight: true, InDuty: false, Diving: false, Mounted: false, Mounting: false, InFlight: false, CanMount: true);

    private static readonly FlightTravelSettings Settings = new(UseFlight: true, MountId: 0, MountDistance: 25f);

    [Fact]
    public void Trip_FliesOnlyFarWhereThePlayerCanFly()
    {
        Assert.Equal(FlightTravelChoice.MountThenFly, FlightTravelPolicy.Choose(Field, Settings, 41f).Choice);
        Assert.Equal(FlightTravelChoice.Fly, FlightTravelPolicy.Choose(Field with { Mounted = true }, Settings, 61f).Choice);
        Assert.Equal(FlightTravelChoice.Ground, FlightTravelPolicy.Choose(Field, Settings, 40f).Choice);
        Assert.Equal(FlightTravelChoice.Ground, FlightTravelPolicy.Choose(Field, Settings with { MountDistance = 100f }, 90f).Choice);
        // Cities and zones whose currents are incomplete.
        Assert.Equal(FlightTravelChoice.Ground, FlightTravelPolicy.Choose(Field with { ZoneAllowsFlight = false }, Settings, 500f).Choice);
        Assert.Equal(FlightTravelChoice.Ground, FlightTravelPolicy.Choose(Field with { InDuty = true }, Settings, 500f).Choice);
        Assert.Equal(FlightTravelChoice.Ground, FlightTravelPolicy.Choose(Field with { Diving = true }, Settings, 500f).Choice);
        Assert.Equal(FlightTravelChoice.Ground, FlightTravelPolicy.Choose(Field, Settings with { UseFlight = false }, 500f).Choice);
        Assert.Equal(FlightTravelChoice.Ground, FlightTravelPolicy.Choose(Field, Settings, float.NaN).Choice);
    }

    [Fact]
    public async Task Navigator_FarTrip_MountsFliesLandsAndArrives()
    {
        using var harness = new TripHarness(Field);
        var target = new Vector3(300, 5, 0);
        harness.OnMove = (_, _) => harness.Position = target;

        Assert.True(await harness.Navigator.TravelTo(target).WaitAsync(TestTimeout));
        Assert.Equal([true], harness.Moves);
        Assert.Equal(1, harness.Game.Mounts);
        Assert.False(harness.Game.State.Mounted);
        Assert.False(harness.Navigator.IsNavigating);
    }

    [Fact]
    public async Task Navigator_FlightThatEndsShort_WalksTheRest()
    {
        using var harness = new TripHarness(Field);
        var target = new Vector3(300, 5, 0);
        harness.OnMove = (_, fly) => harness.Position = fly ? new Vector3(250, 40, 0) : target;

        Assert.True(await harness.Navigator.TravelTo(target).WaitAsync(TestTimeout));
        Assert.Equal([true, false], harness.Moves);
    }

    [Fact]
    public async Task Navigator_FlightThatEndsOnTheRoof_WalksToTheTarget()
    {
        using var harness = new TripHarness(Field);
        var target = new Vector3(300, 5, 0);
        harness.OnMove = (_, fly) => harness.Position = fly ? target + new Vector3(0, 15, 0) : target;

        Assert.True(await harness.Navigator.TravelTo(target).WaitAsync(TestTimeout));
        Assert.Equal([true, false], harness.Moves);
    }

    [Fact]
    public async Task Navigator_CannotLand_IsNotArrival()
    {
        using var harness = new TripHarness(Field);
        harness.Game.CannotLand = true;
        var target = new Vector3(300, 5, 0);
        harness.OnMove = (_, _) => harness.Position = target;

        Assert.False(await harness.Navigator.TravelTo(target).WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal([true], harness.Moves);
    }

    [Fact]
    public async Task Navigator_MountRefused_WalksAsBefore()
    {
        using var harness = new TripHarness(Field with { CanMount = false });
        var target = new Vector3(300, 5, 0);
        harness.OnMove = (_, _) => harness.Position = target;

        Assert.True(await harness.Navigator.TravelTo(target).WaitAsync(TestTimeout));
        Assert.Equal([false], harness.Moves);
        Assert.Equal(0, harness.Game.Mounts);
    }

    [Fact]
    public async Task Navigator_City_WalksWithoutMounting()
    {
        using var harness = new TripHarness(Field with { ZoneAllowsFlight = false });
        var target = new Vector3(300, 5, 0);
        harness.OnMove = (_, _) => harness.Position = target;

        Assert.True(await harness.Navigator.TravelTo(target).WaitAsync(TestTimeout));
        Assert.Equal([false], harness.Moves);
        Assert.Equal(0, harness.Game.Mounts);
        Assert.Equal(0, harness.Game.Dismounts);
    }

    [Fact]
    public async Task Navigator_CallerThatFliesItself_IsLeftMounted()
    {
        using var harness = new TripHarness(Field with { Mounted = true });
        var target = new Vector3(300, 5, 0);
        harness.OnMove = (_, _) => harness.Position = target;

        Assert.True(await harness.Navigator.TravelTo(target, skipLanding: true).WaitAsync(TestTimeout));
        Assert.Equal([true], harness.Moves);
        Assert.Equal(0, harness.Game.Dismounts);
    }

    [Fact]
    public async Task Navigator_StoppedInTheAir_DoesNotSetOffOnFoot()
    {
        using var harness = new TripHarness(Field) { KeepRunning = true };
        var travel = harness.Navigator.TravelTo(new Vector3(300, 5, 0));
        await harness.FirstMove.Task.WaitAsync(TestTimeout);
        await Task.Delay(250);
        harness.Navigator.Stop();

        Assert.False(await travel.WaitAsync(TestTimeout));
        Assert.Equal([true], harness.Moves);
    }

    [Fact]
    public async Task Navigator_UnreadableFlightState_WalksAsBefore()
    {
        using var harness = new TripHarness(Field);
        harness.Game.Broken = true;
        var target = new Vector3(300, 5, 0);
        harness.OnMove = (_, _) => harness.Position = target;

        Assert.True(await harness.Navigator.TravelTo(target).WaitAsync(TestTimeout));
        Assert.Equal([false], harness.Moves);
    }

    private sealed class FakeFlightGame(FlightTravelState state) : IFlightTravelGame
    {
        public FlightTravelState State { get; private set; } = state;
        public bool Broken { get; set; }
        public bool CannotLand { get; set; }
        public int Mounts { get; private set; }
        public int Dismounts { get; private set; }

        public FlightTravelSettings ReadSettings() => Settings;

        public FlightTravelState Read() => Broken ? throw new InvalidOperationException("no state") : State;

        public bool Mount(uint mountId)
        {
            Mounts++;
            State = State with { Mounted = true };
            return true;
        }

        public void Dismount()
        {
            Dismounts++;
            if (!CannotLand)
                State = State with { Mounted = false, InFlight = false };
        }
    }

    /// <summary>vnavmesh that is busy for two polls and then ends wherever <see cref="OnMove"/> put the player.</summary>
    private sealed class TripHarness : IDisposable
    {
        private volatile int _busyPolls;

        public TripHarness(FlightTravelState state)
        {
            Game = new FakeFlightGame(state);
            var plugin = new FakePluginInterface();
            plugin.Plugins.Add(new InstalledPluginState { InternalName = "vnavmesh", Version = new Version(0, 0, 0, 54), IsLoaded = true });
            plugin.Register("vnavmesh.Nav.IsReady", new FuncCallGate<bool>(() => true));
            plugin.Register("vnavmesh.Path.IsRunning", new FuncCallGate<bool>(IsRunning));
            plugin.Register("vnavmesh.Path.GetMovementAllowed", new FuncCallGate<bool>(() => true));
            plugin.Register("vnavmesh.SimpleMove.PathfindInProgress", new FuncCallGate<bool>(() => false));
            plugin.Register("vnavmesh.SimpleMove.PathfindAndMoveTo", new BinaryCallGate<Vector3, bool, bool>(function: (to, fly) =>
            {
                Moves.Add(fly);
                OnMove?.Invoke(to, fly);
                _busyPolls = 2;
                FirstMove.TrySetResult();
                return true;
            }));
            plugin.Register("vnavmesh.Path.Stop", new FuncCallGate<object>(action: () => _busyPolls = 0));
            Navigator = new VnavmeshIpcNavigator(plugin, new FakeFramework(), new NullLogger(), () => Position)
            {
                FlightGame = Game,
            };
        }

        public FakeFlightGame Game { get; }
        public VnavmeshIpcNavigator Navigator { get; }
        public Vector3 Position { get; set; }
        public bool KeepRunning { get; init; }
        public List<bool> Moves { get; } = [];
        public TaskCompletionSource FirstMove { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<Vector3, bool>? OnMove { get; set; }

        public void Dispose() => Navigator.Dispose();

        private bool IsRunning()
        {
            if (_busyPolls <= 0)
                return false;
            if (!KeepRunning)
                _busyPolls--;
            return true;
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
