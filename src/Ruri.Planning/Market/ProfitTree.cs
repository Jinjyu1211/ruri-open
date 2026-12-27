using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Market;
using Ruri.Core.Models;

namespace Ruri.Planning.Market;

/// <summary>
/// One item of the profit tree: a product, an intermediate craft or a raw material, with what the
/// planned route spends on it (its own purchases plus everything below it).
/// </summary>
public sealed record ProfitTreeNode
{
    public uint ItemId { get; init; }
    public bool Hq { get; init; }
    /// <summary>Units this branch needs (recipe amount × crafts of the parent).</summary>
    public int Quantity { get; init; }
    /// <summary>How the plan gets it; Unknown when nothing is planned (the bag already has it).</summary>
    public MaterialSourceType Source { get; init; }
    public bool IsProduct { get; init; }
    /// <summary>Crafts of this node (0 for anything not crafted).</summary>
    public int Crafts { get; init; }
    /// <summary>Gil this branch's share of the route spends, children included.</summary>
    public long Cost { get; init; }
    /// <summary>A purchase below has no price, so <see cref="Cost"/> is a lower bound.</summary>
    public bool CostIncomplete { get; init; }
    /// <summary>What buying <see cref="Quantity"/> from the market would cost, for comparison.</summary>
    public long? BuyValue { get; init; }
    /// <summary>Products only: after-tax revenue of this product row.</summary>
    public long? RevenueAfterTax { get; init; }
    public MaterialSourceOptions Options { get; init; }
    public bool Overridden { get; init; }
    public MaterialSourceType Pinned { get; init; }
    public IReadOnlyList<ProfitTreeNode> Children { get; init; } = Array.Empty<ProfitTreeNode>();
}

/// <summary>
/// Rebuilds the recipe tree behind a flat (aggregated) plan. Each crafted item expands into its
/// recipe ingredients; every other item is a leaf priced by its planned route. Plan steps are shared
/// between branches (two products using the same ingot), so each item's real spend is split across
/// the branches in proportion to how many units each branch needs, and the tree sums to the plan.
/// </summary>
public static class ProfitTreeBuilder
{
    private const int MaxDepth = 10;

    public static IReadOnlyList<ProfitTreeNode> Build(
        IReadOnlyList<ProfitProductRow> products,
        IReadOnlyList<PlanStep> steps,
        IReadOnlyList<ProfitMaterialRow> materials,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        Func<uint, CraftRecipe?> recipeById,
        Func<uint, MaterialSourceOptions> options,
        IReadOnlyDictionary<uint, MaterialSourceType> overrides)
    {
        ArgumentNullException.ThrowIfNull(products);
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(materials);
        ArgumentNullException.ThrowIfNull(quotes);
        ArgumentNullException.ThrowIfNull(recipeById);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(overrides);

        // The recipe the plan uses for each crafted item.
        var recipes = new Dictionary<uint, CraftRecipe>();
        foreach (var step in steps)
        {
            if (step.Type is not (StepType.Craft or StepType.QuickSynth) || step.RecipeId == 0 || recipes.ContainsKey(step.ItemId))
                continue;
            if (recipeById(step.RecipeId) is { } recipe)
                recipes[step.ItemId] = recipe;
        }

        var rowsByItem = materials.GroupBy(static r => r.ItemId).ToDictionary(static g => g.Key, static g => g.ToArray());

        // Pass 1: shape and demand.
        var demand = new Dictionary<uint, int>();
        var roots = new List<Draft>();
        foreach (var product in products)
        {
            var root = Expand(product.ItemId, product.Hq, product.Quantity, isProduct: true, recipes, rowsByItem, demand, [], 0);
            root.Revenue = product.Revenue is { } revenue ? ProfitCalculator.AfterTax(revenue) : null;
            roots.Add(root);
        }

        // Pass 2: split each item's planned spend over its branches.
        var spend = new Dictionary<uint, (long Gil, bool Incomplete)>();
        foreach (var (itemId, rows) in rowsByItem)
        {
            long gil = 0;
            var incomplete = false;
            foreach (var row in rows)
            {
                // Vendor rows carry no price here (the table shows "—" too), so they add nothing.
                if (row.CashCost is { } cash)
                    gil += cash;
                else if (row.Source == MaterialSourceType.MarketBoard)
                    incomplete = true;
            }

            spend[itemId] = (gil, incomplete);
        }

        return roots.Select(root => Finish(root, demand, spend, quotes, options, overrides)).ToArray();
    }

    /// <summary>
    /// Items whose ingredients a profit tree may show: every ingredient of the recipe each craft
    /// step uses. Bag-covered ingredients have no plan step, so they need quoting on their own.
    /// </summary>
    public static IReadOnlyCollection<uint> IngredientIds(IReadOnlyList<PlanStep> steps, Func<uint, CraftRecipe?> recipeById)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(recipeById);
        var ids = new HashSet<uint>();
        foreach (var step in steps)
        {
            if (step.Type is not (StepType.Craft or StepType.QuickSynth) || step.RecipeId == 0)
                continue;
            if (recipeById(step.RecipeId) is not { } recipe)
                continue;
            foreach (var (ingredientId, amount) in recipe.Ingredients)
            {
                if (ingredientId != 0 && amount > 0)
                    ids.Add(ingredientId);
            }
        }

