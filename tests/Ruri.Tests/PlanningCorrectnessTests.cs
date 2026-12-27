using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

public sealed class PlanningCorrectnessTests
{
    [Fact]
    public void RecipeSelectionContext_NonCraftingCurrentJobIsUnrestricted()
    {
        var context = RecipeSelectionContext.ForCurrentClassJob(32);

        Assert.False(context.HasClassJobRestriction);
        Assert.True(context.Allows(8));
        Assert.True(context.Allows(15));
    }

    [Theory]
    [InlineData(8u)]
    [InlineData(15u)]
    public void RecipeSelectionContext_CraftingCurrentJobRemainsRestricted(uint classJobId)
    {
        var context = RecipeSelectionContext.ForCurrentClassJob(classJobId);

        Assert.True(context.HasClassJobRestriction);
        Assert.True(context.Allows(classJobId));
        Assert.False(context.Allows(classJobId == 8 ? 9u : 14u));
    }

    [Fact]
    public async Task Expand_MarketBoardMaterialOverride_PreservesSourceAndPriceInPlan()
    {
        var recipes = new RecipeProvider(Recipe(700, 800, ingredients: [(801, 3)]));
        var expander = new OrderExpander(recipes);

        var expansion = await expander.ExpandAsync(
            new Order
            {
                ItemId = 800,
                Quantity = 2,
                MaxUnitPrice = 1234,
                MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>
                {
                    [801] = MaterialSourceType.MarketBoard,
                },
                MaterialFallbackPolicies = new Dictionary<uint, MaterialFallbackPolicy>
                {
                    [801] = new()
                    {
                        AllowGather = true,
                        GatheringKind = GatheringSourceKind.Land,
                    },
                },
            },
            Snapshot());

        Assert.True(expansion.Success, expansion.ErrorMessage);
        var root = Assert.Single(expansion.SubOrders);
        var material = Assert.Single(root.Dependencies);
        Assert.Equal(MaterialSourceType.MarketBoard, material.Source);
        Assert.Equal(6, material.Quantity);
        Assert.Equal(1234, material.MaxUnitPrice);
        Assert.True(material.FallbackPolicy.AllowGather);

        var plan = new PlanBuilder(recipes).BuildPlan(expansion.SubOrders);
        var purchase = Assert.Single(plan.Steps, step => step.Type == StepType.Purchase);
        Assert.Equal(MaterialSourceType.MarketBoard, purchase.Source);
        Assert.Equal(1234, purchase.MaxUnitPrice);
        Assert.True(purchase.FallbackPolicy.AllowGather);
    }

    [Fact]
    public async Task Expand_HqVendorOverride_FailsClosed()
    {
        var expansion = await new OrderExpander(new RecipeProvider()).ExpandAsync(
            new Order
            {
                ItemId = 900,
                Quantity = 1,
                Hq = true,
                MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>
                {
                    [900] = MaterialSourceType.Vendor,
                },
            },
            Snapshot());

        Assert.False(expansion.Success);
        Assert.Contains("NPC", expansion.ErrorMessage);
        Assert.Equal(MaterialSourceType.Unsupported, Assert.Single(expansion.SubOrders).Source);
    }

    [Fact]
    public async Task ExpandBatch_SharedInventoryIsConsumedOnlyOnce()
    {
        var recipes = new RecipeProvider(
            Recipe(1, 100, ingredients: [(200, 1)]),
            Recipe(2, 101, ingredients: [(200, 1)]));
        var expander = new OrderExpander(recipes);
        var inventory = Snapshot((200, 1, 0));

        var result = await expander.ExpandAsync(
            [new Order { ItemId = 100, Quantity = 1 }, new Order { ItemId = 101, Quantity = 1 }],
            inventory);

        Assert.False(result.Success);
        Assert.Contains("未找到物品 200 可用的配方", result.ErrorMessage);
    }

