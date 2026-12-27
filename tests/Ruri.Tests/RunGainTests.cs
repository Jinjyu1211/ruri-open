using System;
using System.Linq;
using Ruri.Core.Inventory;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

public sealed class RunGainTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 23, 9, 0, 0, TimeSpan.Zero);

    private static BagStack Stack(uint id, int quantity, bool hq = false, bool collectable = false)
        => new(id, 0, (int)id, quantity, hq, collectable);

    private static System.Collections.Generic.Dictionary<uint, int> Made(params BagStack[] stacks)
        => stacks.GroupBy(static s => s.ItemId).ToDictionary(static g => g.Key, static g => g.Sum(static s => s.Quantity));

    private static RunGainLedger After(BagStack[] before, BagStack[] after)
    {
        var ledger = new RunGainLedger();
        ledger.Begin(before);
        ledger.End(after, "军队筹备", At, Made(after));
        return ledger;
    }

    [Fact]
    public void OrderedItemsNeverCountButTheRestOfTheOrderDoes()
    {
        var ledger = new RunGainLedger();
        ledger.Begin([Stack(1, 5)]);
        ledger.Exclude(7); // the ordered item
        ledger.End([Stack(1, 5), Stack(7, 3, hq: true), Stack(8, 50)], RunGainLedger.OrderRun, At, Made(Stack(7, 3), Stack(8, 52)));
        var gain = Assert.Single(ledger.Gains);
        Assert.Equal((8u, 50, RunGainLedger.OrderRun), (gain.ItemId, gain.Quantity, gain.Run));
    }

    [Fact]
    public void GainsCountForAWeek()
    {
        var ledger = After([], [Stack(2, 3)]);
        Assert.Single(ledger.Current([Stack(2, 3)], At.AddDays(6)));
        Assert.Empty(ledger.Current([Stack(2, 3)], At.AddDays(8)));
    }

    [Fact]
    public void HandedOverPagesTakeOnlyItemsWithNoCopyElsewhere()
    {
        var ledger = new RunGainLedger();
        BagStack[] page = [new(1, 2, 0, 4, false, false), new(2, 2, 1, 6, false, false), new(3, 2, 2, 1, true, false)];
        BagStack[] owned = [.. page, new(2, 0, 5, 1, false, false), new(3, 0, 6, 1, false, false)];
        var taken = ledger.Adopt(page, owned, At);
        Assert.Equal([1u], taken.Select(static g => g.ItemId));
        Assert.Equal(RunGainLedger.HandedOver, Assert.Single(ledger.Current(owned, At)).Run);
    }

    [Fact]
    public void OnlyItemsAbsentBeforeTheRunCount()
    {
        var ledger = After([Stack(1, 5)], [Stack(1, 9), Stack(2, 3)]);
        Assert.Equal(2u, Assert.Single(ledger.Gains).ItemId);
    }

    [Fact]
    public void OwningTheOtherQualityMakesItPreExisting()
        => Assert.Empty(After([Stack(1, 5)], [Stack(1, 5), Stack(1, 2, hq: true)]).Gains);

    [Fact]
    public void PlayerAddingMoreDropsTheEntry()
    {
        var ledger = After([], [Stack(2, 3)]);
        Assert.Empty(ledger.Current([Stack(2, 4)], At));
        ledger.Begin([Stack(2, 4)]);
        ledger.End([Stack(2, 4)], "老主顾", At, Made());
        Assert.Empty(ledger.Gains);
    }

    [Fact]
    public void UsingSomeKeepsTheRest()
        => Assert.Equal(2, Assert.Single(After([], [Stack(2, 3)]).Current([Stack(2, 2)], At)).Quantity);

    [Fact]
    public void ItemsTakenFromRetainersOrExchangesNeverCount()
    {
        var ledger = new RunGainLedger();
        ledger.Begin([]);
        ledger.Exclude(7);
        ledger.End([Stack(7, 99), Stack(8, 1)], "军队筹备", At, Made(Stack(7, 99), Stack(8, 1)));
        Assert.Equal(8u, Assert.Single(ledger.Gains).ItemId);
    }

    [Fact]
    public void ItemsRuriDidNotMakeOrBuyNeverCount()
    {
        // 2026-11-23: a soul crystal moved out of an unread container looked new.
        var ledger = new RunGainLedger();
        ledger.Begin([]);
        ledger.End([Stack(10343, 1), Stack(8, 3)], "军队筹备", At, Made(Stack(8, 2)));
        Assert.Empty(ledger.Gains);
    }

    [Fact]
    public void EndWithoutBeginRecordsNothing()
    {
        var ledger = new RunGainLedger();
        ledger.End([Stack(2, 3)], "军队筹备", At, Made(Stack(2, 3)));
        Assert.Empty(ledger.Gains);
    }

    [Fact]
    public void ADroppedCountStaysLowered()
    {
        // 2026-11-23 review: used up 2 of 3, then the player got 2 of his own: those are not a gain.
        var ledger = After([], [Stack(2, 3)]);
        ledger.Reconcile([Stack(2, 1)]);
        Assert.Equal(1, Assert.Single(ledger.Gains).Quantity);
        Assert.Empty(ledger.Current([Stack(2, 3)], At));
        ledger.Reconcile([Stack(2, 3)]);
        Assert.Empty(ledger.Gains);
    }

    [Fact]
    public void ReconcileDuringARunOnlyLowers()
    {
        var ledger = After([], [Stack(2, 3)]);
        ledger.Begin([Stack(2, 3)]);
        // The run itself made more: a preview in between must not drop the entry.
        ledger.Reconcile([Stack(2, 5)]);
        ledger.End([Stack(2, 5)], "军队筹备", At, Made(Stack(2, 2)));
        Assert.Equal(5, Assert.Single(ledger.Gains).Quantity);

        // Used 2 in between, then 2 more than the run made came in: not all from ruri.
        ledger.Begin([Stack(2, 5)]);
        ledger.Reconcile([Stack(2, 3)]);
        ledger.End([Stack(2, 7)], "军队筹备", At, Made(Stack(2, 2)));
        Assert.Empty(ledger.Gains);
    }

    [Fact]
    public void EndLowersWhatTheRunUsed()
    {
        var ledger = After([], [Stack(2, 3)]);
        ledger.Begin([Stack(2, 3)]);
        ledger.End([Stack(2, 1)], "老主顾", At, Made());
        Assert.Equal(1, Assert.Single(ledger.Gains).Quantity);
    }

    [Fact]
    public void AnAbandonedRunRecordsNothing()
    {
        var ledger = new RunGainLedger();
        ledger.Begin([]);
        ledger.Abandon();
        ledger.End([Stack(2, 3)], "军队筹备", At, Made(Stack(2, 3)));
        Assert.Empty(ledger.Gains);
    }

    [Theory]
    // price, sold, vendor, rarity, gear item level
    [InlineData(300, false, 1, 1, 0, GainDisposition.List)]
    [InlineData(299, false, 1, 1, 0, GainDisposition.Discard)]
    [InlineData(5, false, 1, 2, 0, GainDisposition.List)]
    [InlineData(0, true, 1, 1, 0, GainDisposition.List)]
    [InlineData(0, false, 500, 1, 0, GainDisposition.List)]
    [InlineData(0, false, 1, 2, 0, GainDisposition.List)]
    [InlineData(0, false, 1, 1, 600, GainDisposition.List)]
    [InlineData(null, null, 499, 2, 0, GainDisposition.List)]
    [InlineData(0, false, 499, 1, 599, GainDisposition.Discard)]
    [InlineData(0, null, 1, 1, 0, GainDisposition.List)]
    [InlineData(null, false, 1, 1, 0, GainDisposition.List)]
    [InlineData(null, null, 1, 1, 0, GainDisposition.Keep)]
    public void OnlyOrdinaryThingsNobodyBuysAreThrownAway(int? price, bool? sold, long vendor, int rarity, int gearLevel, GainDisposition expected)
    {
        var facts = new GainFacts(true, false, false, new GainMarket(price, sold)) { VendorPrice = vendor, Rarity = rarity, GearItemLevel = gearLevel };
        var gain = new RunGain(1, false, false, 1, "军队筹备", At);
        Assert.Equal(expected, GainCleanupPolicy.Decide(gain, facts).Action);
        Assert.Equal(GainDisposition.Keep, GainCleanupPolicy.Decide(gain, facts with { Tradable = false }).Action);
        Assert.Equal(GainDisposition.Keep, GainCleanupPolicy.Decide(gain, facts with { Protected = true }).Action);
    }

    [Fact]
    public void AStackWorthListingIsListed()
        => Assert.Equal(GainDisposition.List, GainCleanupPolicy.Decide(
            new RunGain(1, false, false, 60, "订单", At), new GainFacts(true, false, false, new GainMarket(5, true))).Action);

    [Fact]
    public void WithoutMarketDataOrdinaryThingsStay()
        => Assert.Equal(GainDisposition.Keep, GainCleanupPolicy.Decide(
            new RunGain(1, false, false, 1, "军队筹备", At), new GainFacts(true, false, false)).Action);

    [Theory]
    [InlineData(true, false, false, GainDisposition.TurnIn)]
    [InlineData(true, true, false, GainDisposition.Discard)]
    [InlineData(false, true, false, GainDisposition.Discard)]
    [InlineData(false, false, false, GainDisposition.Keep)]
    [InlineData(false, true, true, GainDisposition.Keep)]
    public void Collectables(bool canTurnIn, bool belowEveryTier, bool isProtected, GainDisposition expected)
        => Assert.Equal(expected, GainCleanupPolicy.Decide(
            new RunGain(1, false, true, 1, "天穹街", At), new GainFacts(false, isProtected, canTurnIn) { BelowEveryTier = belowEveryTier }).Action);

    [Fact]
    public void TheLowestTierOfAllTakersCounts()
    {
        var book = new CollectableTierBook();
        book.Add(1, 400);
        book.Add(1, 250);
        book.Add(2, 400);
        book.Add(2, 0);
        Assert.Equal(250, book.Lowest(1));
        // One taker without a known tier may take anything; nobody known may mean a quest wants it.
        Assert.Null(book.Lowest(2));
        Assert.Null(book.Lowest(3));
    }

    [Fact]
    public void Market_UnknownIsNotNone()
    {
        var now = new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
        using var json = System.Text.Json.JsonDocument.Parse("""
            {"items":{
              "1":{"itemID":1,"lastUploadTime":FRESH,"listings":[{"pricePerUnit":90},{"pricePerUnit":70}],"recentHistory":[{"timestamp":MONTH}]},
              "2":{"itemID":2,"lastUploadTime":FRESH,"listings":[],"recentHistory":[{"timestamp":OLD}]},
              "3":{"itemID":3,"lastUploadTime":FRESH,"listings":[],"recentHistory":[]},
              "4":{"itemID":4,"lastUploadTime":STALE,"listings":[],"recentHistory":[{"timestamp":OLD}]}
            }}
            """.Replace("FRESH", now.AddHours(-1).ToUnixTimeMilliseconds().ToString())
            .Replace("STALE", now.AddDays(-9).ToUnixTimeMilliseconds().ToString())
            .Replace("MONTH", now.AddDays(-29).ToUnixTimeSeconds().ToString())
            .Replace("OLD", now.AddDays(-31).ToUnixTimeSeconds().ToString()));

        var markets = GainMarket.Parse(json.RootElement, now);

        Assert.Equal(new GainMarket(70, true), markets[1]);
        Assert.Equal(new GainMarket(0, false), markets[2]);
        Assert.Equal(new GainMarket(0, null), markets[3]);
        Assert.Equal(new GainMarket(null, null), markets[4]);
        Assert.False(markets.ContainsKey(5));
    }

    [Fact]
    public void Sales_AreCountedFromTheHistory_AndUnknownStaysUnknown()
    {
        var now = new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);
        var fresh = now.AddHours(-1).ToUnixTimeMilliseconds();
        var sold = now.AddDays(-1).ToUnixTimeSeconds();
        var old = now.AddDays(-30).ToUnixTimeSeconds();
        using var json = System.Text.Json.JsonDocument.Parse("""
            {"items":{
              "1":{"itemID":1,"lastUploadTime":FRESH,"nqSaleVelocity":0,"recentHistory":[{"hq":false,"quantity":14,"timestamp":SOLD}]},
              "2":{"itemID":2,"lastUploadTime":FRESH,"recentHistory":[{"hq":true,"quantity":5,"timestamp":OLD}]},
              "3":{"itemID":3,"lastUploadTime":FRESH,"nqSaleVelocity":0,"recentHistory":[]},
              "4":{"itemID":4,"lastUploadTime":STALE,"recentHistory":[{"hq":false,"quantity":5,"timestamp":OLD}]}
            }}
            """.Replace("FRESH", fresh.ToString()).Replace("SOLD", sold.ToString()).Replace("OLD", old.ToString())
            .Replace("STALE", now.AddDays(-9).ToUnixTimeMilliseconds().ToString()));

        var sales = Ruri.Infrastructure.Market.UniversalisMarketPriceService.ParseSalesPerDay(json.RootElement, now);

        Assert.Equal((2.0, 0.0), sales[1]);
        Assert.Equal((0.0, 0.0), sales[2]);
        Assert.False(sales.ContainsKey(3));
        Assert.False(sales.ContainsKey(4));
    }
}
