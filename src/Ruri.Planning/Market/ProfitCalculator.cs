using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Catalog;
using Ruri.Core.Market;
using Ruri.Core.Models;

namespace Ruri.Planning.Market;

/// <summary>Which acquisition routes exist for an item (drives the fine-tune choices).</summary>
public readonly record struct MaterialSourceOptions(bool Craft, bool Gather, bool Market, bool Vendor);

/// <summary>A finished product of the analysed orders.</summary>
public readonly record struct ProfitProduct(uint ItemId, int Quantity, bool Hq);

public sealed record ProfitMaterialRow(
    uint ItemId,
    bool Hq,
    int Quantity,
    MaterialSourceType Source,
    bool Overridden,
    long? UnitPrice,
    long? MarketValue,
    long? CashCost,
    int ListingsAvailable,
    MaterialSourceOptions Options,
    MaterialSourceType Pinned = MaterialSourceType.Unknown);

public sealed record ProfitProductRow(
    uint ItemId,
    bool Hq,
    int Quantity,
    long? UnitPrice,
    long? Revenue,
    int ListingsAvailable);

public sealed record ProfitAnalysis
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<ProfitProductRow> Products { get; init; } = Array.Empty<ProfitProductRow>();
    public IReadOnlyList<ProfitMaterialRow> Materials { get; init; } = Array.Empty<ProfitMaterialRow>();
    /// <summary>Recipe tree per product (see <see cref="ProfitTreeBuilder"/>); empty without recipe data.</summary>
    public IReadOnlyList<ProfitTreeNode> Tree { get; init; } = Array.Empty<ProfitTreeNode>();
    /// <summary>The self-sufficiency slider's levels (see <see cref="SourceLadder"/>); empty without recipe data.</summary>
    public SourceLadder Ladder { get; init; } = SourceLadder.Empty;
    /// <summary>Gil the planned route spends (market + vendor), from the material optimizer.</summary>
    public long MaterialCost { get; init; }
    /// <summary>
    /// Market value of the materials the bag already covers (rows with <see cref="MaterialSourceType.Inventory"/>).
    /// Not part of <see cref="MaterialCost"/>: nothing is spent, but using them still costs what they would sell for.
    /// </summary>
    public long InventoryValue { get; init; }
    /// <summary>A bag-covered material has no market listing, so <see cref="InventoryValue"/> is a lower bound.</summary>
    public bool InventoryValueIncomplete { get; init; }
    /// <summary>Profit when the bag materials are valued at their market price.</summary>
    public long ProfitAfterInventory => Profit - InventoryValue;
    public long Revenue { get; init; }
    public long RevenueAfterTax { get; init; }
    public long Profit => RevenueAfterTax - MaterialCost;
    public TimeSpan Duration { get; init; }
    /// <summary>Plan steps whose time came from shared measurements instead of the step estimate.</summary>
    public int MeasuredSteps { get; init; }
    public int TimedSteps { get; init; }
    public int CraftSteps { get; init; }
    public int GatherSteps { get; init; }
    public int PurchaseSteps { get; init; }
    public DateTimeOffset? OldestQuoteAt { get; init; }
    /// <summary>A product or a purchased material had no market listing, so totals are incomplete.</summary>
    public bool HasUnpriced { get; init; }

    public static ProfitAnalysis Failed(string error) => new() { Error = error };
}

/// <summary>
/// Turns a prepared execution plan plus market quotes into the profit page: what is bought / gathered /
/// crafted, what the materials cost, what the products sell for and the estimated time.
/// </summary>
public static class ProfitCalculator
{
    /// <summary>Market board sales tax applied to revenue.</summary>
    public const decimal SalesTaxRate = 0.05m;

