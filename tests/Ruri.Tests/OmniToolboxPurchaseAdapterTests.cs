using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class OmniToolboxPurchaseAdapterTests
{
    private const string Loading = "Feature.MarketPurchase.Status.Loading";
    private const string RequestFailed = "Feature.MarketPurchase.Status.RequestFailed";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LoadingWithNativeQueryRejection_CancelsOwnOperationAndWaitsForIdleBeforeRecovery(bool asynchronousCancel)
    {
        var inventory = new MutableInventory();
        var observer = NewObserver();
        var snapshot = AvailableSnapshot();
        var attempts = 0;
        var cancelling = false;
        var cancelProbes = 0;
        var bridge = AvailableBridge(() =>
        {
            Assert.False(snapshot.IsBusy);
            if (++attempts == 1)
            {
                observer.RecordResult(43985, 0, MarketRequestObservation.QueryRejected);
                snapshot = snapshot with { IsBusy = true, StatusKey = Loading };
            }
            else
            {
                observer.RecordPurchaseAttempt();
                inventory.Add(43985, 1);
            }
            return true;
        }) with
        {
            ProbeHandler = () =>
            {
                if (cancelling && ++cancelProbes >= (asynchronousCancel ? 3 : 1))
                    snapshot = snapshot with { IsBusy = false, StatusKey = "ready" };
                return snapshot;
            },
            CancelHandler = () => cancelling = true,
        };
        using var adapter = CreateAdapter(bridge, inventory, marketObserver: observer);

        var result = await adapter.ExecutePurchaseAsync(43985, 1, MaterialSourceType.MarketBoard, false, 500)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(2, bridge.Requests.Count);
        Assert.Equal(["op-1"], bridge.CancelledIds);
    }

    [Theory]
    [InlineData("purchase_sent")]
    [InlineData("partial_inventory")]
    [InlineData("no_rejection")]
    [InlineData("wrong_item")]
    [InlineData("world_changed")]
    [InlineData("operation_lost")]
    [InlineData("waiting_purchase")]
    public async Task UncertainLoadingPurchase_IsNotRetried(string cause)
    {
        var inventory = new MutableInventory();
        var observer = NewObserver();
        var snapshot = AvailableSnapshot();
        var bridge = AvailableBridge(() =>
        {
            if (cause != "no_rejection")
                observer.RecordResult(cause == "wrong_item" ? 456u : 123u, 0, MarketRequestObservation.QueryRejected);
            if (cause == "purchase_sent") observer.RecordPurchaseAttempt();
            if (cause == "partial_inventory") inventory.Add(123, 1);
            if (cause == "world_changed") observer.SetContext(2);
            snapshot = snapshot with
            {
                IsBusy = true,
                StatusKey = cause == "waiting_purchase" ? "Feature.MarketPurchase.Status.WaitingPurchase" : Loading,
            };
            return true;
        }) with { ProbeHandler = () => snapshot, LoseOperations = cause == "operation_lost" };
        using var adapter = CreateAdapter(bridge, inventory, marketObserver: observer);

        var result = await adapter.ExecutePurchaseAsync(123, 2, MaterialSourceType.MarketBoard, false, 500);

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Single(bridge.Requests);
        // A still-running request we own is stopped; a request Omni no longer knows is not.
        Assert.Equal(cause == "operation_lost" ? 0 : 1, bridge.CancelCount);
    }

    [Fact]
    public async Task RepeatedLoadingRejections_AreLimitedToTwoRetries()
    {
        var observer = NewObserver();
        var snapshot = AvailableSnapshot();
        var bridge = AvailableBridge(() =>
        {
            observer.RecordResult(123, 0, MarketRequestObservation.QueryRejected);
            snapshot = snapshot with { IsBusy = true, StatusKey = Loading };
            return true;
        }) with
        {
            ProbeHandler = () => snapshot,
            CancelHandler = () => snapshot = snapshot with { IsBusy = false, StatusKey = "ready" },
        };
        using var adapter = CreateAdapter(bridge, marketObserver: observer);

        var result = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Equal(3, bridge.Requests.Count);
        Assert.Contains("QueryRetries=2", result.Detail);
    }

    [Fact]
    public async Task PurchaseSentWhileCancellationSettles_PreventsLoadingRecovery()
    {
        var observer = NewObserver();
        var snapshot = AvailableSnapshot();
        var bridge = AvailableBridge(() =>
        {
            observer.RecordResult(123, 0, MarketRequestObservation.QueryRejected);
            snapshot = snapshot with { IsBusy = true, StatusKey = Loading };
            return true;
        }) with
        {
            ProbeHandler = () => snapshot,
            CancelHandler = () =>
            {
                observer.RecordPurchaseAttempt();
                snapshot = snapshot with { IsBusy = false, StatusKey = "ready" };
            },
        };
        using var adapter = CreateAdapter(bridge, marketObserver: observer);

        var result = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500);

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Single(bridge.Requests);
        Assert.Equal(1, bridge.CancelCount);
    }

    [Fact]
    public async Task LoadingDoesNotBecomeIdleAfterCancel_IsNotRetriedOrCancelledTwice()
    {
        var observer = NewObserver();
        var snapshot = AvailableSnapshot();
        var bridge = AvailableBridge(() =>
        {
            observer.RecordResult(123, 0, MarketRequestObservation.QueryRejected);
            snapshot = snapshot with { IsBusy = true, StatusKey = Loading };
            return true;
        }) with { ProbeHandler = () => snapshot, CancelKeepsRunning = true };
        using var adapter = CreateAdapter(bridge, marketObserver: observer,
            providerSettleTimeout: TimeSpan.FromMilliseconds(20));

        var result = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Single(bridge.Requests);
        Assert.Equal(1, bridge.CancelCount);
    }

    [Fact]
    public async Task StopCancelsExactlyTheAcceptedOperation_AndNotALaterRun()
    {
        var inventory = new MutableInventory();
        var snapshot = AvailableSnapshot();
        var firstDispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var bridge = AvailableBridge(() =>
        {
            if (++attempts == 1)
            {
                snapshot = snapshot with { IsBusy = true, StatusKey = Loading };
                firstDispatched.TrySetResult();
            }
            else
            {
                inventory.Add(456, 1);
            }
            return true;
        }) with
        {
            ProbeHandler = () => snapshot,
            CancelHandler = () => snapshot = snapshot with { IsBusy = false, StatusKey = "ready" },
        };
        using var adapter = CreateAdapter(bridge, inventory, noProgressTimeout: TimeSpan.FromMilliseconds(800));
        var first = adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500);
        await firstDispatched.Task.WaitAsync(TimeSpan.FromSeconds(1));

        var stopped = await adapter.StopAsync();
        Assert.Equal(ExternalRunDisposition.Indeterminate, stopped.Disposition);
        Assert.Equal(ExternalRunDisposition.Indeterminate,
            (await first.WaitAsync(TimeSpan.FromSeconds(1))).Disposition);

        var second = await adapter.ExecutePurchaseAsync(456, 1, MaterialSourceType.MarketBoard, false, 500)
            .WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(ExternalRunDisposition.Completed, second.Disposition);
        Assert.Equal(["op-1"], bridge.CancelledIds);
    }

    [Fact]
    public async Task ConfirmedQueryRejection_BacksOffThenRecoversWithoutChangingPriceQuantityOrQuality()
    {
        var inventory = new MutableInventory();
        var observer = NewObserver();
        var attempts = 0;
        var bridge = AvailableBridge(() =>
        {
            if (++attempts == 1) observer.RecordResult(36097, 0, MarketRequestObservation.QueryRejected);
            else { observer.RecordPurchaseAttempt(); inventory.Add(36097, 1); }
            return true;
        }) with { ProbeHandler = () => AvailableSnapshot() with
            { StatusKey = attempts == 1 ? RequestFailed : "ready" } };
        using var adapter = CreateAdapter(bridge, inventory, marketObserver: observer);

        var result = await adapter.ExecutePurchaseAsync(36097, 1, MaterialSourceType.MarketBoard, false, 12345);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(2, bridge.Requests.Count);
        Assert.All(bridge.Requests, request => Assert.Equal((36097u, (bool?)false, 1u, 12345), request));
        // Omni already ended the failed request, so there is nothing to cancel.
        Assert.Equal(0, bridge.CancelCount);
    }

    [Fact]
    public async Task RepeatedQueryRejections_AreLimitedToTwoRetries()
    {
        var observer = NewObserver();
        var attempts = 0;
        var bridge = AvailableBridge(() =>
        {
            attempts++;
            observer.RecordResult(123, 0, MarketRequestObservation.QueryRejected);
            return true;
        }) with { ProbeHandler = () => AvailableSnapshot() with
            { StatusKey = attempts > 0 ? RequestFailed : "ready" } };
        using var adapter = CreateAdapter(bridge, marketObserver: observer);

        var result = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Equal(3, bridge.Requests.Count);
        Assert.Contains("QueryRetries=2", result.Detail);
    }

    [Theory]
    [InlineData("wrong_item")]
    [InlineData("unknown_error")]
    public async Task OmniConfirmedQueryFailure_RetriesDespiteBackgroundQueriesFromOtherPlugins(string cause)
    {
        // Another plugin's rejected query can be the latest observed result. Omni's own Failed
        // verdict plus "no purchase packet, inventory unchanged" is enough to back off and retry.
        var inventory = new MutableInventory();
        var observer = NewObserver();
        var attempts = 0;
        var bridge = AvailableBridge(() =>
        {
            if (++attempts == 1)
                observer.RecordResult(cause == "wrong_item" ? 456u : 123u, 0,
                    cause == "unknown_error" ? 1 : MarketRequestObservation.QueryRejected);
            else
                inventory.Add(123, 1);
            return true;
        }) with { ProbeHandler = () => AvailableSnapshot() with { StatusKey = attempts == 1 ? RequestFailed : "ready" } };
        using var adapter = CreateAdapter(bridge, inventory, marketObserver: observer);

        var result = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(2, bridge.Requests.Count);
    }

    [Theory]
    [InlineData("purchase_sent")]
    [InlineData("partial_inventory")]
    [InlineData("other_quality_inventory")]
    [InlineData("stale_rejection")]
    [InlineData("observer_unavailable")]
    [InlineData("world_changed")]
    [InlineData("operation_lost")]
    public async Task UncertainQueryFailure_IsNeverRetried(string cause)
    {
        var inventory = new MutableInventory();
        var observer = NewObserver();
        observer.RecordResult(123, 0, MarketRequestObservation.QueryRejected);
        var snapshot = AvailableSnapshot();
        var bridge = AvailableBridge(() =>
        {
            if (cause != "stale_rejection")
                observer.RecordResult(cause == "wrong_item" ? 456u : 123u, 0,
                    cause == "unknown_error" ? 1 : MarketRequestObservation.QueryRejected);
            switch (cause)
            {
                case "purchase_sent": observer.RecordPurchaseAttempt(); break;
                case "partial_inventory": inventory.Add(123, 1); break;
                case "other_quality_inventory": inventory.Add(123, 1, 1); break;
                case "observer_unavailable": observer.SetAvailable(false); break;
                case "world_changed": observer.SetContext(2); break;
            }
            snapshot = snapshot with { StatusKey = RequestFailed };
            return true;
        }) with { ProbeHandler = () => snapshot, LoseOperations = cause == "operation_lost" };
        using var adapter = CreateAdapter(bridge, inventory, marketObserver: observer);

        var result = await adapter.ExecutePurchaseAsync(123, 2, MaterialSourceType.MarketBoard, false, 500);

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Single(bridge.Requests);
        Assert.Equal(0, bridge.CancelCount);
    }

    [Theory]
    [InlineData("purchase_sent")]
    [InlineData("inventory_arrived")]
    [InlineData("provider_busy")]
    [InlineData("world_changed")]
    [InlineData("stop")]
    public async Task ChangeDuringRecoveryBackoff_InvalidatesRetry(string change)
    {
        var inventory = new MutableInventory();
        var observer = NewObserver();
        var snapshot = AvailableSnapshot();
        var backingOff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = AvailableBridge(() =>
        {
            observer.RecordResult(123, 0, MarketRequestObservation.QueryRejected);
            snapshot = snapshot with { StatusKey = RequestFailed };
            return true;
        }) with { ProbeHandler = () => snapshot };
        var log = new CallbackPluginLog(message =>
        {
            if (message.Contains("已确认查询被拒绝", StringComparison.Ordinal))
                backingOff.TrySetResult();
        });
        using var adapter = CreateAdapter(bridge, inventory, marketObserver: observer,
            marketRecoveryBackoff: TimeSpan.FromMilliseconds(400), log: log);
        var run = adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500);
        await backingOff.Task.WaitAsync(TimeSpan.FromSeconds(2));
        switch (change)
        {
            case "purchase_sent": observer.RecordPurchaseAttempt(); break;
            case "inventory_arrived": inventory.Add(123, 1); break;
            case "provider_busy": snapshot = snapshot with { IsBusy = true }; break;
            case "world_changed": observer.SetContext(2); break;
            case "stop": await adapter.StopAsync(); break;
        }
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(bridge.Requests);
        Assert.Equal(0, bridge.CancelCount); // The failed request already ended; nothing foreign is cancelled.
        Assert.Equal(change == "inventory_arrived" ? ExternalRunDisposition.Completed : ExternalRunDisposition.Indeterminate,
            result.Disposition);
    }

    [Fact]
    public async Task BackgroundRejectionsDuringCooldown_DelayEvenTheFirstPurchaseUntilQuiet()
    {
        var inventory = new MutableInventory();
        var state = NewObserver();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var lastActivity = started;
        var observer = new CallbackObserver(() =>
        {
            if (System.Diagnostics.Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(80))
            {
                state.RecordResult(456, 0, MarketRequestObservation.QueryRejected);
                lastActivity = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            return state.Read();
        });
        var bridge = AvailableBridge(() =>
        {
            Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(lastActivity) >= TimeSpan.FromMilliseconds(25));
            inventory.Add(123, 1);
            return true;
        });
        using var adapter = CreateAdapter(bridge, inventory, marketObserver: observer,
            marketRejectionInterval: TimeSpan.FromMilliseconds(30));

        var result = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500);
        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Single(bridge.Requests);
    }

    [Fact]
    public async Task ContinuousBackgroundRejections_TimeOutWithoutSendingOrCancellingAnyPurchase()
    {
        var state = NewObserver();
        var observer = new CallbackObserver(() =>
        {
            state.RecordResult(456, 0, MarketRequestObservation.QueryRejected);
            return state.Read();
        });
        var bridge = AvailableBridge();
        using var adapter = CreateAdapter(bridge, marketObserver: observer,
            marketQuietTimeout: TimeSpan.FromMilliseconds(30));
        var result = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500);
        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(PurchaseFailureKind.Busy, result.PurchaseFailure);
        Assert.Contains("ItemId=456", result.Detail); // Names the item the other source keeps querying.
        Assert.Empty(bridge.Requests);
        Assert.Equal(0, bridge.CancelCount);
    }

    [Fact]
    public async Task ContinuousBackgroundRejections_SilenceTheNoisySourceThenBuy()
    {
        var inventory = new MutableInventory();
        var state = NewObserver();
        var silencer = new FakeSilencer();
        var observer = new CallbackObserver(() =>
        {
            if (!silencer.Silenced)
                state.RecordResult(44139, 0, MarketRequestObservation.QueryRejected);
            return state.Read();
        });
        var bridge = AvailableBridge(() => { inventory.Add(123, 1); return true; });
        using var adapter = CreateAdapter(bridge, inventory, marketObserver: observer,
            marketQuietTimeout: TimeSpan.FromMilliseconds(60), marketNoiseSilencer: silencer);

        var result = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(1, silencer.SilenceCalls);
        Assert.Single(bridge.Requests);
        adapter.Dispose();
        Assert.Equal(1, silencer.RestoreCalls);
    }

    private sealed class FakeSilencer : IMarketQueryNoiseSilencer
    {
        public bool Silenced { get; private set; }
        public int SilenceCalls { get; private set; }
        public int RestoreCalls { get; private set; }

        public string? TrySilence()
        {
            SilenceCalls++;
            Silenced = true;
            return "已临时关闭 DailyRoutines 模块 AutoRefreshMarketSearchResult";
        }

        public void Restore()
        {
            RestoreCalls++;
            Silenced = false;
        }
    }

    [Fact]
    public async Task StopDuringBackgroundQuietWait_DoesNotSendOrCancelPurchase()
    {
        var state = NewObserver();
        state.RecordResult(456, 0, MarketRequestObservation.QueryRejected);
        var bridge = AvailableBridge();
        using var adapter = CreateAdapter(bridge, marketObserver: state,
            marketRejectionInterval: TimeSpan.FromSeconds(5));
        var run = adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500);
        Assert.False(run.IsCompleted);
        await adapter.StopAsync();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(ExternalRunDisposition.Cancelled, result.Disposition);
        Assert.Empty(bridge.Requests);
        Assert.Equal(0, bridge.CancelCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task MarketQueryFailure_StopsPromptlyWithoutRetryOrNoListingsFallback(int partialQuantity)
    {
        var inventory = new MutableInventory();
        var snapshot = AvailableSnapshot();
        var bridge = AvailableBridge(() =>
        {
            inventory.Add(36079, partialQuantity, partialQuantity);
            snapshot = snapshot with { IsBusy = false, StatusKey = RequestFailed };
            return true;
        }) with { ProbeHandler = () => snapshot };
        using var adapter = CreateAdapter(bridge, inventory, noProgressTimeout: TimeSpan.FromSeconds(1));

        var result = await adapter.ExecutePurchaseAsync(36079, 2, MaterialSourceType.MarketBoard, true, 0)
            .WaitAsync(TimeSpan.FromMilliseconds(500));

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.NotEqual(PurchaseFailureKind.NoListings, result.PurchaseFailure);
        Assert.Contains("市场查询失败", result.Detail);
        Assert.Contains("RequestFailed", result.Detail);
        Assert.Contains($"ObservedIncrease={partialQuantity}", result.Detail);
        Assert.Single(bridge.Requests);
        Assert.Equal(0, bridge.CancelCount);
    }

    [Fact]
    public async Task MarketTerminalStatus_InventoryArrivingDuringProbeWinsOverFailure()
    {
        var inventory = new MutableInventory();
        var requested = false;
        var probes = 0;
        var bridge = AvailableBridge(() => { requested = true; return true; }) with
        {
            ProbeHandler = () =>
            {
                if (!requested) return AvailableSnapshot();
                if (++probes == 2) inventory.Add(36079, 1, 1);
                return AvailableSnapshot() with { StatusKey = RequestFailed };
            },
        };
        using var adapter = CreateAdapter(bridge, inventory, noProgressTimeout: TimeSpan.FromSeconds(1));

        var result = await adapter.ExecutePurchaseAsync(36079, 1, MaterialSourceType.MarketBoard, true, 0);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Single(bridge.Requests);
        Assert.Equal(0, bridge.CancelCount);
    }

    [Fact]
    public async Task MarketNoListingsAfterPartialFill_DoesNotReleaseAcquisitionFallback()
    {
        var inventory = new MutableInventory();
        var requested = false;
        var bridge = AvailableBridge(() =>
        {
            inventory.Add(36079, 1, 1);
            requested = true;
            return true;
        }) with { ProbeHandler = () => AvailableSnapshot() with
            { StatusKey = requested ? "Feature.MarketPurchase.Status.NoListings" : "ready" } };
        using var adapter = CreateAdapter(bridge, inventory);

        var result = await adapter.ExecutePurchaseAsync(36079, 2, MaterialSourceType.MarketBoard, true, 0);

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.NotEqual(PurchaseFailureKind.NoListings, result.PurchaseFailure);
        Assert.Single(bridge.Requests);
    }

    [Fact]
    public async Task ConsecutiveMarketPurchases_WaitAfterProviderIdleThenDispatchOnce()
    {
        var inventory = new MutableInventory();
        var bridge = AvailableBridge(() => { inventory.Add(123, 1); return true; });
        var interval = TimeSpan.FromMilliseconds(100);
        using var adapter = CreateAdapter(bridge, inventory, marketRequestInterval: interval);
        var first = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 0);
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        var second = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 0);

        Assert.Equal(ExternalRunDisposition.Completed, first.Disposition);
        Assert.Equal(ExternalRunDisposition.Completed, second.Disposition);
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(startedAt) >= TimeSpan.FromMilliseconds(80));
        Assert.Equal(2, bridge.Requests.Count);
        Assert.Equal(0, bridge.CancelCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopDuringMarketCooldown_DoesNotSendOrCancelAnotherProviderRequest(bool stopViaAdapter)
    {
        var inventory = new MutableInventory();
        var bridge = AvailableBridge(() => { inventory.Add(123, 1); return true; });
        using var adapter = CreateAdapter(bridge, inventory, marketRequestInterval: TimeSpan.FromSeconds(3));
        await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 0);
        using var cancellation = new CancellationTokenSource();
        var run = adapter.ExecutePurchaseAsync(456, 1, MaterialSourceType.MarketBoard, false, 0, cancellation.Token);
        Assert.False(run.IsCompleted);
        if (stopViaAdapter)
            Assert.Equal(ExternalRunDisposition.Cancelled, (await adapter.StopAsync()).Disposition);
        else
            cancellation.Cancel();

        var result = await run.WaitAsync(TimeSpan.FromMilliseconds(500));
        Assert.Equal(ExternalRunDisposition.Cancelled, result.Disposition);
        Assert.Single(bridge.Requests);
        Assert.Equal(0, bridge.CancelCount);
    }

    [Fact]
    public async Task ProviderStartedDuringCooldown_IsNotOverwrittenOrCancelled()
    {
        var inventory = new MutableInventory();
        var busy = false;
        var bridge = AvailableBridge(() => { inventory.Add(123, 1); return true; }) with
        { ProbeHandler = () => AvailableSnapshot() with { IsBusy = busy } };
        using var adapter = CreateAdapter(bridge, inventory, marketRequestInterval: TimeSpan.FromMilliseconds(100));
        await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 0);
        var run = adapter.ExecutePurchaseAsync(456, 1, MaterialSourceType.MarketBoard, false, 0);
        busy = true;

        var result = await run;
        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(PurchaseFailureKind.Busy, result.PurchaseFailure);
        Assert.Single(bridge.Requests);
        Assert.Equal(0, bridge.CancelCount);
    }

    [Fact]
    public async Task ThrowingPurchaseInvocation_IsUncertainAndNeverRetried()
    {
        var bridge = AvailableBridge(() => throw new InvalidOperationException("accepted then failed"));
        using var adapter = CreateAdapter(bridge);
        var result = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 0);
        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Single(bridge.Requests);
        Assert.Equal(0, bridge.CancelCount); // No operation ID was returned, so none can be cancelled.
    }

    [Fact]
    public async Task BusyProviderWithOldFailureKey_IsAllowedToFinishCurrentPurchase()
    {
        var inventory = new MutableInventory();
        var requested = false;
        var probes = 0;
        var bridge = AvailableBridge(() => { requested = true; return true; }) with
        {
            ProbeHandler = () =>
            {
                if (!requested) return AvailableSnapshot();
                if (++probes == 4) inventory.Add(36079, 1, 1);
                return AvailableSnapshot() with { IsBusy = probes < 4, StatusKey = RequestFailed };
            },
        };
        using var adapter = CreateAdapter(bridge, inventory, noProgressTimeout: TimeSpan.FromSeconds(1));
        var result = await adapter.ExecutePurchaseAsync(36079, 1, MaterialSourceType.MarketBoard, true, 0);
        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Single(bridge.Requests);
        Assert.Equal(0, bridge.CancelCount);
    }

    [Fact]
    public async Task QueryFailure_StillAppliesCooldownBeforeNextExplicitRequest()
    {
        var snapshot = AvailableSnapshot();
        var bridge = AvailableBridge(() =>
        {
            snapshot = snapshot with { StatusKey = RequestFailed };
            return true;
        }) with { ProbeHandler = () => snapshot };
        using var adapter = CreateAdapter(bridge, marketRequestInterval: TimeSpan.FromMilliseconds(100),
            noProgressTimeout: TimeSpan.FromSeconds(1));
        await adapter.ExecutePurchaseAsync(36079, 1, MaterialSourceType.MarketBoard, true, 0);
        var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        await adapter.ExecutePurchaseAsync(36079, 1, MaterialSourceType.MarketBoard, true, 0);

        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(startedAt) >= TimeSpan.FromMilliseconds(30));
        Assert.Equal(2, bridge.Requests.Count);
        Assert.Equal(0, bridge.CancelCount);
    }

    [Fact]
    public async Task MarketCooldown_DoesNotDelayNpcPurchases()
    {
        var inventory = new MutableInventory();
        var market = AvailableBridge(() => { inventory.Add(123, 1); return true; });
        var npc = AvailableNpcBridge(() => { inventory.Add(456, 1); return true; });
        using var adapter = new OmniToolboxPurchaseAdapter(
            new FakePluginInterface(), new FakeFramework(), inventory,
            new NullPluginLog(), market, npc, marketRequestInterval: TimeSpan.FromSeconds(3));
        await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 0);

        var result = await adapter.ExecutePurchaseAsync(456, 1, MaterialSourceType.Vendor, false, 0)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Single(npc.Requests);
    }

    [Fact]
    public async Task ExecutePurchase_MarketBoard_StartsIpcPurchaseAndConfirmsInventory()
    {
        var inventory = new MutableInventory();
        var bridge = AvailableBridge(() =>
        {
            inventory.Add(123, total: 5);
            return true;
        });
        using var adapter = CreateAdapter(bridge, inventory);

        var result = await adapter.ExecutePurchaseAsync(123, 5, MaterialSourceType.MarketBoard, isHq: false, maxUnitPrice: 1000);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal((123u, (bool?)false, 5u, 1000), Assert.Single(bridge.Requests));
        Assert.Equal(0, bridge.CancelCount);
    }

    [Fact]
    public async Task ExecutePurchase_MarketBoardUnavailable_ExplainsTheOmniProblem()
    {
        var bridge = AvailableBridge() with
        {
            Snapshot = OmniMarketPurchaseSnapshot.Unavailable(
                "Omni 模块 VoidMarketBoard 未启用，请在 Omni Toolbox 中开启", "1.1.7.4", pluginLoaded: true, isCompatible: true),
        };
        using var adapter = CreateAdapter(bridge);

        var result = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 100);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(PurchaseFailureKind.ProviderUnavailable, result.PurchaseFailure);
        Assert.Contains("VoidMarketBoard 未启用", result.Detail);
        Assert.Empty(bridge.Requests);
    }

    [Fact]
    public async Task ProbeBySource_ChecksTheOmniModuleThatServesTheSource()
    {
        var marketBridge = AvailableBridge() with
        {
            Snapshot = OmniMarketPurchaseSnapshot.Unavailable(
                "Omni 模块 VoidMarketBoard 未启用，请在 Omni Toolbox 中开启", "1.1.8.1", pluginLoaded: true, isCompatible: true),
        };
        var npcBridge = AvailableNpcBridge();
        using var adapter = new OmniToolboxPurchaseAdapter(
            new FakePluginInterface(),
            new FakeFramework(),
            new MutableInventory(),
            new NullPluginLog(),
            marketBridge,
            npcBridge);

        var vendor = await adapter.ProbeAsync(MaterialSourceType.Vendor);
        var market = await adapter.ProbeAsync(MaterialSourceType.MarketBoard);

        Assert.True(vendor.IsAvailable);
        Assert.False(market.IsAvailable);
        Assert.Contains("VoidMarketBoard 未启用", market.Detail);

        npcBridge = AvailableNpcBridge() with
        {
            Snapshot = OmniNpcPurchaseSnapshot.Unavailable("NPC 商店模块未启用", "1.1.8.1", pluginLoaded: true, isCompatible: true),
        };
        using var npcOff = new OmniToolboxPurchaseAdapter(
            new FakePluginInterface(),
            new FakeFramework(),
            new MutableInventory(),
            new NullPluginLog(),
            AvailableBridge(),
            npcBridge);

        Assert.False((await npcOff.ProbeAsync(MaterialSourceType.Vendor)).IsAvailable);
        Assert.True((await npcOff.ProbeAsync(MaterialSourceType.MarketBoard)).IsAvailable);
    }

    [Fact]
    public async Task ExecutePurchase_VendorWithoutEnoughGil_IsRejectedBeforeDispatch()
    {
        var inventory = new MutableInventory();
        inventory.Add(1, total: 50);
        var npcBridge = AvailableNpcBridge();
        using var adapter = CreateNpcAdapter(npcBridge, inventory, GilCatalog(456, price: 30));

        var result = await adapter.ExecutePurchaseAsync(456, 2, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(PurchaseFailureKind.Currency, result.PurchaseFailure);
        Assert.Contains("60", result.Detail);
        Assert.Empty(npcBridge.Requests);
    }

    [Fact]
    public async Task ExecutePurchase_VendorWithEnoughGilOrUnknownItem_Dispatches()
    {
        var inventory = new MutableInventory();
        inventory.Add(1, total: 60);
        var npcBridge = AvailableNpcBridge(() =>
        {
            inventory.Add(456, total: 2);
            inventory.Add(789, total: 1);
            return true;
        });
        using var adapter = CreateNpcAdapter(npcBridge, inventory, GilCatalog(456, price: 30));

        var known = await adapter.ExecutePurchaseAsync(456, 2, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);
        var unknown = await adapter.ExecutePurchaseAsync(789, 1, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Completed, known.Disposition);
        Assert.Equal(ExternalRunDisposition.Completed, unknown.Disposition);
        Assert.Equal(2, npcBridge.Requests.Count);
    }

    private static Ruri.Core.Catalog.VendorCatalog GilCatalog(uint itemId, uint price)
        => new([new Ruri.Core.Catalog.VendorOffer { ItemId = itemId, NpcId = 1_000_001, Cost = price }]);

    private const string AutoPathUnavailable = "Feature.NpcShopPurchase.Status.AutoPathUnavailable";

    [Fact]
    public async Task ExecutePurchase_VendorUnreachable_NamesAnotherVendorAndStillChecksGil()
    {
        // Own npc and item ids: unreachable vendors are remembered for the session.
        var catalog = new Ruri.Core.Catalog.VendorCatalog([
            new Ruri.Core.Catalog.VendorOffer { ItemId = 46001, NpcId = 1_460_001, Cost = 10 },
            new Ruri.Core.Catalog.VendorOffer { ItemId = 46001, NpcId = 1_460_002, Cost = 11 },
            // Cheap exchange the currency check must not fall back to.
            new Ruri.Core.Catalog.VendorOffer
            {
                ItemId = 46001, NpcId = 1_460_003, Cost = 1, CostItemId = 46002, Currency = Ruri.Core.Catalog.VendorCurrencyKind.Item,
            },
        ]);
        var inventory = new MutableInventory();
        inventory.Add(1, total: 1000);
        inventory.Add(46002, total: 50);
        var npcBridge = AvailableNpcBridge() with
        {
            OperationHandler = id => new OmniOperationSnapshot(id, OmniOperationState.Failed, AutoPathUnavailable, true),
        };
        using var adapter = CreateNpcAdapter(npcBridge, inventory, catalog);

        var result = await adapter.ExecutePurchaseAsync(46001, 2, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal([0u, 1_460_002u], npcBridge.Requests.Select(static r => r.VendorId));

        // Every gil vendor is unreachable now: the gil check still applies.
        var poor = await adapter.ExecutePurchaseAsync(46001, 1000, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);
        Assert.Equal(ExternalRunDisposition.Rejected, poor.Disposition);
        Assert.Contains("金币", poor.Detail);
        Assert.Equal(2, npcBridge.Requests.Count);
    }

    [Fact]
    public async Task ExecutePurchase_VendorUnreachableAfterSomeArrived_IsNotBoughtAgain()
    {
        var catalog = new Ruri.Core.Catalog.VendorCatalog([
            new Ruri.Core.Catalog.VendorOffer { ItemId = 46011, NpcId = 1_460_011, Cost = 10 },
            new Ruri.Core.Catalog.VendorOffer { ItemId = 46011, NpcId = 1_460_012, Cost = 11 },
        ]);
        var inventory = new MutableInventory();
        inventory.Add(1, total: 1000);
        var npcBridge = AvailableNpcBridge(() =>
        {
            inventory.Add(46011, total: 1);
            return true;
        }) with
        {
            OperationHandler = id => new OmniOperationSnapshot(id, OmniOperationState.Failed, AutoPathUnavailable, true),
        };
        using var adapter = CreateNpcAdapter(npcBridge, inventory, catalog);

        var result = await adapter.ExecutePurchaseAsync(46011, 2, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Single(npcBridge.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecutePurchase_Vendor_WalksOnlyAfterTheZoneWasReached(bool reached)
    {
        var catalog = new Ruri.Core.Catalog.VendorCatalog([
            new Ruri.Core.Catalog.VendorOffer { ItemId = 46021, NpcId = 1_460_021, Cost = 10, TerritoryName = "神拳痕", MapX = 9, MapY = 8 },
        ]);
        var inventory = new MutableInventory();
        inventory.Add(1, total: 1000);
        var npcBridge = AvailableNpcBridge(() =>
        {
            inventory.Add(46021, total: 1);
            return true;
        });
        var walks = new List<(uint Npc, uint Territory, string Zone)>();
        using var adapter = CreateNpcAdapter(npcBridge, inventory, catalog,
            ensureInTerritory: (_, _, _, _, _) => Task.FromResult(reached),
            walkToNpc: (npc, territory, zone, _, _, _) =>
            {
                walks.Add((npc, territory, zone));
                return Task.FromResult(true);
            });

        var result = await adapter.ExecutePurchaseAsync(46021, 1, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(reached ? 1 : 0, walks.Count);
        if (reached)
            Assert.Equal((1_460_021u, 0u, "神拳痕"), walks[0]);
    }

    [Fact]
    public async Task ExecutePurchase_Vendor_StartsNpcShopPurchaseWithAutomaticVendor()
    {
        var inventory = new MutableInventory();
        var npcBridge = AvailableNpcBridge(() =>
        {
            inventory.Add(456, total: 2);
            return true;
        });
        using var adapter = CreateNpcAdapter(npcBridge, inventory);

        var result = await adapter.ExecutePurchaseAsync(456, 2, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal((456u, 2u, 0u), Assert.Single(npcBridge.Requests));
    }

    [Fact]
    public async Task ExecutePurchase_Vendor_AllowsTravelBeforeInventoryChanges()
    {
        var inventory = new MutableInventory();
        var snapshot = AvailableNpcSnapshot();
        var inventoryUpdate = Task.CompletedTask;
        var npcBridge = AvailableNpcBridge(() =>
        {
            snapshot = snapshot with { IsBusy = true, StatusKey = "travelling" };
            inventoryUpdate = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(40));
                inventory.Add(456, total: 2);
                snapshot = snapshot with { IsBusy = false, StatusKey = "ready" };
            });
            return true;
        }) with { ProbeHandler = () => snapshot };
        using var adapter = CreateNpcAdapter(npcBridge, inventory);

        var result = await adapter.ExecutePurchaseAsync(456, 2, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);
        await inventoryUpdate;

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(0, npcBridge.CancelCount);
    }

    [Fact]
    public async Task ExecutePurchase_VendorFailedWithoutInventory_IsRejected()
    {
        var npcBridge = AvailableNpcBridge() with
        {
            OperationHandler = id => new OmniOperationSnapshot(id, OmniOperationState.Failed, "VendorUnavailable", true),
        };
        using var adapter = CreateNpcAdapter(npcBridge, new MutableInventory());

        var result = await adapter.ExecutePurchaseAsync(456, 2, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("VendorUnavailable", result.Detail);
        Assert.Equal(0, npcBridge.CancelCount);
    }

    [Fact]
    public async Task ExecutePurchase_VendorUnconfirmed_IsIndeterminate()
    {
        var npcBridge = AvailableNpcBridge() with
        {
            OperationHandler = id => new OmniOperationSnapshot(id, OmniOperationState.Unconfirmed),
        };
        using var adapter = CreateNpcAdapter(npcBridge, new MutableInventory());

        var result = await adapter.ExecutePurchaseAsync(456, 2, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
    }

    [Fact]
    public async Task ExecutePurchase_VendorWithoutNpcIpc_IsRejectedWithoutDispatch()
    {
        var npcBridge = AvailableNpcBridge() with
        {
            Snapshot = OmniNpcPurchaseSnapshot.Unavailable("Omni Toolbox 1.1.7.0 已加载，但没有提供官方 IPC 接口"),
        };
        using var adapter = CreateNpcAdapter(npcBridge, new MutableInventory());

        var result = await adapter.ExecutePurchaseAsync(456, 2, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("官方 IPC", result.Detail);
        Assert.Empty(npcBridge.Requests);
    }

    [Fact]
    public async Task ExecutePurchase_RedMaggots_UsesPinnedTuliyollalVendor()
    {
        var inventory = new MutableInventory();
        inventory.Add(41785, total: 35);
        var npcBridge = AvailableNpcBridge(() =>
        {
            inventory.Add(43858, total: 7);
            return true;
        });
        using var adapter = CreateNpcAdapter(npcBridge, inventory);

        var result = await adapter.ExecutePurchaseAsync(43858, 7, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal((43858u, 7u, 1048386u), Assert.Single(npcBridge.Requests));
    }

    [Fact]
    public async Task ExecutePurchase_RedMaggots_RejectsBeforeTravelWhenOrangeScripIsShort()
    {
        var inventory = new MutableInventory();
        inventory.Add(41785, total: 20);
        var npcBridge = AvailableNpcBridge();
        using var adapter = CreateNpcAdapter(npcBridge, inventory);

        var result = await adapter.ExecutePurchaseAsync(43858, 7, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(PurchaseFailureKind.Currency, result.PurchaseFailure);
        Assert.Contains("35", result.Detail, StringComparison.Ordinal);
        Assert.Contains("20", result.Detail, StringComparison.Ordinal);
        Assert.Empty(npcBridge.Requests);
    }

    [Fact]
    public async Task ExecutePurchase_VendorRuntimeBusy_IsRejectedWithoutDispatch()
    {
        var npcBridge = AvailableNpcBridge() with
        {
            Snapshot = AvailableNpcSnapshot() with { IsBusy = true, StatusKey = "travelling" },
        };
        using var adapter = CreateNpcAdapter(npcBridge, new MutableInventory());

        var result = await adapter.ExecutePurchaseAsync(456, 2, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("busy", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(npcBridge.Requests);
    }

    [Fact]
    public async Task ExecutePurchase_MarketBoardWithZeroPrice_UsesUnboundedCeiling()
    {
        var inventory = new MutableInventory();
        var bridge = AvailableBridge(() =>
        {
            inventory.Add(123, total: 1);
            return true;
        });
        using var adapter = CreateAdapter(bridge, inventory);

        var result = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, isHq: false, maxUnitPrice: 0);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal((123u, (bool?)false, 1u, int.MaxValue), Assert.Single(bridge.Requests));
    }

    [Fact]
    public async Task ExecutePurchase_MarketBoardWithNoInventoryProgress_FailsFastWithDiagnostics()
    {
        var bridge = AvailableBridge();
        using var adapter = CreateAdapter(bridge, noProgressTimeout: TimeSpan.FromMilliseconds(5));

        var result = await adapter.ExecutePurchaseAsync(49212, 2, MaterialSourceType.MarketBoard, isHq: false, maxUnitPrice: 100);

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Contains("背包没有增加", result.Detail, StringComparison.Ordinal);
        Assert.Contains("BaselineTotal=0", result.Detail, StringComparison.Ordinal);
        Assert.Contains("BaselineHq=0", result.Detail, StringComparison.Ordinal);
        Assert.Equal((49212u, (bool?)false, 2u, 100), Assert.Single(bridge.Requests));
    }

    [Fact]
    public async Task ExecutePurchase_SucceededButInventoryShort_IsIndeterminateAfterSettleWindow()
    {
        var bridge = AvailableBridge();
        using var adapter = CreateAdapter(bridge, noProgressTimeout: TimeSpan.FromSeconds(1),
            providerSettleTimeout: TimeSpan.FromMilliseconds(30));

        var result = await adapter.ExecutePurchaseAsync(49212, 2, MaterialSourceType.MarketBoard, false, 100)
            .WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Contains("已完成", result.Detail);
        Assert.Contains("0/2", result.Detail);
        Assert.Equal(0, bridge.CancelCount);
    }

    [Fact]
    public async Task ExecutePurchase_AreaFlagFalse_DefersToProviderRequest()
    {
        var inventory = new MutableInventory();
        var bridge = AvailableBridge(() =>
        {
            inventory.Add(49228, total: 1);
            return true;
        }) with
        {
            Snapshot = AvailableSnapshot() with { CanPurchaseInCurrentArea = false, StatusKey = "void-purchase-disabled" },
        };
        using var adapter = CreateAdapter(bridge, inventory);

        var result = await adapter.ExecutePurchaseAsync(49228, 1, MaterialSourceType.MarketBoard, isHq: false, maxUnitPrice: 7035);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Single(bridge.Requests);
    }

    [Fact]
    public async Task ExecutePurchase_MarketBoardRuntimeRejectsRequest_ReturnsRejectedImmediately()
    {
        var bridge = AvailableBridge(() => false) with
        {
            Snapshot = AvailableSnapshot() with { StatusKey = "no-matching-listing" },
        };
        using var adapter = CreateAdapter(bridge);

        var result = await adapter.ExecutePurchaseAsync(49228, 1, MaterialSourceType.MarketBoard, isHq: false, maxUnitPrice: 7035);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Contains("no-matching-listing", result.Detail, StringComparison.Ordinal);
        Assert.Single(bridge.Requests);
        Assert.Equal(0, bridge.CancelCount);
    }

    [Fact]
    public async Task ExecutePurchase_AcceptedRequestThenNoEligibleListings_ReturnsRejectedImmediately()
    {
        var snapshot = AvailableSnapshot();
        var bridge = AvailableBridge(() =>
        {
            snapshot = snapshot with { IsBusy = false, StatusKey = "Feature.MarketPurchase.Status.NoEligibleListings" };
            return true;
        }) with { ProbeHandler = () => snapshot };
        using var adapter = CreateAdapter(bridge, noProgressTimeout: TimeSpan.FromMilliseconds(50));

        var result = await adapter.ExecutePurchaseAsync(44051, 1, MaterialSourceType.MarketBoard, isHq: true, maxUnitPrice: 700);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(PurchaseFailureKind.NoListings, result.PurchaseFailure);
        Assert.Contains("NoEligibleListings", result.Detail, StringComparison.Ordinal);
        Assert.Single(bridge.Requests);
    }

    [Fact]
    public async Task ExecutePurchase_AcceptedRequestThenNoListings_ReturnsRejectedImmediately()
    {
        var snapshot = AvailableSnapshot();
        var bridge = AvailableBridge(() =>
        {
            snapshot = snapshot with { IsBusy = false, StatusKey = "Feature.MarketPurchase.Status.NoListings" };
            return true;
        }) with { ProbeHandler = () => snapshot };
        using var adapter = CreateAdapter(bridge, noProgressTimeout: TimeSpan.FromSeconds(1));

        var startedAt = DateTimeOffset.UtcNow;
        var result = await adapter.ExecutePurchaseAsync(36098, 4, MaterialSourceType.MarketBoard, isHq: false, maxUnitPrice: 0);
        var elapsed = DateTimeOffset.UtcNow - startedAt;

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(PurchaseFailureKind.NoListings, result.PurchaseFailure);
        Assert.Contains("NoListings", result.Detail, StringComparison.Ordinal);
        Assert.True(elapsed < TimeSpan.FromMilliseconds(700), $"Terminal failure took {elapsed}.");
        Assert.Single(bridge.Requests);
    }

    [Fact]
    public async Task ExecutePurchase_FailedOperationErrorNamesNoListings_WhenStatusKeyIsGeneric()
    {
        var bridge = AvailableBridge() with
        {
            OperationHandler = id => new OmniOperationSnapshot(
                id, OmniOperationState.Failed, "Feature.MarketPurchase.Status.NoListings", true),
        };
        using var adapter = CreateAdapter(bridge);

        var result = await adapter.ExecutePurchaseAsync(36098, 1, MaterialSourceType.MarketBoard, false, 0);

        Assert.Equal(ExternalRunDisposition.Rejected, result.Disposition);
        Assert.Equal(PurchaseFailureKind.NoListings, result.PurchaseFailure);
    }

    [Fact]
    public async Task ExecutePurchase_TransientMarketBoardUnavailable_RetriesUntilAccepted()
    {
        var inventory = new MutableInventory();
        var attempts = 0;
        var bridge = AvailableBridge(() =>
        {
            attempts++;
            if (attempts == 1)
                return false;

            inventory.Add(44051, total: 1);
            return true;
        }) with
        {
            Snapshot = AvailableSnapshot() with
            {
                CanPurchaseInCurrentArea = false,
                StatusKey = "Feature.MarketPurchase.Status.MarketBoardUnavailable",
            },
        };
        using var adapter = CreateAdapter(bridge, inventory);

        var result = await adapter.ExecutePurchaseAsync(44051, 1, MaterialSourceType.MarketBoard, isHq: false, maxUnitPrice: 210);

        Assert.Equal(ExternalRunDisposition.Completed, result.Disposition);
        Assert.Equal(2, bridge.Requests.Count);
        Assert.All(bridge.Requests, request => Assert.Equal((44051u, (bool?)false, 1u, 210), request));
    }

    [Fact]
    public async Task ExecutePurchase_NqRequest_DoesNotCountHqInventoryIncrease()
    {
        var inventory = new MutableInventory();
        var bridge = AvailableBridge(() =>
        {
            inventory.Add(49228, total: 1, hq: 1);
            return true;
        });
        using var adapter = CreateAdapter(bridge, inventory, noProgressTimeout: TimeSpan.FromMilliseconds(5));

        var result = await adapter.ExecutePurchaseAsync(49228, 1, MaterialSourceType.MarketBoard, isHq: false, maxUnitPrice: 7035);

        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
    }

    [Fact]
    public async Task Stop_MarketBoardPurchase_CancelsItsOperation()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshot = AvailableSnapshot();
        var bridge = AvailableBridge(() =>
        {
            snapshot = snapshot with { IsBusy = true, StatusKey = Loading };
            requestStarted.TrySetResult();
            return true;
        }) with { ProbeHandler = () => snapshot };
        using var adapter = CreateAdapter(bridge, noProgressTimeout: TimeSpan.FromSeconds(1));
        var execution = adapter.ExecutePurchaseAsync(49228, 1, MaterialSourceType.MarketBoard, isHq: false, maxUnitPrice: 7035);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        var stopped = await adapter.StopAsync();
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(["op-1"], bridge.CancelledIds);
        Assert.Equal(ExternalRunDisposition.Indeterminate, stopped.Disposition);
        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
    }

    [Fact]
    public async Task Stop_VendorPurchase_CancelsNpcOperation()
    {
        var inventory = new MutableInventory();
        inventory.Add(41785, total: 35);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapshot = AvailableNpcSnapshot();
        var npcBridge = AvailableNpcBridge(() =>
        {
            snapshot = snapshot with { IsBusy = true, StatusKey = "travelling" };
            requestStarted.TrySetResult();
            return true;
        }) with { ProbeHandler = () => snapshot };
        using var adapter = CreateNpcAdapter(npcBridge, inventory);
        var execution = adapter.ExecutePurchaseAsync(43858, 7, MaterialSourceType.Vendor, isHq: false, maxUnitPrice: 0);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));

        var stopped = await adapter.StopAsync();
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(["npc-1"], npcBridge.CancelledIds);
        Assert.Equal(ExternalRunDisposition.Indeterminate, stopped.Disposition);
        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
    }

    [Fact]
    public async Task InventoryArrivesBeforeProviderIdle_WaitsBeforeCompleting()
    {
        var inventory = new MutableInventory();
        var requested = false;
        var ready = false;
        var observedBusy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bridge = AvailableBridge(() =>
        {
            requested = true;
            inventory.Add(123, 1);
            return true;
        }) with
        {
            ProbeHandler = () =>
            {
                if (requested && !ready) observedBusy.TrySetResult();
                return AvailableSnapshot() with { IsBusy = requested && !ready };
            },
        };
        using var adapter = CreateAdapter(bridge, inventory);
        var run = adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500);
        await observedBusy.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(run.IsCompleted);
        ready = true;
        Assert.Equal(ExternalRunDisposition.Completed, (await run.WaitAsync(TimeSpan.FromSeconds(2))).Disposition);
        Assert.Equal(0, bridge.CancelCount);
        Assert.Single(bridge.Requests);
    }

    [Fact]
    public async Task InventoryConfirmedButProviderStuck_CancelsWithoutDispatchingAgain()
    {
        var inventory = new MutableInventory();
        var requested = false;
        var bridge = AvailableBridge(() =>
        {
            requested = true;
            inventory.Add(123, 1);
            return true;
        }) with { ProbeHandler = () => AvailableSnapshot() with { IsBusy = requested } };
        using var adapter = CreateAdapter(bridge, inventory, providerSettleTimeout: TimeSpan.FromMilliseconds(30));
        var result = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(ExternalRunDisposition.Indeterminate, result.Disposition);
        Assert.Equal(1, bridge.CancelCount);
        Assert.Single(bridge.Requests);
    }

    [Fact]
    public async Task NoInventoryProgress_CancelsOwnedOperationAndReleasesPurchaseGate()
    {
        var bridge = AvailableBridge();
        using var adapter = CreateAdapter(bridge, noProgressTimeout: TimeSpan.FromMilliseconds(5));
        var first = await adapter.ExecutePurchaseAsync(123, 1, MaterialSourceType.MarketBoard, false, 500);
        var second = await adapter.ExecutePurchaseAsync(456, 1, MaterialSourceType.MarketBoard, false, 500)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(ExternalRunDisposition.Indeterminate, first.Disposition);
        Assert.Equal(ExternalRunDisposition.Indeterminate, second.Disposition);
        Assert.Equal(["op-1", "op-2"], bridge.CancelledIds);
        Assert.Equal(2, bridge.Requests.Count);
    }

    private static MarketRequestObservationState NewObserver()
    {
        var observer = new MarketRequestObservationState();
        observer.SetContext(1);
        observer.SetAvailable(true);
        return observer;
    }

    private sealed class CallbackObserver(Func<MarketRequestObservation> read) : IMarketRequestObserver
    {
        public MarketRequestObservation Read() => read();
    }

    private sealed class CallbackPluginLog(Action<string> onMessage) : IPluginLog
    {
        public void Information(string message) => onMessage(message);

        public void Warning(string message) => onMessage(message);

        public void Warning(Exception exception, string message) => onMessage(message);

        public void Error(Exception exception, string message) => onMessage(message);
    }

    private static OmniToolboxPurchaseAdapter CreateAdapter(
        FakeOmniMarketPurchaseBridge bridge,
        MutableInventory? inventory = null,
        TimeSpan? noProgressTimeout = null,
        TimeSpan? marketRequestInterval = null,
        IMarketRequestObserver? marketObserver = null,
        TimeSpan? marketRecoveryBackoff = null,
        TimeSpan? marketQuietTimeout = null,
        TimeSpan? marketRejectionInterval = null,
        TimeSpan? providerSettleTimeout = null,
        IPluginLog? log = null,
        IMarketQueryNoiseSilencer? marketNoiseSilencer = null)
        => new(
            new FakePluginInterface(),
            new FakeFramework(),
            inventory ?? new MutableInventory(),
            log ?? new NullPluginLog(),
            bridge,
            AvailableNpcBridge(),
            purchaseTimeout: TimeSpan.FromSeconds(1),
            noProgressTimeout: noProgressTimeout ?? TimeSpan.FromMilliseconds(20),
            pollInterval: TimeSpan.FromMilliseconds(1),
            marketRequestInterval: marketRequestInterval ?? TimeSpan.FromMilliseconds(1),
            marketObserver: marketObserver,
            marketRecoveryBackoff: marketRecoveryBackoff ?? TimeSpan.FromMilliseconds(5),
            marketQuietTimeout: marketQuietTimeout ?? TimeSpan.FromMilliseconds(500),
            marketRejectionInterval: marketRejectionInterval ?? TimeSpan.FromMilliseconds(5),
            providerSettleTimeout: providerSettleTimeout,
            marketNoiseSilencer: marketNoiseSilencer);

    private static OmniToolboxPurchaseAdapter CreateNpcAdapter(
        FakeOmniNpcPurchaseBridge npcBridge, MutableInventory inventory,
        Ruri.Core.Catalog.IVendorCatalog? vendorCatalog = null,
        Func<uint, string, float, float, CancellationToken, Task<bool>>? ensureInTerritory = null,
        Func<uint, uint, string, float, float, CancellationToken, Task<bool>>? walkToNpc = null)
        => new(
            new FakePluginInterface(),
            new FakeFramework(),
            inventory,
            new NullPluginLog(),
            AvailableBridge(),
            npcBridge,
            purchaseTimeout: TimeSpan.FromSeconds(1),
            noProgressTimeout: TimeSpan.FromMilliseconds(100),
            pollInterval: TimeSpan.FromMilliseconds(1),
            providerSettleTimeout: TimeSpan.FromMilliseconds(100),
            vendorCatalog: vendorCatalog,
            ensureInTerritory: ensureInTerritory,
            walkToNpc: walkToNpc);

    private static FakeOmniMarketPurchaseBridge AvailableBridge(Func<bool>? request = null)
        => new()
        {
            Snapshot = AvailableSnapshot(),
            RequestHandler = request ?? (() => true),
        };

    private static OmniMarketPurchaseSnapshot AvailableSnapshot()
        => new(
            PluginLoaded: true,
            IsCompatible: true,
            IsAvailable: true,
            CanPurchaseInCurrentArea: true,
            IsBusy: false,
            StatusKey: "ready",
            Version: "1.1.7.4",
            Detail: "Omni Toolbox 1.1.7.4 官方 IPC 已就绪（ipcVersion=1）。");

    private static FakeOmniNpcPurchaseBridge AvailableNpcBridge(Func<bool>? request = null)
        => new()
        {
            Snapshot = AvailableNpcSnapshot(),
            RequestHandler = request ?? (() => true),
        };

    private static OmniNpcPurchaseSnapshot AvailableNpcSnapshot()
        => new(
            PluginLoaded: true,
            IsCompatible: true,
            IsAvailable: true,
            IsBusy: false,
            StatusKey: "ready",
            Version: "1.1.7.4",
            Detail: "NPC IPC ready.");

    /// <summary>
    /// Market fake whose per-request state follows the last probed status: busy is Running,
    /// a known failure key is Failed, a cancelled idle request is Cancelled, otherwise Succeeded.
    /// </summary>
    private sealed record FakeOmniMarketPurchaseBridge : IOmniMarketPurchaseBridge
    {
        private OmniMarketPurchaseSnapshot? _last;
        private string? _currentId;

        public OmniMarketPurchaseSnapshot Snapshot { get; init; }

        public Func<bool> RequestHandler { get; init; } = () => true;

        public Func<OmniMarketPurchaseSnapshot>? ProbeHandler { get; init; }

        public Action? CancelHandler { get; init; }

        public Func<string, OmniOperationSnapshot?>? OperationHandler { get; init; }

        public bool LoseOperations { get; init; }

        public bool CancelKeepsRunning { get; init; }

        public List<(uint ItemId, bool? IsHq, uint Quantity, int MaxUnitPrice)> Requests { get; } = [];

        public List<string> CancelledIds { get; } = [];

        public int CancelCount => CancelledIds.Count;

        public Task<OmniMarketPurchaseSnapshot> ProbeAsync(CancellationToken cancellationToken = default)
        {
            var snapshot = ProbeHandler?.Invoke() ?? Snapshot;
            _last = snapshot;
            return Task.FromResult(snapshot);
        }

        public Task<OmniOperationRequest> RequestPurchaseAsync(
            uint itemId, bool? isHq, uint quantity, int maxUnitPrice, CancellationToken cancellationToken = default)
        {
            Requests.Add((itemId, isHq, quantity, maxUnitPrice));
            if (!RequestHandler())
                return Task.FromResult(OmniOperationRequest.Rejected((ProbeHandler?.Invoke() ?? Snapshot).StatusKey));
            _currentId = $"op-{Requests.Count}";
            return Task.FromResult(OmniOperationRequest.Started(_currentId));
        }

        public Task<OmniOperationSnapshot?> GetOperationAsync(string operationId, CancellationToken cancellationToken = default)
        {
            if (LoseOperations)
                return Task.FromResult<OmniOperationSnapshot?>(null);
            if (OperationHandler is not null)
                return Task.FromResult(OperationHandler(operationId));
            if (operationId != _currentId)
                return Task.FromResult<OmniOperationSnapshot?>(new(operationId, OmniOperationState.Failed));
            var snapshot = _last ?? Snapshot;
            var state = snapshot.IsBusy
                ? OmniOperationState.Running
                : CancelledIds.Contains(operationId)
                    ? OmniOperationState.Cancelled
                    : snapshot.StatusKey is { } key
                      && (key.EndsWith(".RequestFailed", StringComparison.Ordinal)
                          || key.EndsWith(".NoListings", StringComparison.Ordinal)
                          || key.EndsWith(".NoEligibleListings", StringComparison.Ordinal))
                        ? OmniOperationState.Failed
                        : OmniOperationState.Succeeded;
            if (CancelKeepsRunning && CancelledIds.Contains(operationId))
                state = OmniOperationState.Running;
            return Task.FromResult<OmniOperationSnapshot?>(new(operationId, state));
        }

        public Task<bool> CancelAsync(string operationId, CancellationToken cancellationToken = default)
        {
            CancelledIds.Add(operationId);
            CancelHandler?.Invoke();
            return Task.FromResult(true);
        }

        public void Dispose()
        {
        }
    }

    private sealed record FakeOmniNpcPurchaseBridge : IOmniNpcPurchaseBridge
    {
        private OmniNpcPurchaseSnapshot? _last;

        public OmniNpcPurchaseSnapshot Snapshot { get; init; }

        public Func<bool> RequestHandler { get; init; } = () => true;

        public Func<OmniNpcPurchaseSnapshot>? ProbeHandler { get; init; }

        public Func<string, OmniOperationSnapshot?>? OperationHandler { get; init; }

        public List<(uint ItemId, uint Quantity, uint VendorId)> Requests { get; } = [];

        public List<string> CancelledIds { get; } = [];

        public int CancelCount => CancelledIds.Count;

        public Task<OmniNpcPurchaseSnapshot> ProbeAsync(CancellationToken cancellationToken = default)
        {
            var snapshot = ProbeHandler?.Invoke() ?? Snapshot;
            _last = snapshot;
            return Task.FromResult(snapshot);
        }

        public Task<OmniOperationRequest> RequestPurchaseAsync(
            uint itemId, uint quantity, uint vendorId = 0, CancellationToken cancellationToken = default)
        {
            Requests.Add((itemId, quantity, vendorId));
            return Task.FromResult(RequestHandler()
                ? OmniOperationRequest.Started($"npc-{Requests.Count}")
                : OmniOperationRequest.Rejected("rejected"));
        }

        public Task<OmniOperationSnapshot?> GetOperationAsync(string operationId, CancellationToken cancellationToken = default)
        {
            if (OperationHandler is not null)
                return Task.FromResult(OperationHandler(operationId));
            var busy = (_last ?? Snapshot).IsBusy;
            var state = busy
                ? OmniOperationState.Running
                : CancelledIds.Contains(operationId) ? OmniOperationState.Cancelled : OmniOperationState.Succeeded;
            return Task.FromResult<OmniOperationSnapshot?>(new(operationId, state));
        }

        public Task<bool> CancelAsync(string operationId, CancellationToken cancellationToken = default)
        {
            CancelledIds.Add(operationId);
            return Task.FromResult(true);
        }

        public void Dispose() { }
    }

    private sealed class MutableInventory : IInventoryProvider
    {
        private readonly Dictionary<uint, (int Total, int Hq)> _items = [];

        public void Add(uint itemId, int total, int hq = 0)
        {
            lock (_items)
            {
                var current = _items.GetValueOrDefault(itemId);
                _items[itemId] = (current.Total + total, current.Hq + hq);
            }
        }

        public InventorySnapshot GetSnapshot()
        {
            lock (_items)
                return new()
                {
                    Items = new Dictionary<uint, (int Total, int Hq)>(_items),
                    EmptySlots = 100,
                };
        }
    }
}
