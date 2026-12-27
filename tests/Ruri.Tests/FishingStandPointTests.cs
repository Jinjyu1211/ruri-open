using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Fishing;
using Ruri.Gathering.Data;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// GBR fishing stand positions and the fishing workflow's arrival rules: walk to a recorded
/// stand point, check that Cast works there, fall back to the shore near the map marker, and
/// never start fishing away from the water (2026-10-22 黄金鳗 at 遗产之地).
/// </summary>
public sealed class FishingStandPointTests
{
    private static readonly Vector3 Marker = new(1, 0, 537);

    [Fact]
    public void BundledData_HasTheGoldenEelSpotNearItsMarker()
    {
        var positions = FishingSpotPositions.Load(null);

        var points = positions.Get(325, Marker);

        Assert.True(positions.SpotCount >= 400, $"only {positions.SpotCount} spots");
        Assert.NotEmpty(points);
        // Most used GBR record for 遗产之地: about (2.6, 49.1, 541.9), on the shore at the marker.
        Assert.True(Vector2.Distance(new Vector2(points[0].Position.X, points[0].Position.Z), new Vector2(Marker.X, Marker.Z)) < 10);
        Assert.InRange(points[0].Position.Y, 40, 60);
        Assert.NotEqual(0f, points[0].Rotation);
    }

    [Fact]
    public void Filter_DropsRecordsFiledUnderTheWrongSpot()
    {
        FishingStandPoint[] points =
        [
            new(new Vector3(1200, 10, 1200), 1, 30), // most records, but another lake
            new(new Vector3(5, 10, 540), 1, 10),
            new(new Vector3(-90, 10, 470), 1, 2),    // same lake, other shore
        ];

        var kept = FishingSpotPositions.Filter(points, Marker);

        Assert.Equal(2, kept.Length);
        Assert.DoesNotContain(kept, p => p.Position.X == 1200);
    }

    [Fact]
    public void Filter_WithoutMarkerKeepsTheMostUsedCluster()
    {
        FishingStandPoint[] points =
        [
            new(new Vector3(0, 10, 0), 1, 30),
            new(new Vector3(40, 10, 0), 1, 3),
            new(new Vector3(900, 10, 0), 1, 2),
        ];

        Assert.Equal(2, FishingSpotPositions.Filter(points, null).Length);
    }

