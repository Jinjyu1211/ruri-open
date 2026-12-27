using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Progression;

/// <summary>One crafting log (制作笔记) recipe.</summary>
public sealed record CraftingLogEntry
{
    public required uint RecipeId { get; init; }
    public required uint ItemId { get; init; }
    public string Name { get; init; } = string.Empty;

    /// <summary>8 CRP … 15 CUL.</summary>
    public required uint ClassJobId { get; init; }

    /// <summary>Recipe level (RecipeLevelTable.ClassJobLevel).</summary>
    public int Level { get; init; }

    public int Stars { get; init; }

    /// <summary>Master recipe book that must be read first (0 = none).</summary>
    public uint SecretBookId { get; init; }

    /// <summary>Quest that unlocks the recipe (0 = none).</summary>
    public uint RequiredQuestId { get; init; }

    public bool Expert { get; init; }
    public bool Specialist { get; init; }

    /// <summary>Needs a special item or status in hand (event recipes): not attempted.</summary>
    public bool NeedsSpecialCondition { get; init; }

    public bool Collectable { get; init; }

    /// <summary>
    /// One of the materials is a piece of equipment: the game wants that exact item picked in the
    /// material slot ("未选"); the craft executor picks the first candidate.
    /// </summary>
    public bool NeedsGearMaterial { get; init; }

    /// <summary>Material item ids (crystals included); used to keep what later recipes still need.</summary>
    public IReadOnlyList<uint> Ingredients { get; init; } = [];

    // Live state, filled in from the game before planning.
    public bool Completed { get; init; }
    public bool BookUnlocked { get; init; } = true;
    public bool QuestDone { get; init; } = true;
}

public sealed record CraftingLogOptions
{
    public bool IncludeExpert { get; init; }
    public bool IncludeMasterBooks { get; init; } = true;
    public bool IsSpecialist { get; init; }
    public int MaxItems { get; init; } = 20;
}

public sealed record CraftingLogPlan(IReadOnlyList<CraftingLogEntry> Todo, IReadOnlyList<(CraftingLogEntry Entry, string Reason)> Skipped)
{
    public int Count => Todo.Count;
}

/// <summary>
/// What a crafting log run throws away: log products and leftover materials of the run's own
/// recipes that none of the open recipes needs any more. Everything owned before the run, items
/// taken from retainers or exchanges, gear-set pieces and the keep list are never touched.
/// </summary>
public static class CraftingLogDiscardPolicy
{
    /// <summary>Materials of the recipes, down through every craftable sub-material.</summary>
    public static HashSet<uint> Materials(IEnumerable<CraftingLogEntry> recipes, ILookup<uint, CraftingLogEntry> recipesByItem)
    {
        ArgumentNullException.ThrowIfNull(recipes);
        ArgumentNullException.ThrowIfNull(recipesByItem);
        var result = new HashSet<uint>();
        var open = new Stack<uint>(recipes.SelectMany(static recipe => recipe.Ingredients));
        while (open.TryPop(out var item))
        {
            if (!result.Add(item))
                continue;
            foreach (var ingredient in recipesByItem[item].SelectMany(static recipe => recipe.Ingredients))
                open.Push(ingredient);
        }

        return result;
    }

    /// <param name="planned">Every recipe of the run: only its products and materials can be thrown away.</param>
    /// <param name="open">Recipes still to be made or retried: their materials stay.</param>
    /// <param name="recipesByItem">All recipes by product, to follow sub-materials.</param>
    /// <param name="excluded">Items that came from a retainer or an exchange during the run.</param>
    public static IReadOnlyList<BagStack> Select(
        IReadOnlyList<BagStack> inventory,
        BagSnapshot before,
        IReadOnlyCollection<CraftingLogEntry> planned,
        IEnumerable<CraftingLogEntry> open,
        ILookup<uint, CraftingLogEntry> recipesByItem,
        IReadOnlySet<uint> gearsetItemIds,
        IReadOnlySet<uint> keepItemIds,
        Func<uint, bool>? excluded = null,
        Func<BagStack, bool>? discardable = null)
    {
        ArgumentNullException.ThrowIfNull(planned);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(gearsetItemIds);
        ArgumentNullException.ThrowIfNull(keepItemIds);
        var runItems = Materials(planned, recipesByItem);
        runItems.UnionWith(planned.Select(static recipe => recipe.ItemId));
        if (excluded is not null)
            runItems.RemoveWhere(id => excluded(id));
        var keep = Materials(open, recipesByItem);
        keep.UnionWith(gearsetItemIds);
        keep.UnionWith(keepItemIds);
        return RunDiscardPolicy.Select(inventory, before, runItems, keep, discardable);
    }
}

/// <summary>Reads which material a failed market purchase ran out of.</summary>
public static class MarketShortage
{
    /// <summary>
    /// The item a market purchase ran out of (Omni: no listings at all, or the listings ran out
    /// part way, "ListingsExhausted"), read from the failure text; null for any other failure.
    /// </summary>
    public static uint? ShortItem(string? detail)
    {
        if (detail is null
            || !(detail.Contains("ListingsExhausted", StringComparison.Ordinal)
                 || detail.Contains("NoListings", StringComparison.Ordinal)
                 || detail.Contains("NoEligibleListings", StringComparison.Ordinal)))
            return null;
        var match = System.Text.RegularExpressions.Regex.Match(detail, @"ItemId=(\d+)");
        return match.Success && uint.TryParse(match.Groups[1].Value, out var id) && id != 0 ? id : null;
    }
}

public static class CraftingLogPlanner
{
    /// <summary>
    /// The recipes still missing for one job that the player can make now, lowest level first
    /// (cheapest materials first; the run stops at <see cref="CraftingLogOptions.MaxItems"/>).
    /// </summary>
    public static CraftingLogPlan Plan(
        IEnumerable<CraftingLogEntry> entries,
        uint classJobId,
        int jobLevel,
        CraftingLogOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        options ??= new CraftingLogOptions();
        var todo = new List<CraftingLogEntry>();
        var skipped = new List<(CraftingLogEntry, string)>();
        foreach (var entry in entries.Where(entry => entry.ClassJobId == classJobId && !entry.Completed))
        {
            string? reason = entry switch
            {
                { Level: var level } when level > jobLevel => $"需要 {level} 级",
                { NeedsSpecialCondition: true } => "需要特殊道具或状态",
                // A collectable synthesis does not mark the recipe complete (seen in game
                // 2026-11-22), so crafting it for the log only costs materials.
                { Collectable: true } => "收藏品配方不记入笔记",
                { Specialist: true } when !options.IsSpecialist => "需要专家",
                { Expert: true } when !options.IncludeExpert => "高难度配方",
                { SecretBookId: > 0 } when !options.IncludeMasterBooks => "秘籍配方",
                { SecretBookId: > 0, BookUnlocked: false } => "秘籍没读",
                { QuestDone: false } => "任务没完成",
                _ => null,
            };
            if (reason is null)
                todo.Add(entry);
            else
                skipped.Add((entry, reason));
        }

        var ordered = todo
            .OrderBy(static entry => entry.Level)
            .ThenBy(static entry => entry.Stars)
            .ThenBy(static entry => entry.RecipeId)
            .Take(Math.Max(0, options.MaxItems))
            .ToArray();
        return new CraftingLogPlan(ordered, skipped);
    }
}
