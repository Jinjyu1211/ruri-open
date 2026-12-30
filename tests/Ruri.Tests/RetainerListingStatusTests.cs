using System;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class RetainerListingStatusTests
{
    [Fact]
    public void Snapshot_ComputesAggregateProgressFromQualitySpecificLines()
    {
        var snapshot = new RetainerListingStatusSnapshot(
            RetainerListingState.Listing,
            "正在上架",
            "雇员一号",
            true,
            "Omni Toolbox 已就绪",
            [
                new RetainerListingLineStatus(
                    new RetainerListingLine(10, "测试 NQ", 7, false), 2, 5, 100, "上架中"),
                new RetainerListingLineStatus(
                    new RetainerListingLine(10, "测试 HQ", 3, true), 3, 0, 250, "完成"),
            ]);

        Assert.Equal(10, snapshot.TotalRequested);
        Assert.Equal(5, snapshot.TotalListed);
        Assert.Equal(0.5, snapshot.Progress, 3);
    }

    [Fact]
    public void IdleSnapshot_IsReadyAndHasNoProgress()
    {
        var snapshot = RetainerListingStatusSnapshot.Idle;

        Assert.Equal(RetainerListingState.Idle, snapshot.State);
        Assert.Empty(snapshot.Lines);
        Assert.Equal(0, snapshot.TotalRequested);
        Assert.Equal(0, snapshot.TotalListed);
        Assert.Equal(0, snapshot.Progress);
    }

    [Fact]
    public void SellInventoryReady_RejectsActiveAgentBeforeSellListIsReady()
    {
        var snapshot = new RetainerSellUiSnapshot(
            RetainerAgentActive: true,
            SellListVisible: false,
            SellListReady: false,
            MarketLoaded: true,
            MarketSize: 20);

        Assert.False(RetainerListingUiPolicy.IsSellInventoryReady(snapshot));
    }

    [Fact]
    public void SellInventoryReady_RequiresReadySellListAndLoadedMarket()
    {
        var snapshot = new RetainerSellUiSnapshot(
            RetainerAgentActive: true,
            SellListVisible: true,
            SellListReady: true,
            MarketLoaded: true,
            MarketSize: 20);

        Assert.True(RetainerListingUiPolicy.IsSellInventoryReady(snapshot));
    }

    [Theory]
    [InlineData(500u, 99, 500u)]
    [InlineData(400_000_000u, 3, 333_333_333u)]
    public void CapUnitPrice_KeepsTheTotalWithinTheClientLimit(uint price, int quantity, uint expected)
        => Assert.Equal(expected, RetainerListingUiPolicy.CapUnitPrice(price, quantity));

    [Theory]
    [InlineData(999_999_999u, 1, true)]
    [InlineData(333_333_333u, 3, true)]
    [InlineData(0u, 2, true)]
    [InlineData(2u, 3, false)]
    [InlineData(12_500u, 1, false)]
    public void PlaceholderPrice_IsRecognisedForAnyStackSize(uint unitPrice, int quantity, bool placeholder)
        => Assert.Equal(placeholder, RetainerListingUiPolicy.IsPlaceholderPrice(unitPrice, quantity));
}

