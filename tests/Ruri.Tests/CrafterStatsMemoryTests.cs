using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

public sealed class CrafterStatsMemoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);

    private static GameState Crafter(ulong character, uint job, int stats = 4000) => new()
    {
        IsLoggedIn = true,
        CharacterId = character,
        CurrentClassJobId = job,
        CurrentLevel = 100,
        Craftsmanship = stats,
        Control = stats,
        MaxCraftingPoints = 700,
        UnlockedManipulation = true,
    };

    private static GameState Combat(ulong character) => new()
    {
        IsLoggedIn = true,
        CharacterId = character,
        CurrentClassJobId = 19,
        CurrentLevel = 100,
    };

    [Fact]
    public void RecordsCrafterJobs_AndIgnoresJobsWithoutCraftingStats()
    {
        var memory = new CrafterStatsMemory();

        Assert.True(memory.Observe(Crafter(7, 8), Now));
        Assert.False(memory.Observe(Combat(7), Now));

        var stats = memory.Get(8);
        Assert.NotNull(stats);
        Assert.Equal(4000, stats!.Craftsmanship);
        Assert.True(stats.UnlockedManipulation);
        Assert.Null(memory.Get(19));
    }

    [Fact]
    public void UnchangedStats_AreNotAChange()
    {
        var memory = new CrafterStatsMemory();
        memory.Observe(Crafter(7, 8), Now);
        var version = memory.Version;

        Assert.False(memory.Observe(Crafter(7, 8), Now.AddMinutes(5)));
        Assert.Equal(version, memory.Version);
        Assert.True(memory.Observe(Crafter(7, 8, stats: 4100), Now));
    }

    [Fact]
    public void Stats_BelongToTheCharacterTheyWereObservedOn()
    {
        var memory = new CrafterStatsMemory();
        memory.Observe(Crafter(7, 8), Now);

        memory.Observe(Combat(9), Now); // an alt logs in
        Assert.Null(memory.Get(8));

        memory.Observe(Combat(7), Now); // back on the first character
        Assert.Equal(4000, memory.Get(8)!.Craftsmanship);

        memory.Observe(new GameState { IsLoggedIn = false }, Now);
        Assert.Null(memory.Get(8));
    }

    [Fact]
    public void ExportAndReload_KeepOnlyUsableSnapshots()
    {
        var memory = new CrafterStatsMemory();
        memory.Observe(Crafter(7, 8), Now);
        memory.Observe(Crafter(7, 10, stats: 3900), Now);
        var exported = memory.Export();
        exported.Add(new CrafterStatsSnapshot { CharacterId = 0, ClassJobId = 9, Level = 100, Craftsmanship = 1, Control = 1, CraftingPoints = 1 });
        exported.Add(new CrafterStatsSnapshot { CharacterId = 7, ClassJobId = 19, Level = 100, Craftsmanship = 1, Control = 1, CraftingPoints = 1 });

        var reloaded = new CrafterStatsMemory(exported);
        reloaded.Observe(Combat(7), Now);

        Assert.Equal(4000, reloaded.Get(8)!.Craftsmanship);
        Assert.Equal(3900, reloaded.Get(10)!.Craftsmanship);
        Assert.Null(reloaded.Get(9));
        Assert.Equal(2, reloaded.Export().Count);
    }

    [Fact]
    public void RecordingProvider_ReportsEachChangeOnce_AndPassesTheStateThrough()
    {
        var game = new SwitchableGame(Crafter(7, 8));
        var memory = new CrafterStatsMemory();
        var changes = 0;
        var provider = new StatsRecordingGameStateProvider(game, memory, () => changes++);

        Assert.Equal(8u, provider.GetState().CurrentClassJobId);
        provider.GetState();
        game.State = Crafter(7, 9);
        provider.GetState();

        Assert.Equal(2, changes);
    }

    [Fact]
    public void Configuration_RoundTripsTheNewSettings()
    {
        var memory = new CrafterStatsMemory();
        memory.Observe(Crafter(7, 8), Now);
        var configuration = new PluginConfiguration
        {
            CollectableTier = CollectableTierPreference.Lowest,
            KnownCrafterStats = memory.Export(),
        };

        var restored = JsonSerializer.Deserialize<PluginConfiguration>(JsonSerializer.Serialize(configuration))!;

        Assert.Equal(CollectableTierPreference.Lowest, restored.CollectableTier);
        var snapshot = Assert.Single(restored.KnownCrafterStats);
        Assert.Equal(7ul, snapshot.CharacterId);
        Assert.Equal(4000, snapshot.Craftsmanship);
        Assert.Equal(CollectableTierPreference.Highest, new PluginConfiguration().CollectableTier);
    }

    [Fact]
    public void DryRunProfileFromGameState_KeepsManipulationAndSpecialist()
    {
        // The plan check used to simulate every craft without Manipulation.
        var profile = DryRunProfile.FromGameState(Crafter(7, 8) with { Specialist = true });

        Assert.True(profile.UnlockedManipulation);
        Assert.True(profile.Specialist);
    }

    [Fact]
    public async Task PlanCheck_OnACombatJob_UsesTheRecordedStatsOfTheRecipeJob()
    {
        var recipes = new RecipeBook(new CraftRecipe
        {
            RecipeId = 1,
            ItemResultId = 50,
            ClassJobId = 8,
            CraftLevel = 1,
            CraftDurability = 40,
            CraftProgress = 100,
            CraftQualityMax = 500,
            CanHq = true,
            Ingredients = [(51u, 3)],
        });
        var inventory = new FixedInventory(new InventorySnapshot
        {
            Items = new Dictionary<uint, (int, int)> { [51u] = (3, 0) },
            EmptySlots = 99,
        });
        var game = new SwitchableGame(Combat(7));
        var memory = new CrafterStatsMemory();
        memory.Observe(Crafter(7, 8), Now);
        memory.Observe(Combat(7), Now);
        const string json = """[{"Name":"Ingot","ItemId":50,"Quantity":1,"HQ":false,"Collectable":false,"QuickSynth":false,"SkipIfEnough":false}]""";

        var withoutMemory = new OrderOrchestrator(new OrderExpander(recipes), recipes, inventory, game, null, null, new NullLogger());
        var before = await withoutMemory.ProcessDryRunAsync(json);
        Assert.False(before.Success);
        Assert.Contains("的制作属性", before.ErrorMessage);

        var withMemory = new OrderOrchestrator(
            new OrderExpander(recipes), recipes, inventory, game, null, null, new NullLogger(), crafterStats: memory);
        var after = await withMemory.ProcessDryRunAsync(json);
        Assert.True(after.Success, after.ErrorMessage);
    }

    private sealed class SwitchableGame(GameState state) : IGameStateProvider
    {
        public GameState State { get; set; } = state;
        public GameState GetState() => State;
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

    private sealed class NullLogger : ILogger
    {
        public void Debug(string message) { }
        public void Information(string message) { }
        public void Warning(string message) { }
        public void Error(string message) { }
        public void Error(Exception ex, string message) { }
    }
}
