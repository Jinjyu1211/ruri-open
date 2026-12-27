using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;
using Xunit;
using static Ruri.Tests.CosmicTestData;

namespace Ruri.Tests;

public sealed class CosmicSelectionTests
{
    private const byte Crp = CosmicJobs.Carpenter;
    private const byte Bsm = 9;

    // ------------------------------------------------------------ scores

    [Fact]
    public void ScoreTable_ParseSkipsInvalidEntries()
    {
        var table = MissionScoreTable.Parse("""
            // ruri score table
            {"missions":{"1":45,"2":0,"x":3,"3":-1,"4":"a","70000":5,},}
            """);
        Assert.Equal(2, table.Count);
        Assert.Equal(45, table.ClassScore(1, new Dictionary<ushort, int>()));
    }

    [Fact]
    public void ScoreTable_PriorityTableThenLearnedThenZero()
    {
        var table = MissionScoreTable.Parse("""{"missions":{"1":45,"2":0}}""");
        var learned = new Dictionary<ushort, int> { [1] = 99, [2] = 50, [3] = 1000, [4] = 0, [5] = 999 };
        Assert.Equal(45, table.ClassScore(1, learned));
        Assert.Equal(50, table.ClassScore(2, learned));
        Assert.Equal(0, table.ClassScore(3, learned));
        Assert.Equal(0, table.ClassScore(4, learned));
        Assert.Equal(999, table.ClassScore(5, learned));
        Assert.Equal(0, table.ClassScore(6, learned));
    }

    [Fact]
    public void ScoreTable_SerializeRoundTripAndOverlay()
    {
        var json = MissionScoreTable.Serialize(new Dictionary<ushort, int> { [7] = 70, [3] = 30 });
        var table = MissionScoreTable.Parse(json);
        Assert.Equal(2, table.Count);
        Assert.Equal(30, table.ClassScore(3, new Dictionary<ushort, int>()));
        table.Overlay(new MissionScoreTable(new Dictionary<ushort, int> { [3] = 33, [9] = 90 }));
        Assert.Equal(33, table.ClassScore(3, new Dictionary<ushort, int>()));
        Assert.Equal(3, table.Count);
    }

    [Theory]
    [InlineData(TurnInTier.Gold, 100)]
    [InlineData(TurnInTier.Silver, 125)]
    [InlineData(TurnInTier.Bronze, 500)]
    public void ScoreTable_LearnDividesByTierMultiplier(TurnInTier tier, int expected)
    {
        var learned = new Dictionary<ushort, int>();
        Assert.Equal(expected, MissionScoreTable.Learn(learned, 1, 100, 600, tier));
        Assert.Equal(expected, learned[1]);
    }

    [Fact]
    public void ScoreTable_LearnRemovesEntryOnInvalidValue()
    {
        var learned = new Dictionary<ushort, int> { [1] = 77 };
        Assert.Null(MissionScoreTable.Learn(learned, 1, 0, 5000, TurnInTier.Bronze));
        Assert.False(learned.ContainsKey(1));

        learned[2] = 10;
        Assert.Null(MissionScoreTable.Learn(learned, 2, 100, 100, TurnInTier.Gold));
        Assert.False(learned.ContainsKey(2));

        learned[3] = 10;
        Assert.Null(MissionScoreTable.Learn(learned, 3, -1, 100, TurnInTier.Gold));
        Assert.Null(MissionScoreTable.Learn(learned, 3, 200, 100, TurnInTier.Gold));
        Assert.Equal(10, learned[3]); // unreadable/negative deltas leave the entry alone
    }

    [Fact]
    public void ScoreTable_MissingPlaceholders()
    {
        var catalog = new MissionCatalog([Mission(1, [Crp], bronze: 40), Mission(2, [Crp], bronze: 0), Mission(3, [Crp], bronze: 9)]);
        var table = new MissionScoreTable(new Dictionary<ushort, int> { [3] = 5 });
        var missing = table.MissingPlaceholders(catalog);
        Assert.Equal(40, Assert.Single(missing).Value);
    }

    [Fact]
    public void Statistics_RecordCompletionKeepsPerTierHistory()
    {
        var stats = new MissionStats();
        MissionStatistics.RecordCompletion(stats, 10, TurnInTier.Gold, 2);
        MissionStatistics.RecordCompletion(stats, 20, TurnInTier.Gold, 2);
        MissionStatistics.RecordCompletion(stats, 99, TurnInTier.Bronze, 2);
        MissionStatistics.RecordCompletion(stats, 30, TurnInTier.SequenceGold, 2);
        MissionStatistics.RecordCompletion(stats, 40, TurnInTier.Gold, 2);

        Assert.Equal(4, stats.Gold);
        Assert.Equal(1, stats.Bronze);
        Assert.Equal(5, stats.Completed);
        Assert.Equal(5, stats.Attempts);
        Assert.Equal([20.0, 40.0], stats.Records.Where(r => r.Tier == TurnInTier.Gold).Select(r => r.Seconds));
        Assert.Single(stats.Records, r => r.Tier == TurnInTier.Bronze);
        Assert.Equal(30.0, MissionStatistics.AverageSeconds(stats, TurnInTier.Gold));
        Assert.Equal(20.0, MissionStatistics.BestSeconds(stats));

        MissionStatistics.RecordAbandon(stats);
        Assert.Equal(6, stats.Attempts);
        MissionStatistics.Reset(stats);
        Assert.Empty(stats.Records);
        Assert.Equal(0, stats.Gold);
    }

