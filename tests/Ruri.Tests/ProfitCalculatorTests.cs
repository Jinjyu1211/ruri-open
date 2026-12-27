using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Planning.Market;
using Xunit;

namespace Ruri.Tests;

public sealed class ProfitCalculatorTests
{
    private const uint Product = 100;
    private const uint Ingot = 200;
    private const uint Ore = 300;
    private const uint Abrasive = 400;

    private static readonly DateTimeOffset Now = new(2026, 10, 20, 12, 0, 0, TimeSpan.Zero);

    private static MarketPriceQuote Quote(uint itemId, params (int Price, int Quantity, bool Hq)[] listings)
        => new(itemId, "陆行鸟", Now, Now, listings.Select(l => new MarketListing(l.Price, l.Quantity, l.Hq, 1, "宇宙和音", Now)).ToArray());

    private static IReadOnlyList<PlanStep> Steps() =>
    [
        new PlanStep { Type = StepType.Purchase, ItemId = Abrasive, Quantity = 4, Source = MaterialSourceType.MarketBoard },
        new PlanStep { Type = StepType.Gather, ItemId = Ore, Quantity = 9 },
        new PlanStep { Type = StepType.Craft, ItemId = Ingot, Quantity = 3, OutputQuantity = 3, RequireHq = true },
        new PlanStep { Type = StepType.Craft, ItemId = Product, Quantity = 2, OutputQuantity = 2, RequireHq = true },
    ];

    private static ProfitAnalysis Calculate(IReadOnlyDictionary<uint, MarketPriceQuote>? quotes = null, IReadOnlyDictionary<uint, MaterialSourceType>? overrides = null)
        => ProfitCalculator.Calculate(
            [new ProfitProduct(Product, 2, true)],
            Steps(),
            quotes ?? new Dictionary<uint, MarketPriceQuote>
            {
                [Product] = Quote(Product, (90_000, 1, false), (120_000, 1, true), (125_000, 5, true)),
                [Abrasive] = Quote(Abrasive, (500, 2, false), (700, 10, false)),
                [Ore] = Quote(Ore, (80, 99, false)),
                [Ingot] = Quote(Ingot, (3_000, 5, false), (4_000, 5, true)),
            },
            new StrategyEstimate { EstimatedGil = 2_400, EstimatedDuration = TimeSpan.FromMinutes(12), CraftSteps = 2, GatherSteps = 1, PurchaseSteps = 1 },
            overrides ?? new Dictionary<uint, MaterialSourceType>(),
            id => new MaterialSourceOptions(id is Ingot or Product, id == Ore, true, false));

    [Fact]
    public void ProductRevenueUsesTheCheapestSameQualityListingAfterTax()
    {
        var result = Calculate();

        var product = Assert.Single(result.Products);
        Assert.Equal(120_000, product.UnitPrice);
        Assert.Equal(240_000, product.Revenue);
        Assert.Equal(6, product.ListingsAvailable);
        Assert.Equal(240_000, result.Revenue);
        Assert.Equal(228_000, result.RevenueAfterTax);
        Assert.Equal(2_400, result.MaterialCost);
        Assert.Equal(225_600, result.Profit);
        Assert.Equal(TimeSpan.FromMinutes(12), result.Duration);
        Assert.False(result.HasUnpriced);
    }

    [Fact]
    public void MaterialsExcludeTheProductCraftAndCarryTheirRoute()
    {
        var result = Calculate(overrides: new Dictionary<uint, MaterialSourceType> { [Ore] = MaterialSourceType.Gather });

        Assert.DoesNotContain(result.Materials, m => m.ItemId == Product);
        var abrasive = Assert.Single(result.Materials, m => m.ItemId == Abrasive);
        Assert.Equal(MaterialSourceType.MarketBoard, abrasive.Source);
        Assert.Equal(500, abrasive.UnitPrice);
        Assert.Equal(2 * 500 + 2 * 700, abrasive.MarketValue);
        Assert.Equal(abrasive.MarketValue, abrasive.CashCost);

        var ore = Assert.Single(result.Materials, m => m.ItemId == Ore);
        Assert.Equal(MaterialSourceType.Gather, ore.Source);
        Assert.True(ore.Overridden);
        Assert.Equal(0, ore.CashCost);
        Assert.Equal(9 * 80, ore.MarketValue);
        Assert.True(ore.Options.Gather);

        // An HQ requirement only counts HQ listings.
        var ingot = Assert.Single(result.Materials, m => m.ItemId == Ingot);
        Assert.Equal(4_000, ingot.UnitPrice);
        Assert.False(ingot.Overridden);
        // Purchases are listed first.
        Assert.Equal(MaterialSourceType.MarketBoard, result.Materials[0].Source);
    }

    [Fact]
    public void MissingListingsAreFlagged()
    {
        var result = Calculate(new Dictionary<uint, MarketPriceQuote> { [Ore] = Quote(Ore, (80, 99, false)) });

        Assert.True(result.HasUnpriced);
        Assert.Null(result.Products[0].UnitPrice);
        Assert.Equal(0, result.Revenue);
        Assert.Null(result.Materials.Single(m => m.ItemId == Abrasive).CashCost);
    }

    [Fact]
    public void DepthCostWalksListingsAndPricesTheShortfallAtTheLastListing()
    {
        MarketListing[] listings =
        [
            new(100, 2, false, 1, "a", Now),
            new(150, 3, false, 1, "a", Now),
        ];

        Assert.Equal(2 * 100 + 1 * 150, ProfitCalculator.DepthCost(listings, 3, out var shortA));
        Assert.False(shortA);
        Assert.Equal(2 * 100 + 3 * 150 + 2 * 150, ProfitCalculator.DepthCost(listings, 7, out var shortB));
        Assert.True(shortB);
        Assert.Equal(0, ProfitCalculator.DepthCost([], 5, out var shortC));
        Assert.True(shortC);
        Assert.Equal(95, ProfitCalculator.AfterTax(100));
    }
}