    [Fact]
    public async Task ExpandBatch_MultiYieldSurplusSatisfiesLaterOrder()
    {
        var recipes = new RecipeProvider(Recipe(10, 500, amountResult: 3));
        var expander = new OrderExpander(recipes);

        var result = await expander.ExpandAsync(
            [
                new Order { ItemId = 500, Quantity = 2, SkipIfEnough = true },
                new Order { ItemId = 500, Quantity = 1, SkipIfEnough = true },
            ],
            Snapshot());

        Assert.True(result.Success, result.ErrorMessage);
        var crafted = Assert.Single(result.SubOrders, order => order.Source == MaterialSourceType.Craft);
        Assert.Equal(1, crafted.CraftCount);
        Assert.Equal(3, crafted.ProducedQuantity);
        Assert.Contains(result.SubOrders, order => order.Source == MaterialSourceType.Inventory && order.ItemId == 500);

        var plan = new PlanBuilder(recipes).BuildPlan(result.SubOrders);
        var step = Assert.Single(plan.Steps);
        Assert.Equal(1, step.Quantity);
        Assert.Equal(3, step.OutputQuantity);
    }

    [Fact]
    public async Task ExpandBatch_PreferredRecipeIsHonored()
    {
        var recipes = new RecipeProvider(Recipe(20, 600), Recipe(21, 600));
        var expander = new OrderExpander(recipes);

        var result = await expander.ExpandAsync(
            new Order { ItemId = 600, Quantity = 1, PreferredRecipeId = 21 },
            Snapshot());

        Assert.True(result.Success, result.ErrorMessage);
        var crafted = Assert.Single(result.SubOrders);
        Assert.Equal((uint)21, crafted.RecipeId);
    }

    [Fact]
    public async Task Expand_AutomaticRootSelectionPrefersCurrentJobThenStableRecipeId()
    {
        var recipes = new RecipeProvider(
            Recipe(20, 601),
            Recipe(21, 601, classJobId: 9),
            Recipe(22, 601, classJobId: 8),
            Recipe(23, 601, classJobId: 8));
        var expander = new OrderExpander(recipes);
        var context = new RecipeSelectionContext
        {
            CurrentClassJobId = 8,
            AllowedClassJobIds = new HashSet<uint> { 9 },
        };

        var result = await expander.ExpandAsync(
            new Order { ItemId = 601, Quantity = 1 },
            Snapshot(),
            context);

        Assert.True(result.Success, result.ErrorMessage);
        var crafted = Assert.Single(result.SubOrders);
        Assert.Equal(MaterialSourceType.Craft, crafted.Source);
        Assert.Equal((uint)22, crafted.RecipeId);
    }

    [Fact]
    public async Task Expand_ExplicitRecipeRemainsAuthoritativeAcrossClassJobs()
    {
        var recipes = new RecipeProvider(
            Recipe(24, 602, classJobId: 8),
            Recipe(25, 602, classJobId: 9));
        var expander = new OrderExpander(recipes);

        var result = await expander.ExpandAsync(
            new Order { ItemId = 602, Quantity = 1, PreferredRecipeId = 25 },
            Snapshot(),
            RecipeSelectionContext.ForCurrentClassJob(8));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal((uint)25, Assert.Single(result.SubOrders).RecipeId);
    }

    [Fact]
    public async Task Expand_LegacyCraftJob_SelectsOnlyRequestedClassJob()
    {
        var recipes = new RecipeProvider(
            Recipe(40, 602, classJobId: 8),
            Recipe(41, 602, classJobId: 9));
        var expander = new OrderExpander(recipes);

        var result = await expander.ExpandAsync(
            new Order
            {
                ItemId = 602,
                Quantity = 1,
                SourceIntent = OrderSourceIntent.Craft,
                PreferredClassJobId = 9,
            },
            Snapshot(),
            RecipeSelectionContext.ForCurrentClassJob(8));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(41u, Assert.Single(result.SubOrders).RecipeId);
    }

    [Fact]
    public async Task Expand_LegacyCraftJob_RejectsPreferredRecipeFromAnotherJob()
    {
        var recipes = new RecipeProvider(
            Recipe(42, 602, classJobId: 8),
            Recipe(43, 602, classJobId: 9));
        var expander = new OrderExpander(recipes);

        var result = await expander.ExpandAsync(
            new Order
            {
                ItemId = 602,
                Quantity = 1,
                SourceIntent = OrderSourceIntent.Craft,
                PreferredClassJobId = 9,
                PreferredRecipeId = 42,
            },
            Snapshot());

        Assert.False(result.Success);
        Assert.Contains("不是要求的职业 9", result.ErrorMessage);
    }