    [Fact]
    public void Statistics_ZeroHistoryLimitKeepsEverything()
    {
        var stats = new MissionStats();
        for (var i = 0; i < 5; i++)
            MissionStatistics.RecordCompletion(stats, i + 1, TurnInTier.Silver, 0);
        Assert.Equal(5, stats.Records.Count);
    }

    [Fact]
    public void Statistics_PerMinute()
    {
        Assert.Equal(500, MissionStatistics.PerMinute(100, TurnInTier.Gold, 60), 6);
        Assert.Equal(400, MissionStatistics.PerMinute(100, TurnInTier.Silver, 60), 6);
        Assert.Equal(100, MissionStatistics.PerMinute(100, TurnInTier.Critical, 60), 6);
        Assert.Equal(100, MissionStatistics.PerMinute(100, TurnInTier.Master, 60), 6);
        Assert.Equal(0, MissionStatistics.PerMinute(100, TurnInTier.Gold, null));
        Assert.Equal(0, MissionStatistics.PerMinute(100, TurnInTier.Gold, 0));
        Assert.Equal(0, MissionStatistics.PerMinute(0, TurnInTier.Gold, 60));
    }

    [Fact]
    public void Statistics_BestScorePerMinutePicksBestTier()
    {
        var stats = new MissionStats();
        MissionStatistics.RecordCompletion(stats, 120, TurnInTier.Gold, 10);  // 60*10*5/120 = 25
        MissionStatistics.RecordCompletion(stats, 30, TurnInTier.Silver, 10); // 60*10*4/30 = 80
        var (tier, value) = MissionStatistics.BestScorePerMinute(Mission(1, [Crp]), stats, 10);
        Assert.Equal(TurnInTier.Silver, tier);
        Assert.Equal(80, value, 6);
        Assert.Equal([TurnInTier.Critical], MissionStatistics.TiersFor(Mission(2, [Crp], traits: MissionTraits.Critical)));
        Assert.Equal([TurnInTier.Master], MissionStatistics.TiersFor(Mission(3, [Crp], rank: 6, traits: MissionTraits.Master)));
    }

    [Fact]
    public void Statistics_SequenceGoldPerMinute()
    {
        var first = Mission(1, [Crp]);
        var second = Mission(2, [Crp], previous: 1);
        MissionCatalogBuilder.ExpandChains([first, second]);

        var s1 = new MissionStats();
        var s2 = new MissionStats();
        MissionStatistics.RecordCompletion(s1, 60, TurnInTier.Gold, 10);
        MissionStatistics.RecordCompletion(s2, 120, TurnInTier.Gold, 10);
        var stats = new Dictionary<ushort, MissionStats> { [1] = s1, [2] = s2 };

        var v = MissionStatistics.SequenceGoldPerMinute(second, id => stats.GetValueOrDefault(id), _ => 10);
        Assert.Equal(60.0 * 100 / 180, v, 6);

        Assert.Equal(0, MissionStatistics.SequenceGoldPerMinute(first, id => stats.GetValueOrDefault(id), _ => 10));

        var silverOnly = new MissionStats();
        MissionStatistics.RecordCompletion(silverOnly, 50, TurnInTier.Silver, 10);
        stats[1] = silverOnly;
        Assert.Equal(0, MissionStatistics.SequenceGoldPerMinute(second, id => stats.GetValueOrDefault(id), _ => 10));
        stats.Remove(1);
        Assert.Equal(0, MissionStatistics.SequenceGoldPerMinute(second, id => stats.GetValueOrDefault(id), _ => 10));
    }

    // ------------------------------------------------------------ research math

    [Fact]
    public void Gaps_LeaveOutFullTypes()
    {
        var below = new ResearchInfo(Crp, 1, 2, [new(1, 50, 100, 200), new(2, 100, 100, 200)]);
        Assert.Equal(new Dictionary<byte, int> { [1] = 50 }, ResearchMath.Gaps(below));

        // Ready for the next stage: up to the maximum; at the cap always up to the maximum.
        var ready = new ResearchInfo(Crp, 1, 2, [new(1, 100, 100, 200), new(2, 150, 100, 200)]);
        Assert.Equal(new Dictionary<byte, int> { [1] = 100, [2] = 50 }, ResearchMath.Gaps(ready));
        var cap = new ResearchInfo(Crp, 5, 5, [new(1, 150, 100, 200), new(2, 200, 100, 200)]);
        Assert.Equal(new Dictionary<byte, int> { [1] = 50 }, ResearchMath.Gaps(cap));

        // All full: some mission is still chosen.
        var full = new ResearchInfo(Crp, 5, 5, [new(1, 200, 100, 200), new(3, 250, 100, 200)]);
        Assert.Equal([(byte)3], ResearchMath.Gaps(full).Keys);
        Assert.Empty(ResearchMath.Gaps(ResearchInfo.Empty(Crp)));
    }

    private static IReadOnlyList<ResearchRank> Ranked(ResearchInfo research, MissionInfo[] missions, CosmicConfiguration? cfg = null,
        Func<uint, int?>? proven = null)
        => ResearchMath.Rank(research, missions, static _ => true, id => cfg?.Missions.GetValueOrDefault(id), proven ?? (static _ => null));