        return ids;
    }

    /// <summary>
    /// Units of each non-product item the products really consume, summed over every branch. The
    /// tree expands a crafted intermediate at its full quantity even when the bag covers part of
    /// it, so the ingredients below it are scaled by the share the plan actually crafts
    /// (<paramref name="craftedOutput"/>: units each craft step produces); otherwise an
    /// intermediate taken from the bag would also count its ingredients as taken from the bag.
    /// </summary>
    public static IReadOnlyDictionary<uint, int> MaterialDemand(
        IReadOnlyList<ProfitTreeNode> roots,
        IReadOnlyDictionary<uint, int> craftedOutput)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(craftedOutput);

        var treeDemand = new Dictionary<uint, int>();
        var stack = new Stack<ProfitTreeNode>(roots);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!node.IsProduct)
                treeDemand[node.ItemId] = treeDemand.GetValueOrDefault(node.ItemId) + node.Quantity;
            foreach (var child in node.Children)
                stack.Push(child);
        }

        var demand = new Dictionary<uint, double>();
        var walk = new Stack<(ProfitTreeNode Node, double Share)>(roots.Select(static r => (r, 1d)));
        while (walk.Count > 0)
        {
            var (node, share) = walk.Pop();
            if (!node.IsProduct)
                demand[node.ItemId] = demand.GetValueOrDefault(node.ItemId) + node.Quantity * share;
            if (node.Children.Count == 0)
                continue;

            var crafted = 1d;
            if (!node.IsProduct && treeDemand.TryGetValue(node.ItemId, out var total) && total > 0)
                crafted = Math.Min(1d, craftedOutput.GetValueOrDefault(node.ItemId) / (double)total);
            foreach (var child in node.Children)
                walk.Push((child, share * crafted));
        }

        return demand.ToDictionary(static d => d.Key, static d => (int)Math.Ceiling(d.Value - 1e-9));
    }

    private static Draft Expand(
        uint itemId,
        bool hq,
        int quantity,
        bool isProduct,
        IReadOnlyDictionary<uint, CraftRecipe> recipes,
        IReadOnlyDictionary<uint, ProfitMaterialRow[]> rowsByItem,
        Dictionary<uint, int> demand,
        HashSet<uint> path,
        int depth)
    {
        rowsByItem.TryGetValue(itemId, out var rows);
        var node = new Draft
        {
            ItemId = itemId,
            Hq = hq || rows?.Any(static r => r.Hq) == true,
            Quantity = quantity,
            IsProduct = isProduct,
            Rows = rows ?? Array.Empty<ProfitMaterialRow>(),
        };
        if (!isProduct)
            demand[itemId] = demand.GetValueOrDefault(itemId) + quantity;

        if (!recipes.TryGetValue(itemId, out var recipe) || depth >= MaxDepth || !path.Add(itemId))
        {
            node.Source = DominantSource(node.Rows);
            return node;
        }

        node.Source = MaterialSourceType.Craft;
        node.Crafts = (quantity + Math.Max(1, recipe.AmountResult) - 1) / Math.Max(1, recipe.AmountResult);
        foreach (var (ingredientId, amount) in recipe.Ingredients)
        {
            if (ingredientId == 0 || amount <= 0)
                continue;
            node.Children.Add(Expand(ingredientId, false, amount * node.Crafts, false, recipes, rowsByItem, demand, path, depth + 1));
        }

        path.Remove(itemId);
        return node;
    }

    private static ProfitTreeNode Finish(
        Draft node,
        IReadOnlyDictionary<uint, int> demand,
        IReadOnlyDictionary<uint, (long Gil, bool Incomplete)> spend,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        Func<uint, MaterialSourceOptions> options,
        IReadOnlyDictionary<uint, MaterialSourceType> overrides)
    {
        var children = node.Children.Select(child => Finish(child, demand, spend, quotes, options, overrides)).ToArray();
        long cost = children.Sum(static c => c.Cost);
        var incomplete = children.Any(static c => c.CostIncomplete);
        if (!node.IsProduct && spend.TryGetValue(node.ItemId, out var own) && demand.TryGetValue(node.ItemId, out var total) && total > 0)
        {
            cost += (long)Math.Round((decimal)own.Gil * node.Quantity / total, MidpointRounding.AwayFromZero);
            incomplete |= own.Incomplete;
        }

        var listings = quotes.TryGetValue(node.ItemId, out var quote)
            ? quote.Listings.Where(l => (!node.Hq || l.Hq) && l.UnitPrice > 0 && l.Quantity > 0).OrderBy(static l => l.UnitPrice).ToArray()
            : Array.Empty<MarketListing>();
        var pinned = overrides.GetValueOrDefault(node.ItemId, MaterialSourceType.Unknown);
        return new ProfitTreeNode
        {
            ItemId = node.ItemId,
            Hq = node.Hq,
            Quantity = node.Quantity,
            Source = node.Source,
            IsProduct = node.IsProduct,
            Crafts = node.Crafts,
            Cost = cost,
            CostIncomplete = incomplete,
            BuyValue = listings.Length == 0 ? null : ProfitCalculator.DepthCost(listings, node.Quantity, out _),
            RevenueAfterTax = node.Revenue,
            Options = options(node.ItemId),
            Overridden = !node.IsProduct && pinned != MaterialSourceType.Unknown,
            Pinned = node.IsProduct ? MaterialSourceType.Unknown : pinned,
            Children = children,
        };
    }

    /// <summary>The route that supplies most units of an item; Unknown when nothing is planned.</summary>
    private static MaterialSourceType DominantSource(IReadOnlyList<ProfitMaterialRow> rows)
        => rows.Count == 0 ? MaterialSourceType.Unknown : rows.OrderByDescending(static r => r.Quantity).First().Source;

    private sealed class Draft
    {
        public uint ItemId;
        public bool Hq;
        public int Quantity;
        public bool IsProduct;
        public int Crafts;
        public MaterialSourceType Source;
        public long? Revenue;
        public IReadOnlyList<ProfitMaterialRow> Rows = Array.Empty<ProfitMaterialRow>();
        public readonly List<Draft> Children = [];
    }
}
