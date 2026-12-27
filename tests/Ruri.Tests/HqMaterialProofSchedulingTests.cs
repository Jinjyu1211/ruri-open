using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Crafting.Execution;
using Ruri.Planning.Market;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// 2026-10-18: HQ-material proofs are feasibility checks with a short budget, run concurrently
/// (bounded), and share in-flight work. Before, every proof was a full 5 s preflight, solved one
/// after another (benchmark: up to 39 s before an HQ order list could start).
/// </summary>
public sealed class HqMaterialProofSchedulingTests
{
    // Root 100 <- crafted 201, 202, 203 (each <- gathered 300).
    private static readonly CraftRecipe Root = Recipe(10, 100, (201, 1), (202, 1), (203, 1));
    private static readonly CraftRecipe[] Intermediates =
    [
        Recipe(21, 201, (300, 1)),
        Recipe(22, 202, (300, 1)),
        Recipe(23, 203, (300, 1)),
    ];

    [Fact]
    public async Task Proofs_UseTheFeasibilityCheck_NotTheFullPreflight()
    {
        var evaluator = new FeasibilityOnlyEvaluator();
        var planner = new HqMaterialFallbackPlanner(Book(), new Game(), evaluator);

        var prepared = Assert.Single(await planner.PrepareAsync([HqOrder()]));

        Assert.False(prepared.MaterialQualityOverrides[201]);
        Assert.Equal(1, evaluator.FeasibilityCalls);
    }

    [Fact]
    public async Task SiblingProofs_RunConcurrently_UpToTheSlotLimit()
    {
        var evaluator = new ConcurrencyProbe(releaseAt: 2);
        var planner = new HqMaterialFallbackPlanner(Book(), new Game(), evaluator, maxConcurrentProofs: 2);

        var prepared = Assert.Single(await planner.PrepareAsync([HqOrder()]));

        Assert.Equal(2, evaluator.MaxActive);
        Assert.False(evaluator.TimedOut, "sibling proofs were not solved side by side");
        // Root unproven (HQ intermediates); every intermediate proven, so the shared ore is NQ.
        Assert.False(prepared.MaterialQualityOverrides.ContainsKey(201));
        Assert.False(prepared.MaterialQualityOverrides[300]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task Decisions_DoNotDependOnProofConcurrency(int slots)
    {
        // Intermediate 22 is unproven: its ore stays HQ there while 21/23 prove it NQ -> conflict.
        var evaluator = new ScriptedEvaluator(craft => craft.RecipeId is 21 or 23);
        var planner = new HqMaterialFallbackPlanner(Book(), new Game(), evaluator, maxConcurrentProofs: slots);

        var prepared = Assert.Single(await planner.PrepareAsync([HqOrder()]));

        Assert.Empty(prepared.MaterialQualityOverrides);
        Assert.Equal([10u, 21u, 22u, 23u], evaluator.Recipes.Order());
    }

    [Fact]
    public async Task SameProofNeededByConcurrentOrders_IsSolvedOnce()
    {
        var evaluator = new ScriptedEvaluator(_ => true, delay: TimeSpan.FromMilliseconds(30));
        var planner = new HqMaterialFallbackPlanner(Book(), new Game(), evaluator, maxConcurrentProofs: 3);

        var prepared = await planner.PrepareAsync([HqOrder(), HqOrder()]);

        Assert.Equal(2, prepared.Count);
        Assert.All(prepared, order => Assert.False(order.MaterialQualityOverrides[201]));
        Assert.Equal(1, evaluator.Recipes.Count(recipe => recipe == 10));
    }

    [Fact]
    public async Task CancelledWalk_DoesNotPoisonAWalkWaitingOnTheSameProof()
    {
        var evaluator = new FirstCallBlocksUntilCancelled();
        var planner = new HqMaterialFallbackPlanner(Book(), new Game(), evaluator, maxConcurrentProofs: 3);
        using var cancellation = new CancellationTokenSource();

        var first = planner.PrepareAsync([HqOrder()], cancellation.Token);
        await evaluator.FirstEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = planner.PrepareAsync([HqOrder()]);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var prepared = Assert.Single(await second.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(prepared.MaterialQualityOverrides[201]);
    }

    [Fact]
    public async Task GameState_IsReadOncePerPreparation_AndNotAtAllWithoutHqOrders()
    {
        var game = new CountingGame();
        var planner = new HqMaterialFallbackPlanner(Book(), game, new ScriptedEvaluator(_ => true));

        await planner.PrepareAsync([HqOrder(), HqOrder(), HqOrder() with { ItemId = 201 }]);
        Assert.Equal(1, game.Reads);

        await planner.PrepareAsync([new Order { ItemId = 100, Quantity = 1 }]);
        Assert.Equal(1, game.Reads);
    }

    private static Order HqOrder() => new() { ItemId = 100, Quantity = 1, Hq = true };

    private static RecipeBook Book() => new([Root, .. Intermediates]);

    private static CraftRecipe Recipe(uint recipeId, uint item, params (uint ItemId, int Quantity)[] ingredients) => new()
    {
        RecipeId = recipeId,
        ItemResultId = item,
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
        Ingredients = ingredients,
        IngredientQuality = ingredients
            .Select(ingredient => new CraftIngredientQuality(ingredient.ItemId, ingredient.Quantity, CanBeHq: true, ItemLevel: 100))
            .ToArray(),
    };

    private static CraftPreflightEvaluation Outcome(CraftState craft, bool proven)
        => proven
            ? CraftPreflightEvaluation.Ready(0, craft.CraftQualityMax, "proven")
            : CraftPreflightEvaluation.Rejected("not proven");

    private sealed class RecipeBook(CraftRecipe[] recipes) : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId) => recipes.FirstOrDefault(recipe => recipe.ItemResultId == itemId);
        public IReadOnlyList<CraftRecipe> FindRecipes(uint itemId) => recipes.Where(recipe => recipe.ItemResultId == itemId).ToArray();
        public CraftRecipe? GetRecipe(uint recipeId) => recipes.FirstOrDefault(recipe => recipe.RecipeId == recipeId);
        public bool HasRecipe(uint itemId) => recipes.Any(recipe => recipe.ItemResultId == itemId);
    }

    private sealed class Game : IGameStateProvider
    {
        public GameState GetState() => new()
        {
            IsLoggedIn = true,
            CharacterId = 1,
            CurrentClassJobId = 8,
            CurrentLevel = 100,
            Craftsmanship = 4000,
            Control = 4000,
            MaxCraftingPoints = 700,
            UnlockedManipulation = true,
        };
    }

    private sealed class CountingGame : IGameStateProvider
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public GameState GetState()
        {
            Interlocked.Increment(ref _reads);
            return new Game().GetState();
        }
    }

