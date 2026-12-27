using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Inventory;

/// <summary>A bag / armoury stack seen by 精选 / 分解, with what ruri knows about the item.</summary>
public sealed record BagCareItem
{
    public required uint ItemId { get; init; }
    public required string Name { get; init; }
    public required int Container { get; init; }
    public required int Slot { get; init; }
    public int Quantity { get; init; } = 1;
    public bool Hq { get; init; }
    public bool Collectable { get; init; }

    /// <summary>The ledger key: only items gained by recent task runs are touched without being named.</summary>
    public BagKey Key => new(ItemId, Hq, Collectable);

    public int MateriaCount { get; init; }
    public bool InGearset { get; init; }
    public bool Equipped { get; init; }

    /// <summary>Item.AetherialReduce != 0.</summary>
    public bool Reducible { get; init; }

    /// <summary>Item.Desynth != 0.</summary>
    public bool Desynthable { get; init; }

    /// <summary>Item.ClassJobRepair: the crafter whose desynthesis level applies (8–15).</summary>
    public uint DesynthJob { get; init; }

    public int ItemLevel { get; init; }

    /// <summary>Unique / untradable (the game warns before desynthesis; ruri never confirms that warning).</summary>
    public bool UniqueOrUntradable { get; init; }

    /// <summary>Can be stored in the armoire (Cabinet sheet): keep it.</summary>
    public bool ArmoireItem { get; init; }

    /// <summary>Carries a free company crest.</summary>
    public bool Crest { get; init; }
}

/// <summary>分解 rules. Defaults hand in nothing until a whitelist or an item level cap is set.</summary>
public sealed record DesynthRules
{
    /// <summary>Items always considered (still subject to the protections).</summary>
    public IReadOnlyCollection<uint> Whitelist { get; init; } = [];

    /// <summary>Also any NQ gear at or below this item level that a recent task run brought in (0 = off).</summary>
    public int MaxItemLevel { get; init; }

    /// <summary>Skip when the desynthesis level is more than this below the item level (−1 = no limit).</summary>
    public int MaxLevelGap { get; init; } = 50;

    public bool AllowHq { get; init; }

    public IReadOnlyCollection<uint> KeepItems { get; init; } = [];

    /// <summary>What recent task runs brought in (<see cref="RunGainLedger"/>); everything else needs the whitelist.</summary>
    public IReadOnlySet<BagKey> Gained { get; init; } = new HashSet<BagKey>();

    /// <summary>Stop when the bag has fewer free slots than this.</summary>
    public int MinFreeSlots { get; init; } = 5;
}

public sealed record BagCarePick(BagCareItem Item, string? Skip);

/// <summary>
/// Pure selection for 精选 (aetherial reduction) and 分解 (desynthesis).
/// Desynthesis is irreversible, so every
/// unknown or warned case is skipped.
/// </summary>
public static class BagCarePolicy
{
    public const string OwnedBefore = "任务之前就有的，没点名";

    /// <summary>
    /// Reducible collectables. Only those named by the user or brought in by a recent task run go; never
    /// items an unfinished order / hand-in still needs.
    /// </summary>
    public static IReadOnlyList<BagCarePick> Reduction(
        IEnumerable<BagCareItem> bag, IReadOnlySet<uint> protectedItems, IReadOnlySet<uint> selected, IReadOnlySet<BagKey> gained)
    {
        ArgumentNullException.ThrowIfNull(bag);
        ArgumentNullException.ThrowIfNull(protectedItems);
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(gained);
        return bag.Where(static i => i.Reducible && i.Collectable)
            .Select(i => new BagCarePick(i,
                protectedItems.Contains(i.ItemId) ? "订单要交"
                : selected.Contains(i.ItemId) || gained.Contains(i.Key) ? null
                : OwnedBefore))
            .ToArray();
    }

    /// <summary>Every desynthesis candidate with the reason it is skipped (null = will be desynthesized).</summary>
    public static IReadOnlyList<BagCarePick> Desynthesis(
        IEnumerable<BagCareItem> items, DesynthRules rules, Func<uint, int> desynthLevel)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(desynthLevel);
        var whitelist = rules.Whitelist.ToHashSet();
        var keep = rules.KeepItems.ToHashSet();
        var picks = new List<BagCarePick>();
        foreach (var item in items.Where(static i => i.Desynthable))
        {
            var wanted = whitelist.Contains(item.ItemId) || (rules.MaxItemLevel > 0 && !item.Hq && item.ItemLevel <= rules.MaxItemLevel);
            if (!wanted)
                continue;
            var allowed = whitelist.Contains(item.ItemId) || rules.Gained.Contains(item.Key);
            picks.Add(new BagCarePick(item, SkipReason(item, rules, keep, desynthLevel) ?? (allowed ? null : OwnedBefore)));
        }

        return picks.OrderBy(static p => p.Skip is not null).ThenBy(static p => p.Item.ItemLevel).ThenBy(static p => p.Item.ItemId).ToArray();
    }

    private static string? SkipReason(BagCareItem item, DesynthRules rules, HashSet<uint> keep, Func<uint, int> desynthLevel)
    {
        if (item.Equipped)
            return "正穿着";
        if (item.InGearset)
            return "在套装里";
        if (keep.Contains(item.ItemId))
            return "在保留名单里";
        if (item.Collectable)
            return "收藏品";
        if (item.UniqueOrUntradable)
            return "独特/不可交易（会弹警告）";
        if (item.ArmoireItem)
            return "能放进收藏柜";
        if (item.Crest)
            return "有部队徽章";
        if (item.MateriaCount > 0)
            return "镶了魔晶石";
        if (item.Hq && !rules.AllowHq)
            return "HQ";
        if (item.DesynthJob is < 8 or > 15)
            return "不知道用哪个职业分解";
        var level = desynthLevel(item.DesynthJob);
        if (level <= 0)
            return "这个职业还不能分解";
        if (rules.MaxLevelGap >= 0 && level < item.ItemLevel - rules.MaxLevelGap)
            return $"分解等级 {level} 比物品低太多";
        return null;
    }
}