    [Fact]
    public void Rank_TheSlowestTypeDecidesAndDataBeyondTheNeedCountsNothing()
    {
        // Type 7 needs 190 more and comes 5 at a time; type 1 is 10 short and would fill on the way.
        var research = new ResearchInfo(Crp, 18, 19, [new(1, 8690, 8700, 9500), new(7, 410, 600, 1600)]);
        var scarce = Mission(1, [Crp], rank: 4, research: [new(7, 5)]);
        var plenty = Mission(2, [Crp], rank: 4, research: [new(1, 60)]);
        var ranked = Ranked(research, [plenty, scarce]);
        Assert.Equal((ushort)1, ranked[0].Mission.Id);
        // 60 × gold 5 would be 300, only 10 of it counts (300 s per mission without a record).
        Assert.Equal(2, ranked[1].DataPerMinute, 6);
        Assert.Empty(Ranked(research, [Mission(3, [Crp], rank: 4, research: [new(2, 99)])]));
    }

    [Fact]
    public void Rank_CraftHistoryWithoutQualityIsForgottenAndRecentResultsCount()
    {
        var research = new ResearchInfo(Crp, 3, 4, [new(1, 0, 100_000, 200_000)]);
        var m = Mission(1, [Crp], rank: 4, products: [Recipe(1, 900, 2)], research: [new(1, 10)]);
        var cfg = new CosmicConfiguration();
        var stats = cfg.MissionOrDefault(1).Stats;
        for (var i = 0; i < 30; i++)
            MissionStatistics.RecordCompletion(stats, 45, TurnInTier.Bronze, 100);
        var fresh = Assert.Single(Ranked(research, [m], cfg));
        Assert.Equal(5, fresh.Multiplier, 6);
        Assert.Equal(20 + 2 * 45, fresh.Seconds, 6);

        for (var i = 0; i < 3; i++)
            MissionStatistics.RecordCompletion(stats, 100, TurnInTier.Silver, 100, aimed: true);
        var silver = Assert.Single(Ranked(research, [m], cfg));
        Assert.Equal((2 * 5 + 3 * 4) / 5.0, silver.Multiplier, 6);
        Assert.Equal(100, silver.Seconds, 6);

        MissionStatistics.RecordAbandon(stats);
        Assert.Equal((2 * 5 + 3 * 4) / 6.0, Assert.Single(Ranked(research, [m], cfg)).Multiplier, 6);
        MissionStatistics.RecordCompletion(stats, 100, TurnInTier.Gold, 100, aimed: true);
        Assert.Equal((2 * 5 + 3 * 4 + 5) / 6.0, Assert.Single(Ranked(research, [m], cfg)).Multiplier, 6);
    }

    [Fact]
    public void Rank_ExNeedsAProofAndAnImpossibleRatingIsLeftOut()
    {
        var research = new ResearchInfo(Crp, 18, 19, [new(7, 0, 100_000, 200_000)]);
        var a = Mission(1, [Crp], rank: 4, products: [Recipe(1, 900, 2)], research: [new(7, 5)]);
        var ex = Mission(2, [Crp], rank: 5, bronze: 400, products: [Recipe(2, 901, 1)], research: [new(7, 6)]);
        Assert.Equal((ushort)1, Ranked(research, [a, ex])[0].Mission.Id);
        // One craft at full quality instead of two: the EX mission is the better one once proven.
        Assert.Equal((ushort)2, Ranked(research, [a, ex], proven: id => 5000)[0].Mission.Id);
        // Completion alone cannot reach its bronze score; the A mission still gets bronze that way.
        var ranked = Ranked(research, [a, ex], proven: id => 0);
        Assert.Equal(1, Assert.Single(ranked).Multiplier, 6);
        Assert.Equal((ushort)1, ranked[0].Mission.Id);
    }

    [Fact]
    public void Rank_CriticalIsNotScaled()
    {
        var research = new ResearchInfo(Crp, 18, 19, [new(7, 0, 100_000, 200_000)]);
        var a = Mission(1, [Crp], rank: 4, products: [Recipe(1, 900, 2)], research: [new(7, 5)]);
        var critical = Mission(2, [Crp], rank: 1, traits: MissionTraits.Critical, bronze: 600, products: [Recipe(2, 901, 2)], research: [new(7, 8)]);
        var ranked = Ranked(research, [critical, a]);
        Assert.Equal([(ushort)1, 2], ranked.Select(r => r.Mission.Id));
        Assert.Equal(1, ranked[1].Multiplier, 6);
    }

    [Fact]
    public void ResearchInfo_TurnInAndMaxed()
    {
        Assert.True(new ResearchInfo(Crp, 1, 2, [new(1, 100, 100, 200)]).CanTurnIn);
        Assert.False(new ResearchInfo(Crp, 1, 2, [new(1, 99, 100, 200)]).CanTurnIn);
        Assert.False(new ResearchInfo(Crp, 2, 2, [new(1, 100, 100, 200)]).CanTurnIn);
        Assert.True(new ResearchInfo(Crp, 2, 2, [new(1, 200, 100, 200)]).IsMaxed);
        Assert.False(ResearchInfo.Empty(Crp).IsKnown);
        Assert.Equal(9, ResearchInfo.CapNextStage(9, 9));
        Assert.Equal(5, ResearchInfo.CapNextStage(4, 9));
    }

    // ------------------------------------------------------------ pool building