    [Fact]
    public async Task Expand_RecursiveDependencyUsesCurrentAndAllowedClassJobs()
    {
        var recipes = new RecipeProvider(
            Recipe(26, 603, ingredients: [(604, 2)], classJobId: 8),
            Recipe(27, 604, classJobId: 10),
            Recipe(28, 604, classJobId: 9));
        var expander = new OrderExpander(recipes);
        var context = new RecipeSelectionContext
        {
            CurrentClassJobId = 8,
            AllowedClassJobIds = new HashSet<uint> { 9 },
        };

        var result = await expander.ExpandAsync(
            new Order { ItemId = 603, Quantity = 1 },
            Snapshot(),
            context);

        Assert.True(result.Success, result.ErrorMessage);
        var root = Assert.Single(result.SubOrders);
        Assert.Equal((uint)26, root.RecipeId);
        var dependency = Assert.Single(root.Dependencies);
        Assert.Equal(604u, dependency.ItemId);
        Assert.Equal(2, dependency.Quantity);
        Assert.Equal((uint)28, dependency.RecipeId);
    }

    [Fact]
    public void PlanBuilder_AggregatesRepeatedCraftOperations()
    {
        var recipes = new RecipeProvider(Recipe(30, 700));
        var expanded = new List<ExpandedSubOrder>
        {
            new()
            {
                ItemId = 700, RecipeId = 30, Quantity = 2, CraftCount = 2,
                ProducedQuantity = 2, Source = MaterialSourceType.Craft,
            },
            new()
            {
                ItemId = 700, RecipeId = 30, Quantity = 3, CraftCount = 3,
                ProducedQuantity = 3, Source = MaterialSourceType.Craft,
            },
        };

        var plan = new PlanBuilder(recipes).BuildPlan(expanded);

        var step = Assert.Single(plan.Steps);
        Assert.Equal(5, step.Quantity);
        Assert.Equal(5, step.OutputQuantity);
    }

    [Fact]
    public void PlanBuilder_PreservesPurchaseFallbackPolicy()
    {
        var policy = new MaterialFallbackPolicy
        {
            AllowNqMarketPurchase = true,
            NqQualityProven = true,
            AllowGather = true,
            GatheringKind = GatheringSourceKind.Land,
            NqMarketTarget = new MarketPurchaseTarget
            {
                ItemId = 801,
                Hq = false,
                WorldId = 1167,
                WorldName = "红玉海",
            },
        };

        var plan = new PlanBuilder(new RecipeProvider()).BuildPlan(
        [
            new ExpandedSubOrder
            {
                ItemId = 801,
                Quantity = 6,
                ProducedQuantity = 6,
                RequireHq = true,
                Source = MaterialSourceType.MarketBoard,
                FallbackPolicy = policy,
            },
        ]);

        var step = Assert.Single(plan.Steps);
        Assert.Equal(policy, step.FallbackPolicy);
    }

    [Fact]
    public void PlanBuilder_GroupsContiguousMarketPurchasesByWorld()
    {
        var plan = new PlanBuilder(new RecipeProvider()).BuildPlan(
        [
            MarketPurchase(810, "红玉海", 1167),
            MarketPurchase(811, "神意之地", 1081),
            MarketPurchase(812, "红玉海", 1167),
        ]);

        Assert.Equal([810u, 812u, 811u], plan.Steps.Select(step => step.ItemId));
    }

    [Fact]
    public void PlanBuilder_SchedulesEveryMarketPurchaseInOneWorldGroupedRunBeforeGathering()
    {
        var plan = new PlanBuilder(new RecipeProvider()).BuildPlan(
        [
            MarketPurchase(820, "红玉海", 1167),
            new ExpandedSubOrder
            {
                ItemId = 821,
                Quantity = 1,
                ProducedQuantity = 1,
                Source = MaterialSourceType.Gather,
            },
            MarketPurchase(822, "神意之地", 1081),
            MarketPurchase(823, "红玉海", 1167),
        ]);

        // Purchases and gathers are leaves, so all purchases form one batch (one trip), grouped by
        // world; the gather follows. The old discovery order split them into two market trips.
        Assert.Equal([820u, 823u, 822u, 821u], plan.Steps.Select(step => step.ItemId));
    }

