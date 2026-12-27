using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Solvers;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

public class EndToEndTests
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
        public InventorySnapshot Snapshot { get; set; } = new() { Items = new(), EmptySlots = 100 };
        public InventorySnapshot GetSnapshot() => Snapshot;
    }

    private sealed class MockLogger : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception ex, string message) { }
    }

    [Fact]
    public async Task FullPipeline_SingleOrderWithRecipe_Succeeds()
    {
        var recipeProvider = new MockRecipeProvider();
        recipeProvider.AddRecipe(new CraftRecipe
        {
            RecipeId = 1,
            ItemResultId = 50,
            CraftLevel = 1,
            CraftDurability = 40,
            CraftProgress = 100,
            CraftQualityMax = 500,
            CanHq = true,
            IsExpert = false,
            Ingredients = [(51u, 3)],
        });

        var inventoryProvider = new MockInventoryProvider
        {
            Snapshot = new InventorySnapshot
            {
                Items = new Dictionary<uint, (int, int)> { [51u] = (3, 0) },
                EmptySlots = 99,
            },
        };
        var expander = new OrderExpander(recipeProvider);
        var orchestrator = new OrderOrchestrator(expander, recipeProvider, inventoryProvider, new MockLogger());

        var json = """[{"Name":"Iron Ingot","ItemId":50,"Quantity":1,"HQ":false,"Collectable":false,"QuickSynth":false,"SkipIfEnough":false}]""";
        var result = await orchestrator.ProcessDryRunAsync(json, Profile());

        Assert.True(result.Timeline.Count > 0);
        var importEvent = result.Timeline.FirstOrDefault(e => e.Phase == "Import");
        Assert.True(importEvent?.Success);
        var planEvent = result.Timeline.FirstOrDefault(e => e.Phase == "Plan");
        Assert.True(planEvent?.Success);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.Plan.Steps, s => s.ItemId == 50 && s.Type == StepType.Craft);
    }

    [Fact]
    public async Task FullPipeline_HqInventoryMaterialsContributeStartingQuality()
    {
        var recipeProvider = new MockRecipeProvider();
        recipeProvider.AddRecipe(new CraftRecipe
        {
            RecipeId = 2,
            ItemResultId = 60,
            CraftLevel = 1,
            CraftDurability = 40,
            CraftProgress = 10,
            CraftQualityMax = 100,
            CraftProgressDivider = 100,
            CraftProgressModifier = 100,
            CraftQualityDivider = 100,
            CraftQualityModifier = 100,
            CanHq = true,
            MaterialQualityFactor = 100,
            Ingredients = [(61u, 1)],
            IngredientQuality =
            [
                new CraftIngredientQuality(61, Quantity: 1, CanBeHq: true, ItemLevel: 10),
            ],
        });
        var inventoryProvider = new MockInventoryProvider
        {
            Snapshot = new InventorySnapshot
            {
                Items = new Dictionary<uint, (int, int)> { [61u] = (1, 1) },
                EmptySlots = 99,
            },
        };
        var orchestrator = new OrderOrchestrator(
            new OrderExpander(recipeProvider),
            recipeProvider,
            inventoryProvider,
            new MockLogger());

        var result = await orchestrator.ProcessDryRunAsync(
            """[{"ItemId":60,"Quantity":1,"HQ":true}]""",
            Profile() with { CraftingPoints = 1 });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(CraftResult.SucceededMaxQuality, Assert.Single(result.CraftResults).Result);
    }

    [Fact]
    public async Task FullPipeline_InvalidJson_ReturnsImportFailure()
    {
        var recipeProvider = new MockRecipeProvider();
        var inventoryProvider = new MockInventoryProvider();
        var expander = new OrderExpander(recipeProvider);
        var orchestrator = new OrderOrchestrator(expander, recipeProvider, inventoryProvider);

        var result = await orchestrator.ProcessDryRunAsync("not valid json");
        Assert.False(result.Success);
        Assert.Contains(result.Timeline, e => e.Phase == "Import" && !e.Success);
    }

    [Fact]
    public async Task FullPipeline_EmptyJson_ReturnsImportFailure()
    {
        var recipeProvider = new MockRecipeProvider();
        var inventoryProvider = new MockInventoryProvider();
        var expander = new OrderExpander(recipeProvider);
        var orchestrator = new OrderOrchestrator(expander, recipeProvider, inventoryProvider);

        var result = await orchestrator.ProcessDryRunAsync("");
        Assert.False(result.Success);
    }

    [Fact]
    public async Task FullPipeline_ItemInInventory_SkipsCraft()
    {
        var recipeProvider = new MockRecipeProvider();
        recipeProvider.AddRecipe(new CraftRecipe
        {
            RecipeId = 1,
            ItemResultId = 100,
            CraftLevel = 1,
            CraftDurability = 40,
            CraftProgress = 100,
            CraftQualityMax = 500,
            CanHq = true,
            Ingredients = [],
        });

        var inventoryProvider = new MockInventoryProvider
        {
            Snapshot = new InventorySnapshot
            {
                Items = new Dictionary<uint, (int, int)> { [100u] = (5, 0) },
                EmptySlots = 95,
            },
        };

        var expander = new OrderExpander(recipeProvider);
        var orchestrator = new OrderOrchestrator(expander, recipeProvider, inventoryProvider);

        var json = """[{"Name":"Test Item","ItemId":100,"Quantity":3,"HQ":false,"SkipIfEnough":true}]""";
        var result = await orchestrator.ProcessDryRunAsync(json);

        var importEvent = result.Timeline.FirstOrDefault(e => e.Phase == "Import");
        Assert.True(importEvent?.Success);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Empty(result.Plan.Steps);
    }

    [Fact]
    public async Task FullPipeline_ExpertRecipeIsUnsupported()
    {
        var recipes = new MockRecipeProvider();
        recipes.AddRecipe(new CraftRecipe
        {
            RecipeId = 9,
            ItemResultId = 900,
            CraftLevel = 80,
            CraftDurability = 60,
            CraftProgress = 100,
            CraftQualityMax = 100,
            CraftProgressDivider = 100,
            CraftQualityDivider = 100,
            IsExpert = true,
            ConditionFlags = ushort.MaxValue,
        });
        var orchestrator = new OrderOrchestrator(
            new OrderExpander(recipes), recipes, new MockInventoryProvider());

        var result = await orchestrator.ProcessDryRunAsync(
            """{"ItemId":900,"Quantity":1}""",
            Profile());

        Assert.False(result.Success);
        Assert.Contains(result.Plan.Steps, step => step.Status == StepStatus.Unsupported);
    }

    [Fact]
    public async Task FullPipeline_MissingDryRunProfileFailsClosed()
    {
        var recipes = new MockRecipeProvider();
        recipes.AddRecipe(new CraftRecipe
        {
            RecipeId = 11,
            ItemResultId = 902,
            CraftLevel = 1,
            CraftDurability = 40,
            CraftProgress = 100,
            CraftQualityMax = 100,
            CraftProgressDivider = 100,
            CraftQualityDivider = 100,
        });
        var orchestrator = new OrderOrchestrator(
            new OrderExpander(recipes), recipes, new MockInventoryProvider());

        var result = await orchestrator.ProcessDryRunAsync(
            """{"ItemId":902,"Quantity":1}""");

        Assert.False(result.Success);
        Assert.Contains("缺少制作属性数据", result.ErrorMessage);
        Assert.Contains(result.Timeline, entry => entry.Phase == "Profile" && !entry.Success);
    }

    [Fact]
    public async Task FullPipeline_ProfileForAnotherCraftingJobAllowsAutomaticSwitch()
    {
        var recipes = new MockRecipeProvider();
        recipes.AddRecipe(new CraftRecipe
        {
            RecipeId = 10,
            ItemResultId = 901,
            ClassJobId = 9,
            CraftLevel = 1,
            CraftDurability = 40,
            CraftProgress = 100,
            CraftQualityMax = 100,
            CraftProgressDivider = 100,
            CraftQualityDivider = 100,
        });
        var orchestrator = new OrderOrchestrator(
            new OrderExpander(recipes), recipes, new MockInventoryProvider());

        var result = await orchestrator.ProcessDryRunAsync(
            """{"ItemId":901,"Quantity":1}""",
            Profile() with { ClassJobId = 8 });

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.Timeline, entry => entry.Phase == "Expand" && entry.Success);
        Assert.Contains(result.Plan.Steps, step => step.RecipeId == 10);
    }

    [Fact]
    public async Task CraftingExecutor_DryRun_SolvableRecipeSucceeds()
    {
        var craft = new CraftState
        {
            ItemId = 1,
            RecipeId = 1,
            StatCraftsmanship = 100,
            StatControl = 100,
            StatCP = 300,
            StatLevel = 80,
            CraftDurability = 40,
            CraftProgress = 100,
            CraftQualityMax = 500,
            CanHq = true,
            IsExpert = false,
        };

        var solver = new StandardSolver();
        var executor = new CraftingExecutor(solver);
        var result = await executor.ExecuteDryRunAsync(craft, 0);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(CraftResult.SucceededNoQualityReq, result.Result);
        Assert.NotEmpty(result.ActionLog);
    }

    [Fact]
    public async Task CraftingExecutor_DryRun_HqRecipeRepairsBeforeFinishing()
    {
        var craft = new CraftState
        {
            ItemId = 1,
            RecipeId = 1,
            StatCraftsmanship = 100,
            StatControl = 100,
            StatCP = 124,
            StatLevel = 7,
            CraftLevel = 7,
            CraftDurability = 20,
            CraftProgress = 12,
            CraftQualityMax = 90,
            CraftProgressDivider = 100,
            CraftProgressModifier = 100,
            CraftQualityDivider = 100,
            CraftQualityModifier = 100,
            CanHq = true,
            RequireHq = true,
        };

        var result = await new CraftingExecutor(new StandardSolver())
            .ExecuteDryRunAsync(craft, 0);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(CraftResult.SucceededMaxQuality, result.Result);
        Assert.Equal(
            [
                CraftAction.BasicTouch,
                CraftAction.MastersMend,
                CraftAction.BasicTouch,
                CraftAction.BasicSynthesis,
            ],
            result.ActionLog.Select(entry => entry.Action));
    }

    [Fact]
    public async Task CraftingExecutor_DryRun_UnreachableRequiredQualityIsUnsolvable()
    {
        var craft = new CraftState
        {
            ItemId = 1,
            RecipeId = 1,
            StatCraftsmanship = 100,
            StatControl = 100,
            StatCP = 0,
            StatLevel = 7,
            CraftLevel = 7,
            CraftDurability = 20,
            CraftProgress = 12,
            CraftQualityMax = 90,
            CraftProgressDivider = 100,
            CraftProgressModifier = 100,
            CraftQualityDivider = 100,
            CraftQualityModifier = 100,
            CanHq = true,
            RequireHq = true,
        };

        var result = await new CraftingExecutor(new StandardSolver())
            .ExecuteDryRunAsync(craft, 0);

        Assert.False(result.Success);
        Assert.Equal(CraftResult.Unsolvable, result.Result);
        Assert.Contains("Required quality is unreachable", result.ErrorMessage);
        Assert.Empty(result.ActionLog);
    }

    [Fact]
    public async Task CraftingExecutor_DryRun_StopsWhenNoProgress()
    {
        // At level 1 with insufficient CP, no deterministic quality action is available.
        var craft = new CraftState
        {
            ItemId = 1,
            RecipeId = 1,
            StatCraftsmanship = 1,
            StatControl = 1,
            StatCP = 10,
            StatLevel = 1,
            CraftDurability = 10,
            CraftProgress = 999999,
            CraftQualityMax = 999999,
            CanHq = true,
            RequireHq = true,
            IsExpert = false,
            CraftProgressDivider = 1000,
            CraftProgressModifier = 1,
            CraftQualityDivider = 1000,
            CraftQualityModifier = 1,
        };

        var solver = new StandardSolver();
        var executor = new CraftingExecutor(solver);
        var result = await executor.ExecuteDryRunAsync(craft, 0);

        Assert.False(result.Success);
        Assert.Equal(CraftResult.Unsolvable, result.Result);
        Assert.Equal(
            "Solver exhausted: Required quality is unreachable: 0/999999",
            result.ErrorMessage);
        Assert.Empty(result.ActionLog);
    }

    [Fact]
    public void OrderImporter_ValidSingleOrder_Imports()
    {
        var importer = new OrderImporter();
        var json = """{"Name":"Iron Ingot","ItemId":50,"Quantity":5,"HQ":true}""";
        var result = importer.ImportFromJson(json);

        Assert.True(result.Success);
        Assert.Single(result.Orders);
        Assert.Equal(50u, result.Orders[0].ItemId);
        Assert.Equal(5, result.Orders[0].Quantity);
        Assert.True(result.Orders[0].Hq);
    }

    [Fact]
    public void OrderImporter_ArrayOfOrders_ImportsAll()
    {
        var importer = new OrderImporter();
        var json = """[{"Name":"Iron Ingot","ItemId":50,"Quantity":5},{"Name":"Copper Ingot","ItemId":51,"Quantity":3}]""";
        var result = importer.ImportFromJson(json);

        Assert.True(result.Success);
        Assert.Equal(2, result.Orders.Count);
    }

    [Fact]
    public void OrderImporter_ZeroItemId_Skipped()
    {
        var importer = new OrderImporter();
        var json = """[{"Name":"Invalid","ItemId":0,"Quantity":1},{"Name":"Valid","ItemId":50,"Quantity":1}]""";
        var result = importer.ImportFromJson(json);

        Assert.False(result.Success);
        Assert.Single(result.Orders);
        Assert.Equal(50u, result.Orders[0].ItemId);
        Assert.Single(result.Errors);
    }

    [Fact]
    public async Task FullPipeline_MixedValidAndInvalidImportDoesNotExecutePartialBatch()
    {
        var recipes = new MockRecipeProvider();
        var orchestrator = new OrderOrchestrator(
            new OrderExpander(recipes), recipes, new MockInventoryProvider());

        var result = await orchestrator.ProcessDryRunAsync(
            """[{"ItemId":0,"Quantity":1},{"ItemId":50,"Quantity":1}]""");

        Assert.False(result.Success);
        Assert.Contains("物品 ID 为 0", result.ErrorMessage);
        Assert.DoesNotContain(result.Timeline, entry => entry.Phase == "Expand");
    }

    [Fact]
    public void OrderImporter_RecipeId_IsPreservedAsPreferredRecipe()
    {
        var result = new OrderImporter().ImportFromJson(
            """{"Name":"Variant","ItemId":50,"Quantity":1,"RecipeId":123}""");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal((uint)123, Assert.Single(result.Orders).PreferredRecipeId);
    }

    [Fact]
    public async Task CraftingExecutor_DryRun_RejectsUnusableMacroAction()
    {
        var craft = new CraftState
        {
            ItemId = 1,
            RecipeId = 1,
            StatCraftsmanship = 100,
            StatControl = 100,
            StatCP = 300,
            StatLevel = 80,
            CraftLevel = 1,
            CraftDurability = 40,
            CraftProgress = 100,
            CraftQualityMax = 500,
            CraftProgressDivider = 100,
            CraftQualityDivider = 100,
        };
        var executor = new CraftingExecutor(
            new MacroSolver("invalid", [CraftAction.InnerQuiet, CraftAction.BasicSynthesis]));

        var result = await executor.ExecuteDryRunAsync(craft, 0);

        Assert.False(result.Success);
        Assert.Equal(CraftResult.Unsolvable, result.Result);
        Assert.Equal("Solver recommended unusable action InnerQuiet", result.ErrorMessage);
        Assert.Empty(result.ActionLog);
    }

    [Fact]
    public async Task PlanBuilder_WithDependencies_ProcessesInOrder()
    {
        var recipeProvider = new MockRecipeProvider();
        recipeProvider.AddRecipe(new CraftRecipe { RecipeId = 1, ItemResultId = 200, Ingredients = [(300u, 2)] });
        recipeProvider.AddRecipe(new CraftRecipe { RecipeId = 2, ItemResultId = 300, Ingredients = [] });

        var builder = new PlanBuilder(recipeProvider);
        var expander = new OrderExpander(recipeProvider);
        var expansion = await expander.ExpandAsync(new Order { ItemId = 200, Quantity = 1 },
            new InventorySnapshot { Items = new(), EmptySlots = 100 });

        var plan = builder.BuildPlan(expansion.SubOrders);

        var step300 = plan.Steps.FirstOrDefault(s => s.ItemId == 300);
        var step200 = plan.Steps.FirstOrDefault(s => s.ItemId == 200);

        Assert.NotNull(step300);
        Assert.NotNull(step200);

        var idx300 = plan.Steps.IndexOf(step300);
        var idx200 = plan.Steps.IndexOf(step200);
        Assert.True(idx300 < idx200, "Dependencies should be processed before dependents");
    }

    private static DryRunProfile Profile() => new()
    {
        Craftsmanship = 100,
        Control = 100,
        CraftingPoints = 300,
        Level = 80,
    };
}
