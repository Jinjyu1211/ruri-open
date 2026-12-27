using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Ruri.Core.Dailies;
using Xunit;

namespace Ruri.Tests;

public sealed class LeveOfferTests
{
    private static readonly LeveNpc Kugane = LevePlanner.Issuers.First(i => i.NpcId == 1018997);
    private static readonly LeveNpc Crystarium = LevePlanner.Issuers.First(i => i.NpcId == 1027847);
    private static readonly LeveNpc Limsa = LevePlanner.Issuers.First(i => i.NpcId == 1000970);
    private static readonly LeveNpc KuganeCraft = new(1018998, "尚蒂娜", 628, new Vector3(17.3f, 0f, -81.3f));
    private static readonly LeveNpc KuganeFish = new(1018999, "盖姆雷尔", 628, new Vector3(60f, 0f, -81.3f));
    private static readonly LeveNpc CrystariumCraft = new(1027848, "莫伊丝", 819, new Vector3(-70f, 20f, -111f));
    private static readonly LeveNpc LimsaCraft = new(1001787, "班戈·赞戈", 129, new Vector3(-62.1f, 18f, 9.4f));
    private static readonly HashSet<uint> NoneAccepted = [];

    private static LeveInfo L(uint id, uint job = 8, int level = 60, uint exp = 1000, LeveNpc? issuer = null, LeveNpc? client = null,
        string? name = null, LeveKind kind = LeveKind.Craft, int cost = 1)
        => new()
        {
            LeveId = id, Name = name ?? $"理符{id}", JobId = job, Level = level, Kind = kind, ExpReward = exp, GilReward = 100,
            ItemId = 5000 + id, ItemCount = 1, AllowanceCost = cost, Issuer = issuer ?? Kugane, Client = client ?? KuganeCraft,
        };

    private static LevePick Pick(LeveInfo leve, double score = 1, bool forGil = false) => new(leve, score, score, score, forGil);

    private static LeveListRow[] Rows(params (string Name, int Level)[] rows)
        => rows.Select((r, i) => new LeveListRow(i, r.Name, r.Level)).ToArray();

    private static uint[] Ids(IEnumerable<LeveInfo> leves) => leves.Select(static l => l.LeveId).Order().ToArray();

    [Fact]
    public void Match_TakesTheOfferedLevesAndIgnoresHeadings()
    {
        var all = new[] { L(1), L(2), L(3, job: 9) };
        Assert.Equal(new uint[] { 2 }, Ids(LeveOffers.Match(Rows(("60级", 0), ("理符2 ", 60)), 8, Kugane, all)!));
        Assert.Empty(LeveOffers.Match([], 8, Kugane, all)!);
    }

    [Fact]
    public void Match_RefusesAnotherJobsPageAndUnreadableNames()
    {
        var all = new[] { L(1), L(3, job: 9) };
        Assert.Null(LeveOffers.Match(Rows(("理符3", 60)), 8, Kugane, all));
        Assert.Null(LeveOffers.Match(Rows(("理符1", 60), ("理符3", 60)), 8, Kugane, all));
        Assert.Null(LeveOffers.Match(Rows((string.Empty, 0), ("??", 0)), 8, Kugane, all));
    }

    [Fact]
    public void Match_TellsSameNamesApartByLevelAndUsesTheIssuerRead()
    {
        // 批发委托：高级家具用的木材 is both a level 25 and a level 45 leve of 贡特朗.
        var all = new[] { L(53, level: 25, name: "木材"), L(77, level: 45, name: "木材"), L(5, issuer: Crystarium) };
        Assert.Equal(new uint[] { 77 }, Ids(LeveOffers.Match(Rows(("木材", 45)), 8, Kugane, all)!));
        Assert.Empty(LeveOffers.Match(Rows(("木材", 0)), 8, Kugane, all)!);
        Assert.Equal(Kugane.NpcId, LeveOffers.Match(Rows(("理符5", 60)), 8, Kugane, all)!.Single().Issuer!.NpcId);
    }

    [Fact]
    public void RowOf_FindsTheRowOrRefusesWhenUnsure()
    {
        var leve = L(77, level: 45, name: "木材");
        Assert.Equal(2, LeveOffers.RowOf(Rows(("别的", 0), ("木材", 25), ("木材", 45)), leve));
        Assert.Equal(1, LeveOffers.RowOf(Rows(("别的", 0), ("木材", 0)), leve));
        Assert.Equal(-1, LeveOffers.RowOf(Rows(("木材", 0), ("木材", 0)), leve));
        Assert.Equal(-1, LeveOffers.RowOf(Rows(("木材", 25)), leve));
        Assert.Equal(-1, LeveOffers.RowOf([], leve));
        Assert.Equal(90, LeveOffers.ParseLevel("Lv. 90"));
        Assert.Equal(0, LeveOffers.ParseLevel("推荐"));
        Assert.Equal(0, LeveOffers.ParseLevel(null));
    }