    [Fact]
    public void LearnedPoints_ComeFirstAndSurviveReload()
    {
        var dir = Directory.CreateTempSubdirectory("ruri-fishpos-");
        try
        {
            var path = Path.Combine(dir.FullName, "learned.json");
            var learnedAt = new Vector3(3, 49, 545);
            using (var bundled = Bundled())
            {
                var positions = FishingSpotPositions.Load(bundled, path);
                Assert.True(positions.Learn(325, learnedAt, 2.4f));
                Assert.False(positions.Learn(325, learnedAt + new Vector3(0.5f, 0, 0), 2.4f)); // same place
                positions.SaveLearned();
            }

            using (var bundled = Bundled())
            {
                var reloaded = FishingSpotPositions.Load(bundled, path);
                var points = reloaded.Get(325, Marker);
                Assert.True(points[0].Learned);
                Assert.Equal(learnedAt, points[0].Position);
                Assert.Equal(1, points.Count(p => Vector3.Distance(p.Position, learnedAt) < 2f));
            }
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UnreachableStandPoint_IsSkippedForTheNextOne()
    {
        var world = new World { Player = new Vector3(-229, 31, 127) };
        var first = new Vector3(2.6f, 49, 541.9f);
        var second = new Vector3(-62, 53, 455);
        world.Unreachable.Add(first);
        using var harness = new Harness(world, Spot(Stand(first, 2.5f), Stand(second, 0.6f), MarkerPosition()));

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(1, harness.Fisher.ExecuteCount);
        Assert.Equal(second, world.Player);
        Assert.Equal(0.6f, harness.Fisher.PreparedRotations.Last());
        Assert.Equal(0, harness.Fisher.SnapCalls);
        Assert.Equal(new[] { 42u }, harness.Fisher.Remembered);
    }

    [Fact]
    public async Task StandPointWhereCastIsRefused_FallsBackToTheShoreNearTheMarker()
    {
        var world = new World { Player = new Vector3(-229, 31, 127) };
        var stand = new Vector3(2.6f, 49, 541.9f);
        using var harness = new Harness(world, Spot(Stand(stand, 2.5f), MarkerPosition()));
        harness.Fisher.SnapTo = new Vector3(4, 48, 535);
        harness.Fisher.CastRefusedAt.Add(stand);

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.True(result.Disposition == ExternalRunDisposition.Completed, result.Detail);
        Assert.Equal(1, harness.Fisher.SnapCalls);
        Assert.Equal(new Vector3(4, 48, 535), world.Player);
    }

    [Fact]
    public async Task FaultedRun_EndsQuicklyAndSaysWhy()
    {
        // 2026-10-22: after "长时间无法抛竿" the order sat 15 s waiting for fish that could not
        // have been caught, and the final message only said the bags did not grow.
        var world = new World { Player = new Vector3(2.6f, 49, 541.9f) };
        using var harness = new Harness(world, Spot(Stand(new Vector3(2.6f, 49, 541.9f), 2.5f)), verify: TimeSpan.FromSeconds(30));
        harness.Fisher.Execute = (_, _) => ExternalRunResult.Indeterminate("钓鱼停止：长时间无法抛竿。（本次钓到目标 0 条）");
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Contains("长时间无法抛竿", result.Detail);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [Fact]
    public async Task NothingReachable_FailsWithNotAtTheSpotAndNeverFishes()
    {
        var world = new World { Player = new Vector3(-229, 31, 127) };
        var stand = new Vector3(2.6f, 49, 541.9f);
        world.Unreachable.Add(stand);
        using var harness = new Harness(world, Spot(Stand(stand, 2.5f), MarkerPosition()));
        harness.Fisher.SnapTo = null;

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("没到钓场", result.Detail);
        Assert.Equal(0, harness.Fisher.ExecuteCount);
    }

    [Fact]
    public async Task OtherZone_TeleportsOnlyThenMovesToTheStandPointItself()
    {
        // 2026-10-22: after the teleport a vnavmesh ground path walked all the way from the
        // aetheryte. Now the navigator only teleports and the fisher's own (mounted/flying)
        // move takes the last leg, skipping a stand point it cannot reach.
        var world = new World { Player = new Vector3(0, 0, 0), Territory = 339 };
        var first = new Vector3(2.6f, 49, 541.9f);
        var second = new Vector3(-62, 53, 455);
        world.Unreachable.Add(first);
        using var harness = new Harness(world, Spot(Stand(first, 2.5f), Stand(second, 0.6f)), territory: 1191, aetheryte: true);
        world.TeleportWorks = true;

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(1, harness.Navigator.TeleportCalls);
        Assert.Equal(0, harness.Navigator.AetheryteCalls);
        Assert.Equal(2, harness.Fisher.Moves);
        Assert.Equal(second, world.Player);
    }

    [Fact]
    public async Task AlreadyInTheZone_NoTeleportJustMoves()
    {
        var world = new World { Player = new Vector3(-229, 31, 127), Territory = 1191 };
        var stand = new Vector3(2.6f, 49, 541.9f);
        using var harness = new Harness(world, Spot(Stand(stand, 2.5f)), territory: 1191, aetheryte: true);

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(0, harness.Navigator.TeleportCalls + harness.Navigator.AetheryteCalls);
        Assert.Equal(stand, world.Player);
    }

    [Fact]
    public async Task FailedTeleport_OutsideTheZone_IsRejected()
    {
        var world = new World { Player = new Vector3(0, 0, 0), Territory = 339 };
        world.Unreachable.Add(new Vector3(2.6f, 49, 541.9f));
        using var harness = new Harness(world, Spot(Stand(new Vector3(2.6f, 49, 541.9f), 2.5f)), territory: 1191, aetheryte: true);

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("没到钓场", result.Detail);
        Assert.Equal(0, harness.Fisher.ExecuteCount);
    }

    [Fact]
    public async Task SpotAlert_MovesToAnotherRecordedStandPoint()
    {
        var world = new World { Player = new Vector3(-229, 31, 127) };
        var first = new Vector3(2.6f, 49, 541.9f);
        var second = new Vector3(-62, 53, 455);
        using var harness = new Harness(world, Spot(Stand(first, 2.5f), Stand(second, 0.6f)));
        var runs = 0;
        harness.Fisher.Execute = (itemId, quantity) =>
        {
            if (++runs == 1)
                return ExternalRunResult.Indeterminate("钓鱼停止：无法抛竿：鱼好像对你有所警惕，换个地点吧");
            harness.Inventory.Add(itemId, quantity);
            return ExternalRunResult.Completed("idle");
        };

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(2, runs);
        Assert.Equal(second, world.Player);
    }

    [Fact]
    public async Task ClosedWindowFarAway_IsRejectedBeforeTravel()
    {
        var world = new World { Player = new Vector3(-229, 31, 127) };
        var now = DateTimeOffset.UtcNow;
        var window = new FishingWindowSnapshot(now.AddHours(3), now.AddHours(3.2), false);
        using var harness = new Harness(world, Spot(Stand(new Vector3(2.6f, 49, 541.9f), 2.5f)), window: window);

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("时间窗", result.Detail);
        Assert.Equal(0, harness.Navigator.TravelCalls);
        Assert.Equal(0, harness.Fisher.ExecuteCount);
    }

    [Fact]
    public async Task WindowOpeningSoon_IsWaitedForAtTheSpot()
    {
        var world = new World { Player = new Vector3(-229, 31, 127) };
        var opens = DateTimeOffset.UtcNow.AddMilliseconds(400);
        var window = new FishingWindowSnapshot(opens, opens.AddMinutes(10), false);
        using var harness = new Harness(world, Spot(Stand(new Vector3(2.6f, 49, 541.9f), 2.5f)), window: window);
        DateTimeOffset? startedAt = null;
        harness.Fisher.Execute = (itemId, quantity) =>
        {
            startedAt = DateTimeOffset.UtcNow;
            harness.Inventory.Add(itemId, quantity);
            return ExternalRunResult.Completed("idle");
        };

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.True(startedAt >= opens, $"fished at {startedAt:O}, window opens {opens:O}");
    }

    [Fact]
    public async Task WindowThatHasClosed_StopsTheFisherInsteadOfFishingOn()
    {
        var world = new World { Player = new Vector3(-229, 31, 127) };
        var now = DateTimeOffset.UtcNow;
        var window = new FishingWindowSnapshot(now.AddMinutes(-5), now.AddMilliseconds(600), true);
        using var harness = new Harness(world, Spot(Stand(new Vector3(2.6f, 49, 541.9f), 2.5f)), window: window);
        harness.Fisher.Execute = null; // runs until stopped

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions())
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Contains("时间窗已结束", result.Detail);
        Assert.True(harness.Fisher.StopCount >= 1);
    }

    private static readonly Vector3 ClusterA1 = new(560.6f, -76, -599.3f);
    private static readonly Vector3 ClusterA2 = new(546.9f, -76.3f, -594.2f);
    private static readonly Vector3 ClusterB = new(577.5f, -74.4f, -434.2f);
    private static readonly Vector3 ClusterC = new(433.6f, -77.1f, -493.7f);

    [Fact]
    public async Task Spearfish_SearchesTheOtherClustersBeforeGivingUp()
    {
        var world = new World { Player = new Vector3(570, -18, -620), Territory = 1190 };
        using var harness = new Harness(world, Spot(Node(ClusterA1), Node(ClusterA2), Node(ClusterB), Node(ClusterC)), territory: 1190, spotId: SpearSpot);
        var stops = new List<Vector3>();
        harness.Fisher.Execute = (itemId, quantity) =>
        {
            stops.Add(world.Player);
            if (world.Player != ClusterB)
                return ExternalRunResult.Indeterminate(SpearfishReport.NoneFound(80, 0));
            harness.Inventory.Add(itemId, quantity);
            return ExternalRunResult.Completed("刺鱼已停止");
        };

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 5, new FishingExecutionOptions());

        Assert.True(result.Disposition == ExternalRunDisposition.Completed, result.Detail);
        Assert.Equal(new[] { ClusterA1, ClusterC, ClusterB }, stops);
        // A1 and A2 are 15 y apart: one search covers both, so A2 is not visited.
        Assert.Equal(3, stops.Distinct().Count());
    }

    [Fact]
    public async Task Spearfish_StaysAboveTheWater_FollowsA3DPathDown()
    {
        var world = new World { Player = new Vector3(570, -18, -620), Territory = 1190 };
        using var harness = new Harness(world, Spot(Node(ClusterA1)), territory: 1190, spotId: SpearSpot);
        harness.Fisher.MoveStaysAtHeight = -18;

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.True(result.Disposition == ExternalRunDisposition.Completed, result.Detail);
        Assert.Equal(ClusterA1, world.Player);
        Assert.True(harness.Navigator.LastFly);
    }

    [Fact]
    public async Task Spearfish_CannotGetUnderWater_SaysSoForEveryPositionAndNeverSpears()
    {
        var world = new World { Player = new Vector3(570, -18, -620), Territory = 1190 };
        world.Unreachable.AddRange([ClusterA1, ClusterB]);
        using var harness = new Harness(world, Spot(Node(ClusterA1), Node(ClusterB)), territory: 1190, spotId: SpearSpot);
        harness.Fisher.MoveStaysAtHeight = -18;

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("没潜下去", result.Detail);
        Assert.Contains("记录了 2 个鱼影位置", result.Detail);
        Assert.Equal(0, harness.Fisher.ExecuteCount);
    }

    [Fact]
    public async Task Spearfish_NothingAnywhere_ListsEveryPositionTried()
    {
        var world = new World { Player = new Vector3(570, -18, -620), Territory = 1190 };
        using var harness = new Harness(world, Spot(Node(ClusterA1), Node(ClusterB)), territory: 1190, spotId: SpearSpot);
        harness.Fisher.Execute = (_, _) => ExternalRunResult.Indeterminate(SpearfishReport.NoneFound(80, 0));

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions())
            .WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Contains("停止搜索", result.Detail);
        Assert.Contains("(561,-76,-599) 没看到鱼影", result.Detail);
        Assert.Contains("(578,-74,-434) 没看到鱼影", result.Detail);
        Assert.Equal(2 * SpearfishPatrol.MaxLaps, harness.Fisher.ExecuteCount);
    }

