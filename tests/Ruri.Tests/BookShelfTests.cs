using System.Linq;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

public sealed class BookShelfTests
{
    private static BookEntry Book(string key, bool read = false, bool inBag = false, uint cost = ScripIds.PurpleCrafter, int price = 100)
        => new(key, BookKind.MasterRecipe, 1, 1, key, 8, read, inBag, cost, "巧手紫票", price);

    [Fact]
    public void ReadBooksAndBooksInTheBagCostNothing()
    {
        var plan = BookShelf.Plan([Book("a", read: true), Book("b", inBag: true), Book("c"), Book("d", price: 400)], _ => 300);
        Assert.Equal(["b", "c", "d"], plan.Books.Select(static b => b.Key));
        var cost = Assert.Single(plan.Costs);
        Assert.Equal((500, 300), (cost.Needed, cost.Have));
        Assert.Single(plan.Short);
    }

    [Fact]
    public void BooksNoExchangeSellsAreKeptApart()
    {
        var plan = BookShelf.Plan([Book("old", cost: 0, price: 0), Book("new")], _ => 1000);
        Assert.Equal("old", Assert.Single(plan.NotSold).Key);
        Assert.Equal("new", Assert.Single(plan.Books).Key);
        Assert.Empty(plan.Short);
    }

    [Theory]
    [InlineData(500, 300, 500)]
    [InlineData(500, 600, 0)]
    [InlineData(9000, 100, 4000)]
    public void ScripTargetStopsAtTheCap(int needed, int have, int target) => Assert.Equal(target, BookShelf.ScripTarget(needed, have));

    [Fact]
    public void CrafterScripsAreEarnedByTheCrafter()
    {
        Assert.Equal(8u, BookShelf.EarningJob(ScripIds.PurpleCrafter, 8, 16));
        Assert.Equal(16u, BookShelf.EarningJob(ScripIds.PurpleGatherer, 8, 16));
        Assert.Equal(0u, BookShelf.EarningJob(28063, 8, 16));
    }
}
