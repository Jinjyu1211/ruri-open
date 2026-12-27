using System;
using System.Collections.Generic;
using Dalamud.Game.Network.Structures;
using Dalamud.Plugin.Services;
using Ruri.Core.Models;
using Ruri.Core.Market;

namespace Ruri.Adapters.Dalamud;

public sealed class MarketPurchaseTracker : IDisposable
{
    private readonly IMarketBoard _marketBoard;
    private readonly OrderExecutionMetrics _metrics;
    private readonly IPluginLog _log;
    private readonly IProductionHistoryStore? _historyStore;
    private readonly Func<uint, string>? _itemName;
    private readonly Func<string?>? _worldName;
    private readonly Dictionary<uint, Queue<PendingPurchase>> _pending = [];
    private bool _disposed;

    private sealed record PendingPurchase(int Quantity, int UnitPrice, int Tax, bool IsHq);

    public MarketPurchaseTracker(
        IMarketBoard marketBoard,
        OrderExecutionMetrics metrics,
        IPluginLog log,
        IProductionHistoryStore? historyStore = null,
        Func<uint, string>? itemName = null,
        Func<string?>? worldName = null)
    {
        _marketBoard = marketBoard ?? throw new ArgumentNullException(nameof(marketBoard));
        _metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _historyStore = historyStore;
        _itemName = itemName;
        _worldName = worldName;
        _marketBoard.PurchaseRequested += OnPurchaseRequested;
        _marketBoard.ItemPurchased += OnItemPurchased;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _marketBoard.PurchaseRequested -= OnPurchaseRequested;
        _marketBoard.ItemPurchased -= OnItemPurchased;
    }

    private void OnPurchaseRequested(IMarketBoardPurchaseHandler request)
    {
        if (request.ItemQuantity > int.MaxValue
            || request.PricePerUnit > int.MaxValue
            || request.TotalTax > int.MaxValue)
        {
            _log.Warning("[MarketMetrics] Ignored purchase request with values outside supported range.");
            return;
        }

        _metrics.RecordPurchaseRequested(new MarketPurchaseRequest(
            request.CatalogId,
            (int)request.ItemQuantity,
            (int)request.PricePerUnit,
            (int)request.TotalTax));

        if (_historyStore is not null)
        {
            if (!_pending.TryGetValue(request.CatalogId, out var queue))
                _pending[request.CatalogId] = queue = new Queue<PendingPurchase>();
            queue.Enqueue(new PendingPurchase(
                (int)request.ItemQuantity,
                (int)request.PricePerUnit,
                (int)request.TotalTax,
                request.IsHq));
        }
    }

    private void OnItemPurchased(IMarketBoardPurchase purchase)
    {
        if (purchase.ItemQuantity > int.MaxValue)
        {
            _log.Warning("[MarketMetrics] Ignored purchase confirmation with quantity outside supported range.");
            return;
        }

        _metrics.RecordItemPurchased(new MarketPurchaseConfirmation(
            purchase.CatalogId,
            (int)purchase.ItemQuantity));

        if (_historyStore is null || !_pending.TryGetValue(purchase.CatalogId, out var queue)
            || queue.Count == 0)
            return;

        var left = (int)purchase.ItemQuantity;
        while (left > 0 && queue.Count > 0)
        {
            var request = queue.Dequeue();
            var quantity = Math.Min(left, request.Quantity);
            var tax = request.Quantity == quantity
                ? request.Tax
                : (int)Math.Round(request.Tax * (double)quantity / request.Quantity);
            _historyStore.Append(new ProductionHistoryEntry
            {
                EventType = ProductionHistoryEventType.Purchase,
                ItemId = purchase.CatalogId,
                ItemName = _itemName?.Invoke(purchase.CatalogId) ?? purchase.CatalogId.ToString(),
                Quantity = quantity,
                Quality = request.IsHq ? ProductionHistoryQuality.Hq : ProductionHistoryQuality.Nq,
                GilCost = checked((long)quantity * request.UnitPrice + tax),
                WorldName = _worldName?.Invoke(),
            });
            left -= quantity;
            if (request.Quantity > quantity)
                queue.Enqueue(request with { Quantity = request.Quantity - quantity, Tax = request.Tax - tax });
        }
        if (queue.Count == 0)
            _pending.Remove(purchase.CatalogId);
    }
}
