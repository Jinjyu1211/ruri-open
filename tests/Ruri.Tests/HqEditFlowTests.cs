using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Reproduces the reported flow: an order is checked without HQ, HQ is toggled
/// afterwards (the plan page edits the same order), and the batch executes. The
/// re-prepared plan must carry the HQ requirement through to the craft step —
/// a stale dry-run result must never gate the fresh expansion.
/// </summary>
public sealed class HqEditFlowTests
{
    private sealed class MockRecipeProvider : IRecipeProvider
    {
        private readonly Dictionary<uint, CraftRecipe> _recipes = new();
        public void AddRecipe(CraftRecipe recipe) => _recipes[recipe.ItemResultId] = recipe;
        public CraftRecipe? FindRecipe(uint itemId) => _recipes.TryGetValue(itemId, out var r) ? r : null;
        public CraftRecipe? GetRecipe(uint recipeId) => _recipes.Values.FirstOrDefault(r => r.RecipeId == recipeId);
        public bool HasRecipe(uint itemId) => _recipes.ContainsKey(itemId);
    }

    private sealed class MockInventoryProvider : IInventoryProvider
    {
        // The material for every mock recipe (9xxx items) is already in stock so the
        // expansion does not need a source for it.
        public InventorySnapshot Snapshot { get; set; } = new()
        {
            Items = new Dictionary<uint, (int Total, int Hq)> { [9050u] = (10, 10) },
            EmptySlots = 100,
        };
        public InventorySnapshot GetSnapshot() => Snapshot;
    }

    private static CraftRecipe HqCapableRecipe(uint resultItemId)
        => new()
        {
            RecipeId = 900 + resultItemId,
            ItemResultId = resultItemId,
            CanQuickSynth = false,
            Ingredients = new[] { (9000u + resultItemId, 1) },
            IngredientQuality = new[] { new CraftIngredientQuality(9000u + resultItemId, 1, true, 100) },
            AmountResult = 1,
            CanHq = true,
            CraftDurability = 70,
            CraftProgress = 100,
            CraftQualityMax = 1000,
        };

    [Fact]
    public async Task TogglingHqAfterDryRun_RequiresHqOnFreshExpansion()
    {
        var recipes = new MockRecipeProvider();
        recipes.AddRecipe(HqCapableRecipe(50));
        var orchestrator = new OrderOrchestrator(
            new OrderExpander(recipes), recipes, new MockInventoryProvider());

        // Step 1: check the plan with HQ off (the user's orders-page state).
        var nqResult = await orchestrator.ProcessDryRunAsync(
            """[{"ItemId":50,"Quantity":2,"Hq":false}]""",
            Profile());
        Assert.True(nqResult.Success, nqResult.ErrorMessage);
        Assert.DoesNotContain(nqResult.Plan.Steps, s => s.RequireHq);

        // Step 2: the same order is edited to HQ in the plan page, then the batch
        // executes without a re-check. Execution must re-prepare from the current
        // orders, not reuse anything from the dry run above.
        var hqResult = await orchestrator.ProcessDryRunAsync(
            """[{"ItemId":50,"Quantity":2,"Hq":true}]""",
            Profile());
        Assert.True(hqResult.Success, hqResult.ErrorMessage);
        var hqStep = hqResult.Plan.Steps.SingleOrDefault(s => s.ItemId == 50);
        Assert.NotNull(hqStep);
        Assert.True(hqStep.RequireHq, "fresh expansion must honour the HQ toggle");
    }

    [Fact]
    public async Task TogglingHqOffAfterHqDryRun_DropsRequirement()
    {
        var recipes = new MockRecipeProvider();
        recipes.AddRecipe(HqCapableRecipe(50));
        var orchestrator = new OrderOrchestrator(
            new OrderExpander(recipes), recipes, new MockInventoryProvider());

        var hqFirst = await orchestrator.ProcessDryRunAsync(
            """[{"ItemId":50,"Quantity":1,"Hq":true}]""",
            Profile());
        Assert.True(hqFirst.Success, hqFirst.ErrorMessage);
        Assert.Contains(hqFirst.Plan.Steps, s => s.RequireHq);

        var nqSecond = await orchestrator.ProcessDryRunAsync(
            """[{"ItemId":50,"Quantity":1,"Hq":false}]""",
            Profile());
        Assert.True(nqSecond.Success, nqSecond.ErrorMessage);
        Assert.DoesNotContain(nqSecond.Plan.Steps, s => s.RequireHq);
    }

    private static DryRunProfile Profile() => new()
    {
        Craftsmanship = 100,
        Control = 100,
        CraftingPoints = 300,
        Level = 80,
    };
}
