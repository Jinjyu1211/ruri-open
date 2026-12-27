using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Crafting.Execution;

namespace Ruri.Planning.Market;

/// <summary>
/// Decides which materials of an HQ order really need to be HQ. An HQ craft only forces HQ
/// ingredients when the solver cannot prove that the craft still reaches maximum quality with
/// every ingredient NQ (starting quality 0). The proof runs for the order's recipe and again for
/// every intermediate that still has to be HQ, so a chain such as "HQ part ← HQ intermediate ←
/// gathered ore" keeps the ore NQ whenever the intermediate reaches HQ without it. Proven
/// ingredients are written as runtime NQ quality choices, which the strategy optimizer and the
/// expander both honour; explicit user choices always win. A missing or uncertain proof leaves the
/// default (HQ for HQ-capable ingredients of an HQ craft) unchanged, and the per-craft preflight
/// still checks the real stats and materials before anything is consumed.
/// </summary>
public sealed class HqMaterialFallbackPlanner
{
    /// <summary>
    /// Stats that are not the live stats of the recipe's own job are estimates: this
    /// character's recorded stats for that job (possibly with old gear or food), or the current
    /// crafter's stats. Craftsmanship and control are scaled down for any estimate so a near-miss
    /// does not authorise NQ materials.
    /// </summary>
    public const double OtherJobStatMargin = 0.95;

    /// <summary>Recursion limit for intermediate proofs; deeper chains keep the default.</summary>
    private const int MaxDepth = 8;

    /// <summary>
    /// Proof cache bound. The strategy estimate re-plans on every order edit and the solver does
    /// not cache unproven (timed-out) results, so outcomes are cached here per recipe and stats.
    /// An unproven outcome only keeps the conservative default, so caching it is safe.
    /// </summary>
    private const int MaxCachedProofs = 512;

    /// <summary>
    /// Default number of proofs solved at the same time. Proofs are independent CPU-bound
    /// searches; a few run side by side so an order list with many HQ intermediates is not
    /// prepared one proof after another, while most cores stay with the game.
    /// </summary>
    public static int DefaultMaxConcurrentProofs => Math.Clamp(Environment.ProcessorCount / 4, 1, 3);

    private readonly object _cacheSync = new();

    // Completed and in-flight proofs. Concurrent walks that need the same proof share one solve.
    private readonly Dictionary<ProofKey, Task<bool>> _proofCache = [];
    private readonly SemaphoreSlim _proofSlots;

    private readonly IRecipeProvider _recipeProvider;
    private readonly IGameStateProvider _gameStateProvider;
    private readonly ICraftPreflightEvaluator _preflightEvaluator;
    private readonly ICrafterStatsSource? _crafterStats;

    public HqMaterialFallbackPlanner(
        IRecipeProvider recipeProvider,
        IGameStateProvider gameStateProvider,
        ICraftPreflightEvaluator preflightEvaluator,
        ICrafterStatsSource? crafterStats = null,
        int? maxConcurrentProofs = null)
    {
        _recipeProvider = recipeProvider ?? throw new ArgumentNullException(nameof(recipeProvider));
        _gameStateProvider = gameStateProvider ?? throw new ArgumentNullException(nameof(gameStateProvider));
        _preflightEvaluator = preflightEvaluator ?? throw new ArgumentNullException(nameof(preflightEvaluator));
        _crafterStats = crafterStats;
        var slots = Math.Max(1, maxConcurrentProofs ?? DefaultMaxConcurrentProofs);
        _proofSlots = new SemaphoreSlim(slots, slots);
    }

    public async Task<IReadOnlyList<Order>> PrepareAsync(
        IReadOnlyList<Order> orders,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(orders);
        cancellationToken.ThrowIfCancellationRequested();
        // Orders are independent walks; their proofs share the bounded proof slots and the cache.
        // Results keep the input order. The game state (a main-thread read in the plugin) is read
        // once for the whole list, and only when an order needs a proof.
        var game = new Lazy<GameState>(_gameStateProvider.GetState, LazyThreadSafetyMode.ExecutionAndPublication);
        return await Task.WhenAll(orders.Select(order => PrepareOrderAsync(order, game, cancellationToken)))
            .ConfigureAwait(false);
    }

