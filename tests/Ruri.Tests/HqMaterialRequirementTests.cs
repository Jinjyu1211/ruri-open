using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Crafting.Execution;
using Ruri.Planning;
using Ruri.Planning.Market;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// HQ orders only force HQ materials where the solver cannot prove the craft reaches maximum
/// quality from NQ materials — at the order's recipe and again at every HQ intermediate.
/// </summary>
public sealed class HqMaterialRequirementTests
{
    // Root 100 (job 8) <- intermediate 200 (job 9) <- gathered ore 300.
    private static readonly CraftRecipe Root = Recipe(10, item: 100, job: 8, (200, 1));
    private static readonly CraftRecipe Intermediate = Recipe(20, item: 200, job: 9, (300, 2));

    [Fact]
    public async Task HqIntermediate_ThatReachesHqFromNqOre_LetsTheOreBeGatheredNq()
    {
        var evaluator = new Evaluator(craft => craft.RecipeId == 20);
        var planner = new HqMaterialFallbackPlanner(Recipes(), new Game(job: 8), evaluator);
        var order = new Order { ItemId = 100, Quantity = 1, Hq = true };
        var expander = new OrderExpander(Recipes(), new Gatherable(300));

        // Before: HQ propagates all the way down and gathering cannot guarantee HQ ore.
        var before = await expander.ExpandAsync(order, Inventory());
        Assert.False(before.Success);

        var prepared = Assert.Single(await planner.PrepareAsync([order]));
        Assert.False(prepared.MaterialQualityOverrides[300]);
        Assert.False(prepared.MaterialQualityOverrides.ContainsKey(200)); // still HQ (root unproven)

        var after = await expander.ExpandAsync(prepared, Inventory());
        Assert.True(after.Success, after.ErrorMessage);
        var intermediate = Assert.Single(Assert.Single(after.SubOrders).Dependencies);
        Assert.True(intermediate.RequireHq);
        var ore = Assert.Single(intermediate.Dependencies);
        Assert.Equal(MaterialSourceType.Gather, ore.Source);
        Assert.False(ore.RequireHq);
    }

    [Fact]
    public async Task ProvenRootRecipe_MakesItsMaterialsNq_EvenWhenPlannedFromAnotherCrafterJob()
    {
        var evaluator = new Evaluator(_ => true);
        var planner = new HqMaterialFallbackPlanner(Recipes(), new Game(job: 10), evaluator);

        var prepared = Assert.Single(await planner.PrepareAsync([new Order { ItemId = 100, Quantity = 1, Hq = true }]));

        Assert.False(prepared.MaterialQualityOverrides[200]);
        Assert.True(prepared.MaterialFallbackPolicies[200].NqQualityProven);
        // Another job's tools are unknown: the estimate uses the current crafter's stats with a margin.
        var proof = Assert.Single(evaluator.Crafts, craft => craft.RecipeId == 10);
        Assert.Equal((int)(4000 * HqMaterialFallbackPlanner.OtherJobStatMargin), proof.StatCraftsmanship);
        Assert.Equal((int)(4000 * HqMaterialFallbackPlanner.OtherJobStatMargin), proof.StatControl);
    }

    [Fact]
    public async Task NotOnACrafterJob_KeepsTheDefaultHqRequirement()
    {
        var evaluator = new Evaluator(_ => true);
        var planner = new HqMaterialFallbackPlanner(Recipes(), new Game(job: 19, stats: 0), evaluator);

        var prepared = Assert.Single(await planner.PrepareAsync([new Order { ItemId = 100, Quantity = 1, Hq = true }]));

        Assert.Empty(prepared.MaterialQualityOverrides);
        Assert.Empty(evaluator.Crafts);
    }

    [Fact]
    public async Task ExplicitUserChoice_IsKeptAndItsSubtreeIsStillProven()
    {
        var evaluator = new Evaluator(_ => true);
        var planner = new HqMaterialFallbackPlanner(Recipes(), new Game(job: 8), evaluator);
        var order = new Order
        {
            ItemId = 100,
            Quantity = 1,
            Hq = true,
            MaterialQualityOverrides = new Dictionary<uint, bool> { [200] = true },
        };

        var prepared = Assert.Single(await planner.PrepareAsync([order]));

        Assert.True(prepared.MaterialQualityOverrides[200]);
        Assert.False(prepared.MaterialQualityOverrides[300]);
    }

    [Fact]
    public async Task MaterialNeededHqByOneParentAndNqByAnother_KeepsTheSafeDefault()
    {
        // The root needs HQ ore directly (unproven), the intermediate reaches HQ from NQ ore.
        var root = Recipe(10, item: 100, job: 8, (200, 1), (300, 1));
        var recipes = new RecipeBook(root, Intermediate);
        var evaluator = new Evaluator(craft => craft.RecipeId == 20);
        var planner = new HqMaterialFallbackPlanner(recipes, new Game(job: 8), evaluator);

        var prepared = Assert.Single(await planner.PrepareAsync([new Order { ItemId = 100, Quantity = 1, Hq = true }]));

        Assert.False(prepared.MaterialQualityOverrides.ContainsKey(300));
        Assert.False(prepared.MaterialQualityOverrides.ContainsKey(200));
    }

