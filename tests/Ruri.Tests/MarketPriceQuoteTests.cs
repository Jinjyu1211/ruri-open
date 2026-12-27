using System;
using Ruri.Core.Market;
using Xunit;

namespace Ruri.Tests;

public sealed class MarketPriceQuoteTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TryCalculateCost_FiltersQualityAndAccumulatesListingDepth()
    {
        var quote = Quote(
            Listing(90, 2, hq: false),
            Listing(100, 3, hq: false),
            Listing(1, 99, hq: true));

        var success = quote.TryCalculateCost(4, hq: false, Now, TimeSpan.FromMinutes(15), out var cost);

        // Whole listings: 2 at 90 and all 3 at 100 (the market sells a listing whole).
        Assert.True(success);
        Assert.Equal(480, cost.TotalPrice);
        Assert.Equal(2, cost.ListingCount);
        Assert.Equal(100, cost.MaximumUnitPrice);
        Assert.Equal(4, cost.Quantity);
        Assert.False(cost.Hq);
    }

    [Fact]
    public void TryCalculateCost_UsesOnlyHqListingsWhenHqIsRequired()
    {
        var quote = Quote(
            Listing(10, 20, hq: false),
            Listing(250, 2, hq: true));

        var success = quote.TryCalculateCost(2, hq: true, Now, TimeSpan.FromMinutes(15), out var cost);

        Assert.True(success);
        Assert.Equal(500, cost.TotalPrice);
        Assert.Equal(250, cost.MaximumUnitPrice);
        Assert.True(cost.Hq);
    }

    [Fact]
    public void TryCalculateCost_ReturnsFalseWhenListingDepthIsInsufficient()
    {
        var quote = Quote(Listing(100, 2, hq: false));

        var success = quote.TryCalculateCost(3, hq: false, Now, TimeSpan.FromMinutes(15), out var cost);

        Assert.False(success);
        Assert.Equal(MarketQuoteFailure.InsufficientQuantity, cost.Failure);
        Assert.Equal(2, cost.AvailableQuantity);
    }

    [Fact]
    public void TryCalculateCost_ReturnsFalseWhenRelevantListingIsStale()
    {
        var quote = Quote(
            Listing(100, 1, hq: false, reviewedAt: Now - TimeSpan.FromMinutes(2)),
            Listing(110, 2, hq: false, reviewedAt: Now - TimeSpan.FromMinutes(40)));

        var success = quote.TryCalculateCost(2, hq: false, Now, TimeSpan.FromMinutes(15), out var cost);

        Assert.False(success);
        Assert.Equal(MarketQuoteFailure.Stale, cost.Failure);
        Assert.Equal(Now - TimeSpan.FromMinutes(40), cost.OldestListingReviewAt);
    }

    [Fact]
    public void TryCalculateCost_ThrowsOnTotalPriceOverflow()
    {
        var quote = Quote(Listing(int.MaxValue, 2, hq: false));

        Assert.Throws<OverflowException>(() =>
            quote.TryCalculateCost(2, hq: false, Now, TimeSpan.FromMinutes(15), out _));
    }

    [Fact]
    public void TryCalculateCheapestWorldCost_DoesNotMixWorlds()
    {
        var quote = Quote(
            new MarketListing(10, 1, false, 1, "红玉海", Now - TimeSpan.FromMinutes(1)),
            new MarketListing(20, 1, false, 2, "幻影群岛", Now - TimeSpan.FromMinutes(1)),
            new MarketListing(1, 1, false, 2, "幻影群岛", Now - TimeSpan.FromMinutes(1)));

        var success = quote.TryCalculateCheapestWorldCost(
            2, hq: false, Now, TimeSpan.FromMinutes(15), out var cost, out var worldId, out var worldName);

        Assert.True(success);
        Assert.Equal(2u, worldId);
        Assert.Equal("幻影群岛", worldName);
        Assert.Equal(21, cost.TotalPrice);
    }

    [Fact]
    public void TryCalculateCheapestWorldCost_RejectsWhenNoSingleWorldHasDepth()
    {
        var quote = Quote(
            new MarketListing(10, 1, false, 1, "世界A", Now - TimeSpan.FromMinutes(1)),
            new MarketListing(11, 1, false, 2, "世界B", Now - TimeSpan.FromMinutes(1)));

        var success = quote.TryCalculateCheapestWorldCost(
            2, hq: false, Now, TimeSpan.FromMinutes(15), out var cost, out _, out _);

        Assert.False(success);
        Assert.Equal(MarketQuoteFailure.InsufficientQuantity, cost.Failure);
    }

    [Fact]
    public void TryCalculateCheapestWorldCost_ExcludesWorldsOutsideQuoteDataCenter()
    {
        var quote = new MarketPriceQuote(
            49228,
            "莫古力",
            Now,
            Now,
            [
                new MarketListing(1, 99, false, 1167, "红玉海", Now),
                new MarketListing(6_700, 99, false, 0, "龙巢神殿", Now),
            ]);

        var success = quote.TryCalculateCheapestWorldCost(
            1, hq: false, Now, TimeSpan.FromMinutes(15), out var cost, out _, out var worldName);

        Assert.True(success);
        Assert.Equal("龙巢神殿", worldName);
        Assert.Equal(6_700 * 99, cost.TotalPrice);
    }

    [Fact]
    public void TryCalculateCheapestWorldCost_PrefersASmallStackOverACheaperWholeStack()
    {
        // 2026-11-29 理符: 2 needed, the 99-stack at 300 was bought for 29,700.
        var quote = new MarketPriceQuote(
            44051,
            "陆行鸟",
            Now,
            Now,
            [
                new MarketListing(300, 99, false, 1043, "红玉海", Now),
                new MarketListing(900, 2, false, 1167, "神意之地", Now),
            ]);

        Assert.True(quote.TryCalculateCheapestWorldCost(2, hq: false, Now, TimeSpan.FromMinutes(15), out var cost, out _, out var world));
        Assert.Equal(1_800, cost.TotalPrice);
    }

    [Fact]
    public void EffectiveUnitPrice_CountsTheWholeStack()
    {
        // 2026-11-29: 野生加提卡香蕉 listed only as 99 at 577: three of them really cost the whole stack.
        var quote = Quote(Listing(577, 99, hq: false));
        Assert.Equal((int)Math.Ceiling(577 * 99 / 3.0), quote.EffectiveUnitPrice(3, Now));
        Assert.Null(Quote(Listing(5, 1, hq: true)).EffectiveUnitPrice(3, Now));
    }

    private static MarketPriceQuote Quote(params MarketListing[] listings)
        => new(49235, "陆行鸟", Now, Now, listings);

    private static MarketListing Listing(
        int unitPrice,
        int quantity,
        bool hq,
        DateTimeOffset? reviewedAt = null)
        => new(unitPrice, quantity, hq, 1167, "红玉海", reviewedAt ?? Now - TimeSpan.FromMinutes(1));
}
