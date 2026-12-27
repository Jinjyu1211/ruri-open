using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Planning.Market;
using Xunit;

namespace Ruri.Tests;

public sealed class SourceLadderTests
{
    private const uint Product = 100;
    private const uint Ingot = 200;
    private const uint Ore = 300;
    private const uint Abrasive = 400;
    private const uint Unbuyable = 500;
    private const uint FireShard = 2;

    private static readonly DateTimeOffset Now = new(2026, 10, 27, 12, 0, 0, TimeSpan.Zero);

    private static readonly CraftRecipe[] Recipes =
    [
        Recipe(Product, (Ingot, 2), (Abrasive, 2), (FireShard, 3), (Unbuyable, 1)),
        Recipe(Ingot, (Ore, 3)),
        Recipe(Unbuyable, (Ore, 1)),
    ];

    private static CraftRecipe Recipe(uint result, params (uint ItemId, int Quantity)[] ingredients)
        => new() { RecipeId = result, ItemResultId = result, AmountResult = 1, Ingredients = ingredients };

    private static MarketPriceQuote Quote(uint itemId, int price)
        => new(itemId, "陆行鸟", Now, Now, [new MarketListing(price, 999, false, 1, "宇宙和音", Now)]);

    private static MaterialSourceOptions Options(uint itemId) => new(
        Craft: itemId is Product or Ingot or Unbuyable,
        // Shards report gatherable too; the ladder must still buy them.
        Gather: itemId is Ore or FireShard,
        Market: itemId != Unbuyable,
        Vendor: false);

    private static SourceLadder Build(IReadOnlyDictionary<uint, MarketPriceQuote> quotes, params CraftRecipe[] recipes)
    {
        var all = recipes.Length == 0 ? Recipes : recipes;
        return SourceLadder.Build(
            [new ProfitProduct(Product, 2, false)],
            id => all.FirstOrDefault(r => r.ItemResultId == id),
            Options,
            quotes);
    }

    private static Dictionary<uint, MarketPriceQuote> Prices(int ingot, int ore) => new()
    {
        [Ingot] = Quote(Ingot, ingot),
        [Ore] = Quote(Ore, ore),
        [Abrasive] = Quote(Abrasive, 500),
        [FireShard] = Quote(FireShard, 20),
    };

    [Fact]
    public void BottomBuysEverythingBuyableAndTopMakesEverythingMakeable()
    {
        var ladder = Build(Prices(ingot: 3_000, ore: 100));

        Assert.Equal(2, ladder.Count);
        var bottom = ladder.PinsAt(0);
        Assert.Equal(MaterialSourceType.MarketBoard, bottom[Ingot]);
        Assert.Equal(MaterialSourceType.MarketBoard, bottom[Ore]);
        // Cannot be bought, so it is made on every level.
        Assert.Equal(MaterialSourceType.Craft, bottom[Unbuyable]);

        var top = ladder.PinsAt(ladder.Count);
        Assert.Equal(MaterialSourceType.Craft, top[Ingot]);
        Assert.Equal(MaterialSourceType.Gather, top[Ore]);
        Assert.Equal(MaterialSourceType.Craft, top[Unbuyable]);

        // Buy-only items (and crystals) and the product itself are never pinned by the slider.
        foreach (var pins in new[] { bottom, top })
        {
            Assert.False(pins.ContainsKey(Abrasive));
            Assert.False(pins.ContainsKey(FireShard));
            Assert.False(pins.ContainsKey(Product));
        }
    }

    [Fact]
    public void LevelsSwitchTheBestGilPerMinuteFirst()
    {
        // Ingot: 4 × 3000 bought vs 12 ore × 100 → saves 10,800 over 4 crafts; ore saves 1,400 over a long gather.
        var cheapOre = Build(Prices(ingot: 3_000, ore: 100));
        Assert.Equal([Ingot, Ore], cheapOre.Steps.Select(static s => s.ItemId));
        Assert.Equal(10_800, cheapOre.Steps[0].Saving);
        Assert.Equal(MaterialSourceType.Craft, cheapOre.PinsAt(1)[Ingot]);
        Assert.Equal(MaterialSourceType.MarketBoard, cheapOre.PinsAt(1)[Ore]);

        // Expensive ore: crafting the ingot saves nothing while gathering the ore saves a lot.
        var dearOre = Build(Prices(ingot: 3_000, ore: 1_000));
        Assert.Equal([Ore, Ingot], dearOre.Steps.Select(static s => s.ItemId));
        Assert.Equal(14, dearOre.Steps[0].Quantity);
    }

    [Fact]
    public void AnIngredientIsOnlyReachedOnceTheItemAboveItIsMade()
    {
        // Without the unbuyable branch, ore is only needed when the ingot is crafted.
        var ladder = Build(
            Prices(ingot: 3_000, ore: 1_000),
            Recipe(Product, (Ingot, 2), (Abrasive, 2)),
            Recipe(Ingot, (Ore, 3)));

        Assert.Equal([Ingot, Ore], ladder.Steps.Select(static s => s.ItemId));
    }

    [Fact]
    public void AnUnpricedMaterialIsMadeFirst()
    {
        var quotes = Prices(ingot: 3_000, ore: 100);
        quotes.Remove(Ore);

        var ladder = Build(quotes);

        Assert.Equal(Ore, ladder.Steps[0].ItemId);
        Assert.Null(ladder.Steps[0].Saving);
    }

    [Fact]
    public void LevelOfRecognisesALevelAndManualEdits()
    {
        var ladder = Build(Prices(ingot: 3_000, ore: 100));
        var pins = new Dictionary<uint, MaterialSourceType>(ladder.PinsAt(1)) { [Abrasive] = MaterialSourceType.MarketBoard };

        Assert.Equal(1, ladder.LevelOf(pins));

        pins[Unbuyable] = MaterialSourceType.GatherThenCraft;
        Assert.Null(ladder.LevelOf(pins));
        Assert.Equal(1, ladder.NearestLevel(pins));

        Assert.Null(ladder.LevelOf(new Dictionary<uint, MaterialSourceType>()));
    }

    [Fact]
    public void TreeItemIdsCoverTheFullySelfMadeTreeWithoutProducts()
    {
        var ids = SourceLadder.TreeItemIds(
            [new ProfitProduct(Product, 1, false)],
            id => Recipes.FirstOrDefault(r => r.ItemResultId == id),
            Options);

        Assert.Equal(new uint[] { FireShard, Ingot, Ore, Abrasive, Unbuyable }.Order(), ids.Order());
    }

    [Fact]
    public void NoRecipeMeansNoLadder()
    {
        var ladder = SourceLadder.Build([new ProfitProduct(Product, 1, false)], _ => null, Options, new Dictionary<uint, MarketPriceQuote>());

        Assert.Equal(0, ladder.Count);
        Assert.Empty(ladder.PinsAt(0));
    }
}