    [Fact]
    public void BuildPool_StandardFiltersEnabledLevelAndJob()
    {
        MissionInfo[] ms =
        [
            Mission(1, [Crp], rank: 2),                                         // enabled, mine
            Mission(2, [Crp], rank: 1),                                         // disabled
            Mission(3, [Bsm], rank: 1),                                         // not my job
            Mission(4, [Bsm], rank: 1, traits: MissionTraits.WeatherBound),     // provisional all jobs (default on)
            Mission(5, [Bsm], rank: 1, traits: MissionTraits.Critical),         // critical all jobs (default off)
            Mission(6, [Crp], rank: 1, traits: MissionTraits.Critical),         // my critical
            Mission(7, [Crp], rank: 3),                                         // level 90 needed
            Mission(8, [Crp], rank: 1, territory: Phaenna),                     // other planet
            Mission(9, [Crp], rank: 1),                                         // no config entry
        ];
        var catalog = new MissionCatalog(ms);
        var cfg = ConfigWith(ms.Where(m => m.Id != 9), 1, 3, 4, 5, 6, 7, 8);

        var pool = MissionSelector.BuildPool(Input(catalog, cfg, level: 80));
        Assert.Equal(new ushort[] { 1, 4, 6 }, pool.All.Select(m => m.Id).OrderBy(i => i));
        Assert.Equal([(ushort)1], pool[MissionBucket.C].Select(m => m.Id));
        Assert.Equal([(ushort)4], pool[MissionBucket.Weather].Select(m => m.Id));

        cfg.ProvisionalAllJobs = false;
        cfg.CriticalAllJobs = true;
        pool = MissionSelector.BuildPool(Input(catalog, cfg, level: 80));
        Assert.Equal(new ushort[] { 1, 5, 6 }, pool.All.Select(m => m.Id).OrderBy(i => i));
    }

    [Fact]
    public void BuildPool_StandardLevelUsesBothJobsOfDualMission()
    {
        MissionInfo[] ms = [Mission(1, [16, Crp], rank: 2)];
        var catalog = new MissionCatalog(ms);
        var cfg = ConfigWith(ms, 1);
        Assert.Empty(MissionSelector.BuildPool(Input(catalog, cfg, jobLevel: j => j == 16 ? 40 : 100)).All);
        Assert.Single(MissionSelector.BuildPool(Input(catalog, cfg, jobLevel: _ => 50)).All);
    }

    [Fact]
    public void BuildPool_SortsBucketsByJobPriority()
    {
        MissionInfo[] ms =
        [
            Mission(1, [Bsm], traits: MissionTraits.WeatherBound),
            Mission(2, [Crp], traits: MissionTraits.WeatherBound),
            Mission(3, [Bsm], traits: MissionTraits.WeatherBound),
        ];
        var cfg = ConfigWith(ms, 1, 2, 3);
        cfg.JobPriority = [Bsm, Crp];
        var pool = MissionSelector.BuildPool(Input(new MissionCatalog(ms), cfg));
        Assert.Equal([(ushort)1, 3, 2], pool[MissionBucket.Weather].Select(m => m.Id));
    }

    [Fact]
    public void BuildPool_ResearchTakesOnlyCraftedProvisionalAndGatesCritical()
    {
        MissionInfo[] ms =
        [
            Mission(1, [Crp], rank: 5),
            Mission(2, [Crp], rank: 5, traits: MissionTraits.TimeBound),
            Mission(3, [Crp], rank: 2, traits: MissionTraits.Critical),
            Mission(4, [Bsm], rank: 2),
            Mission(5, [Crp], rank: 2),
            Mission(6, [Crp], rank: 6, traits: MissionTraits.WeatherBound, products: [Recipe(1, 900, 2)]),
        ];
        var catalog = new MissionCatalog(ms);
        var cfg = ConfigWith(ms, 1, 2, 3);

        var pool = MissionSelector.BuildPool(Input(catalog, cfg, RunMode.Research));
        Assert.Equal(new ushort[] { 1, 3, 5, 6 }, pool.All.Select(m => m.Id).OrderBy(i => i));

        cfg.ResearchAllowsCritical = false;
        pool = MissionSelector.BuildPool(Input(catalog, cfg, RunMode.Research));
        Assert.Equal(new ushort[] { 1, 5, 6 }, pool.All.Select(m => m.Id).OrderBy(i => i));

        cfg.ResearchOnlyEnabled = true;
        pool = MissionSelector.BuildPool(Input(catalog, cfg, RunMode.Research));
        Assert.Equal([(ushort)1], pool.All.Select(m => m.Id));
    }

    [Fact]
    public void BuildPool_AllGoldExcludesGoldAndAddsChainUpToLastNonGold()
    {
        var a = Mission(100, [Bsm], traits: MissionTraits.Sequential);
        var b = Mission(101, [Bsm], traits: MissionTraits.Sequential, previous: 100);
        var c = Mission(102, [Bsm], traits: MissionTraits.Sequential, previous: 101);
        var d = Mission(103, [Bsm], traits: MissionTraits.Sequential, previous: 102);
        var std = Mission(1, [Crp], rank: 2);
        var stdGold = Mission(2, [Crp], rank: 2);
        var other = Mission(3, [Bsm], rank: 2);
        MissionInfo[] ms = [a, b, c, d, std, stdGold, other];
        MissionCatalogBuilder.ExpandChains(ms);
        var cfg = ConfigWith(ms); // all-gold ignores the enabled flag
        var gold = new HashSet<ushort> { 100, 102, 103, 2 };

        var pool = MissionSelector.BuildPool(Input(new MissionCatalog(ms), cfg, RunMode.AllGold,
            completion: id => gold.Contains(id) ? CompletionState.Gold : CompletionState.Completed));
        // 100 is gold but stays as the unlock link before 101; 102/103 are gold after the last open link.
        Assert.Equal(new ushort[] { 1, 100, 101 }, pool.All.Select(m => m.Id).OrderBy(i => i));
    }

