using System;
using System.Collections.Generic;
using Ruri.Core.Fete;
using Ruri.Core.Inventory;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class RetainerRepriceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 24, 0, 0, 0, TimeSpan.Zero);
    private static readonly HashSet<ulong> Own = [1, 2];

    private static OwnListing Mine(uint price, bool hq = false, uint vendor = 10, int quantity = 5)
        => new(1, "甲", 0, 100, "东西", hq, quantity, price) { VendorPrice = vendor };

    private static MarketSnapshot Market(params MarketOffer[] offers) => new(100, Now, true, offers);

    private static RepriceDecision Decide(OwnListing listing, MarketSnapshot? market)
        => RetainerRepricePolicy.Decide(listing, market, Own, new RepriceRules(), Now);

    [Fact]
    public void UndercutsTheCheapestOtherSellerByOne()
    {
        var decision = Decide(Mine(500), Market(new MarketOffer(false, 450, 1, 9), new MarketOffer(false, 480, 1, 8)));
        Assert.Equal((RepriceAction.Set, 449u), (decision.Action, decision.NewPrice));
    }

    private static NewListingPrice Price(MarketSnapshot? market, bool hq = false, uint vendor = 10)
        => NewListingPricePolicy.Decide(market, hq, vendor, Own);

    [Fact]
    public void NewListing_GoesOneBelowTheCheapestOtherSellerOfTheSameQuality()
    {
        var market = Market(new MarketOffer(false, 450, 1, 9), new MarketOffer(true, 200, 1, 9), new MarketOffer(false, 50, 1, 8, Mannequin: true));
        Assert.Equal(449u, Price(market).Price);
        Assert.Equal(199u, Price(market, hq: true).Price);
    }

    [Fact]
    public void NewListing_NeverUndercutsAnOwnListing()
    {
        Assert.Equal(400u, Price(Market(new MarketOffer(false, 400, 1, 1), new MarketOffer(false, 450, 1, 9))).Price);
        Assert.Equal(400u, Price(Market(new MarketOffer(false, 400, 1, 2))).Price);
        Assert.Equal(379u, Price(Market(new MarketOffer(false, 400, 1, 1), new MarketOffer(false, 380, 1, 9))).Price);
        Assert.Equal(0u, NewListingPricePolicy.Decide(Market(new MarketOffer(false, 400, 1, 1)), false, 10, new HashSet<ulong>()).Price);
    }

    [Fact]
    public void NewListing_WithoutSellersUsesTheMedianOfRecentSales()
    {
        var market = Market() with
        {
            History = [new(false, 300, Now), new(false, 9_999_999, Now.AddDays(-1)), new(false, 280, Now.AddDays(-2)), new(true, 900, Now)],
        };
        Assert.Equal(300u, Price(market).Price);
        Assert.Equal(900u, Price(market, hq: true).Price);
    }

    [Fact]
    public void NewListing_WithoutAUsablePriceIsNotListed()
    {
        Assert.Equal(0u, Price(null).Price);
        Assert.Equal(0u, Price(Market()).Price);
        Assert.Equal(0u, Price(Market() with { Complete = false, History = [new(false, 300, Now)] }).Price);
        Assert.Equal(0u, Price(Market(new MarketOffer(false, 10, 1, 9)), vendor: 10).Price);
        Assert.Equal(10u, Price(Market(new MarketOffer(false, 11, 1, 9)), vendor: 10).Price);
    }

    private static RepriceReport Preview(params RepriceDecision[] decisions)
        => new(false, new RepriceFilter(0, string.Empty), true, decisions, 0, Now);

    [Fact]
    public void RunNeedsAFreshCompletePreviewOfTheSameListings()
    {
        var all = new RepriceFilter(0, string.Empty);
        var preview = Preview(new RepriceDecision(Mine(500), RepriceAction.Set, 449, "x"));
        Assert.Null(RepriceRunPolicy.BlockReason(preview, all, Now.AddMinutes(5)));
        Assert.NotNull(RepriceRunPolicy.BlockReason(null, all, Now));
        Assert.NotNull(RepriceRunPolicy.BlockReason(preview with { Go = true }, all, Now));
        Assert.NotNull(RepriceRunPolicy.BlockReason(preview with { Success = false }, all, Now));
        Assert.NotNull(RepriceRunPolicy.BlockReason(preview, all with { ItemId = 100 }, Now));
        Assert.NotNull(RepriceRunPolicy.BlockReason(preview, all with { Retainer = "甲" }, Now));
        Assert.NotNull(RepriceRunPolicy.BlockReason(preview, all, Now + RepriceRunPolicy.PreviewMaxAge + TimeSpan.FromSeconds(1)));
        Assert.NotNull(RepriceRunPolicy.BlockReason(preview, all, Now.AddMinutes(-1)));
        Assert.Equal("没有要改的。", RepriceRunPolicy.BlockReason(Preview(new RepriceDecision(Mine(500), RepriceAction.Keep, 500, "x")), all, Now));
    }

    [Fact]
    public void RunMayOnlyChangeWhatThePreviewShowedAsChanging()
    {
        var changing = Mine(500);
        var preview = Preview(
            new RepriceDecision(changing, RepriceAction.Set, 449, "x"),
            new RepriceDecision(Mine(600), RepriceAction.Keep, 600, "x"));
        var approved = RepriceRunPolicy.Approved(preview);
        Assert.Contains(RepriceKey.Of(changing with { Slot = 7 }), approved);
        Assert.DoesNotContain(RepriceKey.Of(Mine(600)), approved);
        Assert.DoesNotContain(RepriceKey.Of(changing with { Price = 449 }), approved);
        Assert.DoesNotContain(RepriceKey.Of(changing with { Hq = true }), approved);
        Assert.DoesNotContain(RepriceKey.Of(changing with { RetainerId = 2 }), approved);
        Assert.Empty(RepriceRunPolicy.Approved(preview with { Go = true }));
        Assert.Empty(RepriceRunPolicy.Approved(preview with { Success = false }));
    }

    [Theory]
    [InlineData(0, RepriceRunPolicy.DefaultMaxChanges)]
    [InlineData(-5, RepriceRunPolicy.DefaultMaxChanges)]
    [InlineData(1, 1)]
    [InlineData(5000, RepriceRunPolicy.MaxChangesLimit)]
    public void SavedSettingsAreNormalized(int saved, int expected)
    {
        var configuration = new PluginConfiguration { RepriceMaxChanges = saved, RepriceRetainer = " 甲 " };
        Assert.True(PluginConfigurationMigration.Apply(configuration));
        Assert.Equal((expected, "甲"), (configuration.RepriceMaxChanges, configuration.RepriceRetainer));
        configuration.RepriceRetainer = null!;
        PluginConfigurationMigration.Apply(configuration);
        Assert.Equal(string.Empty, configuration.RepriceRetainer);
        Assert.False(PluginConfigurationMigration.Apply(configuration));
        Assert.Equal(RepriceRunPolicy.DefaultMaxChanges, new PluginConfiguration().RepriceMaxChanges);
    }

    [Fact]
    public void OwnRetainersAreNoCompetition()
    {
        var decision = Decide(Mine(500), Market(new MarketOffer(false, 300, 1, 2), new MarketOffer(false, 450, 1, 9)));
        Assert.Equal(449u, decision.NewPrice);
        Assert.Equal(RepriceAction.Keep, Decide(Mine(500), Market(new MarketOffer(false, 300, 1, 2))).Action);
    }

    [Fact]
    public void HqAndNqAreSeparateMarkets_MannequinsDoNotCount()
    {
        var market = Market(new MarketOffer(false, 100, 1, 9), new MarketOffer(true, 400, 1, 9), new MarketOffer(true, 50, 1, 9, Mannequin: true));
        Assert.Equal(399u, Decide(Mine(500, hq: true), market).NewPrice);
        Assert.Equal(RepriceAction.Keep, Decide(Mine(500, hq: true), Market(new MarketOffer(false, 100, 1, 9))).Action);
    }

    [Fact]
    public void CheapestStays_TieIsUndercut()
    {
        Assert.Equal(RepriceAction.Keep, Decide(Mine(449), Market(new MarketOffer(false, 450, 1, 9))).Action);
        Assert.Contains("可以手动提价", Decide(Mine(47), Market(new MarketOffer(false, 532, 1, 9))).Reason);
        Assert.Equal(449u, Decide(Mine(450), Market(new MarketOffer(false, 450, 1, 9))).NewPrice);
    }

    [Fact]
    public void NeverBelowVendorPrice_NeverAHugeDropExceptFromThePlaceholder()
    {
        Assert.Equal(RepriceAction.Keep, Decide(Mine(60, vendor: 50), Market(new MarketOffer(false, 50, 1, 9))).Action);
        Assert.Equal(50u, Decide(Mine(60, vendor: 50), Market(new MarketOffer(false, 51, 1, 9))).NewPrice);
        Assert.Equal(RepriceAction.Keep, Decide(Mine(1000), Market(new MarketOffer(false, 100, 1, 9))).Action);
        var placeholder = RetainerListingUiPolicy.PlaceholderPrice / 5;
        Assert.Equal(99u, Decide(Mine(placeholder), Market(new MarketOffer(false, 100, 1, 9))).NewPrice);
    }

    [Fact]
    public void VendorFloorOfHqIsATenthHigher()
        => Assert.Equal(55u, Decide(Mine(60, hq: true, vendor: 50), Market(new MarketOffer(true, 56, 1, 9))).NewPrice);

    [Fact]
    public void UnknownOldOrTruncatedMarketsKeepThePrice()
    {
        Assert.Equal(RepriceAction.Keep, Decide(Mine(500), null).Action);
        Assert.Equal(RepriceAction.Keep, Decide(Mine(500), new MarketSnapshot(100, Now - TimeSpan.FromMinutes(6), true, [new MarketOffer(false, 450, 1, 9)])).Action);
        Assert.Contains("没读全", Decide(Mine(500, hq: true), new MarketSnapshot(100, Now, false, [new MarketOffer(false, 450, 1, 9)])).Reason);
        Assert.Equal(RepriceAction.Keep, RetainerRepricePolicy.Decide(
            Mine(500), Market(new MarketOffer(false, 450, 1, 9)), new HashSet<ulong>(), new RepriceRules(), Now).Action);
    }

    [Fact]
    public void NewListingBelowVendorPriceIsRefused()
    {
        Assert.Null(NewListingPriceGuard.Refuse(10, 10, false));
        Assert.NotNull(NewListingPriceGuard.Refuse(9, 10, false));
        Assert.NotNull(NewListingPriceGuard.Refuse(10, 10, true));
    }

    [Fact]
    public void LastCopyOfAGearsetPieceIsNotListed()
    {
        Assert.Equal(0, ListingGearGuard.Listable(true, 1, copyElsewhere: false));
        Assert.Equal(3, ListingGearGuard.Listable(true, 3, copyElsewhere: true));
        Assert.Equal(2, ListingGearGuard.Listable(true, 3, copyElsewhere: false));
        Assert.Equal(1, ListingGearGuard.Listable(false, 1, copyElsewhere: false));
    }

    private static readonly string[] Menu =
    [
        "道具管理　[现使用栏位：58]", "金币管理　[现保管金币：1,053,585]", "出售（玩家所持物品）", "出售（雇员所持物品）",
        "查看出售记录", "查看雇员探险情况　[结束]", "设置雇员装备　[主手装备中]", "让雇员返回",
    ];

    [Fact]
    public void LeaveEntry_IsNotTheFinishedVenture()
    {
        Assert.Equal(7, RetainerMenu.FindExact(Menu, "让雇员返回", ["结束"]));
        Assert.Equal(2, RetainerMenu.FindExact(Menu, "出售（玩家所持物品）", []));
        Assert.Equal(-1, RetainerMenu.FindExact(Menu, null, ["结束"]));
    }

    [Fact]
    public void ItemManagement_IsFoundByItsTextBeforeTheCounter()
    {
        Assert.Equal("道具管理", RetainerMenu.FixedPart("道具管理　[现使用栏位：]"));
        Assert.Equal(0, RetainerMenu.FindPrefix(Menu, RetainerMenu.FixedPart("道具管理　[现使用栏位：]"), []));
        Assert.Null(RetainerMenu.FixedPart(""));
    }

    [Fact]
    public void FeteObjectIsLeftAloneAfterTriesWithoutChange()
    {
        var attempts = new FeteAttempts();
        var time = new DateTime(2026, 11, 24);
        for (var i = 0; i < FeteAttempts.MaxTries; i++)
        {
            Assert.True(attempts.MayTry(5, time));
            attempts.Note(5, "0/0/0", time);
        }

        Assert.False(attempts.MayTry(5, time));
        Assert.True(attempts.MayTry(6, time));
        Assert.True(attempts.MayTry(5, time + FeteAttempts.Rest));
        attempts.Note(6, "0/0/0", time);
        attempts.Note(6, "1/0/0", time);
        Assert.True(attempts.MayTry(6, time));
    }
}
