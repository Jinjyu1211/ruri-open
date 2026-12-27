using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Plan check (2026-10-25 report): level-100 HQ gear failed with "Quality target 21200 is not
/// reachable" although the plan crafts its HQ intermediates first, and an HQ ingot failed
/// because the check ignored the food/medicine the live run eats while recorded stats of other
/// jobs sometimes already contained them. Recipe numbers are the CN client's 宫廷爱人御敌指环
/// (37906) and 超硬铝锭 (37809); stats are the reporting character's.
/// </summary>
public sealed class PlanCheckStatsAndMaterialsTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 3, 0, 0, TimeSpan.Zero);

    // 椒麻鳗鱼 HQ and 魔匠药液 HQ (ItemFood rows read from the client).
    private static readonly CraftingConsumableCandidate EelHq = new(
        46253, "椒麻鳗鱼", CraftingConsumableKind.Food, IsHq: true,
        [
            new CraftingStatBonus(CraftingStat.CraftingPoints, 26, 100),
            new CraftingStatBonus(CraftingStat.Control, 5, 115),
        ],
        StatusParam: 10_001);

    private static readonly CraftingConsumableCandidate DraughtHq = new(
        44169, "魔匠药液", CraftingConsumableKind.Medicine, IsHq: true,
        [new CraftingStatBonus(CraftingStat.CraftingPoints, 6, 27)],
        StatusParam: 10_002);

    private static IReadOnlyList<CraftingStatBonus> ActiveBonuses => [.. EelHq.Bonuses, .. DraughtHq.Bonuses];

    [Fact]
    public void RemoveBonuses_RecoversTheUnbuffedStats()
    {
        var unbuffed = new PlayerCraftingStats(5845, 5442, 649);
        var buffed = CraftingConsumableCalculator.Apply(unbuffed, EelHq, DraughtHq);

        Assert.Equal(new PlayerCraftingStats(5845, 5557, 776), buffed);
        Assert.Equal(unbuffed, CraftingConsumableCalculator.RemoveBonuses(buffed, ActiveBonuses));
        Assert.Equal(buffed, CraftingConsumableCalculator.RemoveBonuses(buffed, []));

        // Percent bonuses below their cap invert exactly too.
        for (var cp = 300; cp < 400; cp++)
        {
            var small = new PlayerCraftingStats(1000, 1000, cp);
            var applied = CraftingConsumableCalculator.Apply(small, EelHq, DraughtHq);
            Assert.Equal(small, CraftingConsumableCalculator.RemoveBonuses(applied, ActiveBonuses));
        }
    }

    [Fact]
    public void StatsMemory_RecordsStatsWithoutActiveFoodAndMedicine()
    {
        var memory = new CrafterStatsMemory(
        [
            // Persisted before 2026-10-25: may contain a buff.
            new CrafterStatsSnapshot
            {
                CharacterId = 7, ClassJobId = 11, Level = 100,
                Craftsmanship = 5845, Control = 5557, CraftingPoints = 776,
            },
        ]);

        Assert.True(memory.Observe(Crafter(11, 5845, 5557, 776, ActiveBonuses), Now));

        var recorded = memory.Get(11)!;
        Assert.True(recorded.IsBaseStats);
        Assert.Equal((5845, 5442, 649), (recorded.Craftsmanship, recorded.Control, recorded.CraftingPoints));

        // A buff whose bonuses cannot be read leaves the stored stats alone.
        Assert.False(memory.Observe(
            Crafter(11, 5900, 5600, 800, []) with { CraftingBuffsResolved = false }, Now));
        Assert.Equal(649, memory.Get(11)!.CraftingPoints);
    }

    [Fact]
    public async Task PlanCheck_CountsHqIntermediatesTheSamePlanCrafts()
    {
        var recipes = new RecipeBook(Ring(intermediateCanBeHq: true), Gem());
        var orchestrator = Create(recipes, Crafter(11, 5845, 5557, 776, []), projector: null);

        var result = await orchestrator.ProcessDryRunAsync(RingOrder);

        Assert.True(result.Success, Describe(result));
        Assert.Equal(2, result.Plan.Steps.Count);
        Assert.All(result.Plan.Steps, step => Assert.Equal(StepStatus.Completed, step.Status));
    }

    [Fact]
    public async Task PlanCheck_QualityShortfall_IsExplainedInChinese()
    {
        // Same stats, but the ingredient cannot be HQ: the target is out of reach.
        var recipes = new RecipeBook(Ring(intermediateCanBeHq: false), Gem());
        var orchestrator = Create(recipes, Crafter(11, 5845, 5557, 776, []), projector: null);

        var result = await orchestrator.ProcessDryRunAsync(RingOrder);

        Assert.False(result.Success);
        var ring = Assert.Single(result.Plan.Steps, step => step.ItemId == RingItem);
        Assert.Equal(StepStatus.Failed, ring.Status);
        Assert.Contains("达不到HQ所需的 21200", ring.FailureReason);
        Assert.Contains("加工精度 5557", ring.FailureReason);
        Assert.Contains("初始品质 0", ring.FailureReason);
        Assert.DoesNotContain("not reachable", ring.FailureReason);
        Assert.DoesNotContain("Solver", ring.FailureReason);
    }

    [Fact]
    public async Task PlanCheck_AddsTheFoodAndMedicineTheCraftWillUse_OnceOnly()
    {
        var recipes = new RecipeBook(Ingot());
        var withoutFood = Create(recipes, Crafter(9, 5845, 5442, 649, []), projector: null);
        var withoutResult = await withoutFood.ProcessDryRunAsync(IngotOrder);
        Assert.False(withoutResult.Success);
        Assert.Contains("达不到HQ", Assert.Single(withoutResult.Plan.Steps).FailureReason);

        // The player stands on the job with both buffs already active: the projector must get
        // the unbuffed stats, so the buffs are not counted twice.
        var projector = new FixedProjector(new CraftingConsumableProjection(EelHq, DraughtHq));
        var withFood = Create(recipes, Crafter(9, 5845, 5557, 776, ActiveBonuses), projector);
        var result = await withFood.ProcessDryRunAsync(IngotOrder);

        Assert.True(result.Success, Describe(result));
        Assert.Equal(new PlayerCraftingStats(5845, 5442, 649), Assert.Single(projector.Requests));
    }

    [Fact]
    public async Task PlanCheck_LegacyRecordedStatsAreNotBuffedAgain()
    {
        var recipes = new RecipeBook(Ingot());
        var memory = new CrafterStatsMemory(
        [
            new CrafterStatsSnapshot
            {
                CharacterId = 7, ClassJobId = 9, Level = 100, UnlockedManipulation = true,
                Craftsmanship = 5845, Control = 5557, CraftingPoints = 776,
            },
        ]);
        memory.Observe(Crafter(19, 0, 0, 0, []), Now); // on a combat job
        var projector = new FixedProjector(new CraftingConsumableProjection(EelHq, DraughtHq));
        var orchestrator = new OrderOrchestrator(
            new OrderExpander(recipes), recipes, EmptyBags(), new FixedGame(Crafter(19, 0, 0, 0, [])),
            null, null, null, crafterStats: memory, consumableProjector: projector);

        var result = await orchestrator.ProcessDryRunAsync(IngotOrder);

        Assert.True(result.Success, Describe(result));
        Assert.Empty(projector.Requests);
    }

    [Fact]
    public async Task PlanCheck_LegacyRecordedStatsShortfall_SaysHowToRefreshThem()
    {
        var recipes = new RecipeBook(Ingot());
        var memory = new CrafterStatsMemory(
        [
            new CrafterStatsSnapshot
            {
                CharacterId = 7, ClassJobId = 9, Level = 100, UnlockedManipulation = true,
                Craftsmanship = 5845, Control = 5442, CraftingPoints = 649,
            },
        ]);
        memory.Observe(Crafter(19, 0, 0, 0, []), Now);
        var orchestrator = new OrderOrchestrator(
            new OrderExpander(recipes), recipes, EmptyBags(), new FixedGame(Crafter(19, 0, 0, 0, [])),
            null, null, null, crafterStats: memory,
            consumableProjector: new FixedProjector(new CraftingConsumableProjection(EelHq, DraughtHq)));

        var result = await orchestrator.ProcessDryRunAsync(IngotOrder);

        Assert.False(result.Success);
        Assert.Contains("切换到锻铁匠一次即可刷新", Assert.Single(result.Plan.Steps).FailureReason);
    }

    private const uint RingItem = 49271;
    private const uint GemItem = 49215;
    private const uint IngotItem = 49214;
    private const uint OreItem = 49208;

    private const string RingOrder = """[{"Name":"Ring","ItemId":49271,"Quantity":1,"HQ":true,"Collectable":false,"QuickSynth":false,"SkipIfEnough":false}]""";
    private const string IngotOrder = """[{"Name":"Ingot","ItemId":49214,"Quantity":1,"HQ":true,"Collectable":false,"QuickSynth":false,"SkipIfEnough":false}]""";

    private static CraftRecipe Ring(bool intermediateCanBeHq) => Level100(37906, RingItem, 11) with
    {
        CraftProgress = 10040,
        CraftQualityMax = 21200,
        CraftDurability = 70,
        MaterialQualityFactor = 50,
        Ingredients = [(GemItem, 1)],
        IngredientQuality = [new CraftIngredientQuality(GemItem, 1, intermediateCanBeHq, 770)],
    };

    // The intermediate itself is trivial; only its HQ output matters here.
    private static CraftRecipe Gem() => new()
    {
        RecipeId = 37811,
        ItemResultId = GemItem,
        AmountResult = 1,
        ClassJobId = 11,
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

    private static CraftRecipe Ingot() => Level100(37809, IngotItem, 9) with
    {
        CraftProgress = 5622,
        CraftQualityMax = 14204,
        CraftDurability = 35,
        Ingredients = [(OreItem, 4)],
        IngredientQuality = [new CraftIngredientQuality(OreItem, 4, false, 770)],
    };

    private static CraftRecipe Level100(uint recipeId, uint itemId, uint job) => new()
    {
        RecipeId = recipeId,
        ItemResultId = itemId,
        AmountResult = 1,
        ClassJobId = job,
        CraftLevel = 100,
        CraftProgressDivider = 170,
        CraftProgressModifier = 90,
        CraftQualityDivider = 150,
        CraftQualityModifier = 75,
        ConditionFlags = 15,
        CanHq = true,
    };

    private static GameState Crafter(uint job, int craftsmanship, int control, int cp, IReadOnlyList<CraftingStatBonus> buffs) => new()
    {
        IsLoggedIn = true,
        CharacterId = 7,
        CurrentClassJobId = job,
        CurrentLevel = 100,
        Craftsmanship = craftsmanship,
        Control = control,
        MaxCraftingPoints = cp,
        UnlockedManipulation = true,
        ActiveCraftingBonuses = buffs,
    };

    private static OrderOrchestrator Create(IRecipeProvider recipes, GameState game, ICraftingConsumableProjector? projector)
        => new(new OrderExpander(recipes), recipes, EmptyBags(), new FixedGame(game), null, null, null,
            consumableProjector: projector);

    // Raw materials are in the bags; intermediates are not.
    private static IInventoryProvider EmptyBags() => new FixedInventory(new InventorySnapshot
    {
        Items = new Dictionary<uint, (int, int)> { [OreItem] = (4, 0) },
        EmptySlots = 99,
    });

    private static string Describe(OrchestrationResult result)
        => result.ErrorMessage + " | " + string.Join(" | ", result.Plan.Steps.Select(step => $"{step.ItemId}:{step.Status}:{step.FailureReason}"));

    private sealed class FixedProjector(CraftingConsumableProjection projection) : ICraftingConsumableProjector
    {
        public List<PlayerCraftingStats> Requests { get; } = [];

        public Task<CraftingConsumableProjection> ProjectAsync(PlayerCraftingStats baseStats, CancellationToken cancellationToken = default)
        {
            lock (Requests)
                Requests.Add(baseStats);
            return Task.FromResult(projection);
        }
    }

    private sealed class FixedGame(GameState state) : IGameStateProvider
    {
        public GameState GetState() => state;
    }

    private sealed class RecipeBook(params CraftRecipe[] recipes) : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId) => recipes.FirstOrDefault(recipe => recipe.ItemResultId == itemId);
        public IReadOnlyList<CraftRecipe> FindRecipes(uint itemId) => recipes.Where(recipe => recipe.ItemResultId == itemId).ToArray();
        public CraftRecipe? GetRecipe(uint recipeId) => recipes.FirstOrDefault(recipe => recipe.RecipeId == recipeId);
        public bool HasRecipe(uint itemId) => recipes.Any(recipe => recipe.ItemResultId == itemId);
    }

    private sealed class FixedInventory(InventorySnapshot snapshot) : IInventoryProvider
    {
        public InventorySnapshot GetSnapshot() => snapshot;
    }
}
