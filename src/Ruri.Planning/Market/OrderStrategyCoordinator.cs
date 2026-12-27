using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Market;
using Ruri.Core.Models;

namespace Ruri.Planning.Market;

public sealed class OrderStrategyCoordinator
{
    private readonly MaterialStrategyOptimizer _optimizer;
    private readonly IMarketPriceService _marketPriceService;

    public OrderStrategyCoordinator(
        MaterialStrategyOptimizer optimizer,
        IMarketPriceService marketPriceService)
    {
        _optimizer = optimizer ?? throw new ArgumentNullException(nameof(optimizer));
        _marketPriceService = marketPriceService ?? throw new ArgumentNullException(nameof(marketPriceService));
    }

    public async Task<MaterialStrategyResult> OptimizeAsync(
        IReadOnlyList<Order> orders,
        InventorySnapshot inventory,
        AcquisitionStrategy strategy,
        string dataCenter,
        DateTimeOffset now,
        CancellationToken cancellationToken = default,
        bool forceMarketRefresh = false,
        bool allowStaleQuotes = true,
        string? currentWorld = null,
        MarketPurchaseScope purchaseScope = MarketPurchaseScope.SameDataCenter,
        RecipeSelectionContext? selectionContext = null)
    {
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(inventory);

        IReadOnlyDictionary<uint, MarketPriceQuote> quotes;
        if (strategy == AcquisitionStrategy.SelfSufficient)
        {
            quotes = new Dictionary<uint, MarketPriceQuote>();
        }
        else
        {
            // Always fetch the whole data center (莫古力/陆行鸟/猫小胖/豆豆柴 — one
            // 大区, never cross-DC): the optimizer prefers the current world but needs
            // the sibling worlds' depth to fall back to a cross-world purchase when
            // local listings run short. That fallback target lands in the purchase
            // confirmation popup, so nothing is bought without the user reviewing it.
            var quoteScope = MarketQuoteScope.ResolveSameDataCenter(
                dataCenter,
                currentWorld ?? string.Empty);
            if (string.IsNullOrWhiteSpace(quoteScope))
            {
                quoteScope = MarketQuoteScope.Resolve(
                    purchaseScope,
                    dataCenter,
                    currentWorld ?? string.Empty);
            }
            if (string.IsNullOrWhiteSpace(quoteScope))
            {
                return MaterialStrategyResult.Failed(
                    purchaseScope == MarketPurchaseScope.CurrentWorld
                        ? "无法确定当前服务器所在大区，市场估算不可用。"
                        : "无法确定当前数据中心，市场估算不可用。");
            }
            var candidateIds = _optimizer.CollectMarketCandidateItemIds(orders, selectionContext);
            quotes = await _marketPriceService.GetQuotesAsync(
                    quoteScope,
                    candidateIds,
                    forceMarketRefresh,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return _optimizer.Optimize(
            orders,
            inventory,
            quotes,
            strategy,
            now,
            // A forced request already bypassed Ruri's local cache. If Universalis
            // still returns old listings, use them only to choose a same-DC route and
            // price ceiling; Omni validates the live board before spending gil.
            allowStaleQuotes: allowStaleQuotes || forceMarketRefresh,
            purchaseScope: purchaseScope,
            currentWorld: currentWorld,
            selectionContext: selectionContext);
    }
}