    /// <summary>Fails the test if the full (5 s) preflight is used for a proof.</summary>
    private sealed class FeasibilityOnlyEvaluator : ICraftPreflightEvaluator
    {
        private int _feasibilityCalls;

        public int FeasibilityCalls => Volatile.Read(ref _feasibilityCalls);

        public Task<CraftPreflightEvaluation> EvaluateAsync(CraftState craft, int startingQuality,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("HQ-material proofs must use the feasibility check");

        public Task<CraftPreflightEvaluation> EvaluateFeasibilityAsync(CraftState craft, int startingQuality,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _feasibilityCalls);
            return Task.FromResult(Outcome(craft, proven: true));
        }
    }

    private sealed class ScriptedEvaluator(Func<CraftState, bool> proven, TimeSpan? delay = null) : ICraftPreflightEvaluator
    {
        private readonly object _gate = new();
        private readonly List<uint> _recipes = [];

        public IReadOnlyList<uint> Recipes
        {
            get
            {
                lock (_gate)
                    return _recipes.ToArray();
            }
        }

        public Task<CraftPreflightEvaluation> EvaluateAsync(CraftState craft, int startingQuality,
            CancellationToken cancellationToken = default)
            => EvaluateFeasibilityAsync(craft, startingQuality, cancellationToken);

        public async Task<CraftPreflightEvaluation> EvaluateFeasibilityAsync(CraftState craft, int startingQuality,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
                _recipes.Add(craft.RecipeId);
            if (delay is { } wait)
                await Task.Delay(wait, cancellationToken);
            return Outcome(craft, proven(craft));
        }
    }

    /// <summary>
    /// The root is unproven at once; intermediate proofs wait until <paramref name="releaseAt"/> of
    /// them are running together (or 5 s pass, which records a failure instead of hanging).
    /// </summary>
    private sealed class ConcurrencyProbe(int releaseAt) : ICraftPreflightEvaluator
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _active;

        public int MaxActive { get; private set; }
        public bool TimedOut { get; private set; }

        public Task<CraftPreflightEvaluation> EvaluateAsync(CraftState craft, int startingQuality,
            CancellationToken cancellationToken = default)
            => EvaluateFeasibilityAsync(craft, startingQuality, cancellationToken);

        public async Task<CraftPreflightEvaluation> EvaluateFeasibilityAsync(CraftState craft, int startingQuality,
            CancellationToken cancellationToken = default)
        {
            if (craft.RecipeId == 10)
                return Outcome(craft, proven: false);
            lock (_gate)
            {
                _active++;
                MaxActive = Math.Max(MaxActive, _active);
                if (_active >= releaseAt)
                    _released.TrySetResult();
            }

            try
            {
                await _released.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (TimeoutException)
            {
                TimedOut = true;
            }

            lock (_gate)
                _active--;
            return Outcome(craft, proven: true);
        }
    }

    private sealed class FirstCallBlocksUntilCancelled : ICraftPreflightEvaluator
    {
        private int _calls;

        public TaskCompletionSource FirstEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<CraftPreflightEvaluation> EvaluateAsync(CraftState craft, int startingQuality,
            CancellationToken cancellationToken = default)
            => EvaluateFeasibilityAsync(craft, startingQuality, cancellationToken);

        public async Task<CraftPreflightEvaluation> EvaluateFeasibilityAsync(CraftState craft, int startingQuality,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                FirstEntered.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Outcome(craft, proven: true);
        }
    }
}