    [Fact]
    public void BuildPool_AllGoldRespectsProvisionalAllJobs()
    {
        MissionInfo[] ms = [Mission(1, [Bsm], traits: MissionTraits.WeatherBound)];
        var cfg = ConfigWith(ms);
        Assert.Single(MissionSelector.BuildPool(Input(new MissionCatalog(ms), cfg, RunMode.AllGold)).All);
        cfg.ProvisionalAllJobs = false;
        Assert.Empty(MissionSelector.BuildPool(Input(new MissionCatalog(ms), cfg, RunMode.AllGold)).All);
    }

    [Fact]
    public void BuildPool_LevelingUsesBracket()
    {
        MissionInfo[] ms =
        [
            Mission(1, [Crp], rank: 1),
            Mission(2, [Crp], rank: 2),
            Mission(3, [Crp], rank: 2, traits: MissionTraits.Collectable),
            Mission(4, [Crp], rank: 3),
        ];
        var catalog = new MissionCatalog(ms);
        var cfg = ConfigWith(ms);
        var pool = MissionSelector.BuildPool(Input(catalog, cfg, RunMode.Leveling, level: 55));
        Assert.Equal([(ushort)2, 3], pool.Leveling.Select(m => m.Id));
        Assert.Equal(2, pool[MissionBucket.C].Count);

        Assert.Equal([(ushort)1], MissionSelector.BuildPool(Input(catalog, cfg, RunMode.Leveling, level: 20)).Leveling.Select(m => m.Id));
        Assert.Equal([(ushort)4], MissionSelector.BuildPool(Input(catalog, cfg, RunMode.Leveling, level: 95)).Leveling.Select(m => m.Id));
    }

    // ------------------------------------------------------------ ordering

    [Fact]
    public void OrderedList_ProvisionalSubKindTimesJobPriorityDeduped()
    {
        var pool = new CandidatePool();
        var timed8 = Mission(1, [Crp], traits: MissionTraits.TimeBound);
        var weather9 = Mission(2, [Bsm], traits: MissionTraits.WeatherBound);
        var weather8 = Mission(3, [Crp], traits: MissionTraits.WeatherBound);
        var seq8 = Mission(4, [Crp], traits: MissionTraits.Sequential);
        var dualWeather = Mission(5, [16, Crp], traits: MissionTraits.WeatherBound);
        foreach (var m in new[] { timed8, weather9, weather8, seq8, dualWeather })
            pool[m.Bucket].Add(m);
        var cfg = new CosmicConfiguration();
        var input = Input(MissionCatalog.Empty, cfg);

        Assert.Equal([(ushort)3, 5, 2, 4, 1], MissionSelector.OrderedList(MissionTypeKind.Provisional, pool, input).Select(m => m.Id));

        cfg.ProvisionalPriority = [ProvisionalKind.Timed, ProvisionalKind.Weather, ProvisionalKind.Sequential];
        cfg.JobPriority = [Bsm, Crp, 16];
        Assert.Equal([(ushort)1, 2, 3, 5, 4], MissionSelector.OrderedList(MissionTypeKind.Provisional, pool, input).Select(m => m.Id));
    }

    [Fact]
    public void OrderedList_StandardOrderDependsOnMode()
    {
        var pool = new CandidatePool();
        foreach (var m in new[] { Mission(1, [Crp], rank: 1), Mission(2, [Crp], rank: 5), Mission(3, [Crp], rank: 3), Mission(4, [Crp], rank: 6, traits: MissionTraits.Master) })
            pool[m.Bucket].Add(m);
        var cfg = new CosmicConfiguration();
        Assert.Equal([(ushort)2, 3, 1], MissionSelector.OrderedList(MissionTypeKind.Standard, pool, Input(MissionCatalog.Empty, cfg)).Select(m => m.Id));
        Assert.Equal([(ushort)1, 3, 2], MissionSelector.OrderedList(MissionTypeKind.Standard, pool, Input(MissionCatalog.Empty, cfg, RunMode.AllGold)).Select(m => m.Id));
        Assert.Equal([(ushort)4], MissionSelector.OrderedList(MissionTypeKind.Master, pool, Input(MissionCatalog.Empty, cfg)).Select(m => m.Id));
    }

    [Fact]
    public void CheckOrder_MasterOnceAndDroneSearchGated()
    {
        var pool = new CandidatePool();
        pool[MissionBucket.Master].Add(Mission(1, [Crp], rank: 6, traits: MissionTraits.Master));
        var cfg = new CosmicConfiguration
        {
            TypePriority = [MissionTypeKind.Master, MissionTypeKind.DroneSearch, MissionTypeKind.Critical, MissionTypeKind.Master, MissionTypeKind.Standard],
        };
        Assert.Equal([MissionTypeKind.Master, MissionTypeKind.Standard], MissionSelector.CheckOrder(Input(MissionCatalog.Empty, cfg), pool));

        cfg.Drone.AutomateCosmodrome = true;
        Assert.Equal([MissionTypeKind.Master, MissionTypeKind.Standard], MissionSelector.CheckOrder(Input(MissionCatalog.Empty, cfg, hasCosmodrome: false), pool));
        Assert.Equal([MissionTypeKind.Master, MissionTypeKind.DroneSearch, MissionTypeKind.Standard],
            MissionSelector.CheckOrder(Input(MissionCatalog.Empty, cfg, hasCosmodrome: true), pool));

        cfg.Drone.AutomateCosmodrome = false;
        Assert.Equal([MissionTypeKind.Master, MissionTypeKind.Standard], MissionSelector.CheckOrder(Input(MissionCatalog.Empty, cfg, hasCosmodrome: true), pool));

        pool[MissionBucket.Master].Clear();
        pool[MissionBucket.Critical].Add(Mission(2, [Crp], traits: MissionTraits.Critical));
        Assert.Equal([MissionTypeKind.Critical, MissionTypeKind.Standard], MissionSelector.CheckOrder(Input(MissionCatalog.Empty, cfg), pool));
    }

