using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Ruri.Core.Dailies;
using Xunit;

namespace Ruri.Tests;

public sealed class GcSupplyTests
{
    [Fact]
    public void FitSeals_LeavesOutWhatWouldPassTheCap_ButKeepsJobsThatStillGainExperience()
    {
        GcSupplyNeed Need(int index, int seals, uint job, bool hq) => new(new GcSupplyRow(index, (uint)(100 + index), "x", 1, 0, seals, 0, false, true), job, 1, hq);
        GcSupplyNeed[] needs = [Need(0, 1860, 8, true), Need(1, 929, 9, true), Need(2, 1390, 16, false), Need(3, 1860, 10, true)];
        Assert.Equal([0, 2], GcSupply.FitSeals(needs, 44800, 50000, new HashSet<uint> { 8, 9, 10, 16 }).Select(static n => n.Row.Index));
        Assert.Equal([3], GcSupply.FitSeals(needs, 45519, 50000, new HashSet<uint> { 8, 9, 16 }).Select(static n => n.Row.Index));
        Assert.Equal(4, GcSupply.FitSeals(needs, 0, 50000, new HashSet<uint> { 8, 9, 10, 16 }).Count);
    }

    [Fact]
    public void JobForRow_FollowsClassOrder()
    {
        Assert.Equal(8u, GcSupply.JobForRow(GcSupplyTab.Supply, 0));
        Assert.Equal(15u, GcSupply.JobForRow(GcSupplyTab.Supply, 7));
        Assert.Equal(0u, GcSupply.JobForRow(GcSupplyTab.Supply, 8));
        Assert.Equal(16u, GcSupply.JobForRow(GcSupplyTab.Provisioning, 0));
        Assert.Equal(18u, GcSupply.JobForRow(GcSupplyTab.Provisioning, 2));
        Assert.Equal(0u, GcSupply.JobForRow(GcSupplyTab.Provisioning, 3));
        Assert.Equal(0u, GcSupply.JobForRow(GcSupplyTab.ExpertDelivery, 0));
    }

    [Fact]
    public void Needs_CountsMissingAndHqOnlyForSupply()
    {
        var rows = new[]
        {
            new GcSupplyRow(0, 100, "木材", 3, 1, 930, 0, false, true),
            new GcSupplyRow(1, 0, string.Empty, 0, 0, 0, 0, false, false),
            new GcSupplyRow(2, 102, "铠甲", 1, 2, 930, 0, false, true),
        };
        var needs = GcSupply.Needs(GcSupplyTab.Supply, rows, new HashSet<uint> { 8, 10 }, craftHq: true);
        Assert.Equal(new[] { (8u, 2), (10u, 0) }, needs.Select(n => (n.JobId, n.Missing)).ToArray());
        Assert.All(needs, n => Assert.True(n.PreferHq));

        var gather = GcSupply.Needs(GcSupplyTab.Provisioning, [new GcSupplyRow(0, 5, "矿石", 10, 0, 1395, 0, false, true)],
            new HashSet<uint> { 16 }, craftHq: true);
        Assert.False(Assert.Single(gather).PreferHq);
        // Disabled job → nothing.
        Assert.Empty(GcSupply.Needs(GcSupplyTab.Provisioning, [new GcSupplyRow(1, 5, "草", 10, 0, 1, 0, false, true)], new HashSet<uint> { 16 }, true));
    }

    [Fact]
    public void Expert_SkipsProtectedGearAndStopsAtTheCap()
    {
        ExpertCandidate C(int i, int seals, bool hq = false, int materia = 0, int rarity = 2, bool set = false, bool worn = false, uint id = 0)
            => new(i, id == 0 ? (uint)(1000 + i) : id, $"装备{i}", seals, hq, materia, rarity, set, worn);
        var candidates = new[]
        {
            C(0, 575), C(1, 575, hq: true), C(2, 575, materia: 1), C(3, 575, rarity: 3), C(4, 575, set: true),
            C(5, 575, worn: true), C(6, 575, id: 4242), C(7, 500), C(8, 400),
        };
        var rules = new ExpertDeliveryRules { KeepItems = [4242] };
        var plan = GcSupply.PlanExpert(candidates, 88_900, 90_000, 0, rules);
        // 88 900 + 575 + 500 = 89 975 fits; 400 more would pass the cap.
        Assert.Equal(new[] { 0, 7 }, plan.Select(c => c.Index).ToArray());

        // With a 15% bonus the first piece pays 661; neither 575 (500) nor 460 (400) fits after it.
        var withBonus = GcSupply.PlanExpert(candidates, 88_900, 90_000, 15, rules);
        Assert.Equal(new[] { 0 }, withBonus.Select(c => c.Index).ToArray());

        var loose = GcSupply.PlanExpert(candidates, 0, 90_000, 0, new ExpertDeliveryRules { AllowHq = true, AllowMateria = true, MaxRarity = 3 });
        Assert.Equal(new[] { 0, 1, 2, 3, 6, 7, 8 }, loose.Select(c => c.Index).ToArray());
    }

