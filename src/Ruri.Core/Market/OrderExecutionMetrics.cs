using System;
using System.Collections.Generic;

namespace Ruri.Core.Market;

public sealed class OrderExecutionMetrics
{
    private readonly TimeProvider _timeProvider;
    private readonly object _sync = new();
    private readonly List<MarketPurchaseRequest> _pendingPurchases = [];
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _completedAt;
    private long _estimatedGil;
    private TimeSpan _estimatedDuration;
    private long _actualGil;
    private int _purchasedItemCount;

    public OrderExecutionMetrics(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public OrderExecutionMetricsSnapshot Snapshot
    {
        get
        {
            lock (_sync)
            {
                var now = _completedAt ?? _timeProvider.GetUtcNow();
                var duration = _startedAt is { } started ? now - started : TimeSpan.Zero;
                return new OrderExecutionMetricsSnapshot(
                    _startedAt is not null && _completedAt is null,
                    _completedAt is not null,
                    _estimatedGil,
                    _estimatedDuration,
                    _actualGil,
                    duration,
                    _pendingPurchases.Count,
                    _purchasedItemCount,
                    _startedAt,
                    _completedAt);
            }
        }
    }

    public void Begin(long estimatedGil, TimeSpan estimatedDuration)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(estimatedGil);
        if (estimatedDuration < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(estimatedDuration));

        lock (_sync)
        {
            _startedAt = _timeProvider.GetUtcNow();
            _completedAt = null;
            _estimatedGil = estimatedGil;
            _estimatedDuration = estimatedDuration;
            _actualGil = 0;
            _purchasedItemCount = 0;
            _pendingPurchases.Clear();
        }
    }

    public bool RecordPurchaseRequested(MarketPurchaseRequest request)
    {
        if (request.CatalogId == 0 || request.Quantity <= 0 || request.PricePerUnit < 0 || request.TotalTax < 0)
            return false;

        lock (_sync)
        {
            if (_startedAt is null || _completedAt is not null)
                return false;
            _pendingPurchases.Add(request);
            return true;
        }
    }

    public bool RecordItemPurchased(MarketPurchaseConfirmation confirmation)
    {
        if (confirmation.CatalogId == 0 || confirmation.Quantity <= 0)
            return false;

        lock (_sync)
        {
            if (_startedAt is null || _completedAt is not null)
                return false;

            var index = _pendingPurchases.FindIndex(request =>
                request.CatalogId == confirmation.CatalogId
                && request.Quantity == confirmation.Quantity);
            if (index < 0)
                return false;

            var request = _pendingPurchases[index];
            _pendingPurchases.RemoveAt(index);
            var purchaseTotal = checked((long)request.Quantity * request.PricePerUnit + request.TotalTax);
            _actualGil = checked(_actualGil + purchaseTotal);
            _purchasedItemCount = checked(_purchasedItemCount + request.Quantity);
            return true;
        }
    }

    public void Complete()
    {
        lock (_sync)
        {
            if (_startedAt is not null && _completedAt is null)
                _completedAt = _timeProvider.GetUtcNow();
        }
    }
}

public readonly record struct MarketPurchaseRequest(
    uint CatalogId,
    int Quantity,
    int PricePerUnit,
    int TotalTax);

public readonly record struct MarketPurchaseConfirmation(uint CatalogId, int Quantity);

public readonly record struct OrderExecutionMetricsSnapshot(
    bool IsRunning,
    bool IsCompleted,
    long EstimatedGil,
    TimeSpan EstimatedDuration,
    long ActualGil,
    TimeSpan ActualDuration,
    int PendingPurchaseCount,
    int PurchasedItemCount,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt);
