using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

/// <summary>The order pipeline names its phases so the watchdog can say where a stall happened.</summary>
public sealed class OrchestratorProgressTests
{
    [Fact]
    public async Task DryRun_ReportsImportAndExpansionPhasesToTheOwningOperation()
    {
        var recipes = new Recipes();
        var orchestrator = new OrderOrchestrator(
            new OrderExpander(recipes),
            recipes,
            new Inventory());
        var sink = new RecordingSink();

        using (OperationProgress.Enter(sink))
        {
            await orchestrator.ProcessDryRunAsync(
                """[{"Name":"Ingot","ItemId":50,"Quantity":1,"HQ":false,"Collectable":false,"QuickSynth":false,"SkipIfEnough":false}]""");
        }

        Assert.Contains("计划检查：导入订单", sink.Phases);
        Assert.Contains("计划检查：展开材料", sink.Phases);
    }

    [Fact]
    public async Task ProgressDoesNotLeakOutsideTheOperationScope()
    {
        var recipes = new Recipes();
        var orchestrator = new OrderOrchestrator(new OrderExpander(recipes), recipes, new Inventory());
        var sink = new RecordingSink();
        using (OperationProgress.Enter(sink))
        {
        }

        await orchestrator.ProcessDryRunAsync("not json");

        Assert.Empty(sink.Phases);
    }

    private sealed class Recipes : IRecipeProvider
    {
        private static readonly CraftRecipe Ingot = new()
        {
            RecipeId = 1,
            ItemResultId = 50,
            CraftLevel = 1,
            CraftDurability = 40,
            CraftProgress = 100,
            CraftQualityMax = 500,
            CanHq = true,
            Ingredients = [(51u, 3)],
        };

        public CraftRecipe? FindRecipe(uint itemId) => itemId == 50 ? Ingot : null;
        public CraftRecipe? GetRecipe(uint recipeId) => recipeId == 1 ? Ingot : null;
        public bool HasRecipe(uint itemId) => itemId == 50;
    }

    private sealed class Inventory : IInventoryProvider
    {
        public InventorySnapshot GetSnapshot() => new()
        {
            Items = new Dictionary<uint, (int Total, int Hq)> { [51u] = (3, 0) },
            EmptySlots = 99,
        };
    }

    private sealed class RecordingSink : IOperationProgressSink
    {
        private readonly List<string> _phases = [];

        public IReadOnlyList<string> Phases
        {
            get
            {
                lock (_phases)
                    return _phases.ToArray();
            }
        }

        public void Report(string? phase)
        {
            if (phase == null)
                return;
            lock (_phases)
                _phases.Add(phase);
        }
    }
}