    [Fact]
    public async Task RepeatedPreparation_ReusesCachedProofs()
    {
        var evaluator = new Evaluator(craft => craft.RecipeId == 20);
        var planner = new HqMaterialFallbackPlanner(Recipes(), new Game(job: 8), evaluator);
        var order = new Order { ItemId = 100, Quantity = 1, Hq = true };

        await planner.PrepareAsync([order]);
        var calls = evaluator.Crafts.Count;
        await planner.PrepareAsync([order]);

        Assert.Equal(calls, evaluator.Crafts.Count);
    }

    [Fact]
    public async Task OnACombatJob_ThisCharactersRecordedStatsForTheRecipeJobAreUsed()
    {
        var memory = new CrafterStatsMemory();
        memory.Observe(new Game(job: 8, stats: 3000).GetState(), System.DateTimeOffset.UtcNow);
        var combat = new Game(job: 19, stats: 0);
        memory.Observe(combat.GetState(), System.DateTimeOffset.UtcNow);
        var evaluator = new Evaluator(_ => true);
        var planner = new HqMaterialFallbackPlanner(Recipes(), combat, evaluator, memory);

        var prepared = Assert.Single(await planner.PrepareAsync([new Order { ItemId = 100, Quantity = 1, Hq = true }]));

        Assert.False(prepared.MaterialQualityOverrides[200]);
        var proof = Assert.Single(evaluator.Crafts, craft => craft.RecipeId == 10);
        Assert.Equal((int)System.Math.Floor(3000 * HqMaterialFallbackPlanner.OtherJobStatMargin), proof.StatCraftsmanship);
    }

    [Fact]
    public async Task RecordedStatsOfAnotherCharacter_AreNeverUsed()
    {
        var memory = new CrafterStatsMemory();
        memory.Observe(new Game(job: 8, stats: 3000, character: 2).GetState(), System.DateTimeOffset.UtcNow);
        var combat = new Game(job: 19, stats: 0, character: 1);
        memory.Observe(combat.GetState(), System.DateTimeOffset.UtcNow);
        var evaluator = new Evaluator(_ => true);
        var planner = new HqMaterialFallbackPlanner(Recipes(), combat, evaluator, memory);

        var prepared = Assert.Single(await planner.PrepareAsync([new Order { ItemId = 100, Quantity = 1, Hq = true }]));

        Assert.Empty(evaluator.Crafts);
        Assert.Empty(prepared.MaterialQualityOverrides);
    }

    private static RecipeBook Recipes() => new(Root, Intermediate);

    private static InventorySnapshot Inventory() => new()
    {
        Items = new Dictionary<uint, (int, int)>(),
        EmptySlots = 99,
    };

    private static CraftRecipe Recipe(uint recipeId, uint item, uint job, params (uint ItemId, int Quantity)[] ingredients) => new()
    {
        RecipeId = recipeId,
        ItemResultId = item,
        ClassJobId = job,
        CanHq = true,
        CraftLevel = 100,
        CraftDurability = 70,
        CraftProgress = 1000,
        CraftQualityMax = 5000,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
        Ingredients = ingredients,
        IngredientQuality = ingredients
            .Select(ingredient => new CraftIngredientQuality(ingredient.ItemId, ingredient.Quantity, CanBeHq: true, ItemLevel: 100))
            .ToArray(),
    };

    private sealed class RecipeBook(params CraftRecipe[] recipes) : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId) => recipes.FirstOrDefault(recipe => recipe.ItemResultId == itemId);
        public IReadOnlyList<CraftRecipe> FindRecipes(uint itemId) => recipes.Where(recipe => recipe.ItemResultId == itemId).ToArray();
        public CraftRecipe? GetRecipe(uint recipeId) => recipes.FirstOrDefault(recipe => recipe.RecipeId == recipeId);
        public bool HasRecipe(uint itemId) => recipes.Any(recipe => recipe.ItemResultId == itemId);
    }

    private sealed class Game(uint job, int stats = 4000, ulong character = 1) : IGameStateProvider
    {
        public GameState GetState() => new()
        {
            IsLoggedIn = true,
            CharacterId = character,
            CurrentClassJobId = job,
            CurrentLevel = 100,
            Craftsmanship = stats,
            Control = stats,
            MaxCraftingPoints = stats == 0 ? 0 : 700,
            UnlockedManipulation = true,
            FreeInventorySlots = 10,
            GearDurabilityPercent = 100,
        };
    }

    private sealed class Gatherable(params uint[] items) : IMaterialSourceClassifier
    {
        public MaterialSourceType Classify(uint itemId)
            => items.Contains(itemId) ? MaterialSourceType.Gather : MaterialSourceType.Unknown;

        public GatheringSourceKind ClassifyGathering(uint itemId)
            => items.Contains(itemId) ? GatheringSourceKind.Land : GatheringSourceKind.None;
    }

    private sealed class Evaluator(System.Func<CraftState, bool> reachesHqFromNq) : ICraftPreflightEvaluator
    {
        private readonly object _gate = new();
        private readonly List<CraftState> _crafts = [];

        public IReadOnlyList<CraftState> Crafts
        {
            get
            {
                lock (_gate)
                    return _crafts.ToArray();
            }
        }

        public Task<CraftPreflightEvaluation> EvaluateAsync(
            CraftState craft,
            int startingQuality,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal(0, startingQuality);
            Assert.True(craft.RequireHq);
            lock (_gate)
                _crafts.Add(craft);
            return Task.FromResult(reachesHqFromNq(craft)
                ? CraftPreflightEvaluation.Ready(0, craft.CraftQualityMax, "proven")
                : CraftPreflightEvaluation.Rejected("not proven"));
        }
    }
}