    private async Task<Order> PrepareOrderAsync(
        Order order,
        Lazy<GameState> gameState,
        CancellationToken cancellationToken)
    {
        // Fallback proofs are ephemeral runtime data. Never trust a stale/imported proof from a
        // previous character, gearset, or client session.
        order = order with
        {
            MaterialFallbackPolicies = new Dictionary<uint, MaterialFallbackPolicy>(),
        };
        if (!order.Hq || order.Collectable || order.QuickSynth)
            return order;

        var recipe = order.PreferredRecipeId is { } recipeId
            ? _recipeProvider.GetRecipe(recipeId)
            : HqCapableRecipes(order.ItemId).FirstOrDefault();
        if (recipe is null || recipe.ItemResultId != order.ItemId || recipe.CraftQualityMax <= 0)
            return order;

        // Stats belong to the logged-in character; without one there is nothing to estimate from.
        var game = gameState.Value;
        if (!game.IsLoggedIn)
            return order;

        var walk = new ProofWalk(order.MaterialQualityOverrides);
        var rootProven = await VisitAsync(recipe, game, walk, depth: 0, new HashSet<uint> { order.ItemId },
                cancellationToken)
            .ConfigureAwait(false);

        var overrides = new Dictionary<uint, bool>(order.MaterialQualityOverrides);
        foreach (var itemId in walk.ProvenNqItems())
            overrides[itemId] = false;

        var policies = new Dictionary<uint, MaterialFallbackPolicy>(order.MaterialFallbackPolicies);
        if (rootProven)
        {
            foreach (var ingredient in recipe.IngredientQuality)
            {
                if (ingredient.ItemId == 0 || !ingredient.CanBeHq || ingredient.Quantity <= 0)
                    continue;

                // Explicit user quality choices remain authoritative. A configured true means the
                // player deliberately requested HQ; false already requests NQ and needs no fallback.
                if (order.MaterialQualityOverrides.ContainsKey(ingredient.ItemId))
                    continue;

                policies[ingredient.ItemId] = policies.TryGetValue(ingredient.ItemId, out var current)
                    ? current with
                    {
                        AllowNqMarketPurchase = true,
                        NqQualityProven = true,
                    }
                    : new MaterialFallbackPolicy
                    {
                        AllowNqMarketPurchase = true,
                        NqQualityProven = true,
                    };
            }
        }

        return order with
        {
            MaterialQualityOverrides = overrides,
            MaterialFallbackPolicies = policies,
        };
    }

    /// <summary>
    /// Proves <paramref name="recipe"/> from NQ materials, records the quality each HQ-capable
    /// ingredient needs, and recurses into ingredients that still have to be crafted HQ. Sibling
    /// subtrees are independent and are walked concurrently (the decisions do not depend on the
    /// order they are recorded in, see <see cref="ProofWalk"/>); <paramref name="path"/> holds the
    /// ancestors of this recipe and is never modified.
    /// </summary>
    private async Task<bool> VisitAsync(
        CraftRecipe recipe,
        GameState game,
        ProofWalk walk,
        int depth,
        IReadOnlySet<uint> path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var proven = await ProveNqSufficientAsync(recipe, game, cancellationToken).ConfigureAwait(false);
        var children = new List<Task>();
        foreach (var ingredient in recipe.IngredientQuality)
        {
            if (ingredient.ItemId == 0 || !ingredient.CanBeHq || ingredient.Quantity <= 0)
                continue;

            bool requireHq;
            if (walk.ExplicitChoices.TryGetValue(ingredient.ItemId, out var explicitHq))
            {
                requireHq = explicitHq;
            }
            else
            {
                requireHq = !proven;
                walk.Record(ingredient.ItemId, requireHq);
            }

            if (!requireHq || depth + 1 >= MaxDepth || path.Contains(ingredient.ItemId))
                continue;

            // The ingredient stays HQ; if it is crafted, its own materials may still be NQ.
            var childPath = new HashSet<uint>(path) { ingredient.ItemId };
            foreach (var candidate in HqCapableRecipes(ingredient.ItemId))
                children.Add(VisitAsync(candidate, game, walk, depth + 1, childPath, cancellationToken));
        }

        if (children.Count > 0)
            await Task.WhenAll(children).ConfigureAwait(false);
        return proven;
    }

