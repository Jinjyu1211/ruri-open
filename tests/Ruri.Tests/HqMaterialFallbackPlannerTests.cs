using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Crafting.Execution;
using Ruri.Planning.Market;
using Xunit;

namespace Ruri.Tests;

public sealed class HqMaterialFallbackPlannerTests
{
    [Fact]
    public async Task PrepareAsync_AllNqStillReachesMaximumQuality_AuthorizesNqFallback()
    {
        var recipe = Recipe();
        var planner = new HqMaterialFallbackPlanner(
            new RecipeProvider(recipe),
            new GameStateProvider(),
            new PreflightEvaluator(CraftPreflightEvaluation.Ready(
                startingQuality: 0,
                projectedQuality: recipe.CraftQualityMax,
                detail: "solved from zero")));

        var prepared = await planner.PrepareAsync(
        [
            new Order { ItemId = recipe.ItemResultId, Quantity = 1, Hq = true },
        ]);

        var order = Assert.Single(prepared);
        var policy = Assert.Contains(200u, order.MaterialFallbackPolicies);
        Assert.True(policy.AllowNqMarketPurchase);
        Assert.True(policy.NqQualityProven);
    }

    [Fact]
    public async Task PrepareAsync_ZeroQualityRouteNotProven_DoesNotAuthorizeNqFallback()
    {
        var recipe = Recipe();
        var planner = new HqMaterialFallbackPlanner(
            new RecipeProvider(recipe),
            new GameStateProvider(),
            new PreflightEvaluator(CraftPreflightEvaluation.Rejected("not solved")));

        var prepared = await planner.PrepareAsync(
        [
            new Order { ItemId = recipe.ItemResultId, Quantity = 1, Hq = true },
        ]);

        Assert.Empty(Assert.Single(prepared).MaterialFallbackPolicies);
    }

    private static CraftRecipe Recipe() => new()
    {
        RecipeId = 10,
        ItemResultId = 100,
        ClassJobId = 8,
        CanHq = true,
        CraftLevel = 100,
        CraftDurability = 70,
        CraftProgress = 1000,
        CraftQualityMax = 5000,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
        Ingredients = [(200, 2)],
        IngredientQuality = [new CraftIngredientQuality(200, 2, CanBeHq: true, ItemLevel: 100)],
    };

    private sealed class RecipeProvider(CraftRecipe recipe) : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId) => itemId == recipe.ItemResultId ? recipe : null;
        public IReadOnlyList<CraftRecipe> FindRecipes(uint itemId)
            => itemId == recipe.ItemResultId ? [recipe] : [];
        public CraftRecipe? GetRecipe(uint recipeId) => recipeId == recipe.RecipeId ? recipe : null;
        public bool HasRecipe(uint itemId) => itemId == recipe.ItemResultId;
    }

    private sealed class GameStateProvider : IGameStateProvider
    {
        public GameState GetState() => new()
        {
            IsLoggedIn = true,
            CurrentClassJobId = 8,
            CurrentLevel = 100,
            Craftsmanship = 5000,
            Control = 5000,
            MaxCraftingPoints = 700,
            UnlockedManipulation = true,
            FreeInventorySlots = 10,
            GearDurabilityPercent = 100,
        };
    }

    private sealed class PreflightEvaluator(CraftPreflightEvaluation result) : ICraftPreflightEvaluator
    {
        public Task<CraftPreflightEvaluation> EvaluateAsync(
            CraftState craft,
            int startingQuality,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal(0, startingQuality);
            Assert.True(craft.RequireHq);
            return Task.FromResult(result);
        }
    }
}
