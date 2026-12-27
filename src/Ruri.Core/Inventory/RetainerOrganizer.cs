using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Models;
using Ruri.Core.Progression;

namespace Ruri.Core.Inventory;

/// <summary>What the entrust / withdraw planners need to know about an item (from the Item sheet).</summary>
public sealed record RetainerItemFacts(
    uint ItemId,
    string Name,
    uint UiCategoryId,
    bool Untradable,
    bool Unique,
    bool IsCrystal,
    bool IsConsumable,
    bool IsRepairMaterial,
    bool IsMateria)
{
    /// <summary>Item.StackSize; 1 = does not stack (gear).</summary>
    public int StackSize { get; init; } = 1;
}

/// <summary>
/// One entrust rule: an item (<see cref="ItemId"/> != 0) or a whole ItemUICategory
/// (<see cref="UiCategoryId"/>), keeping at least <see cref="KeepInBag"/> in the bag.
/// </summary>
public sealed record RetainerEntrustRule(uint ItemId, uint UiCategoryId, int KeepInBag)
{
    public bool Matches(RetainerItemFacts facts)
        => ItemId != 0 ? facts.ItemId == ItemId : UiCategoryId != 0 && facts.UiCategoryId == UiCategoryId;
}

/// <summary>Items that must never leave the bag, whatever the rules say.</summary>
public sealed record RetainerEntrustProtection
{
    public IReadOnlySet<uint> GearsetItems { get; init; } = new HashSet<uint>();

    /// <summary>Materials the current / queued orders still use.</summary>
    public IReadOnlySet<uint> OrderMaterials { get; init; } = new HashSet<uint>();

    /// <summary>User keep list.</summary>
    public IReadOnlySet<uint> KeepItems { get; init; } = new HashSet<uint>();

    /// <summary>Bag top-ups: this many of an item have to stay, or the run would put in and take out in turns.</summary>
    public IReadOnlyDictionary<uint, int> BagTargets { get; init; } = new Dictionary<uint, int>();

    public bool ProtectConsumables { get; init; } = true;

    public bool ProtectMateria { get; init; } = true;
}

public sealed record RetainerEntrustMove(BagStack Stack, string Name);

public sealed record RetainerEntrustPlan(IReadOnlyList<RetainerEntrustMove> Moves, IReadOnlyList<string> Skipped)
{
    public static RetainerEntrustPlan Empty { get; } = new([], []);
}

/// <summary>
/// Decides which bag stacks go into the open retainer. Whole stacks only (no split dialog):
/// a stack is entrusted only while what stays in the bag is still at least the rule's keep
/// count, so a keep rule can leave more than asked but never less. Unknown items, gear set
/// pieces, order materials, collectables, unique/untradable items and (by default) food,
/// medicine, materia and dark matter always stay. Every non-crystal stack needs a free
/// retainer slot (merging into an existing stack is not assumed).
/// </summary>
public static class RetainerEntrustPlanner
{
    public static RetainerEntrustPlan Plan(
        IReadOnlyList<BagStack> bag,
        IReadOnlyList<RetainerEntrustRule> rules,
        RetainerEntrustProtection protection,
        Func<uint, RetainerItemFacts?> facts,
        int retainerFreeSlots)
    {
        ArgumentNullException.ThrowIfNull(bag);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(protection);
        ArgumentNullException.ThrowIfNull(facts);
        if (rules.Count == 0)
            return RetainerEntrustPlan.Empty;

        var moves = new List<RetainerEntrustMove>();
        var skipped = new List<string>();
        var freeSlots = Math.Max(0, retainerFreeSlots);
        foreach (var group in bag.Where(static s => s.ItemId != 0 && s.Quantity > 0)
                     .GroupBy(static s => (s.ItemId, s.Hq))
                     .OrderBy(static g => g.Key.ItemId).ThenBy(static g => g.Key.Hq))
        {
            var info = facts(group.Key.ItemId);
            if (info is null)
                continue;
            // Item rules win over category rules.
            var rule = rules.FirstOrDefault(r => r.ItemId != 0 && r.Matches(info))
                       ?? rules.FirstOrDefault(r => r.ItemId == 0 && r.Matches(info));
            if (rule is null)
                continue;
            if (ProtectionReason(info, protection) is { } reason)
            {
                skipped.Add($"{info.Name}：{reason}");
                continue;
            }

            var stacks = group.Where(static s => !s.Collectable).OrderBy(static s => s.Quantity).ThenBy(static s => s.Container).ThenBy(static s => s.Slot).ToArray();
            if (stacks.Length != group.Count())
                skipped.Add($"{info.Name}：收藏品不存入");
            var total = stacks.Sum(static s => s.Quantity);
            var keep = Math.Max(Math.Max(0, rule.KeepInBag), protection.BagTargets.GetValueOrDefault(group.Key.ItemId));
            foreach (var stack in stacks)
            {
                if (total - stack.Quantity < keep)
                    break;
                if (!info.IsCrystal)
                {
                    if (freeSlots == 0)
                    {
                        skipped.Add($"{info.Name}：雇员背包没有空格了");
                        break;
                    }

                    freeSlots--;
                }

                moves.Add(new RetainerEntrustMove(stack, info.Name));
                total -= stack.Quantity;
            }
        }

        return new RetainerEntrustPlan(moves, skipped.Distinct().ToArray());
    }

