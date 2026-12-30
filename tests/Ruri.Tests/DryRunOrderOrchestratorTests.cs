using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

public sealed class DryRunOrderOrchestratorTests
{
    [Fact]
    public async Task ProcessDryRun_ExpandsImportedOrdersAsOneBatch()
    {
        var expander = new RecordingExpander
        {
            BatchHandler = orders => Success(orders.Select(order => new ExpandedSubOrder
            {
                ItemId = order.ItemId,
                Quantity = order.Quantity,
                ProducedQuantity = order.Quantity,
                Source = MaterialSourceType.Inventory,
            }).ToList()),
        };
        var orchestrator = Create(expander, new StubRecipeProvider());

        var result = await orchestrator.ProcessDryRunAsync(
            """[{"ItemId":10,"Quantity":1},{"ItemId":20,"Quantity":2}]""");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, expander.BatchCallCount);
        Assert.Equal(new uint[] { 10, 20 }, expander.LastBatch.Select(order => order.ItemId));
    }

    [Fact]
    public async Task ProcessDryRun_PrefersProfileJobButAllowsCrossJobDependencies()
    {
        var expander = new RecordingExpander
        {
            BatchHandler = _ => Success(
            [
                new ExpandedSubOrder
                {
                    ItemId = 10,
                    Quantity = 1,
                    ProducedQuantity = 1,
                    Source = MaterialSourceType.Inventory,
                },
            ]),
        };
        var orchestrator = Create(expander, new StubRecipeProvider());
        var profile = new DryRunProfile
        {
            Craftsmanship = 100,
            Control = 100,
            CraftingPoints = 100,
            Level = 100,
            ClassJobId = 14,
        };

        var result = await orchestrator.ProcessDryRunAsync(
            """{"ItemId":10,"Quantity":1}""",
            profile);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(14u, expander.LastSelectionContext.CurrentClassJobId);
        Assert.True(expander.LastSelectionContext.Allows(15));
        Assert.Equal(1, expander.LastSelectionContext.GetPreferenceRank(15));
    }

    [Fact]
    public async Task ProcessDryRun_CrossJobRecipeUsesActiveStatsForPlanning()
    {
        var recipe = new CraftRecipe
        {
            RecipeId = 700,
            ItemResultId = 30,
            AmountResult = 1,
            ClassJobId = 15,
            CraftLevel = 1,
            CraftDurability = 40,
            CraftProgress = 1,
            CraftQualityMax = 1,
            CraftProgressDivider = 100,
            CraftProgressModifier = 100,
            CraftQualityDivider = 100,
            CraftQualityModifier = 100,
            CanHq = true,
        };
        var expander = new RecordingExpander
        {
            BatchHandler = _ => Success(
            [
                new ExpandedSubOrder
                {
                    ItemId = recipe.ItemResultId,
                    Quantity = 1,
                    CraftCount = 1,
                    ProducedQuantity = 1,
                    RecipeId = recipe.RecipeId,
                    Source = MaterialSourceType.Craft,
                },
            ]),
        };
        var orchestrator = Create(expander, new SingleRecipeProvider(recipe));
        var profile = new DryRunProfile
        {
            Craftsmanship = 1000,
            Control = 1000,
            CraftingPoints = 500,
            Level = 100,
            ClassJobId = 14,
            UnlockedManipulation = true,
        };

        var result = await orchestrator.ProcessDryRunAsync(
            """{"ItemId":30,"Quantity":1}""",
            profile);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain(result.Plan.Steps, step =>
            step.FailureReason?.Contains("requires job", StringComparison.Ordinal) == true);
    }

    [Fact]
    public async Task ProcessDryRun_ExpansionFailureReturnsBeforePlan()
    {
        var expander = new RecordingExpander
        {
            BatchHandler = _ => new ExpansionResult
            {
                Success = false,
                ErrorMessage = "dependency expansion failed",
            },
        };
        var orchestrator = Create(expander, new ThrowingRecipeProvider());

        var result = await orchestrator.ProcessDryRunAsync(
            """{"ItemId":10,"Quantity":1}""");

        Assert.False(result.Success);
        Assert.Contains("dependency expansion failed", result.ErrorMessage);
        Assert.DoesNotContain(result.Timeline, entry => entry.Phase == "Plan");
    }

    [Fact]
    public async Task ProcessDryRun_DeferredStepCannotReportSuccess()
    {
        var expander = new RecordingExpander
        {
            BatchHandler = _ => Success(
            [
                new ExpandedSubOrder
                {
                    ItemId = 30,
                    Quantity = 4,
                    ProducedQuantity = 4,
                    Source = MaterialSourceType.Gather,
                },
            ]),
        };
        var orchestrator = Create(expander, new StubRecipeProvider());

        var result = await orchestrator.ProcessDryRunAsync(
            """{"ItemId":30,"Quantity":4}""");

        Assert.False(result.Success);
        Assert.Equal(PlanStatus.Failed, result.Plan.Status);
        Assert.Contains(result.Plan.Steps, step => step.Status == StepStatus.Deferred);
    }

    [Fact]
    public async Task ProcessDryRun_ConcurrentSimulations_AreReportedInPlanOrder()
    {
        // Several independent crafts (solved side by side since 2026-10-18) plus one step whose
        // recipe is missing: statuses, craft results and the timeline still follow the plan order.
        var recipes = new[] { TrivialRecipe(701, 31), TrivialRecipe(703, 33), TrivialRecipe(704, 34), TrivialRecipe(705, 35) };
        var expander = new RecordingExpander
        {
            BatchHandler = _ => Success(
                new uint[] { 31, 32, 33, 34, 35 }.Select(item => new ExpandedSubOrder
                {
                    ItemId = item,
                    Quantity = 1,
                    CraftCount = 1,
                    ProducedQuantity = 1,
                    RecipeId = 670 + item,
                    Source = MaterialSourceType.Craft,
                }).ToList()),
        };
        var orchestrator = Create(expander, new MultiRecipeProvider(recipes));
        var profile = new DryRunProfile
        {
            Craftsmanship = 1000,
            Control = 1000,
            CraftingPoints = 500,
            Level = 100,
            ClassJobId = 15,
            UnlockedManipulation = true,
        };

        var result = await orchestrator.ProcessDryRunAsync(
            """[{"ItemId":31,"Quantity":1}]""",
            profile);

        var steps = result.Plan.Steps;
        Assert.Equal(5, steps.Count);
        var missing = Assert.Single(steps, step => step.ItemId == 32);
        Assert.Equal(StepStatus.Failed, missing.Status);
        Assert.Equal("找不到配方 702", missing.FailureReason);
        Assert.All(steps.Where(step => step.ItemId != 32), step => Assert.Equal(StepStatus.Completed, step.Status));
        var executed = result.Timeline.Where(entry => entry.Phase == "Execute").ToArray();
        Assert.Equal(steps.Count, executed.Length);
        for (var index = 0; index < steps.Count; index++)
        {
            if (steps[index].ItemId == 32)
                Assert.Equal("找不到配方 702", executed[index].Detail);
            else
                Assert.StartsWith($"物品 {steps[index].ItemId}：", executed[index].Detail, StringComparison.Ordinal);
        }

        Assert.Equal(4, result.CraftResults.Count);
        Assert.All(result.CraftResults, craft => Assert.True(craft.Success));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Omni Toolbox IPC 宿主当前不可用")]
    public async Task ProcessDryRun_PurchaseStepFollowsLiveExecutorReadiness(string? unavailable)
    {
        var expander = new RecordingExpander
        {
            BatchHandler = _ => Success(
            [
                new ExpandedSubOrder
                {
                    ItemId = 40,
                    Quantity = 3,
                    ProducedQuantity = 3,
                    Source = MaterialSourceType.MarketBoard,
                },
            ]),
        };
        var orchestrator = Create(expander, new StubRecipeProvider());
        var probe = new StubPurchaseExecutor(unavailable);

        var result = await orchestrator.ProcessDryRunAsync(
            """{"ItemId":40,"Quantity":3}""",
            new Ruri.Core.Execution.PlanStepExecutorRegistry([probe]));

        var step = Assert.Single(result.Plan.Steps);
        Assert.Equal(StepType.Purchase, step.Type);
        Assert.Equal(1, probe.Probes);
        Assert.Equal(0, probe.Executions);
        if (unavailable is null)
        {
            Assert.True(result.Success);
            Assert.Equal(StepStatus.Pending, step.Status);
            Assert.Null(step.FailureReason);
        }
        else
        {
            Assert.False(result.Success);
            Assert.Equal(StepStatus.Deferred, step.Status);
            Assert.Contains(unavailable, step.FailureReason);
            Assert.DoesNotContain("adapter", step.FailureReason);
        }
    }

    [Fact]
    public async Task ProcessDryRun_VendorAndMarketPurchasesAreProbedPerSource()
    {
        var expander = new RecordingExpander
        {
            BatchHandler = _ => Success(
            [
                new ExpandedSubOrder
                {
                    ItemId = 40,
                    Quantity = 3,
                    ProducedQuantity = 3,
                    Source = MaterialSourceType.MarketBoard,
                },
                new ExpandedSubOrder
                {
                    ItemId = 41,
                    Quantity = 2,
                    ProducedQuantity = 2,
                    Source = MaterialSourceType.Vendor,
                },
                new ExpandedSubOrder
                {
                    ItemId = 42,
                    Quantity = 1,
                    ProducedQuantity = 1,
                    Source = MaterialSourceType.Vendor,
                },
            ]),
        };
        var orchestrator = Create(expander, new StubRecipeProvider());
        var probe = new StubSourcePurchaseExecutor(marketUnavailable: "VoidMarketBoard 未启用");

        var result = await orchestrator.ProcessDryRunAsync(
            """{"ItemId":40,"Quantity":3}""",
            new Ruri.Core.Execution.PlanStepExecutorRegistry([probe]));

        Assert.Equal(
            new[] { MaterialSourceType.MarketBoard, MaterialSourceType.Vendor }.Order().ToArray(),
            probe.ProbedSources.Order().ToArray());
        Assert.Equal(0, probe.Executions);
        var market = Assert.Single(result.Plan.Steps, step => step.Source == MaterialSourceType.MarketBoard);
        Assert.Equal(StepStatus.Deferred, market.Status);
        Assert.Contains("VoidMarketBoard 未启用", market.FailureReason);
        Assert.All(
            result.Plan.Steps.Where(step => step.Source == MaterialSourceType.Vendor),
            step => Assert.Equal(StepStatus.Pending, step.Status));
    }

    private sealed class StubSourcePurchaseExecutor(string? marketUnavailable)
        : Ruri.Core.Execution.IPlanStepExecutor,
          Ruri.Core.Execution.IPlanStepReadinessProbe,
          Ruri.Core.Execution.IPlanStepSourceReadinessProbe
    {
        public List<MaterialSourceType> ProbedSources { get; } = [];
        public int Executions { get; private set; }

        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Purchase];

        public Task<string?> CheckReadinessAsync(System.Threading.CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The source-aware probe must be used.");

        public Task<string?> CheckReadinessAsync(
            MaterialSourceType source, System.Threading.CancellationToken cancellationToken = default)
        {
            ProbedSources.Add(source);
            return Task.FromResult(source == MaterialSourceType.MarketBoard ? marketUnavailable : null);
        }

        public Task<Ruri.Core.Execution.PlanStepExecutionResult> ExecuteAsync(
            PlanStep step, System.Threading.CancellationToken cancellationToken = default)
        {
            Executions++;
            return Task.FromResult(Ruri.Core.Execution.PlanStepExecutionResult.Completed());
        }
    }

    private sealed class StubPurchaseExecutor(string? unavailable)
        : Ruri.Core.Execution.IPlanStepExecutor, Ruri.Core.Execution.IPlanStepReadinessProbe
    {
        public int Probes { get; private set; }
        public int Executions { get; private set; }

        public IReadOnlyCollection<StepType> SupportedStepTypes { get; } = [StepType.Purchase];

        public Task<string?> CheckReadinessAsync(System.Threading.CancellationToken cancellationToken = default)
        {
            Probes++;
            return Task.FromResult(unavailable);
        }

        public Task<Ruri.Core.Execution.PlanStepExecutionResult> ExecuteAsync(
            PlanStep step, System.Threading.CancellationToken cancellationToken = default)
        {
            Executions++;
            return Task.FromResult(Ruri.Core.Execution.PlanStepExecutionResult.Completed());
        }
    }

    private static CraftRecipe TrivialRecipe(uint recipeId, uint itemId) => new()
    {
        RecipeId = recipeId,
        ItemResultId = itemId,
        AmountResult = 1,
        ClassJobId = 15,
        CraftLevel = 1,
        CraftDurability = 40,
        CraftProgress = 1,
        CraftQualityMax = 1,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
        CanHq = true,
    };

    private static OrderOrchestrator Create(
        IOrderExpander expander,
        IRecipeProvider recipes)
        => new(expander, recipes, new StubInventoryProvider());

    private static ExpansionResult Success(List<ExpandedSubOrder> subOrders) => new()
    {
        Success = true,
        SubOrders = subOrders,
    };

    private sealed class RecordingExpander : IOrderExpander
    {
        public required Func<IReadOnlyList<Order>, ExpansionResult> BatchHandler { get; init; }
        public int BatchCallCount { get; private set; }
        public IReadOnlyList<Order> LastBatch { get; private set; } = [];
        public RecipeSelectionContext LastSelectionContext { get; private set; }
            = RecipeSelectionContext.Unrestricted;

        public Task<ExpansionResult> ExpandAsync(
            Order order,
            InventorySnapshot inventory,
            RecipeSelectionContext selectionContext)
            => ExpandAsync([order], inventory, selectionContext);

        public Task<ExpansionResult> ExpandAsync(
            IReadOnlyList<Order> orders,
            InventorySnapshot inventory,
            RecipeSelectionContext selectionContext)
        {
            BatchCallCount++;
            LastBatch = orders.ToArray();
            LastSelectionContext = selectionContext;
            return Task.FromResult(BatchHandler(orders));
        }
    }

    private class StubRecipeProvider : IRecipeProvider
    {
        public virtual CraftRecipe? FindRecipe(uint itemId) => null;
        public virtual CraftRecipe? GetRecipe(uint recipeId) => null;
        public virtual bool HasRecipe(uint itemId) => false;
    }

    private sealed class ThrowingRecipeProvider : StubRecipeProvider
    {
        public override CraftRecipe? FindRecipe(uint itemId)
            => throw new InvalidOperationException("PlanBuilder must not be reached");
    }

    private sealed class SingleRecipeProvider(CraftRecipe recipe) : StubRecipeProvider
    {
        public override CraftRecipe? FindRecipe(uint itemId)
            => itemId == recipe.ItemResultId ? recipe : null;

        public override CraftRecipe? GetRecipe(uint recipeId)
            => recipeId == recipe.RecipeId ? recipe : null;

        public override bool HasRecipe(uint itemId)
            => itemId == recipe.ItemResultId;
    }

    private sealed class MultiRecipeProvider(CraftRecipe[] recipes) : StubRecipeProvider
    {
        public override CraftRecipe? FindRecipe(uint itemId)
            => recipes.FirstOrDefault(recipe => recipe.ItemResultId == itemId);

        public override CraftRecipe? GetRecipe(uint recipeId)
            => recipes.FirstOrDefault(recipe => recipe.RecipeId == recipeId);

        public override bool HasRecipe(uint itemId)
            => recipes.Any(recipe => recipe.ItemResultId == itemId);
    }

    private sealed class StubInventoryProvider : IInventoryProvider
    {
        public InventorySnapshot GetSnapshot() => new()
        {
            Items = [],
            EmptySlots = 100,
        };
    }
}