    private async Task<bool> ProveNqSufficientAsync(
        CraftRecipe recipe,
        GameState game,
        CancellationToken cancellationToken)
    {
        if (!recipe.CanHq || recipe.CraftQualityMax <= 0)
            return false;

        // No stats for this recipe's job: unproven, so the default HQ requirement stays.
        if (ResolveStats(recipe, game) is not { } stats)
            return false;

        var craft = BuildCraftState(recipe, stats);
        var key = ProofKey.For(craft);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TaskCompletionSource<bool>? owner = null;
            Task<bool>? proof;
            lock (_cacheSync)
            {
                if (!_proofCache.TryGetValue(key, out proof))
                {
                    if (_proofCache.Count >= MaxCachedProofs)
                        _proofCache.Clear();
                    owner = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    proof = owner.Task;
                    _proofCache[key] = proof;
                }
            }

            if (owner is null)
            {
                try
                {
                    return await proof.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The walk that owned this proof was cancelled; prove it again for this walk.
                    continue;
                }
            }

            try
            {
                var proven = await SolveProofAsync(craft, recipe.CraftQualityMax, cancellationToken)
                    .ConfigureAwait(false);
                owner.SetResult(proven);
                return proven;
            }
            catch (OperationCanceledException)
            {
                Forget(key, proof);
                owner.SetCanceled(CancellationToken.None);
                throw;
            }
            catch
            {
                // Concurrent walks waiting on this proof keep the conservative default.
                Forget(key, proof);
                owner.SetResult(false);
                throw;
            }
        }
    }

    private async Task<bool> SolveProofAsync(CraftState craft, int qualityMax, CancellationToken cancellationToken)
    {
        await _proofSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Only feasibility matters: the route is never executed and an unproven answer keeps
            // the HQ default, so the short feasibility budget is enough (see
            // CraftPreflightEvaluator.FeasibilityTimeBudget).
            var evaluation = await _preflightEvaluator.EvaluateFeasibilityAsync(
                    craft,
                    startingQuality: 0,
                    cancellationToken)
                .ConfigureAwait(false);
            return evaluation.Success && evaluation.ProjectedQuality >= qualityMax;
        }
        finally
        {
            _proofSlots.Release();
        }
    }

    private void Forget(ProofKey key, Task<bool> proof)
    {
        lock (_cacheSync)
        {
            if (_proofCache.TryGetValue(key, out var current) && ReferenceEquals(current, proof))
                _proofCache.Remove(key);
        }
    }

    private IEnumerable<CraftRecipe> HqCapableRecipes(uint itemId)
        => _recipeProvider.FindRecipes(itemId)
            .Where(candidate => candidate.ItemResultId == itemId && candidate.CanHq)
            .OrderBy(candidate => candidate.RecipeId);

    /// <summary>Only a logged-in crafter (classes 8–15) exposes crafting stats.</summary>
    private static bool HasCrafterStats(GameState game)
        => game.IsLoggedIn
           && CrafterStatsSnapshot.IsCrafterJob(game.CurrentClassJobId)
           && game.CurrentLevel > 0
           && game.Craftsmanship > 0
           && game.Control > 0
           && game.MaxCraftingPoints > 0;

    /// <summary>
    /// Live stats when the player is on the recipe's job; otherwise this character's recorded
    /// stats for that job, else the current crafter's stats — both scaled by the estimate margin.
    /// </summary>
    private StatsEstimate? ResolveStats(CraftRecipe recipe, GameState game)
    {
        var onCrafter = HasCrafterStats(game);
        if (onCrafter && (recipe.ClassJobId == 0 || recipe.ClassJobId == game.CurrentClassJobId))
        {
            return new StatsEstimate(game.Craftsmanship, game.Control, game.MaxCraftingPoints,
                game.CurrentLevel, game.UnlockedManipulation, game.Specialist, Scale: 1d);
        }

        if (_crafterStats?.Get(recipe.ClassJobId) is { IsUsable: true } recorded)
        {
            return new StatsEstimate(recorded.Craftsmanship, recorded.Control, recorded.CraftingPoints,
                recorded.Level, recorded.UnlockedManipulation, recorded.Specialist, OtherJobStatMargin);
        }

        return onCrafter
            ? new StatsEstimate(game.Craftsmanship, game.Control, game.MaxCraftingPoints,
                game.CurrentLevel, game.UnlockedManipulation, Specialist: false, OtherJobStatMargin)
            : null;
    }

    private readonly record struct StatsEstimate(
        int Craftsmanship,
        int Control,
        int CraftingPoints,
        int Level,
        bool UnlockedManipulation,
        bool Specialist,
        double Scale);

    private static CraftState BuildCraftState(CraftRecipe recipe, StatsEstimate stats)
    {
        return new CraftState
        {
            ItemId = recipe.ItemResultId,
            RecipeId = recipe.RecipeId,
            ClassJobId = recipe.ClassJobId,
            StatCraftsmanship = (int)Math.Floor(stats.Craftsmanship * stats.Scale),
            StatControl = (int)Math.Floor(stats.Control * stats.Scale),
            StatCP = stats.CraftingPoints,
            StatLevel = stats.Level,
            UnlockedManipulation = stats.UnlockedManipulation,
            Specialist = stats.Specialist,
            CraftLevel = recipe.CraftLevel,
            CraftDurability = recipe.CraftDurability,
            CraftProgress = recipe.CraftProgress,
            CraftQualityMax = recipe.CraftQualityMax,
            CraftProgressDivider = Math.Max(1, recipe.CraftProgressDivider),
            CraftProgressModifier = recipe.CraftProgressModifier > 0 ? recipe.CraftProgressModifier : 100,
            CraftQualityDivider = Math.Max(1, recipe.CraftQualityDivider),
            CraftQualityModifier = recipe.CraftQualityModifier > 0 ? recipe.CraftQualityModifier : 100,
            CanHq = recipe.CanHq,
            RequireHq = true,
            IsExpert = recipe.IsExpert,
            ConditionFlags = recipe.ConditionFlags,
            IsCollectable = false,
            RequiredQuality = recipe.RequiredQuality,
        };
    }

    /// <summary>Everything a proof depends on besides the immutable recipe data.</summary>
    private readonly record struct ProofKey(
        uint RecipeId,
        int Craftsmanship,
        int Control,
        int CraftingPoints,
        int Level,
        bool UnlockedManipulation,
        bool Specialist)
    {
        public static ProofKey For(CraftState craft) => new(
            craft.RecipeId,
            craft.StatCraftsmanship,
            craft.StatControl,
            craft.StatCP,
            craft.StatLevel,
            craft.UnlockedManipulation,
            craft.Specialist);
    }

    /// <summary>
    /// Quality decisions collected while walking one order's HQ recipe chain. Thread-safe; the
    /// outcome does not depend on the order decisions arrive in: an item is NQ only when every
    /// parent proved it NQ, and any HQ requirement makes it a conflict that keeps the default.
    /// </summary>
    private sealed class ProofWalk(IReadOnlyDictionary<uint, bool> explicitChoices)
    {
        private readonly object _gate = new();
        private readonly Dictionary<uint, bool> _decisions = [];

        /// <summary>
        /// Items needed HQ by one parent and NQ by another. Quality choices are per item for the
        /// whole order, so such an item keeps the default (HQ under HQ parents) to stay safe.
        /// </summary>
        private readonly HashSet<uint> _conflicts = [];

        public IReadOnlyDictionary<uint, bool> ExplicitChoices { get; } = explicitChoices;

        public void Record(uint itemId, bool requireHq)
        {
            lock (_gate)
            {
                if (_decisions.TryGetValue(itemId, out var existing) && existing != requireHq)
                    _conflicts.Add(itemId);
                else
                    _decisions[itemId] = requireHq;
            }
        }

        public IReadOnlyList<uint> ProvenNqItems()
        {
            lock (_gate)
            {
                return _decisions
                    .Where(pair => !pair.Value && !_conflicts.Contains(pair.Key))
                    .Select(pair => pair.Key)
                    .Order()
                    .ToArray();
            }
        }
    }
}