    [Fact]
    public void SkipReason_ExplainsInChinese()
    {
        var rules = new ExpertDeliveryRules();
        Assert.Equal("HQ", GcSupply.SkipReason(new ExpertCandidate(0, 1, "a", 10, true, 0, 2, false, false), rules));
        Assert.Equal("在套装里", GcSupply.SkipReason(new ExpertCandidate(0, 1, "a", 10, false, 0, 2, true, false), rules));
        Assert.Equal("稀有装备", GcSupply.SkipReason(new ExpertCandidate(0, 1, "a", 10, false, 0, 4, false, false), rules));
        Assert.Null(GcSupply.SkipReason(new ExpertCandidate(0, 1, "a", 10, false, 0, 2, false, false), rules));
    }

    [Fact]
    public void Offices_AndCaps()
    {
        Assert.Equal(1002394u, GcSupply.Office(2)!.PersonnelOfficerId);
        Assert.Null(GcSupply.Office(0));
        Assert.Equal(90_000, GcSupply.SealCap(11));
        Assert.Equal(50_000, GcSupply.SealCap(9));
        Assert.Equal(0, GcSupply.SealCap(0));
        Assert.Equal(661, GcSupply.SealsWithBonus(575, 15));
        Assert.Equal("2026-11-22", GcSupply.GameDay(new System.DateTimeOffset(2026, 11, 23, 19, 59, 0, System.TimeSpan.Zero)));
        Assert.Equal("2026-11-23", GcSupply.GameDay(new System.DateTimeOffset(2026, 11, 24, 5, 0, 0, System.TimeSpan.FromHours(9))));
    }
}

public sealed class LevePlannerTests
{
    private static readonly LeveNpc Issuer = LevePlanner.Issuers.First(i => i.NpcId == 1018997);
    private static readonly LeveNpc Client = new(1018998, "尚蒂娜", 628, new Vector3(17.3f, 0f, -81.3f));

    private static LeveInfo L(uint id, uint job, int level, uint exp, uint gil, int repeats = 0, int cost = 1, LeveKind kind = LeveKind.Craft)
        => new()
        {
            LeveId = id, Name = $"理符{id}", JobId = job, Level = level, Kind = kind, ExpReward = exp, GilReward = gil,
            ItemId = kind == LeveKind.FieldGather ? 0 : 5000 + id, ItemCount = 1, Repeats = repeats, AllowanceCost = cost,
            Issuer = Issuer, Client = Client,
        };

    [Fact]
    public void IssuerFor_UsesNearestIssuerOrCityMapping()
    {
        Assert.Equal(1018997u, LevePlanner.IssuerFor(Client)!.NpcId);
        // 利姆萨下层甲板的班戈·赞戈 → 上层甲板的茶·莫克莉.
        Assert.Equal(1000970u, LevePlanner.IssuerFor(new LeveNpc(1001787, "班戈·赞戈", 129, new Vector3(-62.1f, 18f, 9.4f)))!.NpcId);
        // 石场水车的朱利昂贝尔 → 尼埃尔 (not 梅尔特兰 on the other side of the zone).
        Assert.Equal(1000823u, LevePlanner.IssuerFor(new LeveNpc(1001220, "朱利昂贝尔", 153, new Vector3(167.7f, 9.2f, -45.9f)))!.NpcId);
        // A field leve's client is the issuer itself.
        Assert.Equal(1048390u, LevePlanner.IssuerFor(new LeveNpc(1048390, "玛利哈利", 1185, default))!.NpcId);
        Assert.Null(LevePlanner.IssuerFor(new LeveNpc(1, "无名", 9999, default)));
    }

