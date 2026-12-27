using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Planning.Execution;
using Xunit;

namespace Ruri.Tests;

public sealed class PlanStepAdapterTests
{
    [Fact]
    public async Task GatherExecutor_MapsStepArguments()
    {
        var provider = new FakeGatheringService();
        var executor = new GatherStepExecutor(provider);
        var step = new PlanStep
        {
            Type = StepType.Gather,
            ItemId = 91,
            Quantity = 12,
            Collectable = true,
            MinimumCollectability = 600,
            GatheringKind = GatheringSourceKind.Land,
        };

        var result = await executor.ExecuteAsync(step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(91u, provider.LastRequest?.ItemId);
        Assert.Equal(12, provider.LastRequest?.Quantity);
        Assert.True(provider.LastRequest?.Collectable);
        Assert.Equal(600, provider.LastRequest?.MinimumCollectability);
        Assert.Equal(GatheringSourceKind.Land, provider.LastRequest?.GatheringKind);
        Assert.True(provider.LastRequest?.ReturnWhenDone);
    }

    [Fact]
    public async Task GatherExecutor_SkipsReturnWhenMoreGatheringFollows()
    {
        var provider = new FakeGatheringService();
        var step = new PlanStep { Type = StepType.Gather, ItemId = 91, Quantity = 12, MoreGatheringFollows = true };

        await new GatherStepExecutor(provider).ExecuteAsync(step);

        Assert.False(provider.LastRequest?.ReturnWhenDone);
    }

    [Fact]
    public async Task GatherExecutor_ResumesForTheRestWithItsSchedule()
    {
        var provider = new FakeGatheringService { Result = ExternalRunResult.Defer("later") };
        var schedule = new GatherSchedule { YieldAt = DateTimeOffset.UtcNow };
        var step = new PlanStep { Type = StepType.Gather, ItemId = 91, Quantity = 12, AlreadyGathered = 5, GatherSchedule = schedule };

        var result = await new GatherStepExecutor(provider).ExecuteAsync(step);

        Assert.True(result.Deferred);
        Assert.Equal(7, provider.LastRequest?.Quantity);
        Assert.Same(schedule, provider.LastRequest?.Schedule);
    }

    [Fact]
    public async Task FishingExecutor_MapsPresetAndQuantity()
    {
        var provider = new FakeFishingService();
        var executor = new FishingStepExecutor(provider);
        var step = new PlanStep
        {
            Type = StepType.Fisher,
            ItemId = 92,
            Quantity = 4,
            FishingPresetName = "ocean-test",
        };

        var result = await executor.ExecuteAsync(step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal((92u, 4, "ocean-test"), provider.LastRequest);
    }

    [Fact]
    public async Task PurchaseExecutor_MapsSourceQualityAndPrice()
    {
        var provider = new FakePurchaseService();
        var executor = new PurchaseStepExecutor(provider);
        var step = new PlanStep
        {
            Type = StepType.Purchase,
            ItemId = 93,
            Quantity = 8,
            Source = MaterialSourceType.MarketBoard,
            RequireHq = true,
            MaxUnitPrice = 1234,
        };

        var result = await executor.ExecuteAsync(step);

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal((93u, 8, MaterialSourceType.MarketBoard, true, 1234), provider.LastRequest);
    }

    [Fact]
    public async Task PurchaseExecutor_VendorStep_IsGatedOnNpcModuleNotMarket()
    {
        var provider = new SplitModulePurchaseService(marketAvailable: false, vendorAvailable: true);
        var executor = new PurchaseStepExecutor(provider);

        var result = await executor.ExecuteAsync(new PlanStep
        {
            Type = StepType.Purchase,
            ItemId = 5,
            Quantity = 3,
            Source = MaterialSourceType.Vendor,
        });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal([MaterialSourceType.Vendor], provider.Purchases);
        Assert.Null(await executor.CheckReadinessAsync(MaterialSourceType.Vendor));
        Assert.Equal("market off", await executor.CheckReadinessAsync(MaterialSourceType.MarketBoard));
    }

    [Fact]
    public async Task PurchaseExecutor_VendorStep_RejectedWhenNpcModuleUnavailable()
    {
        var provider = new SplitModulePurchaseService(marketAvailable: true, vendorAvailable: false);
        var executor = new PurchaseStepExecutor(provider);

        var result = await executor.ExecuteAsync(new PlanStep
        {
            Type = StepType.Purchase,
            ItemId = 5,
            Quantity = 3,
            Source = MaterialSourceType.Vendor,
        });

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Empty(provider.Purchases);
        Assert.Equal("npc off", await executor.CheckReadinessAsync(MaterialSourceType.Vendor));
        Assert.Null(await executor.CheckReadinessAsync(MaterialSourceType.MarketBoard));
    }

    [Fact]
    public async Task PurchaseExecutor_HqNoListingsWithProof_RetriesNq()
    {
        var provider = new SequencePurchaseService(
            ExternalRunResult.Rejected("No HQ listings", PurchaseFailureKind.NoListings),
            ExternalRunResult.Completed("NQ purchased"));
        var gather = new RecordingStepExecutor();
        var executor = new PurchaseStepExecutor(
            provider,
            gatheringFallbackExecutor: gather);

        var result = await executor.ExecuteAsync(new PlanStep
        {
            Type = StepType.Purchase,
            ItemId = 93,
            Quantity = 8,
            Source = MaterialSourceType.MarketBoard,
            RequireHq = true,
            FallbackPolicy = new MaterialFallbackPolicy
            {
                AllowNqMarketPurchase = true,
                NqQualityProven = true,
            },
        });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(2, provider.Requests.Count);
        Assert.True(provider.Requests[0].Hq);
        Assert.False(provider.Requests[1].Hq);
        Assert.Empty(gather.Requests);
    }

    [Fact]
    public async Task PurchaseExecutor_NqNoListingsWithGatherPolicy_UsesGatherExecutor()
    {
        var provider = new SequencePurchaseService(
            ExternalRunResult.Rejected("No NQ listings", PurchaseFailureKind.NoListings));
        var gather = new RecordingStepExecutor();
        var executor = new PurchaseStepExecutor(
            provider,
            gatheringFallbackExecutor: gather);

        var result = await executor.ExecuteAsync(new PlanStep
        {
            Type = StepType.Purchase,
            ItemId = 36098,
            Quantity = 4,
            Source = MaterialSourceType.MarketBoard,
            RequireHq = false,
            FallbackPolicy = new MaterialFallbackPolicy { AllowGather = true },
        });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        var gatherStep = Assert.Single(gather.Requests);
        Assert.Equal(StepType.Gather, gatherStep.Type);
        Assert.Equal(36098u, gatherStep.ItemId);
        Assert.Equal(4, gatherStep.Quantity);
    }

    [Fact]
    public async Task PurchaseExecutor_NqNoListingsWithFisherPolicy_UsesFishingExecutor()
    {
        var provider = new SequencePurchaseService(
            ExternalRunResult.Rejected("No NQ listings", PurchaseFailureKind.NoListings));
        var gather = new RecordingStepExecutor(StepType.Gather);
        var fisher = new RecordingStepExecutor(StepType.Fisher);
        var executor = new PurchaseStepExecutor(
            provider,
            gatheringFallbackExecutor: gather,
            fishingFallbackExecutor: fisher);

        var result = await executor.ExecuteAsync(new PlanStep
        {
            Type = StepType.Purchase,
            ItemId = 40000,
            Quantity = 2,
            Source = MaterialSourceType.MarketBoard,
            FallbackPolicy = new MaterialFallbackPolicy
            {
                AllowGather = true,
                GatheringKind = GatheringSourceKind.Fisher,
            },
        });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Empty(gather.Requests);
        Assert.Equal(StepType.Fisher, Assert.Single(fisher.Requests).Type);
    }

    [Fact]
    public async Task PurchaseExecutor_HqNoListingsWithoutProof_FailsClosed()
    {
        var provider = new SequencePurchaseService(
            ExternalRunResult.Rejected("No HQ listings", PurchaseFailureKind.NoListings));
        var gather = new RecordingStepExecutor();
        var executor = new PurchaseStepExecutor(
            provider,
            gatheringFallbackExecutor: gather);

        var result = await executor.ExecuteAsync(new PlanStep
        {
            Type = StepType.Purchase,
            ItemId = 93,
            Quantity = 8,
            Source = MaterialSourceType.MarketBoard,
            RequireHq = true,
        });

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Single(provider.Requests);
        Assert.Empty(gather.Requests);
    }

    [Theory]
    [InlineData(ExternalRunDisposition.Rejected, PlanStepExecutionDisposition.Rejected)]
    [InlineData(ExternalRunDisposition.Completed, PlanStepExecutionDisposition.Completed)]
    [InlineData(ExternalRunDisposition.Cancelled, PlanStepExecutionDisposition.Cancelled)]
    [InlineData(ExternalRunDisposition.Indeterminate, PlanStepExecutionDisposition.Indeterminate)]
    public async Task GatherExecutor_PreservesProviderDisposition(
        ExternalRunDisposition providerDisposition,
        PlanStepExecutionDisposition expected)
    {
        var provider = new FakeGatheringService
        {
            Result = new ExternalRunResult(providerDisposition, "provider detail"),
        };

        var result = await new GatherStepExecutor(provider).ExecuteAsync(
            new PlanStep { Type = StepType.Gather, ItemId = 1, Quantity = 1 });

        Assert.Equal(expected, result.Disposition);
        Assert.Equal("provider detail", result.Detail);
    }

    [Fact]
    public async Task Executor_RejectsUnavailableProviderBeforeDispatch()
    {
        var provider = new FakeGatheringService
        {
            Status = IntegrationStatus.Unavailable("GatherBuddyReborn", "not loaded"),
        };

        var result = await new GatherStepExecutor(provider).ExecuteAsync(
            new PlanStep { Type = StepType.Gather, ItemId = 1, Quantity = 1 });

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Null(provider.LastRequest);
        Assert.Contains("not loaded", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GatherExecutor_ResolvesActiveProviderForEachExecution()
    {
        var first = new FakeGatheringService();
        var second = new FakeGatheringService();
        IExternalGatheringService active = first;
        var executor = new GatherStepExecutor(() => active);
        var step = new PlanStep { Type = StepType.Gather, ItemId = 1, Quantity = 2 };

        await executor.ExecuteAsync(step);
        active = second;
        await executor.ExecuteAsync(step);

        Assert.NotNull(first.LastRequest);
        Assert.NotNull(second.LastRequest);
    }

    private sealed class FakeGatheringService : IExternalGatheringService
    {
        public IntegrationStatus Status { get; init; }
            = IntegrationStatus.Available("GatherBuddyReborn", false);

        public ExternalRunResult Result { get; init; } = ExternalRunResult.Completed();

        public GatherExecutionRequest? LastRequest { get; private set; }

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Status);

        public IntegrationStatus GetStatus() => Status;

        public Task<ExternalRunResult> ExecuteGatherAsync(
            GatherExecutionRequest request,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(Result);
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ExternalRunResult.Completed());

        public void Dispose()
        {
        }
    }

    private sealed class FakeFishingService : IFishingAutomationService
    {
        private static readonly IntegrationStatus Status = IntegrationStatus.Available("Fishing", false);

        public (uint ItemId, int Quantity, string? Preset)? LastRequest { get; private set; }

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Status);

        public IntegrationStatus GetStatus() => Status;

        public Task<ExternalRunResult> ExecuteFishingOrderAsync(
            uint itemId,
            int quantity,
            FishingExecutionOptions options,
            CancellationToken cancellationToken = default)
        {
            LastRequest = (itemId, quantity, options.PresetName);
            return Task.FromResult(ExternalRunResult.Completed());
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ExternalRunResult.Completed());

        public void Dispose()
        {
        }
    }

    private sealed class FakePurchaseService : IExternalPurchaseService
    {
        private static readonly IntegrationStatus Status = IntegrationStatus.Available("Omni Toolbox", false);

        public (uint ItemId, int Quantity, MaterialSourceType Source, bool Hq, int MaxPrice)? LastRequest { get; private set; }

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Status);

        public IntegrationStatus GetStatus() => Status;

        public Task<ExternalRunResult> ExecutePurchaseAsync(
            uint itemId,
            int quantity,
            MaterialSourceType source,
            bool isHq,
            int maxUnitPrice,
            CancellationToken cancellationToken = default)
        {
            LastRequest = (itemId, quantity, source, isHq, maxUnitPrice);
            return Task.FromResult(ExternalRunResult.Completed());
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ExternalRunResult.Completed());

        public void Dispose()
        {
        }
    }

    private sealed class SplitModulePurchaseService(bool marketAvailable, bool vendorAvailable)
        : IExternalPurchaseService, ISourceAwarePurchaseProbe
    {
        public List<MaterialSourceType> Purchases { get; } = [];

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => ProbeAsync(MaterialSourceType.MarketBoard, cancellationToken);

        public Task<IntegrationStatus> ProbeAsync(
            MaterialSourceType source,
            CancellationToken cancellationToken = default)
        {
            var vendor = source == MaterialSourceType.Vendor;
            return Task.FromResult((vendor ? vendorAvailable : marketAvailable)
                ? IntegrationStatus.Available("Omni Toolbox", false)
                : IntegrationStatus.Unavailable("Omni Toolbox", vendor ? "npc off" : "market off"));
        }

        public IntegrationStatus GetStatus() => IntegrationStatus.Available("Omni Toolbox", false);

        public Task<ExternalRunResult> ExecutePurchaseAsync(
            uint itemId,
            int quantity,
            MaterialSourceType source,
            bool isHq,
            int maxUnitPrice,
            CancellationToken cancellationToken = default)
        {
            Purchases.Add(source);
            return Task.FromResult(ExternalRunResult.Completed());
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ExternalRunResult.Completed());

        public void Dispose()
        {
        }
    }

    private sealed class SequencePurchaseService(params ExternalRunResult[] results)
        : IExternalPurchaseService
    {
        private readonly Queue<ExternalRunResult> _results = new(results);

        public List<(uint ItemId, int Quantity, bool Hq)> Requests { get; } = [];

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(IntegrationStatus.Available("Omni Toolbox", false));

        public IntegrationStatus GetStatus()
            => IntegrationStatus.Available("Omni Toolbox", false);

        public Task<ExternalRunResult> ExecutePurchaseAsync(
            uint itemId,
            int quantity,
            MaterialSourceType source,
            bool isHq,
            int maxUnitPrice,
            CancellationToken cancellationToken = default)
        {
            Requests.Add((itemId, quantity, isHq));
            return Task.FromResult(_results.Count > 0
                ? _results.Dequeue()
                : ExternalRunResult.Completed());
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ExternalRunResult.Completed());

        public void Dispose()
        {
        }
    }

    private sealed class RecordingStepExecutor(StepType supportedType = StepType.Gather) : IPlanStepExecutor
    {
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [supportedType];
        public List<PlanStep> Requests { get; } = [];

        public Task<PlanStepExecutionResult> ExecuteAsync(
            PlanStep step,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(step);
            return Task.FromResult(PlanStepExecutionResult.Completed("gathered"));
        }
    }
}
