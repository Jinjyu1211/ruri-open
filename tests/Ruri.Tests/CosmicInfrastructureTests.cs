using System.Numerics;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Runtime;
using Xunit;
using static Ruri.Tests.CosmicTestData;

namespace Ruri.Tests;

public sealed class CosmicInfrastructureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ruri-cosmic-tests-" + Guid.NewGuid().ToString("N"));

    public CosmicInfrastructureTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // temp cleanup is best effort
        }
    }

    // ------------------------------------------------------------ sector geometry

    [Fact]
    public void Sector_SpanAndInSectorWrap()
    {
        Assert.Equal(20, SectorGeometry.Span(350, 10), 3);
        Assert.Equal(340, SectorGeometry.Span(10, 350), 3);
        Assert.Equal(359, SectorGeometry.Span(0, 359), 3);
        Assert.Equal(20, SectorGeometry.Span(-10, 10), 3);
        Assert.True(SectorGeometry.InSector(5, 350, 10));
        Assert.True(SectorGeometry.InSector(355, 350, 10));
        Assert.True(SectorGeometry.InSector(-5, 350, 10));
        Assert.False(SectorGeometry.InSector(180, 350, 10));
        Assert.True(SectorGeometry.InSector(180, 0, 359.95f));
        Assert.True(SectorGeometry.InSector(90, 80, 100));
        Assert.False(SectorGeometry.InSector(101, 80, 100));
        Assert.Equal(350, SectorGeometry.Normalize(-10), 3);
        Assert.Equal(10, SectorGeometry.Normalize(370), 3);
    }

    [Fact]
    public void Sector_BearingCompassConvention()
    {
        Assert.Equal(0, SectorGeometry.Bearing(Vector3.Zero, new Vector3(0, 0, -10)), 3);
        Assert.Equal(90, SectorGeometry.Bearing(Vector3.Zero, new Vector3(10, 0, 0)), 3);
        Assert.Equal(180, SectorGeometry.Bearing(Vector3.Zero, new Vector3(0, 0, 10)), 3);
        Assert.Equal(270, SectorGeometry.Bearing(Vector3.Zero, new Vector3(-10, 0, 0)), 3);
        Assert.Equal(45, SectorGeometry.Bearing(new Vector3(1, 0, 1), new Vector3(2, 5, 0)), 3);

        var p = SectorGeometry.PointAt(Vector3.Zero, 90, 2);
        Assert.Equal(2, p.X, 3);
        Assert.Equal(0, p.Z, 3);
    }

    private static bool InArc(float bearing, float start, float span)
    {
        var off = SectorGeometry.Normalize(bearing - start);
        return off <= span + 0.05f || off >= 359.95f;
    }

    [Theory]
    [InlineData(80f, 100f, 0f, -50f)]   // player north, sector east
    [InlineData(80f, 100f, 50f, 0f)]    // player inside the sector
    [InlineData(350f, 10f, 0f, 50f)]    // wrapping sector, player south
    [InlineData(350f, 10f, -50f, -1f)]  // wrapping sector, player west
    public void Sector_StanceStaysInSectorAndDistance(float start, float end, float px, float pz)
    {
        var node = new RouteNode { Position = Vec3Dto.From(new Vector3(10, 5, 10)), SectorStart = start, SectorEnd = end, MinDistance = 1, MaxDistance = 2 };
        var span = SectorGeometry.Span(start, end);
        for (var seed = 0; seed < 60; seed++)
        {
            var p = SectorGeometry.Stance(node, new Vector3(px, 0, pz), 10, new Random(seed));
            var d = Vector2.Distance(new Vector2(p.X, p.Z), new Vector2(10, 10));
            Assert.InRange(d, 0.999f, 2.001f);
            Assert.True(InArc(SectorGeometry.Bearing(node.Position.V, p), start, span), $"seed {seed}: bearing {SectorGeometry.Bearing(node.Position.V, p)}");
            Assert.Equal(5, p.Y);
        }
    }

    [Fact]
    public void Sector_StanceFullCircleAnyAngle()
    {
        var node = new RouteNode { Position = Vec3Dto.From(Vector3.Zero), SectorStart = 0, SectorEnd = 359.95f, MinDistance = 3, MaxDistance = 3 };
        Assert.True(node.FullCircle);
        var p = SectorGeometry.Stance(node, new Vector3(100, 0, 0), 360, new Random(3));
        Assert.Equal(3, p.Length(), 3);
    }

    [Fact]
    public void Sector_LongestArc()
    {
        Assert.Null(SectorGeometry.LongestArc([]));
        Assert.Null(SectorGeometry.LongestArc(new bool[360]));
        Assert.Equal((0f, 359.95f), SectorGeometry.LongestArc(Enumerable.Repeat(true, 360).ToArray()));

        var r = new bool[360];
        for (var i = 350; i < 360; i++) r[i] = true;
        for (var i = 0; i <= 20; i++) r[i] = true;
        for (var i = 100; i <= 110; i++) r[i] = true;
        Assert.Equal((350f, 20f), SectorGeometry.LongestArc(r));

        var simple = new bool[360];
        for (var i = 30; i <= 40; i++) simple[i] = true;
        Assert.Equal((30f, 40f), SectorGeometry.LongestArc(simple));
    }

    // ------------------------------------------------------------ routes

    [Fact]
    public void RouteStore_LearnAppendsNewNodesAndOrdersLoop()
    {
        var store = new RouteStore(null);
        Assert.True(store.Learn(7, Sinus, CosmicJobs.Miner, [(1, new Vector3(0, 0, 0)), (1, new Vector3(100, 0, 0)), (2, new Vector3(10, 0, 0))]));
        var route = store.Get(7)!;
        Assert.Equal("ruri-learned", route.Author);
        Assert.Equal([0f, 10f, 100f], route.Nodes!.Select(n => n.Position.X));
        Assert.All(route.Nodes!, n => Assert.True(n.FullCircle));

        Assert.False(store.Learn(7, Sinus, CosmicJobs.Miner, [(1, new Vector3(0.5f, 0, 0.5f)), (2, new Vector3(10, 0, 1))]));
        Assert.True(store.Learn(7, Sinus, CosmicJobs.Miner, [(3, new Vector3(50, 0, 0))]));
        Assert.Equal(4, store.Get(7)!.Nodes!.Count);
    }

    [Fact]
    public void RouteStore_SaveAndLoadUserDirectory()
    {
        var store = new RouteStore(_dir);
        store.Learn(9, Oizys, CosmicJobs.Botanist, [(1, new Vector3(1, 2, 3))]);
        Assert.True(File.Exists(Path.Combine(_dir, $"route_{Oizys}_9.json")));

        var reload = new RouteStore(_dir);
        reload.LoadUserDirectory();
        var r = reload.Get(9)!;
        Assert.Equal(Oizys, r.Territory);
        Assert.Equal(3, r.Nodes![0].Position.Z);

        File.WriteAllText(Path.Combine(_dir, "broken.json"), "{ not json");
        var warnings = new List<string>();
        new RouteStore(_dir).LoadUserDirectory(warnings.Add);
        Assert.Single(warnings);
    }

    [Fact]
    public void RouteStore_ParseSingleOrArrayAndEmbeddedPriority()
    {
        Assert.Single(RouteStore.Parse("""{"id":5,"territory":1237,"nodes":null}"""));
        Assert.Equal(2, RouteStore.Parse("""[{"id":5},{"id":6,"nodes":[{"baseId":1}]}]""").Count());
        var store = new RouteStore(null);
        store.LoadEmbedded(["""{"id":5,"author":"a"}""", """{"id":5,"author":"b"}"""]);
        Assert.Equal("a", store.Get(5)!.Author);
        Assert.False(store.Get(5)!.HasNodes);
        store.Put(new GatherRoute { Id = 5, Author = "c" });
        Assert.Equal("c", store.Get(5)!.Author);
    }

    private static GatherRoute Route(uint id = 1) => new()
    {
        Id = id,
        Nodes =
        [
            new RouteNode { BaseId = 1, Position = Vec3Dto.From(new Vector3(0, 0, 0)) },
            new RouteNode { BaseId = 2, Position = Vec3Dto.From(new Vector3(50, 0, 0)) },
            new RouteNode { BaseId = 3, Position = Vec3Dto.From(new Vector3(100, 0, 0)) },
        ],
    };

    [Fact]
    public void NodeCursor_FirstEntryStartsAtNearestTargetable()
    {
        var cursor = new NodeCursor();
        var route = Route();
        (uint, Vector3, bool)[] objects = [(1, new Vector3(0, 0, 0), false), (2, new Vector3(50, 0, 0), true), (3, new Vector3(100, 0, 0), true)];
        Assert.Equal(1, cursor.Choose(route, Vector3.Zero, objects, false));
        Assert.Equal(1u, cursor.RouteId);

        Assert.Equal(1, cursor.Choose(route, new Vector3(50, 0, 1), objects, false));
        (uint, Vector3, bool)[] depleted = [(1, new Vector3(0, 0, 0), false), (2, new Vector3(50, 0, 0), false), (3, new Vector3(100, 0, 0), true)];
        Assert.Equal(2, cursor.Choose(route, new Vector3(50, 0, 1), depleted, false));
        Assert.Equal(2, cursor.Choose(route, new Vector3(25, 0, 0), depleted, false)); // between nodes: keep index

        cursor.Reset();
        Assert.Equal(0u, cursor.RouteId);
        Assert.Equal(0, cursor.Choose(route, Vector3.Zero, [], false)); // nothing loaded: index 0
    }

    [Fact]
    public void NodeCursor_SkipsKnownDepletedNodesWhileMoving()
    {
        var cursor = new NodeCursor();
        var route = Route();
        Assert.Equal(2, cursor.Choose(route, new Vector3(95, 0, 0), [], false));
        (uint, Vector3, bool)[] objects = [(1, Vector3.Zero, false), (2, new Vector3(50, 0, 0), false), (3, new Vector3(100, 0, 0), true)];
        Assert.Equal(2, cursor.Choose(route, Vector3.Zero, objects, false));
        cursor.Index = 1;
        Assert.Equal(2, cursor.Choose(route, new Vector3(25, 0, 0), objects, false));
    }

    [Fact]
    public void NodeCursor_PreferNearestTargetable()
    {
        var cursor = new NodeCursor();
        var route = Route();
        (uint, Vector3, bool)[] objects = [(1, new Vector3(0, 0, 0), true), (2, new Vector3(50, 0, 0), false), (3, new Vector3(100, 0, 0), true)];
        cursor.Choose(route, Vector3.Zero, objects, true);
        Assert.Equal(2, cursor.Choose(route, new Vector3(52, 0, 0), objects, true));
        Assert.Null(NodeCursor.Match(route.Nodes![0], [(1, new Vector3(5, 0, 0), true)]));
        Assert.NotNull(NodeCursor.Match(route.Nodes![0], [(1, new Vector3(2, 0, 0), true)]));
    }

    [Fact]
    public void FishingSpots_NextSpotLoopsAndLearnDedupes()
    {
        var area = new FishingArea
        {
            Spots =
            [
                new FishingSpot { Stand = Vec3Dto.From(new Vector3(0, 0, 0)) },
                new FishingSpot { Stand = Vec3Dto.From(new Vector3(10, 0, 0)) },
                new FishingSpot { Stand = Vec3Dto.From(new Vector3(20, 0, 0)) },
            ],
        };
        Assert.Same(area.Spots[2], FishingSpotStore.NextSpot(area, new Vector3(10.5f, 0, 0)));
        Assert.Same(area.Spots[0], FishingSpotStore.NextSpot(area, new Vector3(20, 0, 1)));
        Assert.Same(area.Spots[0], FishingSpotStore.NextSpot(area, new Vector3(500, 0, 0)));
        Assert.Null(FishingSpotStore.NextSpot(new FishingArea(), Vector3.Zero));

        var path = Path.Combine(_dir, "spots.json");
        var store = new FishingSpotStore(path);
        var m = Mission(470, [CosmicJobs.Fisher], marker: 33);
        store.Learn(m, new Vector3(1, 0, 1), new Vector3(5, 0, 5));
        store.Learn(m, new Vector3(2, 0, 1), new Vector3(5, 0, 5));
        store.Learn(m, new Vector3(9, 0, 1), new Vector3(5, 0, 5));
        Assert.Equal(2, store.Get(33)!.Spots.Count);
        Assert.True(new FishingSpotStore(path).HasSpots(33));
        File.WriteAllText(path, "garbage");
        Assert.False(new FishingSpotStore(path).HasSpots(33));
    }

    // ------------------------------------------------------------ config store

    [Fact]
    public void ConfigStore_RoundTrip()
    {
        var path = Path.Combine(_dir, "ruri-cosmic.json");
        var store = new CosmicConfigStore(path);
        store.Config.Mode = RunMode.Research;
        store.Config.MissionOrDefault(5).Enabled = true;
        store.Config.MissionOrDefault(5).Goal = TurnInGoal.Silver;
        store.Config.LearnedScores[5] = 42;
        store.Config.Characters[99] = new CharacterOverrides { NpcRepair = true };
        store.SaveNow();

        var cfg = new CosmicConfigStore(path).Config;
        Assert.Equal(RunMode.Research, cfg.Mode);
        Assert.True(cfg.IsEnabled(5));
        Assert.Equal(TurnInGoal.Silver, cfg.Missions[5].Goal);
        Assert.Equal(42, cfg.LearnedScores[5]);
        Assert.True(cfg.Effective(99).NpcRepair);
        Assert.Contains("\"Research\"", File.ReadAllText(path));
    }

    [Fact]
    public void ConfigStore_CorruptFileFallsBackAndBacksUp()
    {
        var path = Path.Combine(_dir, "bad.json");
        File.WriteAllText(path, "{ nope");
        var warnings = new List<string>();
        var store = new CosmicConfigStore(path, warnings.Add);
        Assert.Equal(RunMode.Standard, store.Config.Mode);
        Assert.Single(warnings);
        Assert.True(File.Exists(path + ".bad"));
        Assert.Equal(CosmicConfiguration.CurrentVersion, new CosmicConfigStore(null).Config.Version);
    }

    [Fact]
    public void ConfigStore_DebouncedTick()
    {
        var path = Path.Combine(_dir, "debounce.json");
        var store = new CosmicConfigStore(path);
        var t0 = new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc);
        Assert.False(store.IsDirty);
        store.Tick(t0);
        Assert.False(File.Exists(path));

        store.MarkDirty(t0);
        store.MarkDirty(t0.AddMilliseconds(400)); // keeps the first timestamp
        Assert.True(store.IsDirty);
        store.Tick(t0.AddMilliseconds(499));
        Assert.False(File.Exists(path));
        store.Tick(t0.AddMilliseconds(500));
        Assert.True(File.Exists(path));
        Assert.False(store.IsDirty);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void ConfigStore_ReplaceMigratesAndSaves()
    {
        var path = Path.Combine(_dir, "replace.json");
        var store = new CosmicConfigStore(path);
        store.Replace(new CosmicConfiguration { Version = 0, TypePriority = [MissionTypeKind.Standard] });
        Assert.Equal(1, store.Config.Version);
        Assert.Equal(5, store.Config.TypePriority.Count);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Migration_AddsMissingTypePriorityOnce()
    {
        var cfg = new CosmicConfiguration { TypePriority = [MissionTypeKind.Standard, MissionTypeKind.Critical, MissionTypeKind.Standard] };
        Assert.True(CosmicConfigMigration.Apply(cfg));
        Assert.Equal(Enum.GetValues<MissionTypeKind>().Length, cfg.TypePriority.Count);
        Assert.Equal(MissionTypeKind.Standard, cfg.TypePriority[0]);
        Assert.Single(cfg.TypePriority, k => k == MissionTypeKind.Master);
        Assert.Single(cfg.TypePriority, k => k == MissionTypeKind.DroneSearch);

        var before = cfg.TypePriority.ToArray();
        CosmicConfigMigration.Apply(cfg);
        Assert.Equal(before, cfg.TypePriority);
    }

    [Fact]
    public void Migration_DefaultsAreStable()
    {
        var cfg = new CosmicConfiguration();
        CosmicConfigMigration.Apply(cfg);
        Assert.False(CosmicConfigMigration.Apply(cfg));
        Assert.Contains(cfg.Gathering.Profiles, p => p.Id == 0);
    }

    [Theory]
    [InlineData(1499, 1000)]
    [InlineData(1500, 2000)]
    [InlineData(0, 1000)]
    [InlineData(-5000, 1000)]
    [InlineData(12345, 10000)]
    [InlineData(3000, 3000)]
    [InlineData(10000, 10000)]
    public void Migration_SnapsLotteryThreshold(int value, int expected)
    {
        var cfg = new CosmicConfiguration();
        cfg.Lottery.StartThreshold = value;
        CosmicConfigMigration.Apply(cfg);
        Assert.Equal(expected, cfg.Lottery.StartThreshold);
    }

    [Fact]
    public void Migration_KeepsOnlyOneContinuousAndRepairsJobs()
    {
        var cfg = new CosmicConfiguration();
        var g1 = new ShopEntry { ItemId = 1, Continuous = true };
        var g2 = new ShopEntry { ItemId = 2, Continuous = true };
        var m1 = new ShopEntry { ItemId = 3, Continuous = true };
        cfg.Shop.GearList.AddRange([g1, g2]);
        cfg.Shop.MaterialList.Add(m1);
        cfg.JobPriority = [16, 1, 16];
        cfg.Movement.StuckMs = 50;
        cfg.Stop.Volume = 3;
        cfg.Shop.TokenThreshold = 5;

        CosmicConfigMigration.Apply(cfg);
        Assert.Equal([true, false, false], new[] { g1, g2, m1 }.Select(e => e.Continuous));
        Assert.Equal(16, cfg.JobPriority[0]);
        Assert.Equal(11, cfg.JobPriority.Count);
        Assert.DoesNotContain((byte)1, cfg.JobPriority);
        Assert.Equal(500, cfg.Movement.StuckMs);
        Assert.Equal(1f, cfg.Stop.Volume);
        Assert.Equal(900, cfg.Shop.TokenThreshold);
    }

    [Fact]
    public void PatchForCatalog_CreatesEntriesAndFixesGoalsAndTiers()
    {
        var master = Mission(1, [8], rank: 6, traits: MissionTraits.Master);
        var normal = Mission(2, [8], rank: 2);
        var masterOld = Mission(3, [8], rank: 6, traits: MissionTraits.Master);
        var fish = Mission(451, [CosmicJobs.Fisher], rank: 1);
        var catalog = new MissionCatalog([master, normal, masterOld, fish]);

        var cfg = new CosmicConfiguration();
        CosmicConfigMigration.Apply(cfg);
        cfg.Missions[2] = new MissionSettings { Goal = TurnInGoal.MasterScore, GatherProfileId = 7 };
        cfg.Missions[2].Stats.Records.Add(new CompletionRecord { Seconds = 5, Tier = TurnInTier.Master });
        cfg.Missions[2].Stats.Master = 1;
        cfg.Missions[3] = new MissionSettings { Goal = TurnInGoal.Gold };
        cfg.Missions[3].Stats.Records.Add(new CompletionRecord { Seconds = 5, Tier = TurnInTier.Bronze });
        cfg.Missions[3].Stats.Bronze = 1;

        Assert.True(CosmicConfigMigration.PatchForCatalog(cfg, catalog, FishingStrategies.Has));
        Assert.Equal(TurnInGoal.MasterGold, cfg.Missions[1].Goal);
        Assert.Equal(TurnInGoal.Gold, cfg.Missions[2].Goal);
        Assert.Equal(0, cfg.Missions[2].GatherProfileId);
        Assert.Equal(TurnInTier.Bronze, cfg.Missions[2].Stats.Records[0].Tier);
        Assert.Equal((0, 1), (cfg.Missions[2].Stats.Master, cfg.Missions[2].Stats.Bronze));
        Assert.Equal(TurnInGoal.MasterGold, cfg.Missions[3].Goal);
        Assert.Equal(TurnInTier.Master, cfg.Missions[3].Stats.Records[0].Tier);
        Assert.Equal((1, 0), (cfg.Missions[3].Stats.Master, cfg.Missions[3].Stats.Bronze));
        Assert.True(cfg.Missions[451].UseBuiltinFishing);

        Assert.False(CosmicConfigMigration.PatchForCatalog(cfg, catalog, FishingStrategies.Has));
    }

    // ------------------------------------------------------------ step queue / throttles

    [Fact]
    public void StepQueue_DonePopsPendingStays()
    {
        var clock = new FakeCosmicClock();
        var q = new StepQueue(clock, _ => { });
        var calls = 0;
        q.Enqueue("a", () => ++calls >= 2 ? StepStatus.Done : StepStatus.Pending);
        q.Enqueue("b", () => StepStatus.Done);
        Assert.Equal("a", q.Current);
        Assert.True(q.Tick());
        Assert.Equal(2, q.Count);
        Assert.True(q.Tick());
        Assert.Equal("b", q.Current);
        Assert.True(q.Tick());
        Assert.True(q.IsEmpty);
        Assert.True(q.Tick());
    }

    [Fact]
    public void StepQueue_NormalTimeoutAborts()
    {
        var clock = new FakeCosmicClock();
        var warnings = new List<string>();
        var q = new StepQueue(clock, warnings.Add);
        q.Enqueue("wait", () => StepStatus.Pending);
        q.Enqueue("next", () => StepStatus.Done);
        Assert.True(q.Tick());
        clock.Advance(StepQueue.DefaultTimeout);
        Assert.True(q.Tick());
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(q.Tick());
        Assert.True(q.IsEmpty);
        Assert.Single(warnings);

        q.Enqueue("custom", () => StepStatus.Pending, TimeSpan.FromSeconds(2));
        q.Tick();
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.False(q.Tick());
    }

    [Fact]
    public void StepQueue_LongStepOnlyWarnsOnce()
    {
        var clock = new FakeCosmicClock();
        var warnings = new List<string>();
        var q = new StepQueue(clock, warnings.Add);
        q.EnqueueLong("craft", () => StepStatus.Pending);
        q.Tick();
        clock.Advance(StepQueue.LongTimeout + TimeSpan.FromSeconds(1));
        Assert.True(q.Tick());
        Assert.True(q.Tick());
        Assert.Single(warnings);
        Assert.Equal("craft", q.Current);
    }

    [Fact]
    public void StepQueue_InsertOrderDelayAndSelfClear()
    {
        var clock = new FakeCosmicClock();
        var q = new StepQueue(clock, _ => { });
        q.Enqueue("last", () => StepStatus.Done);
        q.InsertRange([new Step("one", () => StepStatus.Done), new Step("two", () => StepStatus.Done)]);
        q.Insert("zero", () => StepStatus.Done);
        var order = new List<string>();
        while (!q.IsEmpty)
        {
            order.Add(q.Current!);
            q.Tick();
        }

        Assert.Equal(["zero", "one", "two", "last"], order);

        q.EnqueueDelay("delay", TimeSpan.FromMilliseconds(500));
        q.Tick();
        clock.Advance(TimeSpan.FromMilliseconds(499));
        q.Tick();
        Assert.False(q.IsEmpty);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        q.Tick();
        Assert.True(q.IsEmpty);

        q.Enqueue("replan", () =>
        {
            q.Clear();
            q.Enqueue("fresh", () => StepStatus.Pending);
            return StepStatus.Done;
        });
        q.Tick();
        Assert.Equal("fresh", q.Current);
    }

    [Fact]
    public void Throttles_ReadyAndEveryFrames()
    {
        var clock = new FakeCosmicClock();
        var t = new Throttles(clock);
        Assert.True(t.Ready("a"));
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.False(t.Ready("a"));
        Assert.True(t.Ready("b", 1000));
        clock.Advance(TimeSpan.FromMilliseconds(400));
        Assert.True(t.Ready("a"));
        t.Reset("a");
        Assert.True(t.Ready("a"));

        clock.Frame = 0;
        Assert.True(t.EveryFrames("f"));
        clock.Frame = 7;
        Assert.False(t.EveryFrames("f"));
        clock.Frame = 8;
        Assert.True(t.EveryFrames("f"));
        clock.Frame = 9;
        Assert.True(t.EveryFrames("g", 1));
        t.Clear();
        Assert.True(t.EveryFrames("f"));
        Assert.True(t.Ready("b", 1000));
    }
}