    [Fact]
    public void Book_PlansOnlyOfferedLeves()
    {
        var all = new[] { L(1), L(2), L(3, job: 9), L(4, issuer: Crystarium) };
        var book = new LeveOfferBook();
        Assert.Equal(new uint[] { 1, 2, 3, 4 }, Ids(book.Candidates(all, includeUnvisited: true)));
        Assert.Empty(book.Candidates(all, includeUnvisited: false));

        book.SetOffered(Kugane.NpcId, 8, [all[0]]);
        book.EndVisit(Kugane.NpcId, _ => false);
        // Leve 2 is not offered, job 9 was not read there, 4 is somewhere else.
        Assert.Equal(new uint[] { 1 }, Ids(book.Candidates(all, includeUnvisited: false)));
        Assert.Equal(new uint[] { 1, 4 }, Ids(book.Candidates(all, includeUnvisited: true)));
        Assert.Empty(book.UnreadablePages);
    }

    [Fact]
    public void Book_TheLargeListAddsToThePage()
    {
        var all = new[] { L(1), L(2, cost: 10), L(3) };
        var book = new LeveOfferBook();
        book.SetOffered(Kugane.NpcId, 8, [all[0]]);
        book.SetOffered(Kugane.NpcId, 8, [all[0], all[1]]);
        book.EndVisit(Kugane.NpcId, _ => false);
        Assert.Equal(new uint[] { 1, 2 }, Ids(book.Candidates(all, includeUnvisited: false)));
    }

    [Fact]
    public void Book_UnreadablePageFallsBackToEveryLeveOfThatPage()
    {
        var all = new[] { L(1), L(2), L(3, job: 9), L(4, issuer: Crystarium) };
        var book = new LeveOfferBook();
        book.SetOffered(Kugane.NpcId, 8, [all[1]]);
        book.SetUnreadable(Kugane.NpcId, 9);
        book.EndVisit(Kugane.NpcId, _ => false);
        Assert.Equal(new uint[] { 2, 3 }, Ids(book.Candidates(all, includeUnvisited: false)));
        Assert.Equal((Kugane.NpcId, 9u), book.UnreadablePages.Single());
    }

    [Fact]
    public void Book_EverythingEmptyCountsAsUnreadableUnlessTheJournalExplainsIt()
    {
        var all = new[] { L(1), L(3, job: 9) };
        var book = new LeveOfferBook();
        book.SetOffered(Kugane.NpcId, 8, []);
        book.SetOffered(Kugane.NpcId, 9, []);
        book.EndVisit(Kugane.NpcId, job => job == 9);
        Assert.Equal((Kugane.NpcId, 8u), book.UnreadablePages.Single());
        Assert.Equal(new uint[] { 1 }, Ids(book.Candidates(all, includeUnvisited: false)));

        // One page with rows: the empty one is believed.
        book = new LeveOfferBook();
        book.SetOffered(Kugane.NpcId, 8, []);
        book.SetOffered(Kugane.NpcId, 9, [all[1]]);
        book.EndVisit(Kugane.NpcId, _ => false);
        Assert.Empty(book.UnreadablePages);
        Assert.Equal(new uint[] { 3 }, Ids(book.Candidates(all, includeUnvisited: false)));
    }

    [Fact]
    public void Book_IssuerThatDoesNotOpenIsLeftOut()
    {
        var all = new[] { L(1), L(4, issuer: Crystarium) };
        var book = new LeveOfferBook();
        book.EndVisit(Kugane.NpcId, _ => false);
        Assert.Equal(new uint[] { 4 }, Ids(book.Candidates(all, includeUnvisited: true)));
        Assert.Equal(1, book.VisitCount);
    }

    [Fact]
    public void NextIssuer_GoesToTheBestOneAndStopsWhenFullOrAtTheLimit()
    {
        var book = new LeveOfferBook();
        var here = Pick(L(1), 500);
        var there = Pick(L(4, issuer: Crystarium), 900);
        Assert.Equal(Crystarium.NpcId, book.NextIssuer([here, there], [], full: false, 4)!.NpcId);
        Assert.Null(book.NextIssuer([here, there], [], full: false, 0));
        Assert.Null(book.NextIssuer([], [], full: false, 4));

        book.SetOffered(Crystarium.NpcId, 8, [there.Leve]);
        Assert.Equal(Kugane.NpcId, book.NextIssuer([here, there], [there], full: false, 4)!.NpcId);
        Assert.Null(book.NextIssuer([here, there], [there], full: true, 4));
        Assert.Null(book.NextIssuer([there], [there], full: false, 4));
    }