    [Fact]
    public void PlanBuilder_KeepsTheCraftingJobWhileAReadyCraftUsesIt()
    {
        var recipes = new RecipeProvider(
            Recipe(40, 900, classJobId: 8),
            Recipe(41, 901, classJobId: 9),
            Recipe(42, 902, classJobId: 8),
            Recipe(43, 903, classJobId: 9));
        var plan = new PlanBuilder(recipes).BuildPlan(
        [
            CraftSubOrder(900, 40,
            [
                CraftSubOrder(901, 41),
                CraftSubOrder(902, 42),
                CraftSubOrder(903, 43),
            ]),
        ]);

        // Discovery order 901 (job 9), 902 (8), 903 (9), 900 (8) would switch jobs three times.
        Assert.Equal([901u, 903u, 902u, 900u], plan.Steps.Select(step => step.ItemId));
    }

    [Fact]
    public void PlanBuilder_SchedulesAcquisitionByPhaseAndStillRespectsDependencies()
    {
        var recipes = new RecipeProvider(Recipe(50, 910, classJobId: 8), Recipe(51, 911, classJobId: 8));
        var plan = new PlanBuilder(recipes).BuildPlan(
        [
            CraftSubOrder(910, 50,
            [
                CraftSubOrder(911, 51,
                [
                    new ExpandedSubOrder { ItemId = 920, Quantity = 1, ProducedQuantity = 1, Source = MaterialSourceType.Gather },
                    MarketPurchase(921, "红玉海", 1167),
                ]),
                new ExpandedSubOrder { ItemId = 922, Quantity = 1, ProducedQuantity = 1, Source = MaterialSourceType.Vendor },
                MarketPurchase(923, "红玉海", 1167),
            ]),
        ]);

        Assert.Equal([921u, 923u, 922u, 920u, 911u, 910u], plan.Steps.Select(step => step.ItemId));
        var position = plan.Steps.Select((step, index) => (step.ItemId, index)).ToDictionary(pair => pair.ItemId, pair => pair.index);
        Assert.True(position[920] < position[911] && position[921] < position[911] && position[911] < position[910]);
    }

    [Fact]
    public void PlanBuilder_DoesNotInterleaveFishingWithLandGathering()
    {
        static ExpandedSubOrder Gather(uint itemId, GatheringSourceKind kind) => new()
        {
            ItemId = itemId,
            Quantity = 1,
            ProducedQuantity = 1,
            Source = MaterialSourceType.Gather,
            GatheringKind = kind,
        };

        var plan = new PlanBuilder(new RecipeProvider()).BuildPlan(
        [
            Gather(930, GatheringSourceKind.Fisher),
            Gather(931, GatheringSourceKind.Land),
            Gather(932, GatheringSourceKind.Fisher),
            Gather(933, GatheringSourceKind.Land),
        ]);

        Assert.Equal([931u, 933u, 930u, 932u], plan.Steps.Select(step => step.ItemId));
        Assert.Equal(
            [StepType.Gather, StepType.Gather, StepType.Fisher, StepType.Fisher],
            plan.Steps.Select(step => step.Type));
    }

    [Fact]
    public void PurchaseConfirmationSummary_IncludesEveryPurchaseStepInExecutionOrder()
    {
        var plan = new Plan
        {
            Steps =
            [
                new PlanStep
                {
                    Type = StepType.Purchase,
                    ItemId = 830,
                    Quantity = 3,
                    RequireHq = true,
                    Source = MaterialSourceType.MarketBoard,
                    MaxUnitPrice = 900,
                    MarketWorldId = 1167,
                    MarketWorldName = "红玉海",
                },
                new PlanStep { Type = StepType.Craft, ItemId = 831, Quantity = 1 },
                new PlanStep
                {
                    Type = StepType.Purchase,
                    ItemId = 832,
                    Quantity = 5,
                    Source = MaterialSourceType.Vendor,
                },
            ],
        };

        var summary = PurchaseConfirmationSummary.FromPlan(plan);

        Assert.True(summary.IsRequired);
        Assert.Equal([830u, 832u], summary.Items.Select(item => item.ItemId));
        Assert.Equal(3, summary.Items[0].Quantity);
        Assert.True(summary.Items[0].RequireHq);
        Assert.Equal("红玉海", summary.Items[0].MarketWorldName);
        Assert.Equal(MaterialSourceType.Vendor, summary.Items[1].Source);
    }