    /// <summary>Why the item may not be entrusted, or null.</summary>
    public static string? ProtectionReason(RetainerItemFacts info, RetainerEntrustProtection protection)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(protection);
        if (protection.GearsetItems.Contains(info.ItemId))
            return "套装里的装备";
        if (protection.OrderMaterials.Contains(info.ItemId))
            return "订单要用的材料";
        if (protection.KeepItems.Contains(info.ItemId))
            return "在保留名单里";
        if (info.Unique || info.Untradable)
            return "独特或不可交易物品";
        if (protection.ProtectConsumables && info.IsConsumable)
            return "食物/药品";
        if (protection.ProtectConsumables && info.IsRepairMaterial)
            return "暗物质";
        if (protection.ProtectMateria && info.IsMateria)
            return "魔晶石";
        return null;
    }
}

/// <summary>A material the bag is short of.</summary>
public sealed record RetainerMaterialNeed(uint ItemId, bool HqOnly, int Quantity);

/// <summary>What one retainer holds (from the last time it was opened).</summary>
public sealed record RetainerHolding(ulong RetainerId, string Name, bool Available, IReadOnlyList<ListableItemStack> Items);

public sealed record RetainerWithdrawAssignment(ulong RetainerId, string RetainerName, uint ItemId, bool Hq, int Quantity);

public sealed record RetainerWithdrawPlan(
    IReadOnlyList<RetainerWithdrawAssignment> Assignments,
    IReadOnlyList<RetainerMaterialNeed> Shortfall)
{
    public IReadOnlyList<ulong> Retainers => Assignments.Select(static a => a.RetainerId).Distinct().ToArray();
}

/// <summary>
/// Spreads the bag's shortfall over the retainers so as few retainers as possible are opened:
/// repeatedly the retainer that covers the most of what is still missing (ties: more items,
/// then retainer order). HQ-only needs take HQ copies only; other needs take NQ first, then HQ.
/// </summary>
public static class RetainerWithdrawPlanner
{
    public static RetainerWithdrawPlan Plan(IReadOnlyList<RetainerMaterialNeed> needs, IReadOnlyList<RetainerHolding> holdings)
    {
        ArgumentNullException.ThrowIfNull(needs);
        ArgumentNullException.ThrowIfNull(holdings);
        var remaining = needs.Where(static n => n.ItemId != 0 && n.Quantity > 0)
            .GroupBy(static n => (n.ItemId, n.HqOnly))
            .ToDictionary(static g => g.Key, static g => g.Sum(static n => n.Quantity));
        var stock = holdings.Where(static h => h.Available)
            .Select((h, order) => (Holding: h, Order: order, Items: h.Items
                .Where(static i => i.Quantity > 0)
                .GroupBy(static i => (i.ItemId, i.Hq))
                .ToDictionary(static g => g.Key, static g => g.Sum(static i => i.Quantity))))
            .ToList();
        var assignments = new List<RetainerWithdrawAssignment>();
        var used = new HashSet<ulong>();
        while (remaining.Values.Any(static q => q > 0))
        {
            var best = stock.Where(s => !used.Contains(s.Holding.RetainerId))
                .Select(s => (s.Holding, s.Order, s.Items, Cover: Coverage(remaining, s.Items)))
                .Where(static c => c.Cover.Units > 0)
                .OrderByDescending(static c => c.Cover.Units)
                .ThenByDescending(static c => c.Cover.Kinds)
                .ThenBy(static c => c.Order)
                .FirstOrDefault();
            if (best.Holding is null)
                break;
            used.Add(best.Holding.RetainerId);
            foreach (var key in remaining.Keys.ToArray())
            {
                foreach (var hq in key.HqOnly ? new[] { true } : new[] { false, true })
                {
                    if (remaining[key] <= 0)
                        break;
                    var have = best.Items.GetValueOrDefault((key.ItemId, hq));
                    var take = Math.Min(have, remaining[key]);
                    if (take <= 0)
                        continue;
                    best.Items[(key.ItemId, hq)] = have - take;
                    remaining[key] -= take;
                    assignments.Add(new RetainerWithdrawAssignment(best.Holding.RetainerId, best.Holding.Name, key.ItemId, hq, take));
                }
            }
        }

        var shortfall = remaining.Where(static p => p.Value > 0)
            .Select(static p => new RetainerMaterialNeed(p.Key.ItemId, p.Key.HqOnly, p.Value))
            .OrderBy(static n => n.ItemId)
            .ToArray();
        var merged = assignments.GroupBy(static a => (a.RetainerId, a.RetainerName, a.ItemId, a.Hq))
            .Select(static g => new RetainerWithdrawAssignment(g.Key.RetainerId, g.Key.RetainerName, g.Key.ItemId, g.Key.Hq, g.Sum(static a => a.Quantity)))
            .ToArray();
        return new RetainerWithdrawPlan(merged, shortfall);
    }

