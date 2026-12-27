using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Dailies;

/// <summary>One item a daily run has to make.</summary>
public sealed record CraftNeed(uint ItemId, uint RecipeId, uint JobId, int Quantity, bool Hq, bool Collectable)
{
    /// <summary>Gear and collectables take one slot each.</summary>
    public bool Stacks { get; init; } = true;
}

/// <summary>
/// Puts several crafts of a daily run into one order (one purchase round, one trip to the crafting
/// place, crafts grouped by job), as many as the bag can hold.
/// </summary>
public static class CraftBatching
{
    /// <summary>Slots that stay free (the safety check refuses to craft with a full bag).</summary>
    public const int ReservedSlots = 3;

    /// <summary>Item ids up to here are gil and crystals: they take no bag slot.</summary>
    public const uint LastCrystalId = 19;

    private const int MaxDepth = 2;

    /// <summary>
    /// Items that may come into the bag to make a recipe's product: its materials, or the materials of
    /// a material that can be crafted too. Crystals and items the bag already has a stack of take no
    /// new slot.
    /// </summary>
    public static HashSet<uint> NewMaterials(
        IEnumerable<uint> ingredients, Func<uint, IReadOnlyList<uint>?> ingredientsOf, IReadOnlySet<uint> inBag)
    {
        ArgumentNullException.ThrowIfNull(ingredients);
        ArgumentNullException.ThrowIfNull(ingredientsOf);
        ArgumentNullException.ThrowIfNull(inBag);
        var result = new HashSet<uint>();
        foreach (var item in ingredients)
            Add(item, 1);
        return result;

        void Add(uint item, int depth)
        {
            if (item <= LastCrystalId || inBag.Contains(item))
                return;
            var parts = depth < MaxDepth ? ingredientsOf(item) : null;
            var before = result.Count;
            foreach (var part in parts ?? [])
                Add(part, depth + 1);
            // Bought as it is, or made of materials that need no new slot.
            if (result.Count == before)
                result.Add(item);
        }
    }

    /// <summary>Bag slots the products of a need take.</summary>
    public static int ProductSlots(CraftNeed need)
    {
        ArgumentNullException.ThrowIfNull(need);
        return need.Stacks && !need.Collectable ? 1 : Math.Max(1, need.Quantity);
    }

    /// <summary>
    /// The needs of the next order: taken in the given order while everything they bring in fits into
    /// the free slots. Needs that do not fit are skipped for now. Always at least one when there is
    /// any (a single need is worth trying whatever the estimate says).
    /// </summary>
    /// <param name="materials">New materials of a need (<see cref="NewMaterials"/>); shared ones count once.</param>
    public static IReadOnlyList<CraftNeed> NextBatch(
        IReadOnlyList<CraftNeed> needs, Func<CraftNeed, IReadOnlySet<uint>> materials, int freeSlots, int maxItems = 10)
    {
        ArgumentNullException.ThrowIfNull(needs);
        ArgumentNullException.ThrowIfNull(materials);
        var batch = new List<CraftNeed>();
        var coming = new HashSet<uint>();
        var products = 0;
        foreach (var need in needs)
        {
            if (batch.Count >= Math.Max(1, maxItems))
                break;
            var added = materials(need).Where(id => !coming.Contains(id)).ToArray();
            var slots = ProductSlots(need);
            if (batch.Count > 0 && coming.Count + added.Length + products + slots > freeSlots - ReservedSlots)
                continue;
            batch.Add(need);
            coming.UnionWith(added);
            products += slots;
        }

        return batch;
    }

    /// <summary>
    /// Copies of a collectable that fit: every copy takes a slot, and the materials bought for them
    /// hold theirs until the last copy is made.
    /// </summary>
    public static int CollectableRoom(int freeSlots, int newMaterials)
        => Math.Max(0, freeSlots - Math.Max(0, newMaterials) - 1);

    /// <summary>A failure of buying or travelling to buy: worth one more try of the same order, with what was bought already in the bag.</summary>
    public static bool IsPurchaseTrouble(string? detail)
        => detail is not null && new[] { "购买", "采购", "市场", "服务器", "查询" }.Any(word => detail.Contains(word, StringComparison.Ordinal));
}
