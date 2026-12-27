using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Ruri.Core.Dailies;
using Ruri.Core.Execution;
using Xunit;

namespace Ruri.Tests;

/// <summary>Bait of fish leves: owned, gil, other currencies, 万能拟饵.</summary>
public sealed class LeveBaitTests
{
    private const uint Popper = 43855;
    private const uint Worm = 43854;
    private const uint Credits = 45690;
    private const uint Scrips = 33914;

    private static LeveBaitPlan Decide(Dictionary<uint, LeveBaitMarket> markets, int limit = LeveBait.CheapGil, bool currency = false, long gil = 100_000,
        int fish = 3, params uint[] baits)
        => LeveBait.Decide((baits.Length == 0 ? [Popper] : baits).Select(static id => new LeveBaitNeed(id, 20)).ToList(),
            id => markets.GetValueOrDefault(id, LeveBaitMarket.None), fish, limit, gil, currency, static id => $"#{id}");

    private static LeveBaitMarket Owned(int count) => new(count, null, []);

    private static LeveBaitMarket Gil(int price, int owned = 0) => new(owned, price, []);

    [Fact]
    public void EnoughOwned_NothingIsBought()
    {
        var plan = Decide(new() { [Popper] = new LeveBaitMarket(5, 10, [new(Scrips, 1, 999, true)]) }, currency: true);
        Assert.Null(plan.Problem);
        Assert.Equal(0, plan.Gil);
        Assert.Empty(plan.Buy);
        Assert.Empty(plan.Exchange);
        Assert.False(plan.UsesVersatile);
    }

    [Fact]
    public void CheapGilBait_IsBoughtWithinTheLimitAndThePurse()
    {
        Assert.Equal(20, Decide(new() { [Popper] = Gil(10) }).Buy[Popper]);
        Assert.Equal(15, Decide(new() { [Popper] = Gil(100) }).Buy[Popper]);
        Assert.Equal(1500, Decide(new() { [Popper] = Gil(100) }).Gil);
        Assert.Equal(6, Decide(new() { [Popper] = Gil(100) }, gil: 620).Buy[Popper]);

        // Not even the five that make a trip worth it.
        var dear = Decide(new() { [Popper] = Gil(2192) });
        Assert.Contains("超过上限", dear.Problem);
        Assert.Empty(dear.Buy);
        Assert.Equal(5, Decide(new() { [Popper] = Gil(2192) }, limit: 12000).Buy[Popper]);
    }

    [Fact]
    public void OnlyForCreditsTheLureStandsIn()
    {
        var credits = new LeveBaitMarket(0, null, [new(Credits, 100, 0, false)]);
        var plan = Decide(new() { [Popper] = credits, [LeveBait.VersatileLure] = Gil(300) });
        Assert.Null(plan.Problem);
        Assert.True(plan.UsesVersatile);
        Assert.Equal(5, plan.Versatile);
        Assert.Equal(1500, plan.Gil);

        Assert.Equal(0, Decide(new() { [Popper] = credits, [LeveBait.VersatileLure] = Owned(8) }).Versatile);
        Assert.Equal(2, Decide(new() { [Popper] = credits, [LeveBait.VersatileLure] = Gil(300, owned: 3) }).Versatile);

        var none = Decide(new() { [Popper] = credits });
        Assert.Contains("#45690", none.Problem);
        Assert.Contains("万能拟饵也没有", none.Problem);
        Assert.Contains("只做免费的", none.Problem);
        Assert.Contains("没有 NPC 卖", Decide([]).Problem);

        // 9 fish need more lures than the cheap limit pays for.
        Assert.NotNull(Decide(new() { [Popper] = credits, [LeveBait.VersatileLure] = Gil(300) }, fish: 9).Problem);
    }

