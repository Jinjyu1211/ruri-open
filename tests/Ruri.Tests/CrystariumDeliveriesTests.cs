using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

public sealed class CrystariumDeliveriesTests
{
    // HugeCraftworksNpc rows 1 and 2, client 2026-11-24.
    private static readonly CrystariumFacet Facet = new(1, 1027234, "图楠", [8, 12, 13],
    [
        new(1, 27240, 1, 70, 66, 155, 259822), new(2, 27241, 1, 73, 80, 162, 295466),
        new(3, 27242, 1, 75, 93, 166, 335164), new(4, 27243, 1, 78, 106, 173, 424622),
    ]);

    private static readonly CrystariumFacet Food = new(2, 1027235, "贝斯里克", [14, 15], [new(1, 27248, 3, 70, 66, 155, 259822)]);

    private static IReadOnlySet<ushort> Set(params ushort[] ids) => ids.ToHashSet();

    private static CrystariumWindow Window(int rank = 1, int delivered = 0, uint item = 27240, int quantity = 1, int filled = 0, int owned = 0, int reward = 0, int facet = 1)
        => new(facet, rank, delivered, item, quantity,
            Enumerable.Range(0, CrystariumDeliveries.SlotsPerRank - delivered).Select(i => i < filled).ToArray(), 33913, owned, 4000, reward);

    [Theory]
    [InlineData(3226, null, 0)]
    [InlineData(3227, 0, 1)]
    [InlineData(3231, 1, 4)]
    [InlineData(3232, 1, 5)]
    [InlineData(3240, 4, 4)]
    [InlineData(3241, 4, 5)]
    [InlineData(3242, null, 0)]
    public void StoriesBelongToFacetAndRank(int quest, int? facet, int rank)
    {
        var story = CrystariumDeliveries.StoryOf((uint)quest);
        Assert.Equal(facet, story?.Facet);
        Assert.Equal(rank, story?.Rank ?? 0);
    }

    [Fact]
    public void StoryIsOfferedOnlyOnceTheServerOpenedIt()
    {
        Assert.Equal("要先在水晶都中庸工艺馆把「手工工艺」交到 4 级", CrystariumDeliveries.WhyNotOffered(3231, Set(3230)));
        Assert.Contains("「大地资源」交到 5 级", CrystariumDeliveries.WhyNotOffered(3238, Set(3237)));
        Assert.Null(CrystariumDeliveries.WhyNotOffered(3231, Set(3230, 3231)));
        Assert.Null(CrystariumDeliveries.WhyNotOffered(3230, Set()));
        Assert.Null(CrystariumDeliveries.WhyNotOffered(4134, Set()));
    }

    [Fact]
    public void RankBelowFourIsOnlyKnownFromTheWindow()
    {
        Assert.Equal(default, CrystariumDeliveries.Standing(1, Set(3230), Set(3655), null));
        Assert.Equal(new CrystariumStanding(1, 3), CrystariumDeliveries.Standing(1, Set(3230), Set(3655, 3230), null));
        Assert.Equal(new CrystariumStanding(2, 2, 4), CrystariumDeliveries.Standing(1, Set(3230), Set(3655, 3230), Window(2, 4, 27241)));
        Assert.Equal(new CrystariumStanding(1, 3), CrystariumDeliveries.Standing(1, Set(3230), Set(3655, 3230), Window(2, 4, 27241, facet: 0)));
        Assert.Equal(new CrystariumStanding(4, 4), CrystariumDeliveries.Standing(1, Set(3230, 3231), Set(3655, 3230), Window(3, 5, 27242)));
        Assert.Equal(5, CrystariumDeliveries.Standing(1, Set(3230, 3231, 3232), Set(3655, 3230, 3231), null).MinRank);
        // An opened story stays known by its completion.
        Assert.Equal(4, CrystariumDeliveries.Standing(1, Set(), Set(3655, 3230, 3231), null).MinRank);
    }

    [Fact]
    public void WaitingStoryComesBeforeDeliveries()
    {
        Assert.Equal(CrystariumMove.Blocked, CrystariumDeliveries.Next(Facet, Set(), Set(), 80, null).Move);
        Assert.Equal(new CrystariumNext(CrystariumMove.Story, 3230), CrystariumDeliveries.Next(Facet, Set(3230), Set(3655), 80, null));
        Assert.Equal(CrystariumMove.Deliver, CrystariumDeliveries.Next(Facet, Set(3230), Set(3655, 3230), 70, null).Move);
        Assert.Equal(new CrystariumNext(CrystariumMove.Story, 3231), CrystariumDeliveries.Next(Facet, Set(3230, 3231), Set(3655, 3230), 75, null));
        Assert.Equal(CrystariumMove.Deliver, CrystariumDeliveries.Next(Facet, Set(3230, 3231), Set(3655, 3230, 3231), 78, null).Move);
        Assert.Contains("78", CrystariumDeliveries.Next(Facet, Set(3230, 3231), Set(3655, 3230, 3231), 77, null).Why);
        Assert.Contains("80", CrystariumDeliveries.Next(Facet, Set(3232), Set(3655, 3230, 3231), 79, null).Why);
        Assert.Equal(new CrystariumNext(CrystariumMove.Story, 3232), CrystariumDeliveries.Next(Facet, Set(3232), Set(3655, 3230, 3231), 80, null));
        Assert.Equal(CrystariumMove.Done, CrystariumDeliveries.Next(Facet, Set(), Set(3655, 3230, 3231, 3232), 100, null).Move);
    }