    [Fact]
    public void Exp_CountsRepeatsAndHq()
    {
        var bulk = L(1, 8, 60, 1000, 100, repeats: 2);
        Assert.Equal(6000, LevePlanner.Exp(bulk, hq: true));
        Assert.Equal(3000, LevePlanner.Exp(bulk, hq: false));
        Assert.Equal(1000, LevePlanner.Exp(L(2, 18, 60, 1000, 100, kind: LeveKind.Fish), hq: true));
        Assert.Equal(3, bulk.TotalItems);
    }

    [Fact]
    public void Plan_PicksBestPerAllowanceWithinBudgetAndJournal()
    {
        var leves = new[]
        {
            L(1, 8, 60, 1000, 100),
            L(2, 8, 60, 1000, 100, repeats: 2),       // 3x per allowance
            L(3, 8, 58, 9000, 100, cost: 10),          // 900 per allowance
            L(4, 9, 60, 5000, 100),                    // job not enabled
            L(5, 8, 90, 99999, 100),                   // level too high
            L(6, 8, 60, 99999, 100, kind: LeveKind.FieldGather),
            L(7, 8, 60, 1500, 100),
        };
        var levels = new Dictionary<uint, int> { [8] = 70, [9] = 70 };
        var request = new LevePlanRequest { Jobs = [8], Hq = false };
        var plan = LevePlanner.Plan(leves, levels, 5, 0, new HashSet<uint>(), request);
        // Budget 5 cannot pay the 10-allowance leve.
        Assert.Equal(new uint[] { 2, 7, 1 }, plan.Select(p => p.Leve.LeveId).ToArray());

        // Enough for it: only when asked.
        Assert.Equal(new uint[] { 2, 7, 1 }, LevePlanner.Plan(leves, levels, 20, 0, new HashSet<uint>(), request).Select(p => p.Leve.LeveId).ToArray());
        var big = LevePlanner.Plan(leves, levels, 20, 0, new HashSet<uint>(), request with { AllowLarge = true });
        Assert.Equal(new uint[] { 2, 7, 1, 3 }, big.Select(p => p.Leve.LeveId).ToArray());

        // Reserve, journal slots and already accepted leves.
        Assert.Equal(new uint[] { 2 }, LevePlanner.Plan(leves, levels, 5, 0, new HashSet<uint>(), request with { ReserveAllowances = 4 })
            .Select(p => p.Leve.LeveId).ToArray());
        Assert.Equal(new uint[] { 7 }, LevePlanner.Plan(leves, levels, 5, 15, new HashSet<uint> { 2 }, request)
            .Select(p => p.Leve.LeveId).ToArray());
        Assert.Empty(LevePlanner.Plan(leves, levels, 5, 0, new HashSet<uint>(), request with { MaxLevel = 70, GilWhenMaxed = false }));
        // At the cap the exp goal falls back to gil (every DoH/DoL job at 100).
        var maxed = LevePlanner.Plan(leves, levels, 5, 0, new HashSet<uint>(), request with { MaxLevel = 70 });
        Assert.Equal(new uint[] { 2, 1, 7 }, maxed.Select(p => p.Leve.LeveId).ToArray());
        Assert.All(maxed, static p => Assert.True(p.ForGil));
    }

    [Fact]
    public void Plan_GilGoalSubtractsItemCostAndSkipsUnobtainable()
    {
        var leves = new[] { L(1, 8, 60, 0, 1000), L(2, 8, 60, 0, 1000, repeats: 2), L(3, 8, 60, 0, 5000) };
        var levels = new Dictionary<uint, int> { [8] = 100 };
        var request = new LevePlanRequest { Jobs = [8], Goal = LeveGoal.Gil, Hq = false };
        var plan = LevePlanner.Plan(leves, levels, 10, 0, new HashSet<uint>(), request,
            leve => leve.LeveId switch { 1 => 200, 2 => 900, _ => null });
        // Leve 2: 3000 - 2700 = 300; leve 1: 800; leve 3 cannot be obtained.
        Assert.Equal(new uint[] { 1, 2 }, plan.Select(p => p.Leve.LeveId).ToArray());
        Assert.Equal(800, plan[0].Gil);
    }

    [Fact]
    public void ByIssuer_GroupsLargestFirst()
    {
        var other = LevePlanner.Issuers.First(i => i.NpcId == 1027847);
        var picks = new[]
        {
            new LevePick(L(1, 8, 60, 1, 1), 1, 1, 1),
            new LevePick(L(2, 8, 70, 1, 1) with { Issuer = other }, 1, 1, 1),
            new LevePick(L(3, 8, 70, 1, 1) with { Issuer = other }, 1, 1, 1),
        };
        var groups = LevePlanner.ByIssuer(picks);
        Assert.Equal(new[] { 1027847u, 1018997u }, groups.Select(g => g.Key).ToArray());
    }
}