    [Fact]
    public void NextIssuer_LevelingComesFirstAndMayReplaceGilPicks()
    {
        var gil = Pick(L(1), 9000, forGil: true);
        var leveling = Pick(L(4, issuer: Crystarium), 100);
        var book = new LeveOfferBook();
        Assert.Equal(Crystarium.NpcId, book.NextIssuer([gil, leveling], [], full: false, 4)!.NpcId);

        book.SetOffered(Kugane.NpcId, 8, [gil.Leve]);
        Assert.Equal(Crystarium.NpcId, book.NextIssuer([gil, leveling], [gil], full: true, 4)!.NpcId);
        Assert.Null(book.NextIssuer([gil, leveling with { ForGil = true }], [gil], full: true, 4));
    }

    [Fact]
    public void IsFull_CountsJournalAllowancesAndReserve()
    {
        var request = new LevePlanRequest { Jobs = [8], ReserveAllowances = 10 };
        var picks = new[] { Pick(L(1)), Pick(L(2)) };
        Assert.False(LevePlanner.IsFull(picks, 100, 0, request));
        Assert.True(LevePlanner.IsFull(picks, 12, 0, request));
        Assert.True(LevePlanner.IsFull(picks, 100, 14, request));
        Assert.True(LevePlanner.IsFull([], 5, 0, request));
    }

    [Fact]
    public void IsPlayable_KeepsTheRulesOfThePlan()
    {
        var levels = new Dictionary<uint, int> { [8] = 60 };
        var request = new LevePlanRequest { Jobs = [8] };
        Assert.True(LevePlanner.IsPlayable(L(1), levels, NoneAccepted, request));
        Assert.False(LevePlanner.IsPlayable(L(1, level: 62), levels, NoneAccepted, request));
        Assert.False(LevePlanner.IsPlayable(L(1, job: 9), levels, NoneAccepted, request));
        Assert.False(LevePlanner.IsPlayable(L(1), levels, new HashSet<uint> { 1 }, request));
        Assert.False(LevePlanner.IsPlayable(L(1, cost: 10), levels, NoneAccepted, request));
        Assert.True(LevePlanner.IsPlayable(L(1, cost: 10), levels, NoneAccepted, request with { AllowLarge = true }));
        Assert.False(LevePlanner.IsPlayable(L(1), levels, NoneAccepted, request with { MaxLevel = 60, GilWhenMaxed = false }));
    }

    /// <summary>The loop of the runner: read the best issuer, plan again, until nothing is worth a trip.</summary>
    [Fact]
    public void ReadingAndPlanning_EndsWithOfferedLevesWithinTheReserve()
    {
        var all = new List<LeveInfo>();
        for (uint i = 1; i <= 6; i++)
            all.Add(L(i, exp: 1000 + i));
        for (uint i = 11; i <= 13; i++)
            all.Add(L(i, exp: 100 + i, issuer: Crystarium, client: CrystariumCraft));
        var offeredThere = new Dictionary<uint, uint[]> { [Kugane.NpcId] = [2, 4], [Crystarium.NpcId] = [12, 13] };
        var request = new LevePlanRequest { Jobs = [8], Hq = false, ReserveAllowances = 7 };
        var levels = new Dictionary<uint, int> { [8] = 80 };
        IReadOnlyList<LevePick> Plan(LeveOfferBook b, bool unvisited)
            => LevePlanner.Plan(b.Candidates(all, unvisited), levels, 10, 0, NoneAccepted, request);

        var book = new LeveOfferBook();
        IReadOnlyList<LevePick> offered = [];
        var trips = new List<uint>();
        while (book.NextIssuer(Plan(book, true), offered, LevePlanner.IsFull(offered, 10, 0, request), LevePlanner.MaxIssuersPerRound) is { } issuer)
        {
            trips.Add(issuer.NpcId);
            book.SetOffered(issuer.NpcId, 8, all.Where(l => offeredThere[issuer.NpcId].Contains(l.LeveId)).ToList());
            book.EndVisit(issuer.NpcId, _ => false);
            offered = Plan(book, false);
        }

        Assert.Equal(new[] { Kugane.NpcId, Crystarium.NpcId }, trips);
        Assert.Equal(new uint[] { 4, 2, 13 }, offered.Select(static p => p.Leve.LeveId).ToArray());
    }

