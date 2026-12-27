using System;
using Ruri.Core.Market;
using Xunit;

namespace Ruri.Tests;

public sealed class OrderExecutionMetricsTests
{
    private static readonly DateTimeOffset Start = new(2026, 8, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void PurchaseRequestDoesNotCountUntilMatchingConfirmation()
    {
        var time = new ManualTimeProvider(Start);
        var metrics = new OrderExecutionMetrics(time);
        metrics.Begin(estimatedGil: 1_000, estimatedDuration: TimeSpan.FromMinutes(5));

        metrics.RecordPurchaseRequested(new MarketPurchaseRequest(100, 2, 450, 45));

        Assert.Equal(0, metrics.Snapshot.ActualGil);
        Assert.Equal(1, metrics.Snapshot.PendingPurchaseCount);
    }

    [Fact]
    public void MatchingConfirmationCommitsPriceAndTaxExactlyOnce()
    {
        var metrics = new OrderExecutionMetrics(new ManualTimeProvider(Start));
        metrics.Begin(1_000, TimeSpan.FromMinutes(5));
        metrics.RecordPurchaseRequested(new MarketPurchaseRequest(100, 2, 450, 45));

        var first = metrics.RecordItemPurchased(new MarketPurchaseConfirmation(100, 2));
        var duplicate = metrics.RecordItemPurchased(new MarketPurchaseConfirmation(100, 2));

        Assert.True(first);
        Assert.False(duplicate);
        Assert.Equal(945, metrics.Snapshot.ActualGil);
        Assert.Equal(2, metrics.Snapshot.PurchasedItemCount);
        Assert.Equal(0, metrics.Snapshot.PendingPurchaseCount);
    }

    [Fact]
    public void MismatchedConfirmationDoesNotCommitPendingPurchase()
    {
        var metrics = new OrderExecutionMetrics(new ManualTimeProvider(Start));
        metrics.Begin(1_000, TimeSpan.FromMinutes(5));
        metrics.RecordPurchaseRequested(new MarketPurchaseRequest(100, 2, 450, 45));

        var committed = metrics.RecordItemPurchased(new MarketPurchaseConfirmation(100, 1));

        Assert.False(committed);
        Assert.Equal(0, metrics.Snapshot.ActualGil);
        Assert.Equal(1, metrics.Snapshot.PendingPurchaseCount);
    }

    [Fact]
    public void CompleteFreezesElapsedTime()
    {
        var time = new ManualTimeProvider(Start);
        var metrics = new OrderExecutionMetrics(time);
        metrics.Begin(1_000, TimeSpan.FromMinutes(5));
        time.Advance(TimeSpan.FromMinutes(2));

        metrics.Complete();
        time.Advance(TimeSpan.FromHours(1));

        Assert.False(metrics.Snapshot.IsRunning);
        Assert.True(metrics.Snapshot.IsCompleted);
        Assert.Equal(TimeSpan.FromMinutes(2), metrics.Snapshot.ActualDuration);
        Assert.Equal(1_000, metrics.Snapshot.EstimatedGil);
        Assert.Equal(TimeSpan.FromMinutes(5), metrics.Snapshot.EstimatedDuration);
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan value) => _now += value;
    }
}
