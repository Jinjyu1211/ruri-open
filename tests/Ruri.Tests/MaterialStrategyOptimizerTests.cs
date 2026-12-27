using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Planning;
using Ruri.Planning.Market;
using Xunit;

namespace Ruri.Tests;

public sealed class MaterialStrategyOptimizerTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CollectMarketCandidateItemIds_TraversesSelectedRecipeTree()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (200, 1)), Recipe(2, 200, (300, 2))),
            new SourceClassifier(300));

        var ids = optimizer.CollectMarketCandidateItemIds([new Order { ItemId = 100, Quantity = 1 }]);

        Assert.Equal(new uint[] { 100, 200, 300 }, ids);
    }

    [Fact]
    public void Optimize_SelfSufficientNeverChoosesMarketBoard()
    {
        var recipes = new RecipeProvider(
            Recipe(1, 100, (200, 1)),
            Recipe(2, 200, (300, 4)));
        var optimizer = new MaterialStrategyOptimizer(recipes, new SourceClassifier(300));

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(Quote(200, 1, 1), Quote(300, 1, 4)),
            AcquisitionStrategy.SelfSufficient,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.DoesNotContain(order.MaterialSourceOverrides.Values, source => source == MaterialSourceType.MarketBoard);
        Assert.Equal(MaterialSourceType.Gather, order.MaterialSourceOverrides[300]);
        Assert.Equal(0, result.Estimate.EstimatedGil);
    }

    [Fact]
    public void Optimize_GatherThenCraftKeepsPinAndGathersBelowInsteadOfBuying()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (200, 1)), Recipe(2, 200, (300, 4))),
            new SourceClassifier(300));

        var result = optimizer.Optimize(
            [new Order
            {
                ItemId = 100,
                Quantity = 1,
                MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>
                {
                    [200] = MaterialSourceType.GatherThenCraft,
                },
            }],
            EmptyInventory,
            Quotes(Quote(200, 1, 1), Quote(300, 1, 4)),
            AcquisitionStrategy.ValueFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        var overrides = Assert.Single(result.Orders).MaterialSourceOverrides;
        Assert.Equal(MaterialSourceType.GatherThenCraft, overrides[200]);
        Assert.Equal(MaterialSourceType.Gather, overrides[300]);
        Assert.Equal(0, result.Estimate.EstimatedGil);
    }

    [Fact]
    public async Task Optimize_GatherThenCraftBuysBuyOnlyMaterialsForTheFullCraft()
    {
        // The bag holds the intermediate and one buy-only material. Execution crafts the
        // intermediate in full, so the plan must buy the buy-only material it then lacks.
        var recipes = new RecipeProvider(Recipe(1, 100, (200, 2)), Recipe(2, 200, (300, 3), (400, 1)));
        var classifier = new SourceClassifier(300);
        var inventory = new InventorySnapshot
        {
            Items = new Dictionary<uint, (int, int)> { [200u] = (2, 0), [400u] = (1, 0) },
            EmptySlots = 98,
        };
        var order = new Order
        {
            ItemId = 100,
            Quantity = 1,
            FreshMaterials = true,
            MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>
            {
                [200] = MaterialSourceType.GatherThenCraft,
            },
        };

        var result = new MaterialStrategyOptimizer(recipes, classifier).Optimize(
            [order],
            inventory,
            Quotes(Quote(400, 5, 10)),
            AcquisitionStrategy.SpeedFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        var optimized = Assert.Single(result.Orders);
        Assert.Equal(MaterialSourceType.MarketBoard, optimized.MaterialSourceOverrides[400]);
        var expanded = await new OrderExpander(recipes, classifier).ExpandAsync(optimized, inventory);
        Assert.True(expanded.Success, expanded.ErrorMessage);
    }

    [Fact]
    public async Task FreshMaterials_GathersAndCraftsWholeTreeButKeepsBuyOnlyStock()
    {
        var recipes = new RecipeProvider(Recipe(1, 100, (200, 2)), Recipe(2, 200, (300, 3), (400, 1)));
        var classifier = new SourceClassifier(300);
        var inventory = new InventorySnapshot
        {
            Items = new Dictionary<uint, (int, int)> { [200u] = (9, 0), [300u] = (99, 0), [400u] = (9, 0) },
            EmptySlots = 97,
        };
        var order = new Order { ItemId = 100, Quantity = 1, FreshMaterials = true };

        var result = new MaterialStrategyOptimizer(recipes, classifier).Optimize(
            [order], inventory, Quotes(), AcquisitionStrategy.SelfSufficient, Now);
        Assert.True(result.Success, result.ErrorMessage);
        var expanded = await new OrderExpander(recipes, classifier).ExpandAsync(Assert.Single(result.Orders), inventory);

        Assert.True(expanded.Success, expanded.ErrorMessage);
        var intermediate = Assert.Single(Assert.Single(expanded.SubOrders).Dependencies);
        Assert.Equal(MaterialSourceType.Craft, intermediate.Source);
        var gather = Assert.Single(intermediate.Dependencies, d => d.ItemId == 300);
        Assert.Equal(MaterialSourceType.Gather, gather.Source);
        Assert.Equal(6, gather.Quantity);
        Assert.Equal(MaterialSourceType.Inventory, Assert.Single(intermediate.Dependencies, d => d.ItemId == 400).Source);
    }

    [Fact]
    public void Optimize_SelfSufficientRejectsExplicitMarketSource()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (300, 1))),
            new SourceClassifier(300));

        var result = optimizer.Optimize(
            [new Order
            {
                ItemId = 100,
                Quantity = 1,
                MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>
                {
                    [300] = MaterialSourceType.MarketBoard,
                },
            }],
            EmptyInventory,
            Quotes(Quote(300, 1, 1)),
            AcquisitionStrategy.SelfSufficient,
            Now);

        Assert.False(result.Success);
        Assert.Contains("自给自足", result.ErrorMessage);
    }

    [Fact]
    public void Optimize_SelfSufficientExplainsBlockedNestedMaterial()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(
                Recipe(1, 100, (5503, 1)),
                Recipe(2, 5503, (5291, 1))),
            new SourceClassifier());

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(),
            AcquisitionStrategy.SelfSufficient,
            Now);

        Assert.False(result.Success);
        Assert.Contains("5291", result.ErrorMessage);
        Assert.Contains("自给自足", result.ErrorMessage);
        Assert.Contains("性价比优先", result.ErrorMessage);
    }

    [Fact]
    public void Optimize_SelfSufficientReturnsManualAcquisitionItemForBlockedLeaf()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(
                Recipe(1, 100, (49215, 1)),
                Recipe(2, 49215, (49225, 2))),
            new SourceClassifier());

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(),
            AcquisitionStrategy.SelfSufficient,
            Now);

        Assert.False(result.Success);
        Assert.Equal(new uint[] { 49225 }, result.ManualAcquisitionItemIds);
    }

    [Fact]
    public void Optimize_ValueFirstPreservesExplicitVendorAndMarksPriceIncomplete()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (300, 2))),
            new SourceClassifier());

        var result = optimizer.Optimize(
            [new Order
            {
                ItemId = 100,
                Quantity = 1,
                MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>
                {
                    [300] = MaterialSourceType.Vendor,
                },
            }],
            EmptyInventory,
            Quotes(),
            AcquisitionStrategy.ValueFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(MaterialSourceType.Vendor, Assert.Single(result.Orders).MaterialSourceOverrides[300]);
        Assert.True(result.Estimate.HasUnpricedPurchases);
        Assert.Equal(1, result.Estimate.PurchaseSteps);
    }

    [Fact]
    public void Optimize_ValueFirstCanBuyCheaperIntermediate()
    {
        var recipes = new RecipeProvider(
            Recipe(1, 100, (200, 1)),
            Recipe(2, 200, (300, 20)));
        var optimizer = new MaterialStrategyOptimizer(recipes, new SourceClassifier(300));

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(Quote(200, 100, 1)),
            AcquisitionStrategy.ValueFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal(MaterialSourceType.MarketBoard, order.MaterialSourceOverrides[200]);
        Assert.DoesNotContain(300u, order.MaterialSourceOverrides.Keys);
        Assert.Equal(100, result.Estimate.EstimatedGil);
    }

    [Fact]
    public void Optimize_ValueFirstUsesStaleQuoteOnlyAsAdvisoryEstimate()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (5503, 1))),
            new SourceClassifier());
        var staleQuote = new MarketPriceQuote(
            5503,
            "陆行鸟",
            Now,
            Now - TimeSpan.FromHours(2),
            [new MarketListing(60, 99, false, 1173, "宇宙和音", Now - TimeSpan.FromDays(4))]);

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(staleQuote),
            AcquisitionStrategy.ValueFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(MaterialSourceType.MarketBoard, result.Orders[0].MaterialSourceOverrides[5503]);
        Assert.Equal(5940, result.Estimate.EstimatedGil);
        Assert.True(result.Estimate.HasStaleQuotes);
    }

    [Fact]
    public void Optimize_ExecutionDoesNotCreateMarketPurchaseFromStaleQuote()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (5503, 1))),
            new SourceClassifier());
        var staleQuote = new MarketPriceQuote(
            5503,
            "陆行鸟",
            Now,
            Now - TimeSpan.FromHours(2),
            [new MarketListing(60, 99, false, 1173, "宇宙和音", Now - TimeSpan.FromDays(4))]);

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(staleQuote),
            AcquisitionStrategy.ValueFirst,
            Now,
            allowStaleQuotes: false);

        Assert.False(result.Success);
        Assert.Contains("已过期", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Optimize_InsufficientCurrentWorldDepthNamesCurrentWorld()
    {
        var optimizer = new MaterialStrategyOptimizer(new RecipeProvider(), new SourceClassifier());
        var quote = new MarketPriceQuote(
            49228,
            "莫古力",
            Now,
            Now,
            [
                new MarketListing(6_999, 10, false, 1044, "白银乡", Now),
                new MarketListing(6_899, 30, false, 1175, "梦羽宝境", Now),
            ]);

        var result = optimizer.Optimize(
            [new Order
            {
                ItemId = 49228,
                Quantity = 20,
                SourceIntent = OrderSourceIntent.Purchase,
            }],
            EmptyInventory,
            Quotes(quote),
            AcquisitionStrategy.SpeedFirst,
            Now,
            allowStaleQuotes: false,
            purchaseScope: MarketPurchaseScope.CurrentWorld,
            currentWorld: "白银乡");

        // The home-world shortfall now falls back to the sibling world instead of
        // failing; see CurrentWorldFallbackTests for the new expectations.
        Assert.True(result.Success, result.ErrorMessage);
    }

    [Fact]
    public void Optimize_InsufficientSameDataCenterDepthNamesDataCenter()
    {
        var optimizer = new MaterialStrategyOptimizer(new RecipeProvider(), new SourceClassifier());
        var quote = new MarketPriceQuote(
            49228,
            "莫古力",
            Now,
            Now,
            [
                new MarketListing(6_999, 10, false, 1044, "白银乡", Now),
                new MarketListing(6_899, 10, false, 1175, "梦羽宝境", Now),
            ]);

        var result = optimizer.Optimize(
            [new Order
            {
                ItemId = 49228,
                Quantity = 20,
                SourceIntent = OrderSourceIntent.Purchase,
            }],
            EmptyInventory,
            Quotes(quote),
            AcquisitionStrategy.SpeedFirst,
            Now,
            allowStaleQuotes: false,
            purchaseScope: MarketPurchaseScope.SameDataCenter,
            currentWorld: "白银乡");

        Assert.False(result.Success);
        Assert.Contains("大区 莫古力", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Optimize_SpeedFirstChoosesFasterPurchaseEvenWhenExpensive()
    {
        var recipes = new RecipeProvider(
            Recipe(1, 100, (200, 1)),
            Recipe(2, 200, (300, 100)));
        var optimizer = new MaterialStrategyOptimizer(recipes, new SourceClassifier(300));

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(Quote(200, 100_000, 1)),
            AcquisitionStrategy.SpeedFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(
            MaterialSourceType.MarketBoard,
            Assert.Single(result.Orders).MaterialSourceOverrides[200]);
        Assert.Equal(100_000, result.Estimate.EstimatedGil);
    }

    [Fact]
    public void Optimize_SpeedFirstMarketMaterial_CarriesProvenNqAndGatherFallbacks()
    {
        var recipes = new RecipeProvider(Recipe(1, 100, (300, 1)));
        var optimizer = new MaterialStrategyOptimizer(recipes, new SourceClassifier(300));
        var quote = new MarketPriceQuote(
            300,
            "陆行鸟",
            Now,
            Now,
            [
                new MarketListing(100, 1, true, 1167, "红玉海", Now),
                new MarketListing(50, 1, false, 1173, "宇宙和音", Now),
            ]);

        var result = optimizer.Optimize(
            [new Order
            {
                ItemId = 100,
                Quantity = 1,
                Hq = true,
                MaterialFallbackPolicies = new Dictionary<uint, MaterialFallbackPolicy>
                {
                    [300] = new()
                    {
                        AllowNqMarketPurchase = true,
                        NqQualityProven = true,
                    },
                },
            }],
            EmptyInventory,
            Quotes(quote),
            AcquisitionStrategy.SpeedFirst,
            Now,
            allowStaleQuotes: false);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.Equal(MaterialSourceType.MarketBoard, order.MaterialSourceOverrides[300]);
        var policy = order.MaterialFallbackPolicies[300];
        Assert.True(policy.AllowNqMarketPurchase);
        Assert.True(policy.NqQualityProven);
        Assert.True(policy.AllowGather);
        Assert.NotNull(policy.NqMarketTarget);
        Assert.Equal("宇宙和音", policy.NqMarketTarget!.WorldName);
        Assert.False(policy.NqMarketTarget.Hq);
    }

    [Fact]
    public void Optimize_PreservesTargetCraftEvenWhenTargetMarketQuoteIsCheaper()
    {
        var recipes = new RecipeProvider(Recipe(1, 100, (300, 1)));
        var optimizer = new MaterialStrategyOptimizer(recipes, new SourceClassifier(300));

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(Quote(100, 1, 1)),
            AcquisitionStrategy.SpeedFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.NotEqual(MaterialSourceType.MarketBoard, order.MaterialSourceOverrides.GetValueOrDefault(100u));
        Assert.Equal(OrderSourceIntent.Automatic, order.SourceIntent);
    }

    [Fact]
    public void Optimize_ConsumesInventoryBeforePricingDeficit()
    {
        var recipes = new RecipeProvider(Recipe(1, 100, (300, 5)));
        var optimizer = new MaterialStrategyOptimizer(recipes, new SourceClassifier());
        var inventory = new InventorySnapshot
        {
            Items = new Dictionary<uint, (int Total, int Hq)> { [300] = (3, 0) },
            EmptySlots = 50,
        };

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            inventory,
            Quotes(Quote(300, 100, 2)),
            AcquisitionStrategy.ValueFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(200, result.Estimate.EstimatedGil);
        Assert.Equal(MaterialSourceType.MarketBoard, Assert.Single(result.Orders).MaterialSourceOverrides[300]);
    }

    [Fact]
    public void Optimize_MarketEstimateDoesNotCreateImplicitExecutionCeiling()
    {
        var recipes = new RecipeProvider(Recipe(1, 100, (300, 2)));
        var optimizer = new MaterialStrategyOptimizer(recipes, new SourceClassifier(300));
        var quote = new MarketPriceQuote(
            300,
            "陆行鸟",
            Now,
            Now,
            [Listing(100, 1), Listing(120, 1)]);

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(quote),
            AcquisitionStrategy.SpeedFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.DoesNotContain(300u, order.MaterialMaxUnitPrices.Keys);
        Assert.Equal(0, order.MaxUnitPrice);
    }

    [Fact]
    public void Optimize_NoHardPriceLimitKeepsLivePurchaseUnbounded()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (300, 1))),
            new SourceClassifier());

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1, MaxUnitPrice = 0 }],
            EmptyInventory,
            Quotes(Quote(300, 700, 1)),
            AcquisitionStrategy.ValueFirst,
            Now,
            allowStaleQuotes: false);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(300u, Assert.Single(result.Orders).MaterialMaxUnitPrices.Keys);
    }

    [Fact]
    public void Optimize_PreservesExplicitPerItemHardCeiling()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (300, 1))),
            new SourceClassifier());

        var result = optimizer.Optimize(
            [new Order
            {
                ItemId = 100,
                Quantity = 1,
                MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>
                {
                    [300] = MaterialSourceType.MarketBoard,
                },
                MaterialMaxUnitPrices = new Dictionary<uint, int> { [300] = 100_000 },
            }],
            EmptyInventory,
            Quotes(Quote(300, 100, 1)),
            AcquisitionStrategy.ValueFirst,
            Now,
            allowStaleQuotes: false);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(100_000, result.Orders[0].MaterialMaxUnitPrices[300]);
    }

    [Fact]
    public void Optimize_RejectsMarketListingAboveUserHardLimit()
    {
        var optimizer = new MaterialStrategyOptimizer(new RecipeProvider(), new SourceClassifier());

        var result = optimizer.Optimize(
            [new Order
            {
                ItemId = 300,
                Quantity = 1,
                SourceIntent = OrderSourceIntent.Purchase,
                MaxUnitPrice = 100,
            }],
            EmptyInventory,
            Quotes(Quote(300, 200, 1)),
            AcquisitionStrategy.ValueFirst,
            Now,
            allowStaleQuotes: false);

        Assert.False(result.Success);
        Assert.Contains("硬上限", result.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Optimize_SharesListingDepthAcrossDifferentOrders()
    {
        var recipes = new RecipeProvider(
            Recipe(1, 100, (300, 1)),
            Recipe(2, 200, (300, 1)));
        var optimizer = new MaterialStrategyOptimizer(recipes, new SourceClassifier());
        var quote = new MarketPriceQuote(
            300,
            "陆行鸟",
            Now,
            Now,
            [Listing(100, 1), Listing(1_000, 1)]);

        var result = optimizer.Optimize(
            [
                new Order { ItemId = 100, Quantity = 1 },
                new Order { ItemId = 200, Quantity = 1 },
            ],
            EmptyInventory,
            Quotes(quote),
            AcquisitionStrategy.SpeedFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1_100, result.Estimate.EstimatedGil);
        Assert.DoesNotContain(300u, result.Orders[0].MaterialMaxUnitPrices.Keys);
        Assert.DoesNotContain(300u, result.Orders[1].MaterialMaxUnitPrices.Keys);
    }

    [Fact]
    public void Optimize_HqCraftPlansHqEligibleIngredientsFromHqMarketDepth()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (300, 2))),
            new SourceClassifier());
        var quote = new MarketPriceQuote(
            300,
            "陆行鸟",
            Now,
            Now,
            [new MarketListing(250, 2, true, 1167, "红玉海", Now - TimeSpan.FromMinutes(1))]);

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1, Hq = true }],
            EmptyInventory,
            Quotes(quote),
            AcquisitionStrategy.SpeedFirst,
            Now,
            allowStaleQuotes: false);

        Assert.True(result.Success, result.ErrorMessage);
        var order = Assert.Single(result.Orders);
        Assert.True(order.MaterialQualityOverrides[300]);
        var target = Assert.Single(order.MaterialMarketTargets);
        Assert.Equal(300u, target.ItemId);
        Assert.True(target.Hq);
        Assert.Equal(500, result.Estimate.EstimatedGil);
    }

    [Fact]
    public async System.Threading.Tasks.Task Optimize_PricesTheRecipeTheExpanderExecutes_ForTheCurrentJob()
    {
        // Intermediate 200 has two recipes with different materials (like the 413 client items
        // whose alternative recipes use another crystal): job 8 needs 300, job 9 needs 301.
        var recipes = new RecipeProvider(
            Recipe(1, 100, (200, 1)) with { ClassJobId = 9 },
            Recipe(2, 200, (300, 2)) with { ClassJobId = 8 },
            Recipe(3, 200, (301, 2)) with { ClassJobId = 9 });
        var classifier = new SourceClassifier();
        var optimizer = new MaterialStrategyOptimizer(recipes, classifier);
        var context = RecipeSelectionContext.ForAutomaticJobSwitch(9);
        var order = new Order { ItemId = 100, Quantity = 1 };

        Assert.Equal(new uint[] { 100, 200, 301 }, optimizer.CollectMarketCandidateItemIds([order], context));
        var result = optimizer.Optimize(
            [order],
            EmptyInventory,
            Quotes(Quote(300, 10, 10), Quote(301, 30, 10)),
            AcquisitionStrategy.ValueFirst,
            Now,
            selectionContext: context);

        Assert.True(result.Success, result.ErrorMessage);
        var optimized = Assert.Single(result.Orders);
        Assert.Equal(MaterialSourceType.MarketBoard, optimized.MaterialSourceOverrides[301]);
        Assert.False(optimized.MaterialSourceOverrides.ContainsKey(300));
        Assert.Equal(300, result.Estimate.EstimatedGil);

        // The execution expander (same job preference) buys exactly what was priced.
        var expansion = await new Ruri.Planning.OrderExpander(recipes, classifier)
            .ExpandAsync(optimized, EmptyInventory, context);
        Assert.True(expansion.Success, expansion.ErrorMessage);
        var intermediate = Assert.Single(Assert.Single(expansion.SubOrders).Dependencies);
        Assert.Equal(3u, intermediate.RecipeId);
        var material = Assert.Single(intermediate.Dependencies);
        Assert.Equal(301u, material.ItemId);
        Assert.Equal(MaterialSourceType.MarketBoard, material.Source);
    }

    [Fact]
    public void Optimize_WithoutSelectionContext_KeepsTheLowestRecipeId()
    {
        var recipes = new RecipeProvider(
            Recipe(1, 100, (200, 1)),
            Recipe(2, 200, (300, 2)) with { ClassJobId = 8 },
            Recipe(3, 200, (301, 2)) with { ClassJobId = 9 });
        var optimizer = new MaterialStrategyOptimizer(recipes, new SourceClassifier());

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(Quote(300, 10, 10), Quote(301, 30, 10)),
            AcquisitionStrategy.ValueFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(MaterialSourceType.MarketBoard, Assert.Single(result.Orders).MaterialSourceOverrides[300]);
        Assert.Equal(100, result.Estimate.EstimatedGil);
    }

    [Fact]
    public void Optimize_CheaperGilShopBeatsTheMarket()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (300, 10))),
            new SourceClassifier(),
            vendorCatalog: Vendors(GilOffer(300, 5)));

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(Quote(300, 50, 99)),
            AcquisitionStrategy.ValueFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(MaterialSourceType.Vendor, Assert.Single(result.Orders).MaterialSourceOverrides[300]);
        Assert.Equal(50, result.Estimate.EstimatedGil);
        Assert.False(result.Estimate.HasUnpricedPurchases);
    }

    [Fact]
    public void Optimize_CheaperMarketBeatsTheGilShop()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (300, 10))),
            new SourceClassifier(),
            vendorCatalog: Vendors(GilOffer(300, 5_000)));

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(Quote(300, 2, 99)),
            AcquisitionStrategy.ValueFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(MaterialSourceType.MarketBoard, Assert.Single(result.Orders).MaterialSourceOverrides[300]);
    }

    [Fact]
    public void Optimize_UnlockGatedNpcIsNotChosenAutomatically()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (300, 10))),
            new SourceClassifier(),
            vendorCatalog: Vendors(GilOffer(300, 1) with { RequiresUnlock = true }));

        var result = optimizer.Optimize(
            [new Order { ItemId = 100, Quantity = 1 }],
            EmptyInventory,
            Quotes(Quote(300, 50, 99)),
            AcquisitionStrategy.ValueFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(MaterialSourceType.MarketBoard, Assert.Single(result.Orders).MaterialSourceOverrides[300]);
    }

    [Fact]
    public void Optimize_HqMaterialNeverComesFromAnNpc()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (300, 2))),
            new SourceClassifier(),
            vendorCatalog: Vendors(GilOffer(300, 1)));

        var result = optimizer.Optimize(
            [new Order
            {
                ItemId = 100,
                Quantity = 1,
                MaterialQualityOverrides = new Dictionary<uint, bool> { [300] = true },
            }],
            EmptyInventory,
            Quotes(new MarketPriceQuote(300, "陆行鸟", Now, Now,
                [new MarketListing(500, 9, true, 1167, "红玉海", Now - TimeSpan.FromMinutes(1))])),
            AcquisitionStrategy.ValueFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotEqual(MaterialSourceType.Vendor, Assert.Single(result.Orders).MaterialSourceOverrides[300]);
    }

    [Fact]
    public void Optimize_PinnedNpcSourceIsPricedFromTheCatalog()
    {
        var optimizer = new MaterialStrategyOptimizer(
            new RecipeProvider(Recipe(1, 100, (300, 4))),
            new SourceClassifier(),
            vendorCatalog: Vendors(GilOffer(300, 7)));

        var result = optimizer.Optimize(
            [new Order
            {
                ItemId = 100,
                Quantity = 1,
                MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType> { [300] = MaterialSourceType.Vendor },
            }],
            EmptyInventory,
            Quotes(),
            AcquisitionStrategy.ValueFirst,
            Now);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(28, result.Estimate.EstimatedGil);
        Assert.False(result.Estimate.HasUnpricedPurchases);
    }

    private static Ruri.Core.Catalog.VendorCatalog Vendors(params Ruri.Core.Catalog.VendorOffer[] offers) => new(offers);

    private static Ruri.Core.Catalog.VendorOffer GilOffer(uint itemId, uint price) => new()
    {
        ItemId = itemId,
        NpcId = 1_000_001,
        NpcName = "材料商",
        TerritoryName = "利姆萨·罗敏萨下层甲板",
        Cost = price,
    };

    private static InventorySnapshot EmptyInventory { get; } = new() { EmptySlots = 100 };

    private static IReadOnlyDictionary<uint, MarketPriceQuote> Quotes(params MarketPriceQuote[] quotes)
        => quotes.ToDictionary(quote => quote.ItemId);

    private static MarketPriceQuote Quote(uint itemId, int unitPrice, int quantity)
        => new(itemId, "陆行鸟", Now, Now, [Listing(unitPrice, quantity)]);

    private static MarketListing Listing(int unitPrice, int quantity)
        => new(unitPrice, quantity, false, 1167, "红玉海", Now - TimeSpan.FromMinutes(1));

    private static CraftRecipe Recipe(
        uint recipeId,
        uint itemId,
        params (uint ItemId, int Quantity)[] ingredients)
        => new()
        {
            RecipeId = recipeId,
            ItemResultId = itemId,
            AmountResult = 1,
            CanHq = true,
            Ingredients = ingredients,
            IngredientQuality = ingredients
                .Select(ingredient => new CraftIngredientQuality(
                    ingredient.ItemId,
                    ingredient.Quantity,
                    CanBeHq: true,
                    ItemLevel: 1))
                .ToArray(),
        };

    private sealed class RecipeProvider(params CraftRecipe[] recipes) : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId)
            => recipes.Where(recipe => recipe.ItemResultId == itemId).OrderBy(recipe => recipe.RecipeId).FirstOrDefault();

        public IReadOnlyList<CraftRecipe> FindRecipes(uint itemId)
            => recipes.Where(recipe => recipe.ItemResultId == itemId).OrderBy(recipe => recipe.RecipeId).ToArray();

        public CraftRecipe? GetRecipe(uint recipeId)
            => recipes.FirstOrDefault(recipe => recipe.RecipeId == recipeId);

        public bool HasRecipe(uint itemId) => recipes.Any(recipe => recipe.ItemResultId == itemId);
    }

    private sealed class SourceClassifier(params uint[] gatherable) : IMaterialSourceClassifier
    {
        public MaterialSourceType Classify(uint itemId)
            => gatherable.Contains(itemId) ? MaterialSourceType.Gather : MaterialSourceType.Unsupported;

        public GatheringSourceKind ClassifyGathering(uint itemId)
            => gatherable.Contains(itemId) ? GatheringSourceKind.Land : GatheringSourceKind.None;
    }
}