    [Fact]
    public void Scrips_OnlyWhenNotFree_AndOnlyWhatIsThere()
    {
        var markets = new Dictionary<uint, LeveBaitMarket>
        {
            [Popper] = new(0, null, [new(Credits, 100, 0, false), new(Scrips, 50, 700, true)]),
            [LeveBait.VersatileLure] = Gil(300),
        };
        var plan = Decide(markets, currency: true);
        Assert.Equal((Popper, 14, Scrips, 700), Assert.Single(plan.Exchange));
        Assert.Equal(0, plan.Gil);
        Assert.False(plan.UsesVersatile);
        Assert.True(Decide(markets).UsesVersatile);

        // Two baits for the same scrips: the second gets only what is left.
        markets[Worm] = new(0, null, [new(Scrips, 5, 700, true)]);
        Assert.True(Decide(markets, currency: true, baits: [Popper, Worm]).UsesVersatile);
        Assert.Equal(2, Decide(markets, currency: true, baits: [Worm, Popper]).Exchange.Count);

        // Sold at an NPC for something else: left to the fisher.
        var npc = Decide(new() { [Popper] = new(0, null, [new(Credits, 100, 5000, false)]) }, currency: true);
        Assert.Equal(20, npc.Buy[Popper]);
        Assert.Empty(npc.Exchange);
    }

    [Fact]
    public void NoBaitNeeded_IsFine()
    {
        Assert.Null(LeveBait.Decide([], static _ => LeveBaitMarket.None, 9, 0, 0, false, static id => id.ToString()).Problem);
        Assert.Equal(LeveBait.CheapGil, LeveBait.GilLimit(0));
        Assert.Equal(3000, LeveBait.GilLimit(3000));
        Assert.Equal(5000, LeveBait.GilLimit(null));
    }

    [Fact]
    public async Task PurchaseLimit_FlowsWithTheRunAndEnds()
    {
        Assert.Equal(20, BaitPurchases.Allow(Popper, 20));
        using (BaitPurchases.Limit(static (id, _) => id == Popper ? 7 : 0))
        {
            Assert.True(BaitPurchases.Limited);
            Assert.Equal(7, await Task.Run(static () => BaitPurchases.Allow(Popper, 20)));
            Assert.Equal(3, BaitPurchases.Allow(Popper, 3));
            Assert.Equal(0, BaitPurchases.Allow(Worm, 20));
        }

        Assert.False(BaitPurchases.Limited);
    }

    [Fact]
    public void Plan_BaitCountsAsCostButNotAgainstTheMaterialLimit()
    {
        var issuer = LevePlanner.Issuers.First(static i => i.NpcId == 1048390);
        LeveInfo Fish(uint id, uint gil, int count) => new()
        {
            LeveId = id, Name = $"鱼{id}", JobId = 18, Level = 98, GilReward = gil, Kind = LeveKind.Fish, ItemId = 100 + id, ItemCount = count, Issuer = issuer, Client = issuer,
        };
        var leves = new[] { Fish(1, 2660, 9), Fish(2, 2660, 3), Fish(3, 2610, 3) };
        var bait = new Dictionary<uint, LeveSpend> { [2] = new(true, 1500, []) };
        var spending = new LeveSpending(new Dictionary<uint, LeveRecipe>(), new Dictionary<uint, int>(), new Dictionary<uint, int>(), bait);
        var plan = LevePlanner.Plan(leves, new Dictionary<uint, int> { [18] = 100 }, 10, 0, new HashSet<uint>(),
            new LevePlanRequest { Jobs = [18], MaxSpend = 0 }, l => bait.TryGetValue(l.LeveId, out var spend) ? spend.Gil / l.TotalItems : 0, spending);
        Assert.Equal(new uint[] { 1, 3, 2 }, plan.Select(static p => p.Leve.LeveId).ToArray());
        Assert.Equal(1500, plan[2].Spend!.Gil);
        Assert.Equal(1160, plan[2].Gil);

        // The same pay: the one with fewer fish first.
        Assert.Equal(new uint[] { 2, 1 }, LevePlanner.Plan(leves.Take(2), new Dictionary<uint, int> { [18] = 100 }, 10, 0, new HashSet<uint>(),
            new LevePlanRequest { Jobs = [18] }).Select(static p => p.Leve.LeveId).ToArray());
    }

    [Fact]
    public void Probes_TheMarkThenRingsAtItsHeight()
    {
        var mark = new Vector3(147.889f, 97.7f, -84.9f);
        var probes = FieldLeves.Probes(mark);
        Assert.Equal(17, probes.Count);
        Assert.Equal(mark, probes[0]);
        Assert.All(probes, p => Assert.Equal(mark.Y, p.Y));
        Assert.Equal(17, probes.Distinct().Count());
        Assert.Equal(5f, FieldLeves.MapDistance(new Vector3(0, 99, 0), new Vector3(3, 0, 4)));
    }
}