    [Fact]
    public void Route_AcceptsAndHandsInCityByCity()
    {
        var kugane = new[] { L(1), L(2), L(3, job: 18, client: KuganeFish, kind: LeveKind.Fish) };
        var crystarium = new[] { L(4, issuer: Crystarium, client: CrystariumCraft) };
        var carried = new[] { L(5, client: KuganeCraft), L(6, issuer: Limsa, client: LimsaCraft) };
        var stops = LeveRoute.Plan([.. crystarium, .. kugane], carried, currentTerritory: 0);

        Assert.Equal(new uint[] { 628, 819, 128 }, stops.Select(static s => s.City).ToArray());
        Assert.Equal(new uint[] { 1, 2, 3 }, Ids(stops[0].Accept.Single()));
        // Crafting receiver (next to the issuer) first, with the carried leve; then the fishing one.
        Assert.Equal(2, stops[0].HandIn.Count);
        Assert.Equal(new uint[] { 1, 2, 5 }, Ids(stops[0].HandIn[0]));
        Assert.Equal(new uint[] { 3 }, Ids(stops[0].HandIn[1]));
        Assert.Equal(new uint[] { 4 }, Ids(stops[1].HandIn.Single()));
        Assert.Empty(stops[2].Accept);
        Assert.Equal(new uint[] { 6 }, Ids(stops[2].HandIn.Single()));

        // Standing in the Crystarium: that one first.
        Assert.Equal(819u, LeveRoute.Plan([.. crystarium, .. kugane], carried, 819)[0].City);
    }

    [Fact]
    public void Route_CityDistrictsAreOneStopAndReceiversComeAfterAccepting()
    {
        // Limsa: accepted on the upper decks, handed in on the lower ones.
        var stop = LeveRoute.Plan([L(1, issuer: Limsa, client: LimsaCraft)], [], 129).Single();
        Assert.Equal(128u, stop.City);
        Assert.Equal(new uint[] { 1 }, Ids(stop.HandIn.Single()));

        // Accepted second, received in the city visited first: handed in at the end.
        var stops = LeveRoute.Plan([L(1), L(2), L(3, issuer: Crystarium, client: KuganeCraft)], [], 0);
        Assert.Equal(new uint[] { 628, 819, 628 }, stops.Select(static s => s.City).ToArray());
        Assert.Equal(new uint[] { 1, 2 }, Ids(stops[0].HandIn.Single()));
        Assert.Empty(stops[1].HandIn);
        Assert.Equal(new uint[] { 3 }, Ids(stops[2].HandIn.Single()));
    }

    [Fact]
    public void Route_FieldLevesAreAcceptedButRunSeparately()
    {
        var field = L(9, job: 17, kind: LeveKind.FieldGather, client: Kugane) with { ItemId = 0 };
        var stop = LeveRoute.Plan([field], [field with { LeveId = 10 }], 0).Single();
        Assert.Equal(new uint[] { 9 }, Ids(stop.Accept.Single()));
        Assert.Empty(stop.HandIn);
        Assert.Empty(LeveRoute.Plan([], [], 0));
    }
}

public sealed class GcFisherMemoryTests
{
    private static readonly DateTimeOffset Today = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FailedFish_IsRememberedUntilTheMissionsReset()
    {
        var memory = new GcFisherMemory();
        Assert.False(memory.FailedToday(43845, Today));
        memory.Remember(43845, "钓 梭鲈 ×10 失败：钓鱼在超时前没有结束，已停止。", Today);
        Assert.True(memory.FailedToday(43845, Today));
        Assert.True(memory.FailedToday(43845, new DateTimeOffset(2026, 11, 23, 19, 59, 0, TimeSpan.Zero)));
        Assert.False(memory.FailedToday(1, Today));
        Assert.False(memory.FailedToday(43845, new DateTimeOffset(2026, 11, 23, 20, 0, 0, TimeSpan.Zero)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("购买失败：NoListings ItemId=2585")]
    [InlineData("钓 梭鲈 ×10 失败：背包里没有鱼饵 2585，也没有万能拟饵。")]
    [InlineData("库存快照不可用")]
    [InlineData("钓鱼已取消")]
    public void ShortagesAndStoppedRuns_AreNotRemembered(string? problem)
    {
        var memory = new GcFisherMemory();
        memory.Remember(43845, problem, Today);
        Assert.False(memory.FailedToday(43845, Today));
    }

    [Fact]
    public void Explicit_IsTheRetryWordOrFisherAlone()
    {
        Assert.True(GcFisherMemory.IsExplicit(false, [18]));
        Assert.True(GcFisherMemory.IsExplicit(true, [8, 18]));
        Assert.False(GcFisherMemory.IsExplicit(false, [8, 18]));
        Assert.False(GcFisherMemory.IsExplicit(false, []));
    }
}