    [Fact]
    public void SelectFirstOnBoard_TakesFirstOrderedMissionShown()
    {
        var ordered = new[] { Mission(1, [Crp]), Mission(2, [Crp]), Mission(3, [Crp]) };
        Assert.Equal(SelectionResult.Accept(2), MissionSelector.SelectFirstOnBoard(ordered, [3, 2]));
        Assert.Equal(SelectionResult.None, MissionSelector.SelectFirstOnBoard(ordered, [9]));
    }

    [Fact]
    public void Select_StandardUsesBoardOfKind()
    {
        var crit = Mission(5, [Crp], traits: MissionTraits.Critical);
        var pool = new CandidatePool();
        pool[MissionBucket.Critical].Add(crit);
        var input = Input(MissionCatalog.Empty, new CosmicConfiguration());
        Assert.Equal(SelectionKind.None, MissionSelector.Select(MissionTypeKind.Critical, pool, input, Boards(basic: [5])).Kind);
        Assert.Equal(SelectionResult.Accept(5), MissionSelector.Select(MissionTypeKind.Critical, pool, input, Boards(critical: [5])));
    }

    // ------------------------------------------------------------ leveling / rank unlock

    [Fact]
    public void SelectLeveling_ChecksEveryCandidate()
    {
        var c1 = Mission(1, [Crp], traits: MissionTraits.Collectable);
        var n1 = Mission(2, [Crp]);
        var n2 = Mission(3, [Crp]);
        var pool = new CandidatePool();
        pool.Leveling.AddRange([c1, n1, n2]);
        var catalog = new MissionCatalog([c1, n1, n2]);

        var locked = Input(catalog, new CosmicConfiguration(), RunMode.Leveling, collectablesUnlocked: false);
        Assert.Equal(SelectionResult.Accept(3), MissionSelector.SelectLeveling(pool, locked, Boards(basic: [1, 3])));

        var unlocked = Input(catalog, new CosmicConfiguration(), RunMode.Leveling, collectablesUnlocked: true);
        Assert.Equal(SelectionResult.Accept(1), MissionSelector.SelectLeveling(pool, unlocked, Boards(basic: [1, 3])));

        Assert.Equal(SelectionKind.None, MissionSelector.SelectLeveling(pool, locked, Boards(basic: [1])).Kind);
    }

    [Fact]
    public void SelectLeveling_StopsOnlyWhenAllCandidatesAreCollectableLocked()
    {
        var c1 = Mission(1, [Crp], traits: MissionTraits.Collectable);
        var c2 = Mission(2, [Crp], traits: MissionTraits.Reduction);
        var pool = new CandidatePool();
        pool.Leveling.AddRange([c1, c2]);
        var input = Input(new MissionCatalog([c1, c2]), new CosmicConfiguration(), RunMode.Leveling, collectablesUnlocked: false);
        var r = MissionSelector.SelectLeveling(pool, input, Boards(basic: [1, 2]));
        Assert.Equal(SelectionKind.Stop, r.Kind);
        Assert.Contains("M1", r.Message);
    }

    [Fact]
    public void RankUnlockFill_PicksIncompleteUnlockMissionOnBoard()
    {
        var c2a = Mission(10, [Crp], rank: 2);
        var c2b = Mission(11, [Crp], rank: 2);
        var d1 = Mission(12, [Crp], rank: 1);
        var catalog = new MissionCatalog([c2a, c2b, d1]);
        var done = new HashSet<ushort>();
        SelectionInput In(int level) => Input(catalog, new CosmicConfiguration(), level: level,
            completion: id => done.Contains(id) ? CompletionState.Completed : CompletionState.None);

        Assert.Equal((ushort)10, MissionSelector.RankUnlockFill(In(95), Boards(basic: [11, 10, 12]), false));
        done.Add(10);
        Assert.Equal((ushort)11, MissionSelector.RankUnlockFill(In(95), Boards(basic: [11, 10, 12]), false));
        done.Add(11);
        Assert.Null(MissionSelector.RankUnlockFill(In(95), Boards(basic: [11, 10, 12]), false));

        Assert.Equal((ushort)12, MissionSelector.RankUnlockFill(In(60), Boards(basic: [12]), false));
        Assert.Null(MissionSelector.RankUnlockFill(In(60), Boards(basic: [12, 10]), false)); // rank 2 already shown
        Assert.Null(MissionSelector.RankUnlockFill(In(30), Boards(basic: [12]), false));
    }

    [Fact]
    public void RankUnlockFill_ResearchAimsForThreeBGolds()
    {
        var bs = Enumerable.Range(20, 5).Select(i => Mission((ushort)i, [Crp], rank: 3)).ToArray();
        var catalog = new MissionCatalog(bs);
        var states = new Dictionary<ushort, CompletionState>();
        var input = Input(catalog, new CosmicConfiguration(), RunMode.Research, level: 100,
            completion: id => states.GetValueOrDefault(id));
        var board = Boards(basic: [20, 21]);

        Assert.Equal((ushort)20, MissionSelector.RankUnlockFill(input, board, true));
        states[20] = CompletionState.Gold;
        states[21] = CompletionState.Completed;
        Assert.Equal((ushort)21, MissionSelector.RankUnlockFill(input, board, true)); // 21 is not gold yet
        states[21] = CompletionState.Gold;
        states[22] = CompletionState.Gold;
        // 3 golds reached, but only 3 completions: needs any completion on the board.
        Assert.Null(MissionSelector.RankUnlockFill(input, board, true));
        Assert.Equal((ushort)23, MissionSelector.RankUnlockFill(input, Boards(basic: [20, 23]), true));
    }