    [Fact]
    public void PurchaseConfirmationSummary_NoPurchasesDoesNotRequireConfirmation()
    {
        var summary = PurchaseConfirmationSummary.FromPlan(new Plan
        {
            Steps = [new PlanStep { Type = StepType.Craft, ItemId = 840, Quantity = 1 }],
        });

        Assert.False(summary.IsRequired);
        Assert.Empty(summary.Items);
    }

    [Fact]
    public async Task Expand_SkipIfEnoughFalse_PlansRequestedProduction()
    {
        var recipes = new RecipeProvider(Recipe(31, 701));
        var expander = new OrderExpander(recipes);

        var result = await expander.ExpandAsync(
            new Order { ItemId = 701, Quantity = 2, SkipIfEnough = false },
            Snapshot((701, 99, 0)));

        Assert.True(result.Success, result.ErrorMessage);
        var craft = Assert.Single(result.SubOrders);
        Assert.Equal(MaterialSourceType.Craft, craft.Source);
        Assert.Equal(2, craft.CraftCount);
    }

    [Fact]
    public async Task Expand_QuickSynth_IsPreservedAsDeferredPlanStep()
    {
        var recipes = new RecipeProvider(Recipe(32, 702, canQuickSynth: true));
        var expander = new OrderExpander(recipes);

        var result = await expander.ExpandAsync(
            new Order { ItemId = 702, Quantity = 3, QuickSynth = true },
            Snapshot());

        Assert.True(result.Success, result.ErrorMessage);
        var plan = new PlanBuilder(recipes).BuildPlan(result.SubOrders);
        var step = Assert.Single(plan.Steps);
        Assert.Equal(StepType.QuickSynth, step.Type);
    }

    [Fact]
    public async Task Expand_QuickSynthCapableIntermediateMaterial_UsesQuickSynthesis()
    {
        var recipes = new RecipeProvider(
            Recipe(320, 720, ingredients: [(721, 3)]),
            Recipe(321, 721, amountResult: 2, canQuickSynth: true));
        var expander = new OrderExpander(recipes);

        var result = await expander.ExpandAsync(
            new Order { ItemId = 720, Quantity = 2 },
            Snapshot());

        Assert.True(result.Success, result.ErrorMessage);
        var root = Assert.Single(result.SubOrders);
        Assert.False(root.QuickSynth);
        var material = Assert.Single(root.Dependencies);
        Assert.True(material.QuickSynth);
        Assert.Equal(3, material.CraftCount);
        Assert.Equal(6, material.ProducedQuantity);

        var plan = new PlanBuilder(recipes).BuildPlan(result.SubOrders);
        Assert.Contains(plan.Steps, step => step.ItemId == 721 && step.Type == StepType.QuickSynth);
        Assert.Contains(plan.Steps, step => step.ItemId == 720 && step.Type == StepType.Craft);
    }

    [Fact]
    public async Task Expand_Collectable_SelectsCollectableRecipe()
    {
        var recipes = new RecipeProvider(
            Recipe(33, 703),
            Recipe(34, 703, isCollectable: true));
        var expander = new OrderExpander(recipes);

        var result = await expander.ExpandAsync(
            new Order { ItemId = 703, Quantity = 1, Collectable = true },
            Snapshot());

        Assert.True(result.Success, result.ErrorMessage);
        var craft = Assert.Single(result.SubOrders);
        Assert.Equal((uint)34, craft.RecipeId);
        Assert.True(craft.Collectable);
    }

    [Fact]
    public async Task Expand_QuickSynthHq_FailsClosed()
    {
        var recipes = new RecipeProvider(Recipe(35, 704, canQuickSynth: true));
        var result = await new OrderExpander(recipes).ExpandAsync(
            new Order { ItemId = 704, Quantity = 1, Hq = true, QuickSynth = true },
            Snapshot());

        Assert.False(result.Success);
        Assert.Contains("无法保证", result.ErrorMessage);
    }