    [Fact]
    public async Task Spearfish_BlockedCharacter_IsRejectedBeforeTravel()
    {
        var world = new World { Player = new Vector3(570, -18, -620), Territory = 1190 };
        using var harness = new Harness(world, Spot(Node(ClusterA1)), territory: 1190, spotId: SpearSpot);
        harness.Fisher.Blocker = "捕鱼人副手是空的";

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("捕鱼人副手是空的", result.Detail);
        Assert.Equal(0, harness.Fisher.Moves + harness.Navigator.TravelCalls + harness.Fisher.ExecuteCount);
    }

    [Fact]
    public async Task Spearfish_UsedPoint_GoesToAnotherClusterNotToItsOtherPosition()
    {
        var world = new World { Player = new Vector3(570, -18, -620), Territory = 1190 };
        using var harness = new Harness(world, Spot(Node(ClusterA1), Node(ClusterA2), Node(ClusterB), Node(ClusterC)), territory: 1190, spotId: SpearSpot);
        var stops = new List<Vector3>();
        harness.Fisher.Execute = (itemId, quantity) =>
        {
            stops.Add(world.Player);
            harness.Fisher.Speared.Add(world.Player);
            harness.Inventory.Add(itemId, 1);
            return ExternalRunResult.Indeterminate(SpearfishReport.NoneFound(80, 1));
        };

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 4, new FishingExecutionOptions());