    // ------------------------------------------------------------ research selection

    [Fact]
    public void SelectResearch_RanksByTimeSavedAndUsesCriticalBoard()
    {
        var research = new ResearchInfo(Crp, 3, 4, [new(1, 0, 100, 200), new(2, 100, 100, 200)]);
        var m1 = Mission(1, [Crp], rank: 5, research: [new(1, 10)]);
        var m2 = Mission(2, [Crp], rank: 5, research: [new(1, 30)]);
        var m3 = Mission(3, [Crp], rank: 5, research: [new(2, 500)]);
        var crit = Mission(4, [Crp], rank: 2, traits: MissionTraits.Critical, research: [new(1, 50)]);
        var catalog = new MissionCatalog([m1, m2, m3, crit]);
        var pool = new CandidatePool();
        foreach (var m in new[] { m1, m2, m3, crit })
            pool[m.Bucket].Add(m);
        var input = Input(catalog, new CosmicConfiguration(), RunMode.Research, research: research);

        Assert.Equal((ushort)2, MissionSelector.SelectResearch(pool, input, Boards(basic: [1, 2, 3])).MissionId);
        Assert.Equal((ushort)4, MissionSelector.SelectResearch(pool, input, Boards(basic: [1, 2, 3], critical: [4])).MissionId);
        Assert.Equal([(ushort)2, 1, 4], MissionSelector.ResearchProofCandidates(pool, input, Boards(basic: [2, 1, 3], critical: [4]))
            .OrderByDescending(m => m.Rank).ThenByDescending(m => m.Id).Select(m => m.Id));

        // Per minute: a quick gold (history) beats more XP that only ever came back bronze and slow.
        var config = new CosmicConfiguration();
        config.MissionOrDefault(1).Stats = new MissionStats { Completed = 2, Attempts = 2, Gold = 2, Records = [new() { Seconds = 60, Tier = TurnInTier.Gold, Aimed = true }, new() { Seconds = 60, Tier = TurnInTier.Gold, Aimed = true }] };
        config.MissionOrDefault(2).Stats = new MissionStats { Completed = 1, Attempts = 1, Bronze = 1, Records = [new() { Seconds = 600, Tier = TurnInTier.Bronze, Aimed = true }] };
        var timed = Input(catalog, config, RunMode.Research, research: research);
        Assert.Equal((ushort)1, MissionSelector.SelectResearch(pool, timed, Boards(basic: [1, 2, 3])).MissionId);
        Assert.Equal(SelectionKind.None, MissionSelector.SelectResearch(pool, input, Boards(basic: [3])).Kind);

        var unknown = Input(catalog, new CosmicConfiguration(), RunMode.Research, research: ResearchInfo.Empty(Crp));
        Assert.Equal(SelectionKind.None, MissionSelector.SelectResearch(pool, unknown, Boards(basic: [1, 2])).Kind);
        Assert.Equal(SelectionKind.None, MissionSelector.SelectResearch(pool, Input(catalog, new CosmicConfiguration(), RunMode.Research), Boards(basic: [1, 2])).Kind);
    }

    [Fact]
    public void ShouldWaitForSpecial_OnlyAllGoldWithoutStandardWork()
    {
        var pool = new CandidatePool();
        pool[MissionBucket.Critical].Add(Mission(1, [Crp], traits: MissionTraits.Critical));
        var cfg = new CosmicConfiguration();
        Assert.True(MissionSelector.ShouldWaitForSpecial(Input(MissionCatalog.Empty, cfg, RunMode.AllGold), pool));
        Assert.False(MissionSelector.ShouldWaitForSpecial(Input(MissionCatalog.Empty, cfg, RunMode.Standard), pool));
        Assert.False(MissionSelector.ShouldWaitForSpecial(Input(MissionCatalog.Empty, cfg, RunMode.AllGold, completion: _ => CompletionState.Gold), pool));
        pool[MissionBucket.D].Add(Mission(2, [Crp]));
        Assert.False(MissionSelector.ShouldWaitForSpecial(Input(MissionCatalog.Empty, cfg, RunMode.AllGold), pool));
    }

    // ------------------------------------------------------------ reroll

    private static CandidatePool PoolWith(params MissionBucket[] buckets)
    {
        var pool = new CandidatePool();
        ushort id = 9000;
        foreach (var b in buckets)
            pool[b].Add(Mission(id++, [Crp]));
        return pool;
    }

    private static RerollPick? Reroll(IReadOnlyList<MissionInfo> visible, CandidatePool pool, byte last = 0, Func<ushort, double>? seen = null,
        Func<byte, int>? level = null, RunMode mode = RunMode.Standard, int seed = 1)
        => RerollPlanner.Choose(visible, pool, mode, last, seen ?? (_ => 0), level ?? (_ => 100), new Random(seed));

