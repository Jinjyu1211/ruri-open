using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Dailies;

/// <summary>A recipe as far as its cost goes.</summary>
public sealed record LeveRecipe(int Yield, IReadOnlyList<(uint ItemId, int Quantity)> Materials);

/// <summary>A material that has to be bought (or made); no price = none is known.</summary>
public sealed record LeveMaterialNeed(uint ItemId, int Count, int? Price);

/// <summary>What one leve is expected to cost in gil.</summary>
public sealed record LeveSpend(bool Known, double Gil, IReadOnlyList<LeveMaterialNeed> Missing)
{
    public static readonly LeveSpend Free = new(true, 0, []);
}

/// <summary>
/// Expected gil of a plan's crafting leves: the materials the bag does not hold, at the cheapest
/// listing. Materials taken by one leve are gone for the next. Fishing leves cost their bait, field
/// leves nothing (teleports are not counted).
/// </summary>
public sealed class LeveSpending
{
    private readonly IReadOnlyDictionary<uint, LeveRecipe> _recipes;
    private readonly IReadOnlyDictionary<uint, int> _prices;
    private readonly Dictionary<uint, int> _left;
    private readonly IReadOnlyDictionary<uint, LeveSpend> _fishing;

    /// <param name="recipes">Recipe per leve item.</param>
    /// <param name="prices">Cheapest listing per material.</param>
    /// <param name="owned">What may be used: materials in the bag, and finished items the run may hand in.</param>
    /// <param name="fishing">Bait cost per fish leve id.</param>
    public LeveSpending(IReadOnlyDictionary<uint, LeveRecipe> recipes, IReadOnlyDictionary<uint, int> prices, IReadOnlyDictionary<uint, int> owned,
        IReadOnlyDictionary<uint, LeveSpend>? fishing = null)
    {
        _fishing = fishing ?? new Dictionary<uint, LeveSpend>();
        _recipes = recipes ?? throw new ArgumentNullException(nameof(recipes));
        _prices = prices ?? throw new ArgumentNullException(nameof(prices));
        ArgumentNullException.ThrowIfNull(owned);
        _left = owned.ToDictionary(static p => p.Key, static p => p.Value);
    }

    public LeveSpend Estimate(LeveInfo leve) => Work(leve, take: false);

    /// <summary>As <see cref="Estimate"/>, and what it uses is gone.</summary>
    public LeveSpend Take(LeveInfo leve) => Work(leve, take: true);

    private LeveSpend Work(LeveInfo leve, bool take)
    {
        ArgumentNullException.ThrowIfNull(leve);
        if (leve.Kind != LeveKind.Craft)
            return leve.Kind == LeveKind.Fish && _fishing.TryGetValue(leve.LeveId, out var bait) ? bait : LeveSpend.Free;
        var uses = new Dictionary<uint, int>();
        var missing = new List<LeveMaterialNeed>();
        var known = true;
        var toMake = leve.TotalItems - Use(leve.ItemId, leve.TotalItems);
        if (toMake > 0)
        {
            if (!_recipes.TryGetValue(leve.ItemId, out var recipe) || recipe.Materials.Count == 0)
                return new LeveSpend(false, 0, []);
            var yield = Math.Max(1, recipe.Yield);
            var crafts = (toMake + yield - 1) / yield;
            foreach (var (itemId, quantity) in recipe.Materials)
            {
                var lacking = quantity * crafts - Use(itemId, quantity * crafts);
                if (lacking <= 0)
                    continue;
                int? price = _prices.TryGetValue(itemId, out var found) ? found : null;
                known &= price is not null;
                missing.Add(new LeveMaterialNeed(itemId, lacking, price));
            }
        }

        if (take)
        {
            foreach (var (itemId, count) in uses)
                _left[itemId] = _left.GetValueOrDefault(itemId) - count;
        }

        return new LeveSpend(known, missing.Sum(static m => (double)(m.Price ?? 0) * m.Count), missing);

        int Use(uint itemId, int wanted)
        {
            var used = Math.Clamp(wanted, 0, Math.Max(0, _left.GetValueOrDefault(itemId) - uses.GetValueOrDefault(itemId)));
            uses[itemId] = uses.GetValueOrDefault(itemId) + used;
            return used;
        }
    }
}