    [Fact]
    public async Task Expand_ResultQuantityOverflow_ReturnsFailure()
    {
        var recipes = new RecipeProvider(Recipe(36, 705, amountResult: 2));
        var result = await new OrderExpander(recipes).ExpandAsync(
            new Order { ItemId = 705, Quantity = int.MaxValue },
            Snapshot());

        Assert.False(result.Success);
        Assert.Contains("溢出", result.ErrorMessage, System.StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Expand_CollectableTargetInventory_FailsInsteadOfUsingInventory()
    {
        var recipes = new RecipeProvider(Recipe(37, 706, isCollectable: true));
        var result = await new OrderExpander(recipes).ExpandAsync(
            new Order
            {
                ItemId = 706,
                Quantity = 1,
                Collectable = true,
                SkipIfEnough = true,
            },
            Snapshot((706, 10, 0)));

        Assert.False(result.Success);
        Assert.Contains("补到目标数量", result.ErrorMessage);
        Assert.Empty(result.SubOrders);
    }

    [Fact]
    public async Task Expand_UnavailableInventoryFailsClosed()
    {
        var result = await new OrderExpander(new RecipeProvider()).ExpandAsync(
            new Order { ItemId = 1, Quantity = 1 },
            new InventorySnapshot { IsAvailable = false, UnavailableReason = "partial snapshot" });

        Assert.False(result.Success);
        Assert.Contains("partial snapshot", result.ErrorMessage);
    }

    [Fact]
    public void PlanBuilder_RetainerAndMissingRecipeAreDeferred()
    {
        var plan = new PlanBuilder(new RecipeProvider()).BuildPlan(
        [
            new ExpandedSubOrder
            {
                ItemId = 800,
                Quantity = 1,
                ProducedQuantity = 1,
                Source = MaterialSourceType.Retainer,
            },
            new ExpandedSubOrder
            {
                ItemId = 801,
                Quantity = 1,
                CraftCount = 1,
                ProducedQuantity = 1,
                Source = MaterialSourceType.Craft,
            },
        ]);

        Assert.DoesNotContain(plan.Steps, step => step.Status == StepStatus.Pending);
        Assert.Contains(plan.Steps, step => step.Type == StepType.Retainer);
        Assert.Contains(plan.Steps, step => step.FailureReason == "找不到可用的配方");
    }

    private static CraftRecipe Recipe(
        uint recipeId,
        uint itemId,
        int amountResult = 1,
        (uint ItemId, int Quantity)[]? ingredients = null,
        bool canQuickSynth = false,
        bool isCollectable = false,
        uint classJobId = 0) => new()
        {
            RecipeId = recipeId,
            ItemResultId = itemId,
            AmountResult = amountResult,
            ClassJobId = classJobId,
            CanHq = true,
            CanQuickSynth = canQuickSynth,
            IsCollectable = isCollectable,
            Ingredients = ingredients ?? [],
        };

    private static ExpandedSubOrder CraftSubOrder(uint itemId, uint recipeId, List<ExpandedSubOrder>? dependencies = null)
        => new()
        {
            ItemId = itemId,
            RecipeId = recipeId,
            Quantity = 1,
            CraftCount = 1,
            ProducedQuantity = 1,
            Source = MaterialSourceType.Craft,
            Dependencies = dependencies ?? [],
        };

    private static ExpandedSubOrder MarketPurchase(uint itemId, string worldName, uint worldId)
        => new()
        {
            ItemId = itemId,
            Quantity = 1,
            ProducedQuantity = 1,
            Source = MaterialSourceType.MarketBoard,
            MarketWorldId = worldId,
            MarketWorldName = worldName,
        };

    private static InventorySnapshot Snapshot(params (uint ItemId, int Total, int Hq)[] items) => new()
    {
        EmptySlots = 100,
        Items = items.ToDictionary(item => item.ItemId, item => (item.Total, item.Hq)),
    };

    private sealed class RecipeProvider(params CraftRecipe[] recipes) : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId)
            => recipes.Where(recipe => recipe.ItemResultId == itemId).OrderBy(recipe => recipe.RecipeId).FirstOrDefault();

        public IReadOnlyList<CraftRecipe> FindRecipes(uint itemId)
            => recipes.Where(recipe => recipe.ItemResultId == itemId).OrderBy(recipe => recipe.RecipeId).ToList();

        public CraftRecipe? GetRecipe(uint recipeId)
            => recipes.FirstOrDefault(recipe => recipe.RecipeId == recipeId);

        public bool HasRecipe(uint itemId) => recipes.Any(recipe => recipe.ItemResultId == itemId);
    }
}
