using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Planning.Market;
using Xunit;

namespace Ruri.Tests;

public sealed class OrderStrategyCoordinatorTests
{
    [Theory]
    [InlineData(false, "陆行鸟")]
    [InlineData(true, "红玉海")]
    public void MarketQuoteScope_UsesCurrentWorldOnlyForLiveExecution(
        bool liveExecution,
        string expected)
    {
        var scope = MarketQuoteScope.Resolve(
            dataCenter: "陆行鸟",
            currentWorld: "红玉海",
            liveExecution);

        Assert.Equal(expected, scope);
    }

    [Theory]
    [InlineData("豆豆柴", "白银乡", "莫古力")]
    [InlineData("莫古力", "红玉海", "陆行鸟")]
    [InlineData("陆行鸟", "柔风海湾", "猫小胖")]
    [InlineData("猫小胖", "水晶塔", "豆豆柴")]
    public void MarketQuoteScope_CurrentWorldCorrectsDataCenter(
        string reportedDataCenter,
        string currentWorld,
        string expected)
    {
        var scope = MarketQuoteScope.ResolveSameDataCenter(reportedDataCenter, currentWorld);

        Assert.Equal(expected, scope);
    }

    [Fact]
    public async Task SelfSufficientDoesNotRequestMarketData()
    {
        var prices = new RecordingPriceService();
        var optimizer = new MaterialStrategyOptimizer(new EmptyRecipes(), new GatherClassifier());
        var coordinator = new OrderStrategyCoordinator(optimizer, prices);

        var result = await coordinator.OptimizeAsync(
            [new Order { ItemId = 300, Quantity = 1, SourceIntent = OrderSourceIntent.Gather }],
            new InventorySnapshot(),
            AcquisitionStrategy.SelfSufficient,
            "陆行鸟",
            DateTimeOffset.UtcNow);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(0, prices.CallCount);
    }

    [Fact]
    public async Task SelfSufficientDoesNotRequireCurrentWorldForCurrentWorldPurchaseScope()
    {
        var prices = new RecordingPriceService();
        var optimizer = new MaterialStrategyOptimizer(new EmptyRecipes(), new GatherClassifier());
        var coordinator = new OrderStrategyCoordinator(optimizer, prices);

        var result = await coordinator.OptimizeAsync(
            [new Order { ItemId = 300, Quantity = 1, SourceIntent = OrderSourceIntent.Gather }],
            new InventorySnapshot(),
            AcquisitionStrategy.SelfSufficient,
            dataCenter: "莫古力",
            now: DateTimeOffset.UtcNow,
            currentWorld: string.Empty,
            purchaseScope: MarketPurchaseScope.CurrentWorld);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(0, prices.CallCount);
    }

    [Fact]
    public async Task ValueFirstRequestsCandidateTreeAsOneBatch()
    {
        var prices = new RecordingPriceService();
        var optimizer = new MaterialStrategyOptimizer(new EmptyRecipes(), new GatherClassifier());
        var coordinator = new OrderStrategyCoordinator(optimizer, prices);

        await coordinator.OptimizeAsync(
            [new Order { ItemId = 300, Quantity = 1, SourceIntent = OrderSourceIntent.Gather }],
            new InventorySnapshot(),
            AcquisitionStrategy.ValueFirst,
            "陆行鸟",
            DateTimeOffset.UtcNow);

        Assert.Equal(1, prices.CallCount);
        Assert.Equal("陆行鸟", prices.DataCenter);
        Assert.Equal(new uint[] { 300 }, prices.ItemIds);
    }