public sealed class MenuTextTests
{
    [Fact]
    public void Find_UsesKeywordOrder()
    {
        var menu = new[] { "继续提交", "制作理符", "采集理符", "取消" };
        Assert.Equal(1, MenuText.Find(menu, ["制作理符"]));
        Assert.Equal(2, MenuText.Find(menu, ["采集", "制作"]));
        Assert.Equal(-1, MenuText.Find(menu, ["筹备"]));
        Assert.Equal(-1, MenuText.Find(menu, [string.Empty]));
    }
}

public sealed class FieldLeveTests
{
    private static LeveInfo Field(uint id, FieldLeveRule rule, uint eventItem = 0, int level = 90, bool start = true, int nodes = 8)
        => new()
        {
            LeveId = id, Name = $"野外{id}", JobId = 17, Level = level, Kind = LeveKind.FieldGather, Rule = rule, EventItemId = eventItem,
            Start = start ? new LeveNpc(0, "湿地", 1188, new Vector3(100, 0, 100)) : null,
            NodeIds = Enumerable.Range(1, nodes).Select(static n => (uint)n).ToArray(),
            Issuer = LevePlanner.Issuers.First(i => i.NpcId == 1048390), Client = LevePlanner.Issuers.First(i => i.NpcId == 1048390),
        };

    [Fact]
    public void IsPlayableField_NeedsStartNodesAndASupportedRule()
    {
        Assert.True(LevePlanner.IsPlayableField(Field(1, FieldLeveRule.Search)));
        Assert.True(LevePlanner.IsPlayableField(Field(2, FieldLeveRule.Procurance, 2003515)));
        Assert.False(LevePlanner.IsPlayableField(Field(3, FieldLeveRule.Procurance)));
        Assert.False(LevePlanner.IsPlayableField(Field(4, FieldLeveRule.Execution)));
        Assert.False(LevePlanner.IsPlayableField(Field(5, FieldLeveRule.Search, start: false)));
        Assert.False(LevePlanner.IsPlayableField(Field(6, FieldLeveRule.Search, nodes: 0)));
    }

    [Fact]
    public void Plan_TakesFieldLevesOnlyWhenAskedAndRanksByLevel()
    {
        var leves = new[] { Field(1, FieldLeveRule.Search, level: 90), Field(2, FieldLeveRule.Search, level: 94), Field(3, FieldLeveRule.Execution, level: 98) };
        var levels = new Dictionary<uint, int> { [17] = 95 };
        var request = new LevePlanRequest { Jobs = [17] };
        Assert.Empty(LevePlanner.Plan(leves, levels, 10, 0, new HashSet<uint>(), request));
        var plan = LevePlanner.Plan(leves, levels, 10, 0, new HashSet<uint>(), request with { IncludeField = true });
        Assert.Equal(new uint[] { 2, 1 }, plan.Select(p => p.Leve.LeveId).ToArray());
        // No gil in the sheet → nothing for the gil goal.
        Assert.Empty(LevePlanner.Plan(leves, levels, 10, 0, new HashSet<uint>(), request with { IncludeField = true, Goal = LeveGoal.Gil }));
        Assert.Empty(LevePlanner.Plan(leves, new Dictionary<uint, int> { [17] = 100 }, 10, 0, new HashSet<uint>(), request with { IncludeField = true }));
    }

    [Fact]
    public void ExplorePoints_TwoRingsAroundTheStart()
    {
        var points = LevePlanner.ExplorePoints(new Vector3(100, 5, 100));
        Assert.Equal(12, points.Count);
        Assert.Equal(80f, Vector3.Distance(points[0], new Vector3(100, 5, 100)), 3);
        Assert.Equal(160f, Vector3.Distance(points[11], new Vector3(100, 5, 100)), 3);
    }

