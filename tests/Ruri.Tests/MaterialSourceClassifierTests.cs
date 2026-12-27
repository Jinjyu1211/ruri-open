using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

public sealed class MaterialSourceClassifierTests
{
    [Fact]
    public async Task Expand_NoRecipeClassifiedAsGather_CreatesGatherSubOrder()
    {
        var classifier = new RecordingSourceClassifier((100, MaterialSourceType.Gather));
        var expander = new OrderExpander(new RecipeProvider(), classifier);

        var result = await expander.ExpandAsync(
            new Order { ItemId = 100, Quantity = 5 },
            EmptyInventory());

        Assert.True(result.Success, result.ErrorMessage);
        var gather = Assert.Single(result.SubOrders);
        Assert.Equal(MaterialSourceType.Gather, gather.Source);
        Assert.Equal(100u, gather.ItemId);
        Assert.Equal(5, gather.Quantity);
        Assert.Equal(5, gather.ProducedQuantity);
        Assert.Null(gather.RecipeId);
        Assert.Equal([100u], classifier.Requests);
    }

    [Theory]
    [InlineData(OrderSourceIntent.Gather, GatheringSourceKind.Fisher)]
    [InlineData(OrderSourceIntent.Fisher, GatheringSourceKind.Land)]
    public async Task Expand_ExplicitGatheringProfession_RejectsMismatchedItemKind(
        OrderSourceIntent sourceIntent,
        GatheringSourceKind actualKind)
    {
        var classifier = new RecordingSourceClassifier((100, MaterialSourceType.Gather))
        {
            GatheringKind = actualKind,
        };
        var expander = new OrderExpander(new RecipeProvider(), classifier);

        var result = await expander.ExpandAsync(
            new Order { ItemId = 100, Quantity = 2, SourceIntent = sourceIntent },
            EmptyInventory());

        Assert.False(result.Success);
        Assert.Contains($"不支持指定的「{sourceIntent}」来源", result.ErrorMessage);
        Assert.Equal(MaterialSourceType.Unsupported, Assert.Single(result.SubOrders).Source);
    }

    [Fact]
    public async Task Expand_GatherIngredient_PlanPlacesGatherBeforeDependentCraft()
    {
        var recipes = new RecipeProvider(new CraftRecipe
        {
            RecipeId = 700,
            ItemResultId = 200,
            AmountResult = 1,
            CanHq = true,
            Ingredients = [(100u, 4)],
        });
        var classifier = new RecordingSourceClassifier((100, MaterialSourceType.Gather));
        var expander = new OrderExpander(recipes, classifier);

        var expansion = await expander.ExpandAsync(
            new Order { ItemId = 200, Quantity = 1 },
            EmptyInventory());

        Assert.True(expansion.Success, expansion.ErrorMessage);
        var craft = Assert.Single(expansion.SubOrders);
        var gather = Assert.Single(craft.Dependencies);
        Assert.Equal(MaterialSourceType.Gather, gather.Source);
        Assert.Equal(4, gather.Quantity);

        var plan = new PlanBuilder(recipes).BuildPlan(expansion.SubOrders);

        Assert.Equal([StepType.Gather, StepType.Craft], plan.Steps.Select(step => step.Type));
        Assert.Equal([100u, 200u], plan.Steps.Select(step => step.ItemId));
        Assert.Equal(PlanStatus.Pending, plan.Status);
    }

    [Fact]
    public async Task Expand_HqItemClassifiedAsGather_FailsClosed()
    {
        var classifier = new RecordingSourceClassifier((100, MaterialSourceType.Gather));
        var expander = new OrderExpander(new RecipeProvider(), classifier);

        var result = await expander.ExpandAsync(
            new Order { ItemId = 100, Quantity = 2, Hq = true },
            EmptyInventory());

        Assert.False(result.Success);
        Assert.Contains("物品 100 使用采集无法保证 HQ", result.ErrorMessage);
        var unsupported = Assert.Single(result.SubOrders);
        Assert.Equal(MaterialSourceType.Unsupported, unsupported.Source);
        Assert.True(unsupported.RequireHq);
        Assert.Equal(0, unsupported.ProducedQuantity);
        Assert.Equal([100u], classifier.Requests);
    }

    [Fact]
    public async Task Expand_CollectableItemClassifiedAsGather_FailsClosed()
    {
        var classifier = new RecordingSourceClassifier((100, MaterialSourceType.Gather));
        var expander = new OrderExpander(new RecipeProvider(), classifier);

        var result = await expander.ExpandAsync(
            new Order { ItemId = 100, Quantity = 2, Collectable = true },
            EmptyInventory());

        Assert.False(result.Success);
        Assert.Contains(
            "物品 100 不是可收藏的采集产物",
            result.ErrorMessage);
        var unsupported = Assert.Single(result.SubOrders);
        Assert.Equal(MaterialSourceType.Unsupported, unsupported.Source);
        Assert.True(unsupported.Collectable);
        Assert.Equal(0, unsupported.ProducedQuantity);
        Assert.Equal([100u], classifier.Requests);
    }