    [Fact]
    public async Task ExecutionStrategyUsesRefreshedStaleQuoteAsAdvisoryRoute()
    {
        var prices = new RecordingPriceService();
        var optimizer = new MaterialStrategyOptimizer(new EmptyRecipes(), new GatherClassifier());
        var coordinator = new OrderStrategyCoordinator(optimizer, prices);
        var now = new DateTimeOffset(2026, 8, 19, 12, 0, 0, TimeSpan.Zero);
        prices.Quotes = new Dictionary<uint, MarketPriceQuote>
        {
            [300] = new(
                300,
                "红玉海",
                now,
                now - TimeSpan.FromHours(2),
                [new MarketListing(100, 10, false, 1167, "红玉海", now - TimeSpan.FromHours(2))]),
        };

        var result = await coordinator.OptimizeAsync(
            [new Order { ItemId = 300, Quantity = 1, SourceIntent = OrderSourceIntent.Purchase }],
            new InventorySnapshot(),
            AcquisitionStrategy.ValueFirst,
            "红玉海",
            now,
            forceMarketRefresh: true,
            allowStaleQuotes: false);

        Assert.True(prices.ForceRefresh);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.Estimate.HasStaleQuotes);
        Assert.Equal("红玉海", Assert.Single(result.Orders[0].MaterialMarketTargets).WorldName);
    }

    [Fact]
    public async Task CurrentWorldScopeFetchesBigZoneButBuysOnHomeWorld()
    {
        var prices = new RecordingPriceService
        {
            Quotes = new Dictionary<uint, MarketPriceQuote>
            {
                [300] = new(
                    300,
                    "莫古力",
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    [
                        new MarketListing(1000, 1, false, 101, "白银乡", DateTimeOffset.UtcNow),
                        new MarketListing(1, 1, false, 102, "红玉海", DateTimeOffset.UtcNow),
                    ]),
            },
        };
        var optimizer = new MaterialStrategyOptimizer(new EmptyRecipes(), new GatherClassifier());
        var coordinator = new OrderStrategyCoordinator(optimizer, prices);

        var result = await coordinator.OptimizeAsync(
            [new Order { ItemId = 300, Quantity = 1, SourceIntent = OrderSourceIntent.Purchase }],
            new InventorySnapshot(),
            AcquisitionStrategy.ValueFirst,
            dataCenter: "莫古力",
            now: DateTimeOffset.UtcNow,
            currentWorld: "白银乡",
            purchaseScope: MarketPurchaseScope.CurrentWorld);

        Assert.True(result.Success, result.ErrorMessage);
        // Quotes are fetched for the whole data center (one 大区) so the optimizer
        // can fall back to sibling worlds; the purchase itself still lands on the
        // home world when its depth covers the order.
        Assert.Equal("莫古力", prices.DataCenter);
        Assert.Equal("白银乡", Assert.Single(result.Orders[0].MaterialMarketTargets).WorldName);
    }

    [Fact]
    public async Task CurrentWorldScopeFailsWhenCurrentWorldIsUnavailable()
    {
        var prices = new RecordingPriceService();
        var optimizer = new MaterialStrategyOptimizer(new EmptyRecipes(), new GatherClassifier());
        var coordinator = new OrderStrategyCoordinator(optimizer, prices);

        var result = await coordinator.OptimizeAsync(
            [new Order { ItemId = 300, Quantity = 1, SourceIntent = OrderSourceIntent.Purchase }],
            new InventorySnapshot(),
            AcquisitionStrategy.ValueFirst,
            dataCenter: "莫古力",
            now: DateTimeOffset.UtcNow,
            currentWorld: string.Empty,
            purchaseScope: MarketPurchaseScope.CurrentWorld);

        // Without a known current world the planner still works from the data-center
        // quote; this stub returns no quotes, so the run fails on the missing quote.
        Assert.False(result.Success);
        Assert.Contains("市场报价", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(1, prices.CallCount);
    }

    private sealed class RecordingPriceService : IMarketPriceService
    {
        public int CallCount { get; private set; }
        public string? DataCenter { get; private set; }
        public IReadOnlyCollection<uint>? ItemIds { get; private set; }
        public bool ForceRefresh { get; private set; }
        public IReadOnlyDictionary<uint, MarketPriceQuote> Quotes { get; set; }
            = new Dictionary<uint, MarketPriceQuote>();

        public Task<IReadOnlyDictionary<uint, MarketPriceQuote>> GetQuotesAsync(
            string dataCenter,
            IReadOnlyCollection<uint> itemIds,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            DataCenter = dataCenter;
            ItemIds = itemIds;
            return Task.FromResult(Quotes);
        }

        public Task<IReadOnlyDictionary<uint, MarketPriceQuote>> GetQuotesAsync(
            string dataCenter,
            IReadOnlyCollection<uint> itemIds,
            bool forceRefresh,
            CancellationToken cancellationToken = default)
        {
            ForceRefresh = forceRefresh;
            return GetQuotesAsync(dataCenter, itemIds, cancellationToken);
        }
    }

    [Fact]
    public async Task SelectionContext_RequestsQuotesForTheCurrentJobsRecipe()
    {
        var prices = new RecordingPriceService();
        var optimizer = new MaterialStrategyOptimizer(new TwoJobRecipes(), new GatherClassifier());
        var coordinator = new OrderStrategyCoordinator(optimizer, prices);

        await coordinator.OptimizeAsync(
            [new Order { ItemId = 100, Quantity = 1 }],
            new InventorySnapshot(),
            AcquisitionStrategy.ValueFirst,
            "陆行鸟",
            DateTimeOffset.UtcNow,
            selectionContext: RecipeSelectionContext.ForAutomaticJobSwitch(9));

        Assert.Equal(new uint[] { 100, 301 }, prices.ItemIds);
    }

    /// <summary>Item 100: recipe 1 (job 8) uses 300, recipe 2 (job 9) uses 301.</summary>
    private sealed class TwoJobRecipes : IRecipeProvider
    {
        private static readonly CraftRecipe[] Recipes =
        [
            new() { RecipeId = 1, ItemResultId = 100, AmountResult = 1, ClassJobId = 8, Ingredients = [(300, 1)] },
            new() { RecipeId = 2, ItemResultId = 100, AmountResult = 1, ClassJobId = 9, Ingredients = [(301, 1)] },
        ];

        public CraftRecipe? FindRecipe(uint itemId) => FindRecipes(itemId) is [var first, ..] ? first : null;
        public IReadOnlyList<CraftRecipe> FindRecipes(uint itemId) => Array.FindAll(Recipes, recipe => recipe.ItemResultId == itemId);
        public CraftRecipe? GetRecipe(uint recipeId) => Array.Find(Recipes, recipe => recipe.RecipeId == recipeId);
        public bool HasRecipe(uint itemId) => itemId == 100;
    }

    private sealed class EmptyRecipes : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId) => null;
        public CraftRecipe? GetRecipe(uint recipeId) => null;
        public bool HasRecipe(uint itemId) => false;
    }

    private sealed class GatherClassifier : IMaterialSourceClassifier
    {
        public MaterialSourceType Classify(uint itemId) => MaterialSourceType.Gather;
    }
}
