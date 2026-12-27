using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Market;
using Ruri.Core.Models;

namespace Ruri.Planning.Market;

/// <summary>One rung of the ladder: the material that switches from buying to gathering / crafting.</summary>
public sealed record SourceLadderStep(uint ItemId, MaterialSourceType Source, int Quantity, long? Saving);

/// <summary>
/// The 收益 page's self-sufficiency slider. Level 0 buys every material that can be bought; the
/// top level gathers or crafts everything that can be gathered or crafted (crystals and items that
/// can only be bought are still bought). Each level in between switches one more material from
/// buying to making, in order of gil saved per minute of work, starting from the products' direct
/// ingredients and only reaching an ingredient once the item above it is made. Items that cannot be
/// bought are made on every level.
/// </summary>
public sealed class SourceLadder
{
    private const int MaxDepth = 10;

    public static SourceLadder Empty { get; } = new([], new Dictionary<uint, MaterialSourceType>(), new HashSet<uint>());

    private readonly IReadOnlyDictionary<uint, MaterialSourceType> _selfSource;
    private readonly IReadOnlySet<uint> _required;

    private SourceLadder(
        IReadOnlyList<SourceLadderStep> steps,
        IReadOnlyDictionary<uint, MaterialSourceType> selfSource,
        IReadOnlySet<uint> required)
    {
        Steps = steps;
        _selfSource = selfSource;
        _required = required;
    }

    /// <summary>Materials in the order they switch to making; level N makes the first N.</summary>
    public IReadOnlyList<SourceLadderStep> Steps { get; }

    /// <summary>The top level (everything makeable is made).</summary>
    public int Count => Steps.Count;

    /// <summary>Every material whose pin the slider owns.</summary>
    public IEnumerable<uint> ItemIds => _selfSource.Keys;

    /// <summary>The source pin of every slider-owned material at <paramref name="level"/>.</summary>
    public IReadOnlyDictionary<uint, MaterialSourceType> PinsAt(int level)
    {
        level = Math.Clamp(level, 0, Count);
        var made = Steps.Take(level).Select(static s => s.ItemId).ToHashSet();
        return _selfSource.ToDictionary(
            static kv => kv.Key,
            kv => _required.Contains(kv.Key) || made.Contains(kv.Key) ? kv.Value : MaterialSourceType.MarketBoard);
    }

    /// <summary>The level whose pins <paramref name="overrides"/> carry exactly, or null after manual edits.</summary>
    public int? LevelOf(IReadOnlyDictionary<uint, MaterialSourceType> overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        var level = NearestLevel(overrides);
        var pins = PinsAt(level);
        return pins.All(pin => overrides.GetValueOrDefault(pin.Key, MaterialSourceType.Unknown) == pin.Value) ? level : null;
    }

    /// <summary>Where to show the slider when the pins match no level: the longest prefix that is made.</summary>
    public int NearestLevel(IReadOnlyDictionary<uint, MaterialSourceType> overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        var level = 0;
        while (level < Count && overrides.GetValueOrDefault(Steps[level].ItemId, MaterialSourceType.Unknown) == Steps[level].Source)
            level++;
        return level;
    }

    /// <summary>
    /// Every item the fully self-made recipe tree of <paramref name="products"/> touches (products
    /// excluded), so the caller can quote them before <see cref="Build"/>.
    /// </summary>
    public static IReadOnlyCollection<uint> TreeItemIds(
        IReadOnlyList<ProfitProduct> products,
        Func<uint, CraftRecipe?> recipeFor,
        Func<uint, MaterialSourceOptions> options)
        => Expand(products, recipeFor, options).Demand.Keys.ToArray();

    public static SourceLadder Build(
        IReadOnlyList<ProfitProduct> products,
        Func<uint, CraftRecipe?> recipeFor,
        Func<uint, MaterialSourceOptions> options,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        StrategyTimingProfile? timing = null)
    {
        ArgumentNullException.ThrowIfNull(quotes);
        timing ??= StrategyTimingProfile.Default;
        var tree = Expand(products, recipeFor, options);
        if (tree.SelfSource.Count == 0)
            return Empty;

        var required = tree.SelfSource.Keys.Where(id => !options(id).Market).ToHashSet();
        var made = new HashSet<uint>();
        var frontier = new HashSet<uint>();
        void Reach(uint itemId)
        {
            if (!frontier.Add(itemId) || !required.Contains(itemId))
                return;
            // Unbuyable items are made on every level, so their ingredients are in reach from the start.
            foreach (var ingredient in tree.Ingredients.GetValueOrDefault(itemId, []))
                Reach(ingredient);
        }

        foreach (var root in tree.Roots)
            Reach(root);

        var steps = new List<SourceLadderStep>();
        while (true)
        {
            var best = frontier
                .Where(id => tree.SelfSource.ContainsKey(id) && !required.Contains(id) && !made.Contains(id))
                .Select(id => (Id: id, Saving: Saving(id, tree, quotes, out var known), Known: known))
                .Select(c => (c.Id, c.Saving, c.Known, Score: c.Known ? c.Saving / Math.Max(1d, Effort(c.Id, tree, timing)) : double.MaxValue))
                .OrderByDescending(static c => c.Score)
                .ThenBy(static c => c.Id)
                .FirstOrDefault();
            if (best.Id == 0)
                break;

            made.Add(best.Id);
            steps.Add(new SourceLadderStep(best.Id, tree.SelfSource[best.Id], tree.Demand[best.Id], best.Known ? best.Saving : null));
            foreach (var ingredient in tree.Ingredients.GetValueOrDefault(best.Id, []))
                Reach(ingredient);
        }

        return new SourceLadder(steps, tree.SelfSource, required);
    }

