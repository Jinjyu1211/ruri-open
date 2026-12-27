using System.Linq;
using Ruri.Core.Catalog;
using Ruri.Core.Interfaces;
using Xunit;

namespace Ruri.Tests;

public sealed class ItemCatalogSearchTests
{
    [Fact]
    public void Search_NumericId_ReturnsUnsupportedItem()
    {
        var unsupported = Entry(42, "Unsupported item", craftable: false, gatherable: false);

        var result = ItemCatalogSearch.Search([unsupported], " 42 ", 30);

        Assert.Same(unsupported, Assert.Single(result));
    }

    [Fact]
    public void Search_NameQuery_OnlyReturnsItemsWithAutomatedSource()
    {
        var craft = Entry(1, "Test crafted item", craftable: true, gatherable: false);
        var gather = Entry(2, "Test gathered item", craftable: false, gatherable: true);
        var unsupported = Entry(3, "Test vendor item", craftable: false, gatherable: false);

        var result = ItemCatalogSearch.Search([unsupported, gather, craft], "Test", 30);

        Assert.Equal([craft.ItemId, gather.ItemId], result.Select(entry => entry.ItemId).Order());
        Assert.DoesNotContain(unsupported, result);
    }

    [Fact]
    public void Search_ExactMatchWinsBeforeLimitEvenWhenInputIsLast()
    {
        var lowQualityMatches = Enumerable.Range(1, 50)
            .Select(index => Entry((uint)index, $"Low quality target {index:D2}", true, false));
        var exact = Entry(999, "target", true, false);

        var result = ItemCatalogSearch.Search(lowQualityMatches.Append(exact), "target", 1);

        Assert.Same(exact, Assert.Single(result));
    }

    [Fact]
    public void Search_RanksExactThenPrefixThenSubstring()
    {
        var substring = Entry(1, "Superior magic ink", true, false);
        var prefix = Entry(2, "Magic ink HQ", true, false);
        var exact = Entry(3, "Magic ink", false, true);

        var result = ItemCatalogSearch.Search([substring, prefix, exact], "magic ink", 30);

        Assert.Equal([exact.ItemId, prefix.ItemId, substring.ItemId], result.Select(entry => entry.ItemId));
    }

    [Fact]
    public void Search_SubstringsPreferEarlierAndCloserMatches()
    {
        var late = Entry(1, "Durable material target", true, false);
        var earlyLong = Entry(2, "A target material", true, false);
        var earlyShort = Entry(3, "A target", true, false);

        var result = ItemCatalogSearch.Search([late, earlyLong, earlyShort], "target", 30);

        Assert.Equal([earlyShort.ItemId, earlyLong.ItemId, late.ItemId], result.Select(entry => entry.ItemId));
    }

    [Fact]
    public void Search_IsTrimmedCaseInsensitiveAndCapped()
    {
        var entries = Enumerable.Range(1, 150)
            .Select(index => Entry((uint)index, $"ITEM {index:D3}", true, false));

        var result = ItemCatalogSearch.Search(entries, " item ", 500);

        Assert.Equal(100, result.Count);
        Assert.Equal("ITEM 001", result[0].Name);
    }

    private static ItemCatalogEntry Entry(
        uint itemId,
        string name,
        bool craftable,
        bool gatherable)
        => new(itemId, name, 0, craftable, gatherable, IsFish: false);
}