    [Fact]
    public void ParseRule_ReadsTheSheetNames()
    {
        Assert.Equal(FieldLeveRule.Search, LeveSheets.ParseRule("GatheringLeveSearch"));
        Assert.Equal(FieldLeveRule.Procurance, LeveSheets.ParseRule("GatheringLeveProcurance"));
        Assert.Equal(FieldLeveRule.SearchProcurance, LeveSheets.ParseRule("GatheringLeveSearchProcurance"));
        Assert.Equal(FieldLeveRule.None, LeveSheets.ParseRule(string.Empty));
        Assert.Equal(17u, LeveSheets.JobForAssignment(3));
        Assert.Equal(15u, LeveSheets.JobForAssignment(12));
    }
}

public sealed class GcSupplySplitTests
{
    // In-game 2026-11-23: the agent array holds the 11 daily rows, then expert gear with garbage NumRequested.
    private static readonly (uint Item, int Requested, uint Job)[] Daily =
    [
        (43323, 1, 8), (43263, 1, 9), (43347, 1, 10), (43341, 1, 11), (42482, 1, 12), (43320, 1, 13), (44159, 3, 14), (44103, 3, 15),
        (43995, 20, 16), (43984, 20, 17), (43845, 5, 18),
    ];

    private static IReadOnlyList<GcSupplyRow> Array()
    {
        var rows = Daily.Select((d, i) => new GcSupplyRow(i, d.Item, $"物品{d.Item}", d.Requested, 0, 930, 0, false, false)).ToList();
        rows.Add(new GcSupplyRow(11, 46649, "正派冠军双牙", 17432576, 1, 2104, 0, false, true, 0, 3500, 4));
        rows.Add(new GcSupplyRow(12, 44731, "绝境伊甸之晨双手剑", 16908288, 1, 2074, 0, false, true, 0, 3500, 5));
        return rows;
    }

    [Fact]
    public void Split_SeparatesDailyTabsAndExpertRows_WithTabRowIndices()
    {
        var jobs = Daily.ToDictionary(static d => d.Item, static d => d.Job);
        var (supply, provisioning, expert) = GcSupply.Split(Array(), item => jobs.GetValueOrDefault(item));
        Assert.Equal(Enumerable.Range(8, 8).Select(static j => (uint)j), supply.Select(static r => r.JobId));
        Assert.Equal(Enumerable.Range(0, 8), supply.Select(static r => r.Index));
        Assert.Equal(new uint[] { 16, 17, 18 }, provisioning.Select(static r => r.JobId));
        Assert.Equal(new[] { 0, 1, 2 }, provisioning.Select(static r => r.Index));
        Assert.Equal(new[] { 8, 9, 10 }, provisioning.Select(static r => r.ArrayIndex));
        Assert.Equal(new uint[] { 46649, 44731 }, expert.Select(static r => r.ItemId));
        Assert.Equal(new[] { 0, 1 }, expert.Select(static r => r.Index));
        Assert.All(expert, static r => Assert.Equal(0u, r.JobId));
    }

    [Fact]
    public void Split_FallsBackToClassOrderForUnknownItems_AndNeedsUseTheRowJob()
    {
        var (supply, provisioning, _) = GcSupply.Split(Array(), _ => 0);
        Assert.Equal(15u, supply[^1].JobId);
        Assert.Equal(18u, provisioning[^1].JobId);
        var needs = GcSupply.Needs(GcSupplyTab.Provisioning, provisioning, new HashSet<uint> { 18 }, craftHq: true);
        Assert.Equal((18u, 5), (Assert.Single(needs).JobId, needs[0].Missing));
    }

    [Fact]
    public void Split_NoDailyRowsLeft_AllExpert()
    {
        var rows = Array().Skip(11).ToList();
        var (supply, provisioning, expert) = GcSupply.Split(rows, _ => 0);
        Assert.Empty(supply);
        Assert.Empty(provisioning);
        Assert.Equal(2, expert.Count);
    }

    [Fact]
    public void GcWindowRow_SkipsMissionsDeliveredToday()
    {
        static Ruri.Core.Dailies.GcSupplyRow Row(int index, uint item, bool delivered)
            => new(index, item, "x", 1, 1, 930, 0, delivered, true);
        Ruri.Core.Dailies.GcSupplyRow[] rows = [Row(0, 10, true), Row(1, 11, false), Row(2, 12, true), Row(3, 13, false)];

        Assert.Equal(0, Ruri.Core.Dailies.GcSupply.WindowRow(rows, 11));
        Assert.Equal(1, Ruri.Core.Dailies.GcSupply.WindowRow(rows, 13));
        Assert.Equal(-1, Ruri.Core.Dailies.GcSupply.WindowRow(rows, 12));
    }
}