    /// <summary>
    /// Gil saved by making the item instead of buying it, with its ingredients bought. Unknown when
    /// the item itself has no listing (then making it is the only sure way, so it goes first);
    /// an unpriced ingredient counts as free.
    /// </summary>
    private static long Saving(uint itemId, Tree tree, IReadOnlyDictionary<uint, MarketPriceQuote> quotes, out bool known)
    {
        var buy = BuyCost(quotes, itemId, tree.Demand[itemId]);
        known = buy is not null;
        if (buy is not { } saving)
            return 0;
        if (tree.SelfSource[itemId] != MaterialSourceType.Craft || tree.Recipes.GetValueOrDefault(itemId) is not { } recipe)
            return saving;

        var crafts = Crafts(tree.Demand[itemId], recipe);
        foreach (var (ingredientId, amount) in recipe.Ingredients)
        {
            if (ingredientId != 0 && amount > 0)
                saving -= BuyCost(quotes, ingredientId, amount * crafts) ?? 0;
        }

        return saving;
    }

    /// <summary>Seconds of work making the item takes, from the same timing model as the strategy.</summary>
    private static double Effort(uint itemId, Tree tree, StrategyTimingProfile timing)
    {
        var quantity = tree.Demand[itemId];
        if (tree.SelfSource[itemId] == MaterialSourceType.Craft && tree.Recipes.GetValueOrDefault(itemId) is { } recipe)
            return timing.CraftRound.TotalSeconds * Crafts(quantity, recipe);
        return timing.GatherSetup.TotalSeconds + timing.GatherPerItem.TotalSeconds * quantity;
    }

    private static long? BuyCost(IReadOnlyDictionary<uint, MarketPriceQuote> quotes, uint itemId, int quantity)
    {
        if (!quotes.TryGetValue(itemId, out var quote))
            return null;
        var listings = quote.Listings.Where(static l => l.UnitPrice > 0 && l.Quantity > 0).OrderBy(static l => l.UnitPrice).ToArray();
        return listings.Length == 0 ? null : ProfitCalculator.DepthCost(listings, quantity, out _);
    }

    private static int Crafts(int quantity, CraftRecipe recipe)
        => (quantity + Math.Max(1, recipe.AmountResult) - 1) / Math.Max(1, recipe.AmountResult);

    private static bool IsCrystal(uint itemId) => itemId is >= 2 and <= 19;

    /// <summary>
    /// The recipe tree with every makeable material made: gatherable items are gathered (crystals
    /// never), other craftable items crafted and expanded. Demand sums each item over its branches.
    /// </summary>
    private static Tree Expand(
        IReadOnlyList<ProfitProduct> products,
        Func<uint, CraftRecipe?> recipeFor,
        Func<uint, MaterialSourceOptions> options)
    {
        ArgumentNullException.ThrowIfNull(products);
        ArgumentNullException.ThrowIfNull(recipeFor);
        ArgumentNullException.ThrowIfNull(options);

        var tree = new Tree();
        var productIds = products.Select(static p => p.ItemId).ToHashSet();
        var path = new HashSet<uint>();

        void Visit(uint itemId, int quantity, int depth)
        {
            tree.Demand[itemId] = tree.Demand.GetValueOrDefault(itemId) + quantity;
            if (!tree.SelfSource.ContainsKey(itemId) && !tree.Unmakeable.Contains(itemId))
            {
                var option = options(itemId);
                var recipe = option.Craft ? recipeFor(itemId) : null;
                if (option.Gather && !IsCrystal(itemId))
                {
                    tree.SelfSource[itemId] = MaterialSourceType.Gather;
                }
                else if (recipe is not null)
                {
                    tree.SelfSource[itemId] = MaterialSourceType.Craft;
                    tree.Recipes[itemId] = recipe;
                    tree.Ingredients[itemId] = recipe.Ingredients
                        .Where(i => i.ItemId != 0 && i.Quantity > 0 && !productIds.Contains(i.ItemId))
                        .Select(static i => i.ItemId)
                        .Distinct()
                        .ToArray();
                }
                else
                {
                    tree.Unmakeable.Add(itemId);
                }
            }

            if (tree.Recipes.GetValueOrDefault(itemId) is { } craft && depth < MaxDepth && path.Add(itemId))
            {
                var crafts = Crafts(quantity, craft);
                foreach (var (ingredientId, amount) in craft.Ingredients)
                {
                    if (ingredientId != 0 && amount > 0 && !productIds.Contains(ingredientId))
                        Visit(ingredientId, amount * crafts, depth + 1);
                }

                path.Remove(itemId);
            }
        }

        foreach (var product in products.GroupBy(static p => p.ItemId))
        {
            if (recipeFor(product.Key) is not { } recipe)
                continue;
            var crafts = Crafts(product.Sum(static p => p.Quantity), recipe);
            path.Add(product.Key);
            foreach (var (ingredientId, amount) in recipe.Ingredients)
            {
                if (ingredientId == 0 || amount <= 0 || productIds.Contains(ingredientId))
                    continue;
                tree.Roots.Add(ingredientId);
                Visit(ingredientId, amount * crafts, 1);
            }

            path.Remove(product.Key);
        }

        return tree;
    }

    private sealed class Tree
    {
        public readonly List<uint> Roots = [];
        public readonly Dictionary<uint, int> Demand = [];
        public readonly Dictionary<uint, MaterialSourceType> SelfSource = [];
        public readonly Dictionary<uint, CraftRecipe> Recipes = [];
        public readonly Dictionary<uint, uint[]> Ingredients = [];
        public readonly HashSet<uint> Unmakeable = [];
    }
}
