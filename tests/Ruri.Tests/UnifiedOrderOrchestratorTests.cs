using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Safety;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

public sealed partial class UnifiedOrderOrchestratorTests
{
    [Fact]
    public async Task Process_MixedPlanUsesRegisteredExecutorsInDependencyOrder()
    {
        var inventory = new MutableInventoryProvider();
        var calls = new List<StepType>();
        var executors = new[]
        {
            new RecordingStepExecutor(StepType.Gather, calls, inventory),
            new RecordingStepExecutor(StepType.Fisher, calls, inventory),
            new RecordingStepExecutor(StepType.Purchase, calls, inventory),
            new RecordingStepExecutor(StepType.Craft, calls, inventory),
        };
        var root = CraftSubOrder(
            itemId: 200,
            recipeId: 700,
            craftCount: 2,
            producedQuantity: 6,
            dependencies:
            [
                GatherSubOrder(100, 4),
                FishSubOrder(101, 2, "Ruby Sea"),
                PurchaseSubOrder(102, 3, MaterialSourceType.MarketBoard, 987),
            ]);
        var orchestrator = CreateOrchestrator([root], inventory);

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":200,"Quantity":6}""",
            new PlanStepExecutorRegistry(executors));

        Assert.True(result.Success, result.ErrorMessage);
        // Acquisition is scheduled by travel phase (market, then gathering/fishing), crafts last.
        Assert.Equal(
            [StepType.Purchase, StepType.Gather, StepType.Fisher, StepType.Craft],
            calls);
        Assert.All(result.Plan.Steps, step => Assert.Equal(StepStatus.Completed, step.Status));
        Assert.Equal(4, result.Timeline.Count(entry => entry.Phase == "VerifyInventory" && entry.Success));
    }

    [Fact]
    public async Task Process_CraftThatAteSomeOfItsOwnOutputStillVerifies()
    {
        // 2026-11-29: 椒麻鳗鱼 HQ made 3 and ate 1 as food; the inventory check must expect 2.
        var inventory = new MutableInventoryProvider();
        var root = CraftSubOrder(itemId: 200, recipeId: 700, craftCount: 1, producedQuantity: 3, dependencies: []);
        var orchestrator = CreateOrchestrator([root], inventory);

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":200,"Quantity":3}""",
            new PlanStepExecutorRegistry([new EatingCraftExecutor(inventory)]));

        Assert.True(result.Success, result.ErrorMessage);
    }

    private sealed class EatingCraftExecutor(MutableInventoryProvider inventory) : IPlanStepExecutor
    {
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Craft];

        public Task<PlanStepExecutionResult> ExecuteAsync(PlanStep step, CancellationToken cancellationToken = default)
        {
            inventory.Add(step.ItemId, (step.OutputQuantity > 0 ? step.OutputQuantity : step.Quantity) - 1);
            return Task.FromResult(PlanStepExecutionResult.Completed(outputSpent: 1));
        }
    }

    [Fact]
    public async Task Process_GathersReadyItemsBeforeWaitingOnTimedNode()
    {
        var inventory = new MutableInventoryProvider();
        var gathered = new List<uint>();
        // Item 100 is on a timed node 10 minutes away; 101 and 102 are up now.
        var gather = new TimedGatherExecutor(gathered, inventory, new Dictionary<uint, TimeSpan>
        {
            [100] = TimeSpan.FromMinutes(10),
        });
        var root = CraftSubOrder(
            itemId: 200,
            recipeId: 700,
            craftCount: 1,
            producedQuantity: 1,
            dependencies: [GatherSubOrder(100, 1), GatherSubOrder(101, 1), GatherSubOrder(102, 1)]);
        var orchestrator = CreateOrchestrator([root], inventory);

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":200,"Quantity":1}""",
            new PlanStepExecutorRegistry([gather, new RecordingStepExecutor(StepType.Craft, [], inventory)]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal([101u, 102u, 100u], gathered);
    }

    [Fact]
    public async Task Process_DeferredGatherRunsAgainAfterOtherGathering()
    {
        var inventory = new MutableInventoryProvider();
        var gathered = new List<uint>();
        var root = CraftSubOrder(
            itemId: 200,
            recipeId: 700,
            craftCount: 1,
            producedQuantity: 1,
            dependencies: [GatherSubOrder(100, 1), GatherSubOrder(101, 1), GatherSubOrder(102, 1)]);
        var orchestrator = CreateOrchestrator([root], inventory);

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":200,"Quantity":1}""",
            new PlanStepExecutorRegistry([new DeferringGatherExecutor(100, gathered, inventory), new RecordingStepExecutor(StepType.Craft, [], inventory)]));

        Assert.True(result.Success, result.ErrorMessage);
        // 100 defers once (its node closed on the way), runs after 101 and 102, and is not deferred again.
        Assert.Equal([101u, 102u, 100u], gathered);
    }

    [Fact]
    public async Task Process_TwoTimedGathersDoNotSwapForever()
    {
        var inventory = new MutableInventoryProvider();
        var gathered = new List<uint>();
        var waits = new Dictionary<uint, TimeSpan> { [100] = TimeSpan.FromMinutes(17), [101] = TimeSpan.FromMinutes(23) };
        var root = CraftSubOrder(
            itemId: 200,
            recipeId: 700,
            craftCount: 1,
            producedQuantity: 1,
            dependencies: [GatherSubOrder(101, 1), GatherSubOrder(100, 1)]);
        var orchestrator = CreateOrchestrator([root], inventory);

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":200,"Quantity":1}""",
            new PlanStepExecutorRegistry([new TimedDeferringExecutor(gathered, inventory, waits), new RecordingStepExecutor(StepType.Craft, [], inventory)]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal([100u, 101u], gathered);
    }

    [Fact]
    public async Task Process_LongWaitDefersBehindASoonerGatherEvenAfterWaitingOnce()
    {
        // 100 opens in 2 minutes (nothing sooner: it waits), then misses its window and would
        // wait 35 minutes while 101 opens in 10: it must go and gather 101 first.
        var inventory = new MutableInventoryProvider();
        var gathered = new List<uint>();
        var waits = new Dictionary<uint, TimeSpan> { [100] = TimeSpan.FromMinutes(2), [101] = TimeSpan.FromMinutes(10) };
        var executor = new MissedWindowExecutor(gathered, inventory, waits);
        var root = CraftSubOrder(
            itemId: 200,
            recipeId: 700,
            craftCount: 1,
            producedQuantity: 1,
            dependencies: [GatherSubOrder(100, 1), GatherSubOrder(101, 1)]);
        var orchestrator = CreateOrchestrator([root], inventory);

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":200,"Quantity":1}""",
            new PlanStepExecutorRegistry([executor, new RecordingStepExecutor(StepType.Craft, [], inventory)]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal([101u, 100u], gathered);
    }

    [Fact]
    public async Task Process_CraftsIndependentStepsWhileWaitingOnATimedNode()
    {
        // 300 needs 100 (timed, 20 minutes away) and 200; 200 is crafted from bag stock only.
        var inventory = new MutableInventoryProvider();
        var calls = new List<string>();
        var recipes = new ListRecipeProvider(
            new CraftRecipe { RecipeId = 701, ItemResultId = 300, AmountResult = 1, Ingredients = [(100, 1), (200, 1)] },
            new CraftRecipe { RecipeId = 702, ItemResultId = 200, AmountResult = 1, Ingredients = [(150, 1)] });
        var root = CraftSubOrder(
            itemId: 300,
            recipeId: 701,
            craftCount: 1,
            producedQuantity: 1,
            dependencies: [GatherSubOrder(100, 1), CraftSubOrder(200, 702, 1, 1)]);
        var orchestrator = CreateOrchestrator([root], inventory, recipes);
        var waits = new Dictionary<uint, TimeSpan> { [100] = TimeSpan.FromMinutes(20) };

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":300,"Quantity":1}""",
            new PlanStepExecutorRegistry([new ProbeGatherExecutor(calls, inventory, waits), new NamedCraftExecutor(calls, inventory)]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["craft 200", "gather 100", "craft 300"], calls);
    }

    [Fact]
    public async Task Process_ChainsGatheringInTheCurrentZoneFirst()
    {
        var inventory = new MutableInventoryProvider();
        var calls = new List<string>();
        var root = CraftSubOrder(
            itemId: 300,
            recipeId: 701,
            craftCount: 1,
            producedQuantity: 1,
            dependencies: [GatherSubOrder(100, 1), GatherSubOrder(101, 1)]);
        var orchestrator = CreateOrchestrator([root], inventory);
        var gather = new ProbeGatherExecutor(calls, inventory, []) { InZone = [101] };

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":300,"Quantity":1}""",
            new PlanStepExecutorRegistry([gather, new NamedCraftExecutor(calls, inventory)]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["gather 101", "gather 100", "craft 300"], calls);
    }

    private sealed class ProbeGatherExecutor(
        List<string> calls,
        MutableInventoryProvider inventory,
        Dictionary<uint, TimeSpan> waits) : IPlanStepExecutor, Ruri.Planning.Execution.IGatherAvailabilityProbe
    {
        public HashSet<uint> InZone { get; init; } = [];

        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Gather];

        public Task<TimeSpan?> TimeUntilAvailableAsync(PlanStep step, CancellationToken cancellationToken = default)
            => Task.FromResult<TimeSpan?>(waits.GetValueOrDefault(step.ItemId, TimeSpan.Zero));

        public Task<Ruri.Core.Integrations.GatherAvailability?> PreviewAsync(PlanStep step, CancellationToken cancellationToken = default)
            => Task.FromResult<Ruri.Core.Integrations.GatherAvailability?>(new(
                waits.GetValueOrDefault(step.ItemId, TimeSpan.Zero), InZone.Contains(step.ItemId), true));

        public Task<PlanStepExecutionResult> ExecuteAsync(PlanStep step, CancellationToken cancellationToken = default)
        {
            calls.Add($"gather {step.ItemId}");
            waits.Remove(step.ItemId);
            inventory.Add(step.ItemId, step.Quantity);
            return Task.FromResult(PlanStepExecutionResult.Completed());
        }
    }

    private sealed class NamedCraftExecutor(List<string> calls, MutableInventoryProvider inventory) : IPlanStepExecutor
    {
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Craft];

        public Task<PlanStepExecutionResult> ExecuteAsync(PlanStep step, CancellationToken cancellationToken = default)
        {
            calls.Add($"craft {step.ItemId}");
            inventory.Add(step.ItemId, step.OutputQuantity > 0 ? step.OutputQuantity : step.Quantity);
            return Task.FromResult(PlanStepExecutionResult.Completed());
        }
    }

    private sealed class MissedWindowExecutor(
        List<uint> gathered,
        MutableInventoryProvider inventory,
        Dictionary<uint, TimeSpan> waits) : IPlanStepExecutor, Ruri.Planning.Execution.IGatherAvailabilityProbe
    {
        private bool _missed;

        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Gather];

        public Task<TimeSpan?> TimeUntilAvailableAsync(PlanStep step, CancellationToken cancellationToken = default)
            => Task.FromResult<TimeSpan?>(waits.GetValueOrDefault(step.ItemId, TimeSpan.Zero));

        public Task<PlanStepExecutionResult> ExecuteAsync(PlanStep step, CancellationToken cancellationToken = default)
        {
            if (step.ItemId == 100 && !_missed)
            {
                // First attempt: the window is missed; the next one is 35 minutes away.
                _missed = true;
                waits[100] = TimeSpan.FromMinutes(35);
            }

            var ownReadyAt = DateTimeOffset.UtcNow + waits.GetValueOrDefault(step.ItemId, TimeSpan.Zero);
            if (step.MayDefer && ownReadyAt > step.OtherGatherReadyAt + TimeSpan.FromSeconds(90))
                return Task.FromResult(PlanStepExecutionResult.Defer("waiting for timed node"));
            gathered.Add(step.ItemId);
            inventory.Add(step.ItemId, step.Quantity);
            return Task.FromResult(PlanStepExecutionResult.Completed());
        }
    }

    private sealed class TimedDeferringExecutor(
        List<uint> gathered,
        MutableInventoryProvider inventory,
        Dictionary<uint, TimeSpan> waits) : IPlanStepExecutor, Ruri.Planning.Execution.IGatherAvailabilityProbe
    {
        private int _calls;

        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Gather];

        public Task<TimeSpan?> TimeUntilAvailableAsync(PlanStep step, CancellationToken cancellationToken = default)
            => Task.FromResult<TimeSpan?>(waits.GetValueOrDefault(step.ItemId, TimeSpan.Zero));

        public Task<PlanStepExecutionResult> ExecuteAsync(PlanStep step, CancellationToken cancellationToken = default)
        {
            Assert.True(++_calls < 10, "steps keep deferring each other");
            // Same rule as the gathering adapter: defer only when another gather is up clearly sooner.
            var ownReadyAt = DateTimeOffset.UtcNow + waits.GetValueOrDefault(step.ItemId, TimeSpan.Zero);
            if (step.MayDefer && ownReadyAt > step.OtherGatherReadyAt + TimeSpan.FromSeconds(90))
                return Task.FromResult(PlanStepExecutionResult.Defer("waiting for timed node"));
            gathered.Add(step.ItemId);
            inventory.Add(step.ItemId, step.Quantity);
            return Task.FromResult(PlanStepExecutionResult.Completed());
        }
    }

    private sealed class DeferringGatherExecutor(
        uint deferredItem,
        List<uint> gathered,
        MutableInventoryProvider inventory) : IPlanStepExecutor
    {
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Gather];

        public Task<PlanStepExecutionResult> ExecuteAsync(PlanStep step, CancellationToken cancellationToken = default)
        {
            if (step.ItemId == deferredItem && step.MayDefer)
                return Task.FromResult(PlanStepExecutionResult.Defer("waiting for timed node"));
            gathered.Add(step.ItemId);
            inventory.Add(step.ItemId, step.Quantity);
            return Task.FromResult(PlanStepExecutionResult.Completed());
        }
    }

    private sealed class TimedGatherExecutor(
        List<uint> gathered,
        MutableInventoryProvider inventory,
        Dictionary<uint, TimeSpan> waits) : IPlanStepExecutor, Ruri.Planning.Execution.IGatherAvailabilityProbe
    {
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Gather];

        public Task<TimeSpan?> TimeUntilAvailableAsync(PlanStep step, CancellationToken cancellationToken = default)
            => Task.FromResult<TimeSpan?>(waits.GetValueOrDefault(step.ItemId, TimeSpan.Zero));

        public Task<PlanStepExecutionResult> ExecuteAsync(PlanStep step, CancellationToken cancellationToken = default)
        {
            gathered.Add(step.ItemId);
            inventory.Add(step.ItemId, step.Quantity);
            return Task.FromResult(PlanStepExecutionResult.Completed());
        }
    }

    [Fact]
    public async Task Process_MissingExecutorFailsBeforeAnyStepIsDispatched()
    {
        var inventory = new MutableInventoryProvider();
        var calls = new List<StepType>();
        var root = CraftSubOrder(
            itemId: 200,
            recipeId: 700,
            craftCount: 1,
            producedQuantity: 1,
            dependencies: [GatherSubOrder(100, 1)]);
        var orchestrator = CreateOrchestrator([root], inventory);

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":200,"Quantity":1}""",
            new PlanStepExecutorRegistry(
                [new RecordingStepExecutor(StepType.Gather, calls, inventory)]));

        Assert.False(result.Success);
        Assert.Contains("Craft", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task Process_CancellationPropagatesIntoActiveStepExecutor()
    {
        using var cancellation = new CancellationTokenSource();
        var inventory = new MutableInventoryProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new BlockingStepExecutor(entered);
        var orchestrator = CreateOrchestrator([GatherSubOrder(100, 1)], inventory);

        var execution = orchestrator.ProcessAsync(
            """{"ItemId":100,"Quantity":1}""",
            new PlanStepExecutorRegistry([executor]),
            cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        Assert.Equal(cancellation.Token, executor.LastToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Process_UnavailableCraftingBlocksBeforePurchaseBatchButAllowsPurchaseOnly(bool purchaseOnly)
    {
        const string reason = "本地制作技能映射不可用：Action seed CraftAction:100451 is missing or ambiguous";
        var inventory = new MutableInventoryProvider();
        var purchaseCalls = new List<string>();
        var craftCalls = new List<StepType>();
        var purchase = MarketPurchaseSubOrder(12895, "龙巢神殿", 1167);
        var root = purchaseOnly
            ? purchase
            : CraftSubOrder(49240, 37825, 1, 3, [purchase]);
        var orchestrator = CreateOrchestrator([root], inventory);
        var result = await orchestrator.ProcessAsync(
            """{"ItemId":49240,"Quantity":3}""",
            new PlanStepExecutorRegistry([
                new RecordingBatchPurchaseExecutor(purchaseCalls, inventory),
                new RecordingStepExecutor(StepType.Craft, craftCalls, inventory)
                {
                    UnavailableReason = reason,
                },
            ]));

        Assert.Empty(craftCalls);
        if (purchaseOnly)
        {
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(["begin:12895", "buy:12895", "complete"], purchaseCalls);
        }
        else
        {
            Assert.False(result.Success);
            Assert.Equal(reason, result.ErrorMessage);
            Assert.Empty(purchaseCalls);
            Assert.Equal(0, inventory.GetSnapshot().GetItemCount(12895).Total);
            Assert.Equal(PlanStatus.Failed, result.Plan.Status);
            Assert.Contains(result.Timeline, entry => entry.Phase == "PreFlight" && !entry.Success);
            Assert.Equal(reason, Assert.Single(result.Plan.Steps, step => step.Type == StepType.Craft).FailureReason);
        }
    }

    [Fact]
    public async Task Process_CancellationPropagatesIntoPurchaseBatchCleanup()
    {
        using var cancellation = new CancellationTokenSource();
        var inventory = new MutableInventoryProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executor = new BlockingBatchPurchaseExecutor(entered);
        var orchestrator = CreateOrchestrator(
            [MarketPurchaseSubOrder(401, "红玉海", 1167)],
            inventory);

        var execution = orchestrator.ProcessAsync(
            """[{"ItemId":401,"Quantity":1}]""",
            new PlanStepExecutorRegistry([executor]),
            cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        Assert.True(executor.CompleteToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Process_IndeterminateStepPreservesTerminalDisposition()
    {
        var inventory = new MutableInventoryProvider();
        var orchestrator = CreateOrchestrator([GatherSubOrder(100, 1)], inventory);

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":100,"Quantity":1}""",
            new PlanStepExecutorRegistry([new IndeterminateStepExecutor()]));

        Assert.False(result.Success);
        Assert.Equal(PlanStepExecutionDisposition.Indeterminate, result.FailureDisposition);
        Assert.Contains("may still be running", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Process_ProvenHqPurchaseFallback_VerifiesNqInventoryDelta()
    {
        var inventory = new MutableInventoryProvider();
        var subOrder = new ExpandedSubOrder
        {
            ItemId = 300,
            Quantity = 2,
            ProducedQuantity = 2,
            RequireHq = true,
            Source = MaterialSourceType.MarketBoard,
            FallbackPolicy = new MaterialFallbackPolicy
            {
                AllowNqMarketPurchase = true,
                NqQualityProven = true,
            },
        };
        var orchestrator = CreateOrchestrator([subOrder], inventory);

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":300,"Quantity":2,"HQ":true,"SourceIntent":"Purchase"}""",
            new PlanStepExecutorRegistry([new NqFallbackStepExecutor(inventory)]));

        Assert.True(result.Success, result.ErrorMessage);
    }

    [Fact]
    public async Task Process_ContiguousPurchasesUseOneBatchInGroupedWorldOrder()
    {
        var inventory = new MutableInventoryProvider();
        var calls = new List<string>();
        var executor = new RecordingBatchPurchaseExecutor(calls, inventory);
        var orchestrator = CreateOrchestrator(
        [
            MarketPurchaseSubOrder(401, "红玉海", 1167),
            MarketPurchaseSubOrder(402, "神意之地", 1081),
            MarketPurchaseSubOrder(403, "红玉海", 1167),
        ], inventory);

        var result = await orchestrator.ProcessAsync(
            """[{"ItemId":401,"Quantity":1}]""",
            new PlanStepExecutorRegistry([executor]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(
            ["begin:401,403,402", "buy:401", "buy:403", "buy:402", "complete"],
            calls);
    }

    [Fact]
    public async Task Process_PurchasesOfSeparateCraftBranchesShareOneBatchBeforeAnyCraft()
    {
        // Root <- (intermediate A <- market 501) + (intermediate B <- market 502). The former
        // discovery order bought 501, crafted A, then started a second batch for 502.
        var inventory = new MutableInventoryProvider();
        var calls = new List<string>();
        var crafts = new List<StepType>();
        var root = CraftSubOrder(
            itemId: 600,
            recipeId: 900,
            craftCount: 1,
            producedQuantity: 1,
            dependencies:
            [
                CraftSubOrder(601, 901, 1, 1, [MarketPurchaseSubOrder(501, "红玉海", 1167)]),
                CraftSubOrder(602, 902, 1, 1, [MarketPurchaseSubOrder(502, "红玉海", 1167)]),
            ]);
        var orchestrator = CreateOrchestrator([root], inventory);

        var result = await orchestrator.ProcessAsync(
            """{"ItemId":600,"Quantity":1}""",
            new PlanStepExecutorRegistry(
            [
                new RecordingBatchPurchaseExecutor(calls, inventory),
                new RecordingStepExecutor(StepType.Craft, crafts, inventory),
            ]));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["begin:501,502", "buy:501", "buy:502", "complete"], calls);
        Assert.Equal(3, crafts.Count);
        Assert.Equal(
            [StepType.Purchase, StepType.Purchase, StepType.Craft, StepType.Craft, StepType.Craft],
            result.Plan.Steps.Select(step => step.Type));
    }

    [Fact]
    public async Task PreparePlan_ReturnsPurchaseStepsWithoutExecutingThem()
    {
        var inventory = new MutableInventoryProvider();
        var orchestrator = CreateOrchestrator(
            [MarketPurchaseSubOrder(410, "红玉海", 1167)],
            inventory);

        var prepared = await orchestrator.PreparePlanAsync(
            """[{"ItemId":410,"Quantity":1}]""",
            inventory.GetSnapshot());

        Assert.True(prepared.Success, prepared.ErrorMessage);
        var purchase = Assert.Single(prepared.Plan.Steps);
        Assert.Equal(StepType.Purchase, purchase.Type);
        Assert.Equal(0, inventory.GetSnapshot().GetItemCount(410).Total);
    }

    private static OrderOrchestrator CreateOrchestrator(
        IReadOnlyList<ExpandedSubOrder> subOrders,
        IInventoryProvider inventory,
        IRecipeProvider? recipes = null)
    {
        var logger = new NullLogger();
        var gameState = new StaticGameStateProvider(new GameState
        {
            IsLoggedIn = true,
            FreeInventorySlots = 100,
            GearDurabilityPercent = 100,
        });
        return new OrderOrchestrator(
            new StaticExpander(subOrders),
            recipes ?? new EmptyRecipeProvider(),
            inventory,
            gameState,
            new SecurityGuard(gameState, logger),
            new EmergencyStop(logger),
            logger);
    }

    private static ExpandedSubOrder CraftSubOrder(
        uint itemId,
        uint recipeId,
        int craftCount,
        int producedQuantity,
        List<ExpandedSubOrder>? dependencies = null)
        => new()
        {
            ItemId = itemId,
            Quantity = producedQuantity,
            CraftCount = craftCount,
            ProducedQuantity = producedQuantity,
            RecipeId = recipeId,
            Source = MaterialSourceType.Craft,
            Dependencies = dependencies ?? [],
        };

    private static ExpandedSubOrder GatherSubOrder(uint itemId, int quantity)
        => new()
        {
            ItemId = itemId,
            Quantity = quantity,
            ProducedQuantity = quantity,
            Source = MaterialSourceType.Gather,
        };

    private static ExpandedSubOrder FishSubOrder(uint itemId, int quantity, string presetName)
        => new()
        {
            ItemId = itemId,
            Quantity = quantity,
            ProducedQuantity = quantity,
            Source = MaterialSourceType.Gather,
            GatheringKind = GatheringSourceKind.Fisher,
            FishingPresetName = presetName,
        };

    private static ExpandedSubOrder PurchaseSubOrder(
        uint itemId,
        int quantity,
        MaterialSourceType source,
        int maxUnitPrice)
        => new()
        {
            ItemId = itemId,
            Quantity = quantity,
            ProducedQuantity = quantity,
            Source = source,
            MaxUnitPrice = maxUnitPrice,
        };

    private static ExpandedSubOrder MarketPurchaseSubOrder(
        uint itemId,
        string worldName,
        uint worldId)
        => new()
        {
            ItemId = itemId,
            Quantity = 1,
            ProducedQuantity = 1,
            Source = MaterialSourceType.MarketBoard,
            MarketWorldName = worldName,
            MarketWorldId = worldId,
        };

    private sealed class StaticExpander(IReadOnlyList<ExpandedSubOrder> subOrders) : IOrderExpander
    {
        public Task<ExpansionResult> ExpandAsync(
            Order order,
            InventorySnapshot inventory,
            RecipeSelectionContext selectionContext)
            => Task.FromResult(Result());

        public Task<ExpansionResult> ExpandAsync(
            IReadOnlyList<Order> orders,
            InventorySnapshot inventory,
            RecipeSelectionContext selectionContext)
            => Task.FromResult(Result());

        private ExpansionResult Result() => new()
        {
            Success = true,
            SubOrders = subOrders.ToList(),
        };
    }

    private sealed class MutableInventoryProvider : IInventoryProvider
    {
        private readonly Dictionary<uint, (int Total, int Hq)> _items = [];

        public void Add(uint itemId, int total, int hq = 0)
        {
            _items.TryGetValue(itemId, out var current);
            _items[itemId] = (current.Total + total, current.Hq + hq);
        }

        public InventorySnapshot GetSnapshot() => new()
        {
            Items = new Dictionary<uint, (int Total, int Hq)>(_items),
            EmptySlots = 100,
        };
    }

    private sealed class RecordingStepExecutor(
        StepType stepType,
        List<StepType> calls,
        MutableInventoryProvider inventory) : IPlanStepExecutor
    {
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [stepType];
        public string? UnavailableReason { get; init; }

        public Task<PlanStepExecutionResult> ExecuteAsync(
            PlanStep step,
            CancellationToken cancellationToken = default)
        {
            calls.Add(step.Type);
            inventory.Add(step.ItemId, step.OutputQuantity > 0 ? step.OutputQuantity : step.Quantity);
            return Task.FromResult(PlanStepExecutionResult.Completed());
        }
    }

    private sealed class BlockingStepExecutor(TaskCompletionSource entered) : IPlanStepExecutor
    {
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Gather];
        public CancellationToken LastToken { get; private set; }

        public async Task<PlanStepExecutionResult> ExecuteAsync(
            PlanStep step,
            CancellationToken cancellationToken = default)
        {
            LastToken = cancellationToken;
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return PlanStepExecutionResult.Completed();
        }
    }

    private sealed class BlockingBatchPurchaseExecutor(TaskCompletionSource entered)
        : IPlanStepExecutor, IPlanStepBatchExecutor
    {
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Purchase];
        public CancellationToken CompleteToken { get; private set; }

        public Task<PlanStepExecutionResult> BeginBatchAsync(
            IReadOnlyList<PlanStep> steps,
            CancellationToken cancellationToken = default)
            => Task.FromResult(PlanStepExecutionResult.Completed());

        public async Task<PlanStepExecutionResult> ExecuteAsync(
            PlanStep step,
            CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return PlanStepExecutionResult.Completed();
        }

        public Task<PlanStepExecutionResult> CompleteBatchAsync(
            CancellationToken cancellationToken = default)
        {
            CompleteToken = cancellationToken;
            return Task.FromResult(PlanStepExecutionResult.Cancelled());
        }
    }

    private sealed class IndeterminateStepExecutor : IPlanStepExecutor
    {
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Gather];

        public Task<PlanStepExecutionResult> ExecuteAsync(
            PlanStep step,
            CancellationToken cancellationToken = default)
            => Task.FromResult(PlanStepExecutionResult.Indeterminate(
                "External request may still be running."));
    }

    private sealed class NqFallbackStepExecutor(MutableInventoryProvider inventory) : IPlanStepExecutor
    {
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Purchase];

        public Task<PlanStepExecutionResult> ExecuteAsync(
            PlanStep step,
            CancellationToken cancellationToken = default)
        {
            inventory.Add(step.ItemId, step.Quantity);
            return Task.FromResult(PlanStepExecutionResult.Completed(
                "proven NQ fallback",
                inventoryRequireHq: false));
        }
    }

    private sealed class RecordingBatchPurchaseExecutor(
        List<string> calls,
        MutableInventoryProvider inventory) : IPlanStepExecutor, IPlanStepBatchExecutor
    {
        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Purchase];

        public Task<PlanStepExecutionResult> BeginBatchAsync(
            IReadOnlyList<PlanStep> steps,
            CancellationToken cancellationToken = default)
        {
            calls.Add($"begin:{string.Join(',', steps.Select(step => step.ItemId))}");
            return Task.FromResult(PlanStepExecutionResult.Completed());
        }

        public Task<PlanStepExecutionResult> ExecuteAsync(
            PlanStep step,
            CancellationToken cancellationToken = default)
        {
            calls.Add($"buy:{step.ItemId}");
            inventory.Add(step.ItemId, step.OutputQuantity);
            return Task.FromResult(PlanStepExecutionResult.Completed());
        }

        public Task<PlanStepExecutionResult> CompleteBatchAsync(
            CancellationToken cancellationToken = default)
        {
            calls.Add("complete");
            return Task.FromResult(PlanStepExecutionResult.Completed());
        }
    }

    private sealed class ListRecipeProvider(params CraftRecipe[] recipes) : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId) => recipes.FirstOrDefault(r => r.ItemResultId == itemId);
        public CraftRecipe? GetRecipe(uint recipeId) => recipes.FirstOrDefault(r => r.RecipeId == recipeId);
        public bool HasRecipe(uint itemId) => recipes.Any(r => r.ItemResultId == itemId);
    }

    private sealed class EmptyRecipeProvider : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId) => null;
        public CraftRecipe? GetRecipe(uint recipeId) => null;
        public bool HasRecipe(uint itemId) => false;
    }

    private sealed class StaticGameStateProvider(GameState state) : IGameStateProvider
    {
        public GameState GetState() => state;
    }

    private sealed class NullLogger : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception ex, string message) { }
    }
}