    [Fact]
    public void LevelOfTheSeenRankCounts()
    {
        var done = Set(3655, 3230);
        Assert.Equal(CrystariumMove.Deliver, CrystariumDeliveries.Next(Facet, Set(3230), done, 72, Window()).Move);
        var next = CrystariumDeliveries.Next(Facet, Set(3230), done, 72, Window(2, 0, 27241));
        Assert.Equal(CrystariumMove.Blocked, next.Move);
        Assert.Contains("73", next.Why);
    }

    [Fact]
    public void BatchTakesTheRanksTheLevelReaches()
    {
        Assert.Equal([(1, 2), (2, 6), (3, 6)],
            CrystariumDeliveries.Batch(Facet, Window(1, 4), 75).Select(static need => (need.Request.Rank, need.Slots)));
        Assert.Equal([(2, 6)], CrystariumDeliveries.Batch(Facet, Window(2, 0, 27241), 73).Select(static need => (need.Request.Rank, need.Slots)));
        Assert.Equal(4, CrystariumDeliveries.Batch(Facet, Window(), 100).Count);
    }

    [Theory]
    // slots, hq, nq, per slot -> missing
    [InlineData(6, 0, 0, 1, 6)]
    [InlineData(6, 4, 2, 1, 0)]
    [InlineData(6, 17, 2, 3, 1)]
    [InlineData(6, 0, 5, 3, 15)]
    [InlineData(2, 30, 0, 3, 0)]
    public void MissingCountsWholeSlotsOfOneQuality(int slots, int hq, int nq, int perSlot, int expected)
    {
        Assert.Equal(expected, CrystariumDeliveries.Missing(slots, hq, nq, perSlot));
        Assert.True(CrystariumDeliveries.SlotsReady(hq + expected, nq, perSlot) >= slots);
    }

    [Fact]
    public void OnlyTheExpectedWindowIsUsed()
    {
        Assert.Null(CrystariumDeliveries.WhyNotThisWindow(Facet, Window()));
        Assert.Null(CrystariumDeliveries.WhyNotThisWindow(Facet, Window(3, 5, 27242)));
        Assert.NotNull(CrystariumDeliveries.WhyNotThisWindow(Food, Window()));
        Assert.NotNull(CrystariumDeliveries.WhyNotThisWindow(Facet, Window(2)));
        Assert.NotNull(CrystariumDeliveries.WhyNotThisWindow(Facet, Window(quantity: 3)));
        Assert.NotNull(CrystariumDeliveries.WhyNotThisWindow(Facet, Window(5, 0, 0)));
        Assert.NotNull(CrystariumDeliveries.WhyNotThisWindow(Facet, Window() with { Delivered = 2 }));
        Assert.NotNull(CrystariumDeliveries.WhyNotThisWindow(Facet, Window(1, 6)));
    }

    [Fact]
    public void WindowIsFilledThenDelivered()
    {
        Assert.Equal(CrystariumFillAction.Refuse, CrystariumDeliveries.NextFill(Window(), 5, 0).Action);
        Assert.Equal(new CrystariumFill(CrystariumFillAction.Fill, 0), CrystariumDeliveries.NextFill(Window(), 6, 0));
        Assert.Equal(new CrystariumFill(CrystariumFillAction.Fill, 4), CrystariumDeliveries.NextFill(Window(filled: 4), 4, 2));
        Assert.Equal(CrystariumFillAction.Deliver, CrystariumDeliveries.NextFill(Window(filled: 6, owned: 3000, reward: 594), 6, 0).Action);
        Assert.Contains("上限 4000", CrystariumDeliveries.NextFill(Window(filled: 6, owned: 3500, reward: 594), 6, 0).Why);
        Assert.Equal(594, CrystariumDeliveries.MostScrips(Facet.At(1)!, 6));
    }

    [Fact]
    public void MenuEntryIsTheDelivery()
    {
        Assert.Equal(1, CrystariumDeliveries.MenuEntry(["实录数据002", "中庸工艺馆交易", "取消"]));
        Assert.Equal(-1, CrystariumDeliveries.MenuEntry(["闲聊"]));
    }

    [Fact]
    public void TradeBookWaitsForAllFiveFacets()
    {
        var book = ClassQuestBook.LoadEmbedded();
        uint[] finals = [68765, 68768, 68771, 68774, 68777];
        Assert.Equal(finals.Append(69190u).Order(), book.Get(68778)!.PreviousQuestIds.Order());
        var completed = book.ForJob(8).Where(static q => q.Level < 80).Select(static q => q.QuestId)
            .Concat(book.ForJob(8).Where(static q => q.Level < 80).SelectMany(static q => q.PreviousQuestIds)).Append(69190u).Append(68768u).ToHashSet();
        Assert.DoesNotContain(QuestItemPreparation.Upcoming(book, 8, 80, completed, new HashSet<uint>()), static q => q.QuestId == 68778);
    }
}
