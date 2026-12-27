using Ruri.Adapters.Dalamud;
using Xunit;

namespace Ruri.Tests;

public sealed class TradeContextMenuPolicyTests
{
    [Fact]
    public void FindTradeEntryIndex_ReturnsLocalizedTradeEntry()
    {
        var index = TradeContextMenuPolicy.FindTradeEntryIndex(["使用", "交易", "丢弃"]);

        Assert.Equal(1, index);
    }

    [Fact]
    public void FindTradeEntryIndex_DoesNotMatchSimilarLabels()
    {
        var index = TradeContextMenuPolicy.FindTradeEntryIndex(["交易品", "交易 "]);

        Assert.Equal(1, index);
    }

    [Theory]
    [InlineData(1, 99, true)]
    [InlineData(2, 2, false)]
    [InlineData(2, 3, true)]
    [InlineData(0, 10, false)]
    public void NeedsQuantityInput_IdentifiesPartialStacksIncludingSingleItemRequests(
        int requested,
        int available,
        bool expected)
    {
        Assert.Equal(expected, TradeContextMenuPolicy.NeedsQuantityInput(requested, available));
    }
}
