using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Inventory;

namespace Ruri.Core.Progression;

/// <summary>One gathering log (采集笔记) entry: a GatheringItem listed in GatheringNotebookList.</summary>
public sealed record GatheringLogEntry
{
    public required uint GatheringItemId { get; init; }
    public required uint ItemId { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>16 MIN or 17 BTN (fishing logs are not handled here).</summary>
    public required uint ClassJobId { get; init; }

    public int Level { get; init; }
    public bool Hidden { get; init; }
    public bool Collectable { get; init; }
    public bool Completed { get; init; }

    /// <summary>False when ruri's gathering catalog has no node for the item.</summary>
    public bool HasKnownNode { get; init; } = true;

    /// <summary>True when every node of the item is timed (unspoiled/ephemeral/legendary).</summary>
    public bool TimedOnly { get; init; }

    /// <summary>Folklore/legendary nodes that need a book the player may not own.</summary>
    public bool NeedsFolklore { get; init; }
}

public sealed record GatheringLogPlan(IReadOnlyList<GatheringLogEntry> Todo, IReadOnlyList<(GatheringLogEntry Entry, string Reason)> Skipped)
{
    public int Count => Todo.Count;
}

public sealed record GatheringLogOptions
{
    public bool IncludeTimedNodes { get; init; } = true;
    public bool IncludeFolklore { get; init; }
    public bool IncludeCollectables { get; init; } = true;
    public int MaxItems { get; init; } = 200;
}

public static class GatheringLogPlanner
{
    /// <summary>
    /// The entries still missing for one job, gatherable at its level, ordered so normal nodes
    /// come first (low level first) and timed nodes last.
    /// </summary>
    public static GatheringLogPlan Plan(
        IEnumerable<GatheringLogEntry> entries,
        uint classJobId,
        int jobLevel,
        GatheringLogOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        options ??= new GatheringLogOptions();
        var todo = new List<GatheringLogEntry>();
        var skipped = new List<(GatheringLogEntry, string)>();
        foreach (var entry in entries.Where(entry => entry.ClassJobId == classJobId && !entry.Completed))
        {
            string? reason = entry switch
            {
                { Level: var level } when level > jobLevel => $"需要 {level} 级",
                { HasKnownNode: false } => "没有已知采集点",
                { NeedsFolklore: true } when !options.IncludeFolklore => "需要传承录",
                { TimedOnly: true } when !options.IncludeTimedNodes => "限时采集点",
                { Collectable: true } when !options.IncludeCollectables => "收藏品",
                _ => null,
            };
            if (reason is null)
                todo.Add(entry);
            else
                skipped.Add((entry, reason));
        }

        var ordered = todo
            .OrderBy(static entry => entry.TimedOnly)
            .ThenBy(static entry => entry.Hidden)
            .ThenBy(static entry => entry.Level)
            .ThenBy(static entry => entry.ItemId)
            .Take(Math.Max(0, options.MaxItems))
            .ToArray();
        return new GatheringLogPlan(ordered, skipped);
    }

    /// <summary>Why the other missing entries are left out ("没有跳过的" when none is).</summary>
    public static string SkippedText(GatheringLogPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Skipped.Count == 0)
            return "没有跳过的";
        return "跳过：" + string.Join("，", plan.Skipped
            .GroupBy(static skipped => skipped.Reason.StartsWith("需要 ", StringComparison.Ordinal) ? "等级不够" : skipped.Reason)
            .OrderByDescending(static group => group.Count())
            .Select(static group => $"{group.Key} {group.Count()} 条"));
    }

    /// <summary>What a run says when it has nothing to do.</summary>
    public static string NothingToDoText(string jobName, int done, int total, GatheringLogPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.Skipped.Count == 0
            ? $"{jobName}采集笔记已经全部完成（{done}/{total}），没有要补的。"
            : $"{jobName}采集笔记没有现在能补的条目（已完成 {done}/{total}，{SkippedText(plan)}）。";
    }

    /// <summary>
    /// The entry to gather next: the first one that can be gathered in the zone the player is in,
    /// so a zone is finished before the next teleport; otherwise the first of the list.
    /// </summary>
    public static int NextIndex(IReadOnlyList<GatheringLogEntry> remaining, IReadOnlySet<uint> inCurrentZone)
    {
        ArgumentNullException.ThrowIfNull(remaining);
        ArgumentNullException.ThrowIfNull(inCurrentZone);
        for (var i = 0; i < remaining.Count; i++)
        {
            if (inCurrentZone.Contains(remaining[i].GatheringItemId))
                return i;
        }

        return 0;
    }
}

/// <summary>One bag stack the discard step may remove.</summary>
public sealed record BagStack(uint ItemId, int Container, int Slot, int Quantity, bool Hq, bool Collectable);

/// <summary>What was in which slot when a run started (counts per item, quality and collectable flag).</summary>
public sealed class BagSnapshot
{
    private readonly Dictionary<(int Container, int Slot), uint> _slots;
    private readonly Dictionary<BagKey, BagStack[]> _stacks;

