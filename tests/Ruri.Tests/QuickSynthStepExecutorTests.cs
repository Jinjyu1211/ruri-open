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

public sealed class QuickSynthStepExecutorTests
{
    [Fact]
    public async Task ExecuteAsync_MoreThanNinetyNineCrafts_SplitsAndVerifiesBatches()
    {
        var inventory = new MutableInventory();
        var service = new FakeQuickSynthesisService(crafts => inventory.Add(500, crafts * 2));
        var executor = new QuickSynthStepExecutor(
            new RecipeProvider(Recipe(amountResult: 2)),
            inventory,
            service);

        var result = await executor.ExecuteAsync(new PlanStep
        {
            Type = StepType.QuickSynth,
            ItemId = 500,
            RecipeId = 50,
            Quantity = 120,
            OutputQuantity = 240,
        });

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
        Assert.Equal(new[] { 99, 21 }, service.Batches);
        Assert.Equal(240, inventory.GetSnapshot().GetItemCount(500).Total);
    }

    [Fact]
    public async Task ExecuteAsync_ProviderCompletesWithoutInventoryDelta_FailsIndeterminate()
    {
        var inventory = new MutableInventory();
        var service = new FakeQuickSynthesisService(_ => { });
        var executor = new QuickSynthStepExecutor(
            new RecipeProvider(Recipe()),
            inventory,
            service,
            inventoryConfirmationTimeout: System.TimeSpan.FromMilliseconds(10),
            inventoryPollInterval: System.TimeSpan.FromMilliseconds(1));

        var result = await executor.ExecuteAsync(new PlanStep
        {
            Type = StepType.QuickSynth,
            ItemId = 500,
            RecipeId = 50,
            Quantity = 1,
            OutputQuantity = 1,
        });

        Assert.Equal(PlanStepExecutionDisposition.Indeterminate, result.Disposition);
        Assert.Equal(1, service.StopCount);
    }

    [Fact]
    public async Task ExecuteAsync_InventoryUpdatesAfterProviderCompletion_WaitsForDelta()
    {
        var inventory = new MutableInventory();
        var update = Task.CompletedTask;
        var service = new FakeQuickSynthesisService(crafts =>
        {
            update = Task.Run(async () =>
            {
                await Task.Delay(20);
                inventory.Add(500, crafts);
            });
        });
        var executor = new QuickSynthStepExecutor(
            new RecipeProvider(Recipe()),
            inventory,
            service,
            inventoryConfirmationTimeout: System.TimeSpan.FromMilliseconds(200),
            inventoryPollInterval: System.TimeSpan.FromMilliseconds(1));

        var result = await executor.ExecuteAsync(new PlanStep
        {
            Type = StepType.QuickSynth,
            ItemId = 500,
            RecipeId = 50,
            Quantity = 1,
            OutputQuantity = 1,
        });
        await update;

        Assert.Equal(PlanStepExecutionDisposition.Completed, result.Disposition);
    }

    [Fact]
    public async Task ExecuteAsync_HqQuickSynthesis_IsRejectedBeforeDispatch()
    {
        var inventory = new MutableInventory();
        var service = new FakeQuickSynthesisService(_ => { });
        var executor = new QuickSynthStepExecutor(
            new RecipeProvider(Recipe()),
            inventory,
            service);

        var result = await executor.ExecuteAsync(new PlanStep
        {
            Type = StepType.QuickSynth,
            ItemId = 500,
            RecipeId = 50,
            Quantity = 1,
            OutputQuantity = 1,
            RequireHq = true,
        });

        Assert.Equal(PlanStepExecutionDisposition.Rejected, result.Disposition);
        Assert.Empty(service.Batches);
    }

    private static CraftRecipe Recipe(int amountResult = 1) => new()
    {
        RecipeId = 50,
        ItemResultId = 500,
        AmountResult = amountResult,
        ClassJobId = 8,
        CanQuickSynth = true,
    };

    private sealed class RecipeProvider(CraftRecipe recipe) : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId) => itemId == recipe.ItemResultId ? recipe : null;
        public IReadOnlyList<CraftRecipe> FindRecipes(uint itemId)
            => itemId == recipe.ItemResultId ? [recipe] : [];
        public CraftRecipe? GetRecipe(uint recipeId) => recipeId == recipe.RecipeId ? recipe : null;
        public bool HasRecipe(uint itemId) => itemId == recipe.ItemResultId;
    }

    private sealed class MutableInventory : IInventoryProvider
    {
        private int _total;

        public void Add(uint itemId, int quantity) => _total += quantity;

        public InventorySnapshot GetSnapshot() => new()
        {
            EmptySlots = 10,
            Items = new Dictionary<uint, (int Total, int Hq)> { [500] = (_total, 0) },
        };
    }

    private sealed class FakeQuickSynthesisService(System.Action<int> onBatch)
        : IQuickSynthesisService
    {
        public List<int> Batches { get; } = [];
        public int StopCount { get; private set; }

        public Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(IntegrationStatus.Available("NativeQuickSynthesis", false));

        public Task<ExternalRunResult> ExecuteBatchAsync(
            uint recipeId,
            uint classJobId,
            int craftCount,
            CancellationToken cancellationToken = default)
        {
            Batches.Add(craftCount);
            onBatch(craftCount);
            return Task.FromResult(ExternalRunResult.Completed());
        }

        public Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            return Task.FromResult(ExternalRunResult.Completed());
        }

        public void Dispose()
        {
        }
    }
}