        Assert.True(result.Disposition == ExternalRunDisposition.Completed, result.Detail);
        // Every cluster once, then the one used longest ago; never A1's sister position.
        Assert.Equal(4, stops.Count);
        Assert.Equal(3, stops.Take(3).Distinct().Count());
        Assert.DoesNotContain(ClusterA2, stops.Take(3));
        Assert.True(Vector3.Distance(stops[3], stops[0]) < 20);
        Assert.Equal(4, harness.Fisher.SpearPositions.Count);
    }

    [Fact]
    public async Task Spearfish_PointsThatRefuse_StopAfterTwoClustersWithTheReason()
    {
        var world = new World { Player = new Vector3(570, -18, -620), Territory = 1190 };
        using var harness = new Harness(world, Spot(Node(ClusterA1), Node(ClusterA2), Node(ClusterB), Node(ClusterC)), territory: 1190, spotId: SpearSpot);
        harness.Fisher.Execute = (_, _) => ExternalRunResult.Indeterminate(SpearfishReport.Refused("游戏提示 测试", 0));

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 1, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Contains("游戏提示 测试", result.Detail);
        Assert.Equal(SpearfishPatrol.MaxRefusedStops, harness.Fisher.ExecuteCount);
    }

    private const uint SpearSpot = (1u << 31) | 61;

    private static FishingWorldPosition Node(Vector3 p)
        => new(p.X, p.Y, p.Z, 0, "鱼类数据") { Kind = FishingPositionKind.Node };

    [Theory]
    [InlineData(1, 20)]
    [InlineData(10, 50)]
    [InlineData(500, 999)]
    public void BaitTarget_StocksSeveralCastsPerFish(int fish, int bait)
        => Assert.Equal(bait, FishingAutomationService.BaitTarget(fish));

    [Fact]
    public async Task Bait_IsToppedUpToSeveralCastsAndPredatorBaitIsBoughtToo()
    {
        var world = new World { Player = new Vector3(2.6f, 49, 541.9f) };
        var purchases = new Purchases();
        using var harness = new Harness(world, Spot(Stand(new Vector3(2.6f, 49, 541.9f), 2.5f)), purchases: purchases,
            extraBaits: [600u]);
        harness.Inventory.Add(500, 3);
        purchases.Inventory = harness.Inventory;

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 2, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(new (uint, int)[] { (500u, 17), (600u, 20) }, purchases.Bought);
    }

    [Fact]
    public async Task FailedBaitTopUp_WithSomeBaitLeft_StillFishes()
    {
        var world = new World { Player = new Vector3(2.6f, 49, 541.9f) };
        var purchases = new Purchases { Result = ExternalRunResult.Rejected("商店没开") };
        using var harness = new Harness(world, Spot(Stand(new Vector3(2.6f, 49, 541.9f), 2.5f)), purchases: purchases);
        harness.Inventory.Add(500, 3);

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 2, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(1, harness.Fisher.ExecuteCount);
    }

    [Fact]
    public async Task FailedBaitPurchase_WithNoBaitAtAll_IsNotFished()
    {
        var world = new World { Player = new Vector3(2.6f, 49, 541.9f) };
        var purchases = new Purchases { Result = ExternalRunResult.Rejected("商店没开") };
        using var harness = new Harness(world, Spot(Stand(new Vector3(2.6f, 49, 541.9f), 2.5f)), purchases: purchases);

        var result = await harness.Service.ExecuteFishingOrderAsync(900, 2, new FishingExecutionOptions());

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(0, harness.Fisher.ExecuteCount);
    }

    private static Stream Bundled()
        => typeof(FishingSpotPositions).Assembly.GetManifestResourceStream(FishingSpotPositions.ResourceName)!;

    private static FishingWorldPosition Stand(Vector3 p, float rotation)
        => new(p.X, p.Y, p.Z, rotation, "GBR 钓鱼记录") { Kind = FishingPositionKind.Stand };

    private static FishingWorldPosition MarkerPosition()
        => new(Marker.X, 0, Marker.Z, 0, "鱼类数据 map marker") { Kind = FishingPositionKind.Marker };

    private static FishingWorldPosition[] Spot(params FishingWorldPosition[] positions) => positions;

    /// <summary>Player position shared by the fake navigator and the fake fisher.</summary>
    private sealed class World
    {
        public Vector3 Player { get; set; }
        public uint Territory { get; set; }
        public bool TeleportWorks { get; set; }
        public List<Vector3> Unreachable { get; } = [];
    }

    private sealed class Harness : IDisposable
    {
        public Harness(
            World world,
            IReadOnlyList<FishingWorldPosition> positions,
            uint territory = 0,
            bool aetheryte = false,
            FishingWindowSnapshot? window = null,
            Purchases? purchases = null,
            uint[]? extraBaits = null,
            TimeSpan? verify = null,
            uint spotId = 42)
        {
            Inventory = new Inventory();
            if (purchases == null)
                Inventory.Add(500, 50);
            Navigator = new Navigator(world);
            Fisher = new Fisher(world, Inventory, Navigator);
            var snapshot = new FishLocationSnapshot(
                900, "黄金鳗", 500, "测试饵",
                new FishSpotSnapshot(spotId, "遗产之地", territory, 1, 10, 20, 5, aetheryte ? 212u : 0u, aetheryte ? "雷转质矿场" : string.Empty,
                    positions, window),
                [])
            {
                AdditionalBaitIds = extraBaits ?? [],
            };
            Service = new FishingAutomationService(
                new Data(snapshot), Navigator, Fisher, Inventory, purchases, new GameState(world), new NullLogger())
            {
                FailedRunInventoryTimeout = TimeSpan.FromMilliseconds(100),
                InventoryVerificationTimeout = verify ?? TimeSpan.FromMilliseconds(300),
                SpotAlertSettleDelay = TimeSpan.Zero,
            };
        }

        public Inventory Inventory { get; }
        public Navigator Navigator { get; }
        public Fisher Fisher { get; }
        public FishingAutomationService Service { get; }

        public void Dispose() => Service.Dispose();
    }

    private sealed class Navigator(World world) : INavigator
    {
        public int TravelCalls { get; private set; }
        public bool LastFly { get; private set; }
        public int AetheryteCalls { get; private set; }
        public int TeleportCalls { get; private set; }
        public bool IsNavigating => false;

        public Task<bool?> TeleportToAetheryte(uint aetheryteId, string aetheryteName, uint territoryId, CancellationToken cancellationToken = default)
        {
            TeleportCalls++;
            if (!world.TeleportWorks)
                return Task.FromResult<bool?>(false);
            world.Territory = territoryId;
            return Task.FromResult<bool?>(true);
        }

        public Task<bool> TravelTo(Vector3 position, bool skipLanding = false, CancellationToken cancellationToken = default)
        {
            TravelCalls++;
            LastFly = skipLanding;
            if (world.Unreachable.Any(u => Vector3.Distance(u, position) < 0.5f))
                return Task.FromResult(false);
            world.Player = position;
            return Task.FromResult(true);
        }

        public Task<bool> TravelToArea(string areaName, Vector3 position, bool skipLanding = false, CancellationToken cancellationToken = default)
            => TravelTo(position, skipLanding, cancellationToken);

        public Task<bool> TravelViaAetheryte(uint aetheryteId, string aetheryteName, uint territoryId, Vector3 position,
            bool skipLanding = false, CancellationToken cancellationToken = default)
        {
            AetheryteCalls++;
            if (world.Territory == 0 || territoryId == 0 || world.Territory == 339 && world.Unreachable.Count > 0)
                return Task.FromResult(false);
            world.Territory = territoryId;
            return TravelTo(position, skipLanding, cancellationToken);
        }

        public void Stop()
        {
        }
    }

    private sealed class Fisher(World world, Inventory inventory, Navigator navigator) : IExternalFishingService, IFishingPositionService
    {
        public int Moves { get; private set; }
        public float? MoveStaysAtHeight { get; set; }
        public string? Blocker { get; set; }
        public List<Vector3> Speared { get; } = [];
        public IReadOnlyList<Vector3> SpearPositions { get; private set; } = [];

        public void SetSpearPositions(IReadOnlyList<Vector3> positions) => SpearPositions = positions;

        public IReadOnlyList<Vector3> TakeSpearedPositions()
        {
            var taken = Speared.ToArray();
            Speared.Clear();
            return taken;
        }

        public Task<string?> FindBlockerAsync(uint itemId, CancellationToken cancellationToken = default) => Task.FromResult(Blocker);
        public IReadOnlyList<uint> Baits { get; set; } = [];

        public IReadOnlyList<uint> PlanBaits(uint itemId) => Baits;

        public Task<bool> MoveToAsync(Vector3 target, CancellationToken cancellationToken = default)
        {
            Moves++;
            if (MoveStaysAtHeight is { } height)
            {
                // vnavmesh "arrives" horizontally while the player floats on the water.
                world.Player = target with { Y = height };
                return Task.FromResult(true);
            }

            return navigator.TravelTo(target, cancellationToken: cancellationToken);
        }

        private TaskCompletionSource? _stopped;

        public Func<uint, int, ExternalRunResult>? Execute { get; set; } = (itemId, quantity) =>
        {
            inventory.Add(itemId, quantity);
            return ExternalRunResult.Completed("idle");
        };

        public int ExecuteCount { get; private set; }
        public int StopCount { get; private set; }
        public int SnapCalls { get; private set; }
        public Vector3? SnapTo { get; set; }
        public List<Vector3> CastRefusedAt { get; } = [];
        public List<float?> PreparedRotations { get; } = [];
        public List<uint> Remembered { get; } = [];

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(IntegrationStatus.Available("fisher", false));

        public IntegrationStatus GetStatus() => IntegrationStatus.Available("fisher", false);

        public async Task<ExternalRunResult> ExecuteFishingAsync(uint itemId, int quantity, FishingExecutionOptions options,
            CancellationToken cancellationToken = default)
        {
            ExecuteCount++;
            if (Execute != null)
                return Execute(itemId, quantity);
            _stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await _stopped.Task.WaitAsync(cancellationToken);
            return ExternalRunResult.Completed("钓鱼已停止，本次钓到目标 0 条。");
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            _stopped?.TrySetResult();
            return Task.FromResult(ExternalRunResult.Cancelled("收竿"));
        }

        public Task<Vector3?> ResolveStandPointAsync(Vector3 marker, float radius, CancellationToken cancellationToken = default)
        {
            SnapCalls++;
            return Task.FromResult(SnapTo);
        }

        public Task<Vector3?> GetPlayerPositionAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<Vector3?>(world.Player);

        public Task<string?> PrepareToFishAsync(uint itemId, float? rotation, CancellationToken cancellationToken = default)
        {
            PreparedRotations.Add(rotation);
            return Task.FromResult(CastRefusedAt.Any(p => Vector3.Distance(p, world.Player) < 1f) ? "这里抛不了竿" : null);
        }

        public Task RememberStandPointAsync(uint spotId, CancellationToken cancellationToken = default)
        {
            Remembered.Add(spotId);
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }

    private sealed class Purchases : IExternalPurchaseService
    {
        public ExternalRunResult Result { get; init; } = ExternalRunResult.Completed("bought");
        public Inventory? Inventory { get; set; }
        public List<(uint ItemId, int Quantity)> Bought { get; } = [];

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(IntegrationStatus.Available("purchase", false));

        public IntegrationStatus GetStatus() => IntegrationStatus.Available("purchase", false);

        public Task<ExternalRunResult> ExecutePurchaseAsync(uint itemId, int quantity, MaterialSourceType source, bool isHq, int maxUnitPrice,
            CancellationToken cancellationToken = default)
        {
            Bought.Add((itemId, quantity));
            if (Result.Disposition == ExternalRunDisposition.Completed)
                Inventory?.Add(itemId, quantity);
            return Task.FromResult(Result);
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ExternalRunResult.Cancelled());

        public void Dispose()
        {
        }
    }

    private sealed class Data(FishLocationSnapshot snapshot) : IFishingDataProvider
    {
        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(IntegrationStatus.Available("data", false));

        public IntegrationStatus GetStatus() => IntegrationStatus.Available("data", false);

        public Task<FishLocationResult> GetFishLocationAsync(FishLocationQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(FishLocationResult.Available(snapshot));

        public void Dispose()
        {
        }
    }

    private sealed class GameState(World world) : IGameStateProvider
    {
        public Ruri.Core.Models.GameState GetState() => new() { TerritoryId = world.Territory };
    }

    private sealed class Inventory : IInventoryProvider
    {
        private readonly Dictionary<uint, int> _items = [];

        public void Add(uint itemId, int quantity)
        {
            lock (_items)
                _items[itemId] = _items.GetValueOrDefault(itemId) + quantity;
        }

        public InventorySnapshot GetSnapshot()
        {
            lock (_items)
                return new InventorySnapshot { Items = _items.ToDictionary(x => x.Key, x => (x.Value, 0)), EmptySlots = 100 };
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