    public BagSnapshot(IEnumerable<BagStack> stacks)
    {
        ArgumentNullException.ThrowIfNull(stacks);
        var all = stacks.ToArray();
        _slots = all.ToDictionary(static stack => (stack.Container, stack.Slot), static stack => stack.ItemId);
        _stacks = all.GroupBy(KeyOf).ToDictionary(static group => group.Key, static group => group.ToArray());
    }

    public static BagKey KeyOf(BagStack stack) => new(stack.ItemId, stack.Hq, stack.Collectable);

    public int Count(BagKey key) => _stacks.TryGetValue(key, out var stacks) ? stacks.Sum(static stack => stack.Quantity) : 0;

    /// <summary>True when this slot already held the same item (any quality) at the start.</summary>
    public bool HeldBefore(BagStack stack) => _slots.TryGetValue((stack.Container, stack.Slot), out var item) && item == stack.ItemId;

    /// <summary>
    /// True when every copy owned at the start is still in its own slot. When one was moved or used,
    /// nothing tells the old copies (melds, spiritbond, signature) from the run's own any more.
    /// </summary>
    public bool StillInPlace(BagKey key, IEnumerable<BagStack> now)
    {
        if (!_stacks.TryGetValue(key, out var owned))
            return true;
        var current = now.Where(stack => KeyOf(stack) == key).ToDictionary(static stack => (stack.Container, stack.Slot), static stack => stack.Quantity);
        return owned.All(stack => current.TryGetValue((stack.Container, stack.Slot), out var quantity) && quantity >= stack.Quantity);
    }
}

/// <summary>
/// Decides which stacks a run may throw away: whole stacks of the run's own items, in slots that
/// did not hold the item before, while everything owned before is untouched in its slots.
/// </summary>
public static class RunDiscardPolicy
{
    public static IReadOnlyList<BagStack> Select(
        IReadOnlyList<BagStack> inventory,
        BagSnapshot before,
        IReadOnlySet<uint> runItemIds,
        IReadOnlySet<uint> keepItemIds,
        Func<BagStack, bool>? discardable = null)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(runItemIds);
        ArgumentNullException.ThrowIfNull(keepItemIds);
        var discards = new List<BagStack>();
        foreach (var group in inventory.Where(stack => runItemIds.Contains(stack.ItemId) && !keepItemIds.Contains(stack.ItemId))
                     .GroupBy(BagSnapshot.KeyOf))
        {
            if (!before.StillInPlace(group.Key, group))
                continue;
            var surplus = group.Sum(static stack => stack.Quantity) - before.Count(group.Key);
            // Whole stacks only, smallest first, so the pre-run amount always stays.
            foreach (var stack in group.Where(stack => !before.HeldBefore(stack) && (discardable?.Invoke(stack) ?? true))
                         .OrderBy(static stack => stack.Quantity))
            {
                if (stack.Quantity > surplus)
                    continue;
                discards.Add(stack);
                surplus -= stack.Quantity;
            }
        }

        return discards;
    }
}

/// <summary>
/// What a gathering log run throws away so the bag does not fill up: only items the run really
/// gathered (targets and bonus items), never gear-set pieces or the keep list.
/// </summary>
public static class GatherDiscardPolicy
{
    public static IReadOnlyList<BagStack> Select(
        IReadOnlyList<BagStack> inventory,
        BagSnapshot before,
        IReadOnlySet<uint> gatheredItemIds,
        IReadOnlySet<uint> gearsetItemIds,
        IReadOnlySet<uint> keepItemIds,
        Func<BagStack, bool>? discardable = null)
    {
        ArgumentNullException.ThrowIfNull(gearsetItemIds);
        ArgumentNullException.ThrowIfNull(keepItemIds);
        return RunDiscardPolicy.Select(inventory, before, gatheredItemIds, gearsetItemIds.Concat(keepItemIds).ToHashSet(), discardable);
    }
}

/// <summary>
/// Which below-threshold collectables a delivery run may throw away: only copies in slots that did
/// not hold the item before the run, and only while every low copy owned before is still in its slot.
/// </summary>
public static class LowCollectableDiscardPolicy
{
    public static IReadOnlyList<BagStack> Select(IReadOnlyList<BagStack> lowNow, IReadOnlyList<BagStack> lowBefore, BagSnapshot before)
    {
        ArgumentNullException.ThrowIfNull(lowNow);
        ArgumentNullException.ThrowIfNull(lowBefore);
        ArgumentNullException.ThrowIfNull(before);
        var current = lowNow.Select(static stack => (stack.ItemId, stack.Container, stack.Slot)).ToHashSet();
        if (!lowBefore.All(stack => current.Contains((stack.ItemId, stack.Container, stack.Slot))))
            return [];
        var owned = lowBefore.Select(static stack => (stack.Container, stack.Slot)).ToHashSet();
        return lowNow.Where(stack => stack.Collectable && !owned.Contains((stack.Container, stack.Slot)) && !before.HeldBefore(stack)).ToArray();
    }
}