    [Fact]
    public void Reroll_MoreThanTwoExOrA()
    {
        var pool = PoolWith(MissionBucket.Ex);
        var ex = new[] { Mission(1, [Crp], rank: 5), Mission(2, [Crp], rank: 5), Mission(3, [Crp], rank: 6) };
        var a = new[] { Mission(4, [Crp], rank: 4), Mission(5, [Crp], rank: 4), Mission(6, [Crp], rank: 4) };

        var pick = Reroll([.. ex, a[0]], pool)!.Value;
        Assert.Contains(pick.MissionId, ex.Select(m => m.Id));
        Assert.Equal(5, pick.AbandonedRank);

        pick = Reroll([ex[0], .. a], pool)!.Value;
        Assert.Contains(pick.MissionId, a.Select(m => m.Id));
        Assert.Equal(4, pick.AbandonedRank);
    }

    [Fact]
    public void Reroll_AlternatesByLastAbandonedRank()
    {
        var pool = PoolWith(MissionBucket.A);
        MissionInfo[] visible = [Mission(1, [Crp], rank: 5), Mission(2, [Crp], rank: 4)];
        Assert.Equal(new RerollPick(1, 5), Reroll(visible, pool, last: 4));
        Assert.Equal(new RerollPick(2, 4), Reroll(visible, pool, last: 5));
        Assert.Equal(new RerollPick(2, 4), Reroll(visible, pool, last: 0));
        Assert.Equal(new RerollPick(1, 5), Reroll([visible[0]], pool, last: 5));
    }

    [Fact]
    public void Reroll_FallsBackToBCD()
    {
        MissionInfo[] visible = [Mission(1, [Crp], rank: 5), Mission(2, [Crp], rank: 3), Mission(3, [Crp], rank: 2), Mission(4, [Crp], rank: 1)];
        Assert.Equal(new RerollPick(2, 3), Reroll(visible, PoolWith(MissionBucket.B, MissionBucket.C)));
        Assert.Equal(new RerollPick(3, 2), Reroll(visible, PoolWith(MissionBucket.C, MissionBucket.D)));
        Assert.Equal(new RerollPick(4, 1), Reroll(visible, PoolWith(MissionBucket.D)));
        Assert.Null(Reroll(visible, PoolWith(MissionBucket.Critical)));
        Assert.Null(Reroll([Mission(1, [Crp], rank: 5)], PoolWith(MissionBucket.B)));
    }

    [Fact]
    public void Reroll_PrefersFrequentMission()
    {
        var pool = PoolWith(MissionBucket.A);
        MissionInfo[] a = [Mission(1, [Crp], rank: 4), Mission(2, [Crp], rank: 4), Mission(3, [Crp], rank: 4)];
        for (var seed = 0; seed < 20; seed++)
            Assert.Equal((ushort)2, Reroll(a, pool, seen: id => id == 2 ? 3 : 2.9, seed: seed)!.Value.MissionId);
    }

    [Fact]
    public void Reroll_DualClassFrequentNeedsBothJobsAtCap()
    {
        var pool = PoolWith(MissionBucket.A);
        MissionInfo[] a = [Mission(1, [Crp], rank: 4), Mission(2, [16, Crp], rank: 4), Mission(3, [Crp], rank: 4)];
        Func<ushort, double> seen = id => id == 2 ? 5 : 0;

        for (var seed = 0; seed < 20; seed++)
            Assert.Equal((ushort)2, Reroll(a, pool, seen: seen, level: _ => 100, seed: seed)!.Value.MissionId);

        var picks = Enumerable.Range(0, 40).Select(seed => Reroll(a, pool, seen: seen, level: j => j == 16 ? 99 : 100, seed: seed)!.Value.MissionId).ToHashSet();
        Assert.True(picks.Count > 1, "with a sub-100 gather job the dual mission must not be forced as frequent");
    }

    [Fact]
    public void Reroll_LevelingFallback()
    {
        MissionInfo[] visible = [Mission(1, [Crp], rank: 1), Mission(2, [Crp], rank: 2)];
        var poolB = PoolWith(MissionBucket.B);
        Assert.Equal(new RerollPick(2, 2), Reroll(visible, poolB, mode: RunMode.Leveling));
        Assert.Null(Reroll(visible, poolB, mode: RunMode.Standard));
        Assert.Equal(new RerollPick(1, 1), Reroll([visible[0]], poolB, mode: RunMode.Leveling));
    }

    [Fact]
    public void SightingCounter_DecaysWithHalfLife()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var c = new SightingCounter(TimeSpan.FromMinutes(10));
        c.Seen(1, t0);
        c.Seen(1, t0);
        c.Seen(1, t0);
        Assert.Equal(3, c.Get(1, t0), 6);
        Assert.True(c.Get(1, t0) >= RerollPlanner.FrequentThreshold);
        Assert.Equal(1.5, c.Get(1, t0.AddMinutes(10)), 6);
        Assert.True(c.Get(1, t0.AddMinutes(10)) < RerollPlanner.FrequentThreshold);
        c.Seen(1, t0.AddMinutes(10));
        Assert.Equal(2.5, c.Get(1, t0.AddMinutes(10)), 6);
        Assert.Equal(0, c.Get(2, t0));
        Assert.Equal(TimeSpan.FromMinutes(20), new SightingCounter().HalfLife);
        c.Clear();
        Assert.Equal(0, c.Get(1, t0));
    }

    [Theory]
    [InlineData(6, 'X')]
    [InlineData(5, 'X')]
    [InlineData(4, 'A')]
    [InlineData(3, 'B')]
    [InlineData(2, 'C')]
    [InlineData(1, 'D')]
    public void Reroll_Group(byte rank, char group) => Assert.Equal(group, RerollPlanner.Group(rank));
}