    private static (int Units, int Kinds) Coverage(Dictionary<(uint ItemId, bool HqOnly), int> remaining, Dictionary<(uint ItemId, bool Hq), int> items)
    {
        var units = 0;
        var kinds = 0;
        foreach (var ((itemId, hqOnly), quantity) in remaining)
        {
            if (quantity <= 0)
                continue;
            var have = items.GetValueOrDefault((itemId, true)) + (hqOnly ? 0 : items.GetValueOrDefault((itemId, false)));
            var cover = Math.Min(have, quantity);
            if (cover <= 0)
                continue;
            units += cover;
            kinds++;
        }

        return (units, kinds);
    }

    /// <summary>
    /// Stacks to take (whole stacks only) from the live retainer pages to cover
    /// <paramref name="quantity"/>: the smallest single stack that covers it, else the largest
    /// stacks first. May overshoot; never picks stacks of the wrong quality or collectables.
    /// </summary>
    public static IReadOnlyList<BagStack> PickStacks(IReadOnlyList<BagStack> live, uint itemId, bool hq, int quantity)
    {
        ArgumentNullException.ThrowIfNull(live);
        if (quantity <= 0)
            return [];
        var candidates = live.Where(s => s.ItemId == itemId && s.Hq == hq && !s.Collectable && s.Quantity > 0).ToArray();
        var single = candidates.Where(s => s.Quantity >= quantity).OrderBy(static s => s.Quantity).ThenBy(static s => s.Container).ThenBy(static s => s.Slot).FirstOrDefault();
        if (single is not null)
            return [single];
        var picked = new List<BagStack>();
        var left = quantity;
        foreach (var stack in candidates.OrderByDescending(static s => s.Quantity).ThenBy(static s => s.Container).ThenBy(static s => s.Slot))
        {
            if (left <= 0)
                break;
            picked.Add(stack);
            left -= stack.Quantity;
        }

        return picked;
    }

    /// <summary>The bag's shortfall for each need (need − bag count, by the need's quality rule).</summary>
    public static IReadOnlyList<RetainerMaterialNeed> Shortfall(IReadOnlyList<RetainerMaterialNeed> needs, Func<uint, bool, int> bagCount)
    {
        ArgumentNullException.ThrowIfNull(needs);
        ArgumentNullException.ThrowIfNull(bagCount);
        return needs.Select(n => n with { Quantity = n.Quantity - (n.HqOnly ? bagCount(n.ItemId, true) : bagCount(n.ItemId, false) + bagCount(n.ItemId, true)) })
            .Where(static n => n.Quantity > 0)
            .ToArray();
    }
}

/// <summary>Per-character retainer organize settings (整理).</summary>
public sealed class RetainerOrganizeSettings
{
    /// <summary>Press the retainer window's native "合并同类" button for every retainer.</summary>
    public bool MergeDuplicates { get; set; } = true;

    /// <summary>Run the entrust rules.</summary>
    public bool EntrustByRules { get; set; } = true;

    public List<RetainerEntrustRule> EntrustRules { get; set; } = [];

    /// <summary>Bag top-ups: withdraw from any retainer until the bag holds this many.</summary>
    public List<RetainerWithdrawTarget> WithdrawTargets { get; set; } = [];

    /// <summary>Sort the retainer (and player) inventory with the native item sort afterwards.</summary>
    public bool SortAfterwards { get; set; } = true;

    public bool ProtectConsumables { get; set; } = true;

    public bool ProtectMateria { get; set; } = true;

    public List<uint> KeepItems { get; set; } = [];
}

/// <summary>Keep at least <see cref="Quantity"/> of an item in the bag, taken from retainers.</summary>
public sealed record RetainerWithdrawTarget(uint ItemId, bool HqOnly, int Quantity);

/// <summary>Every item id the given orders use down their recipe trees (the orders' own items included).</summary>
public static class OrderMaterialCollector
{
    public static IReadOnlySet<uint> Collect(IEnumerable<uint> orderItemIds, Ruri.Core.Interfaces.IRecipeProvider recipes, int maxDepth = 8)
    {
        ArgumentNullException.ThrowIfNull(orderItemIds);
        ArgumentNullException.ThrowIfNull(recipes);
        var result = new HashSet<uint>();
        var frontier = new Queue<(uint ItemId, int Depth)>(orderItemIds.Where(static id => id != 0).Select(static id => (id, 0)));
        while (frontier.Count > 0)
        {
            var (itemId, depth) = frontier.Dequeue();
            if (!result.Add(itemId) || depth >= maxDepth)
                continue;
            foreach (var recipe in recipes.FindRecipes(itemId))
            {
                foreach (var (ingredient, _) in recipe.Ingredients)
                {
                    if (ingredient != 0 && !result.Contains(ingredient))
                        frontier.Enqueue((ingredient, depth + 1));
                }
            }
        }

        return result;
    }
}