    public static ProfitAnalysis Calculate(
        IReadOnlyList<ProfitProduct> products,
        IReadOnlyList<PlanStep> steps,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        StrategyEstimate estimate,
        IReadOnlyDictionary<uint, MaterialSourceType> overrides,
        Func<uint, MaterialSourceOptions> options,
        IReadOnlyDictionary<string, ProductionTimingSummary>? measured = null,
        StrategyTimingProfile? timing = null,
        Func<uint, CraftRecipe?>? recipeById = null,
        IVendorCatalog? vendors = null)
    {
        ArgumentNullException.ThrowIfNull(products);
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(quotes);
        ArgumentNullException.ThrowIfNull(estimate);
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(options);

        var unpriced = false;
        var productRows = new List<ProfitProductRow>();
        foreach (var product in products.GroupBy(static p => (p.ItemId, p.Hq)))
        {
            var quantity = product.Sum(static p => p.Quantity);
            var listings = SameQuality(quotes, product.Key.ItemId, product.Key.Hq);
            long? unit = listings.Count == 0 ? null : listings[0].UnitPrice;
            if (unit is null)
                unpriced = true;
            productRows.Add(new ProfitProductRow(
                product.Key.ItemId,
                product.Key.Hq,
                quantity,
                unit,
                unit * quantity,
                listings.Sum(static l => l.Quantity)));
        }

        var productIds = products.Select(static p => p.ItemId).ToHashSet();
        var materialRows = new List<ProfitMaterialRow>();
        foreach (var group in steps
                     .Where(static s => s.Type is StepType.Craft or StepType.QuickSynth or StepType.Gather or StepType.Fisher or StepType.Purchase)
                     .Where(s => !(productIds.Contains(s.ItemId) && s.Type is StepType.Craft or StepType.QuickSynth))
                     .GroupBy(static s => (s.ItemId, s.RequireHq, Source: SourceOf(s))))
        {
            var quantity = group.Sum(static s => s.OutputQuantity > 0 ? s.OutputQuantity : s.Quantity);
            var (itemId, hq, source) = group.Key;
            var listings = Usable(quotes, itemId, hq);
            var value = DepthCost(listings, quantity, out var short_);
            long? unit = listings.Count == 0 ? null : listings[0].UnitPrice;
            if (source == MaterialSourceType.MarketBoard && (unit is null || short_))
                unpriced = true;
            materialRows.Add(new ProfitMaterialRow(
                itemId,
                hq,
                quantity,
                source,
                overrides.TryGetValue(itemId, out var forced) && forced != MaterialSourceType.Unknown,
                unit,
                listings.Count == 0 ? null : value,
                source switch
                {
                    MaterialSourceType.MarketBoard => listings.Count == 0 ? null : value,
                    MaterialSourceType.Vendor => vendors?.BestGilOffer(itemId)?.CostFor(quantity),
                    _ => 0,
                },
                listings.Sum(static l => l.Quantity),
                options(itemId),
                overrides.GetValueOrDefault(itemId, MaterialSourceType.Unknown)));
        }

        var tree = recipeById is null
            ? Array.Empty<ProfitTreeNode>()
            : ProfitTreeBuilder.Build(productRows, steps, materialRows, quotes, recipeById, options, overrides);

        // Materials the recipe tree needs beyond what the plan acquires come out of the bag. They
        // used to be invisible (an all-in-bag plan showed no materials at all); list them with
        // their market value so the page still shows what the products are made of.
        long inventoryValue = 0;
        var inventoryIncomplete = false;
        var planned = materialRows.GroupBy(static r => r.ItemId).ToDictionary(static g => g.Key, static g => g.Sum(static r => r.Quantity));
        var craftedOutput = materialRows
            .Where(static r => r.Source == MaterialSourceType.Craft)
            .GroupBy(static r => r.ItemId)
            .ToDictionary(static g => g.Key, static g => g.Sum(static r => r.Quantity));
        foreach (var (itemId, needed) in ProfitTreeBuilder.MaterialDemand(tree, craftedOutput))
        {
            var fromBag = needed - planned.GetValueOrDefault(itemId);
            if (fromBag <= 0)
                continue;
            var listings = Usable(quotes, itemId, hq: false);
            var value = DepthCost(listings, fromBag, out _);
            if (listings.Count == 0)
                inventoryIncomplete = true;
            else
                inventoryValue += value;
            materialRows.Add(new ProfitMaterialRow(
                itemId,
                false,
                fromBag,
                MaterialSourceType.Inventory,
                overrides.TryGetValue(itemId, out var forced) && forced != MaterialSourceType.Unknown,
                listings.Count == 0 ? null : listings[0].UnitPrice,
                listings.Count == 0 ? null : value,
                0,
                listings.Sum(static l => l.Quantity),
                options(itemId),
                overrides.GetValueOrDefault(itemId, MaterialSourceType.Unknown)));
        }
        var revenue = productRows.Sum(static r => r.Revenue ?? 0);
        var duration = AdjustDuration(estimate.EstimatedDuration, steps, measured, timing ?? StrategyTimingProfile.Default, out var measuredSteps, out var timedSteps);
        return new ProfitAnalysis
        {
            Success = true,
            Products = productRows,
            Materials = materialRows
                .OrderBy(static r => SourceOrder(r.Source))
                .ThenByDescending(static r => r.MarketValue ?? 0)
                .ThenBy(static r => r.ItemId)
                .ToArray(),
            Tree = tree,
            MaterialCost = estimate.EstimatedGil,
            InventoryValue = inventoryValue,
            InventoryValueIncomplete = inventoryIncomplete,
            Revenue = revenue,
            RevenueAfterTax = AfterTax(revenue),
            Duration = duration,
            MeasuredSteps = measuredSteps,
            TimedSteps = timedSteps,
            CraftSteps = estimate.CraftSteps,
            GatherSteps = estimate.GatherSteps,
            PurchaseSteps = estimate.PurchaseSteps,
            OldestQuoteAt = quotes.Count == 0 ? null : quotes.Values.Min(static q => q.FetchedAt),
            HasUnpriced = unpriced || estimate.HasUnpricedPurchases,
        };
    }