    [Fact]
    public async Task Expand_CollectableGatheringItem_CreatesCollectableGatherStep()
    {
        var classifier = new RecordingSourceClassifier((100, MaterialSourceType.Gather))
        {
            GatheringKind = GatheringSourceKind.Land,
            IsCollectable = true,
        };
        var expander = new OrderExpander(new RecipeProvider(), classifier);

        var result = await expander.ExpandAsync(
            new Order
            {
                ItemId = 100,
                Quantity = 2,
                Collectable = true,
                SourceIntent = OrderSourceIntent.Gather,
            },
            EmptyInventory());

        Assert.True(result.Success, result.ErrorMessage);
        var gather = Assert.Single(result.SubOrders);
        Assert.Equal(MaterialSourceType.Gather, gather.Source);
        Assert.Equal(GatheringSourceKind.Land, gather.GatheringKind);
        Assert.True(gather.Collectable);

        var step = Assert.Single(new PlanBuilder(new RecipeProvider()).BuildPlan(result.SubOrders).Steps);
        Assert.Equal(StepType.Gather, step.Type);
        Assert.True(step.Collectable);
    }

    [Theory]
    [InlineData(OrderSourceIntent.Gather)]
    [InlineData(OrderSourceIntent.Fisher)]
    public async Task Expand_ExplicitGatheringSource_DoesNotUseAvailableRecipe(
        OrderSourceIntent sourceIntent)
    {
        var recipes = new RecipeProvider(new CraftRecipe
        {
            RecipeId = 701,
            ItemResultId = 100,
            AmountResult = 1,
            CanHq = true,
        });
        var classifier = new RecordingSourceClassifier((100, MaterialSourceType.Gather))
        {
            GatheringKind = sourceIntent == OrderSourceIntent.Fisher
                ? GatheringSourceKind.Fisher
                : GatheringSourceKind.Land,
        };
        var expander = new OrderExpander(recipes, classifier);

        var result = await expander.ExpandAsync(
            new Order { ItemId = 100, Quantity = 2, SourceIntent = sourceIntent },
            EmptyInventory());

        Assert.True(result.Success, result.ErrorMessage);
        var gather = Assert.Single(result.SubOrders);
        Assert.Equal(MaterialSourceType.Gather, gather.Source);
        Assert.Null(gather.RecipeId);
        Assert.Equal([100u], classifier.Requests);
    }

    [Fact]
    public async Task Expand_ExplicitCraftSource_DoesNotFallBackToGathering()
    {
        var classifier = new RecordingSourceClassifier((100, MaterialSourceType.Gather));
        var expander = new OrderExpander(new RecipeProvider(), classifier);

        var result = await expander.ExpandAsync(
            new Order { ItemId = 100, Quantity = 2, SourceIntent = OrderSourceIntent.Craft },
            EmptyInventory());

        Assert.False(result.Success);
        Assert.Contains("未找到物品 100 可用的配方", result.ErrorMessage);
        Assert.Equal(MaterialSourceType.Unsupported, Assert.Single(result.SubOrders).Source);
        Assert.Empty(classifier.Requests);
    }

    private static InventorySnapshot EmptyInventory() => new()
    {
        Items = [],
        EmptySlots = 100,
    };

    private sealed class RecordingSourceClassifier(
        params (uint ItemId, MaterialSourceType Source)[] sources) : IMaterialSourceClassifier
    {
        private readonly Dictionary<uint, MaterialSourceType> _sources
            = sources.ToDictionary(entry => entry.ItemId, entry => entry.Source);

        public List<uint> Requests { get; } = [];

        public GatheringSourceKind GatheringKind { get; init; } = GatheringSourceKind.Land;

        public bool IsCollectable { get; init; }

        public MaterialSourceType Classify(uint itemId)
        {
            Requests.Add(itemId);
            return _sources.GetValueOrDefault(itemId, MaterialSourceType.Unknown);
        }

        public GatheringSourceKind ClassifyGathering(uint itemId)
            => _sources.GetValueOrDefault(itemId, MaterialSourceType.Unknown)
                == MaterialSourceType.Gather
                ? GatheringKind
                : GatheringSourceKind.None;

        public bool IsCollectableGathering(uint itemId)
            => IsCollectable
               && _sources.GetValueOrDefault(itemId, MaterialSourceType.Unknown)
                   == MaterialSourceType.Gather;
    }

    private sealed class RecipeProvider(params CraftRecipe[] recipes) : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId)
            => FindRecipes(itemId).FirstOrDefault();

        public IReadOnlyList<CraftRecipe> FindRecipes(uint itemId)
            => recipes
                .Where(recipe => recipe.ItemResultId == itemId)
                .OrderBy(recipe => recipe.RecipeId)
                .ToList();

        public CraftRecipe? GetRecipe(uint recipeId)
            => recipes.FirstOrDefault(recipe => recipe.RecipeId == recipeId);

        public bool HasRecipe(uint itemId)
            => recipes.Any(recipe => recipe.ItemResultId == itemId);
    }
}