    /// <summary>
    /// Replaces the step-count estimate of each craft / gather step that has a shared measurement
    /// (median seconds per synthesis or per item) by that measurement; other steps keep the estimate.
    /// </summary>
    public static TimeSpan AdjustDuration(
        TimeSpan estimated,
        IReadOnlyList<PlanStep> steps,
        IReadOnlyDictionary<string, ProductionTimingSummary>? measured,
        StrategyTimingProfile timing,
        out int measuredSteps,
        out int timedSteps)
    {
        measuredSteps = 0;
        timedSteps = 0;
        var total = estimated;
        foreach (var step in steps)
        {
            var key = TimingKey(step);
            if (key is null)
                continue;
            timedSteps++;
            if (measured is null || !measured.TryGetValue(key, out var summary) || summary.SecondsPerUnit <= 0 || summary.Samples <= 0)
                continue;

            var units = Math.Max(1, step.Quantity);
            var model = step.Type is StepType.Craft or StepType.QuickSynth
                ? timing.CraftRound * units
                : timing.GatherSetup + timing.GatherPerItem * units;
            total += TimeSpan.FromSeconds(summary.SecondsPerUnit * units) - model;
            measuredSteps++;
        }

        return total < TimeSpan.Zero ? TimeSpan.Zero : total;
    }

    /// <summary>Shared-timing key of a plan step (see <see cref="ProductionTimingKeys"/>), or null.</summary>
    public static string? TimingKey(PlanStep step) => step.Type switch
    {
        StepType.Craft when step.RecipeId != 0 => ProductionTimingKeys.ForCraft(step.RecipeId, quickSynth: false),
        StepType.QuickSynth when step.RecipeId != 0 => ProductionTimingKeys.ForCraft(step.RecipeId, quickSynth: true),
        StepType.Gather when step.ItemId != 0 => ProductionTimingKeys.ForGather(step.ItemId, fish: false),
        StepType.Fisher when step.ItemId != 0 => ProductionTimingKeys.ForGather(step.ItemId, fish: true),
        _ => null,
    };

    public static long AfterTax(long revenue) => (long)decimal.Floor(revenue * (1m - SalesTaxRate));

    /// <summary>Cost of buying <paramref name="quantity"/> from the cheapest listings (whole listings).</summary>
    public static long DepthCost(IReadOnlyList<MarketListing> sortedListings, int quantity, out bool insufficientDepth)
    {
        long cost = 0;
        var remaining = quantity;
        foreach (var listing in sortedListings)
        {
            if (remaining <= 0)
                break;
            var take = Math.Min(remaining, listing.Quantity);
            cost += (long)listing.UnitPrice * take;
            remaining -= take;
        }

        insufficientDepth = remaining > 0;
        if (insufficientDepth && sortedListings.Count > 0)
            cost += (long)sortedListings[^1].UnitPrice * remaining;
        return cost;
    }

    private static IReadOnlyList<MarketListing> SameQuality(IReadOnlyDictionary<uint, MarketPriceQuote> quotes, uint itemId, bool hq)
        => quotes.TryGetValue(itemId, out var quote)
            ? quote.Listings.Where(l => l.Hq == hq && l.UnitPrice > 0 && l.Quantity > 0).OrderBy(static l => l.UnitPrice).ToArray()
            : Array.Empty<MarketListing>();

    /// <summary>Listings that satisfy a material requirement (HQ requirement needs HQ; otherwise either).</summary>
    private static IReadOnlyList<MarketListing> Usable(IReadOnlyDictionary<uint, MarketPriceQuote> quotes, uint itemId, bool hq)
        => quotes.TryGetValue(itemId, out var quote)
            ? quote.Listings.Where(l => (!hq || l.Hq) && l.UnitPrice > 0 && l.Quantity > 0).OrderBy(static l => l.UnitPrice).ToArray()
            : Array.Empty<MarketListing>();

    private static MaterialSourceType SourceOf(PlanStep step) => step.Type switch
    {
        StepType.Craft or StepType.QuickSynth => MaterialSourceType.Craft,
        StepType.Gather or StepType.Fisher => MaterialSourceType.Gather,
        StepType.Purchase => step.Source == MaterialSourceType.Vendor ? MaterialSourceType.Vendor : MaterialSourceType.MarketBoard,
        _ => step.Source,
    };

    private static int SourceOrder(MaterialSourceType source) => source switch
    {
        MaterialSourceType.MarketBoard => 0,
        MaterialSourceType.Vendor => 1,
        MaterialSourceType.Gather => 2,
        MaterialSourceType.Craft => 3,
        MaterialSourceType.Inventory => 4,
        _ => 5,
    };
}
