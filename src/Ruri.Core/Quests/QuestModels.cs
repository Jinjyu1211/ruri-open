using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Core.Quests;

/// <summary>Where a quest NPC stands (from the client Level sheet; position may be zero when unknown).</summary>
public sealed record QuestNpcLocation(uint NpcId, string Name, uint TerritoryId, Vector3 Position)
{
    public bool HasPosition => TerritoryId != 0 && Position != Vector3.Zero;
}

/// <summary>What a repeatable quest needs the player to do between accepting and handing in.</summary>
public enum QuestWorkKind
{
    /// <summary>Make the quest items from the materials the NPC gives (quest-only recipes).</summary>
    Craft,

    /// <summary>Gather the quest items in the quest's marked area (mining / botany).</summary>
    Gather,

    /// <summary>Fish the quest items in the quest's marked area.</summary>
    Fish,

    /// <summary>Both crafting and gathering steps (some Namazu quests).</summary>
    Mixed,

    /// <summary>Talk / emote / battle / plain delivery: ruri does not run these.</summary>
    Unsupported,
}

/// <summary>
/// A quest item to craft with one job's recipe: how many of each material the NPC gave one craft
/// uses (crystals and other bought materials are not listed; the order pipeline sources them).
/// </summary>
public sealed record QuestCraft(uint ItemId, string ItemName, uint RecipeId, uint JobId, IReadOnlyDictionary<uint, int> MaterialsPerCraft, bool CanHq);

/// <summary>
/// A repeatable quest ruri can accept and hand in by itself (allied society dailies, relic tool
/// upgrade quests). Built from the client Quest sheet at runtime.
/// </summary>
public sealed record RepeatableQuest(
    uint QuestId,
    string Name,
    QuestWorkKind Kind,
    QuestNpcLocation? Issuer,
    QuestNpcLocation? Target,
    IReadOnlyList<uint> AllowedJobs,
    IReadOnlyList<QuestCraft> Crafts,
    IReadOnlyList<uint> GatherItemIds,
    IReadOnlyList<uint> ScriptItemIds,
    int RequiredRank = 0,
    uint TribeId = 0)
{
    /// <summary>Gathering quest item per gatherer job (16 采矿 / 17 园艺 / 18 捕鱼), from QST_GATHERING_ITEM_*.</summary>
    public IReadOnlyDictionary<uint, uint> GatherItemByJob { get; init; } = new Dictionary<uint, uint>();

    /// <summary>The quest script has enemies to fight (ENEMY* params): ruri does not run it.</summary>
    public bool HasCombat { get; init; }

    /// <summary>The quest script has objects to interact with (EOBJECT* params).</summary>
    public bool HasObjects { get; init; }

    /// <summary>Event objects of the quest (EOBJECT* params).</summary>
    public IReadOnlyList<uint> ObjectIds { get; init; } = [];

    /// <summary>
    /// What to visit in each sequence (Quest.TodoParams → Level rows): NPCs or event objects with
    /// their position. Sequence 255 is the hand-in.
    /// </summary>
    public IReadOnlyDictionary<int, IReadOnlyList<QuestNpcLocation>> StepTargets { get; init; } = new Dictionary<int, IReadOnlyList<QuestNpcLocation>>();

    /// <summary>Quest-only gathering points (GatheringPoint rows) that give the job's quest item.</summary>
    public IReadOnlyDictionary<uint, IReadOnlyList<uint>> GatherPointsByJob { get; init; } = new Dictionary<uint, IReadOnlyList<uint>>();

    public bool AllowsJob(uint jobId) => AllowedJobs.Count == 0 || AllowedJobs.Contains(jobId);

    /// <summary>The crafts this quest needs when done as <paramref name="jobId"/> (one per quest item).</summary>
    public IReadOnlyList<QuestCraft> CraftsFor(uint jobId)
        => Crafts.Where(c => c.JobId == jobId).GroupBy(static c => c.ItemId).Select(static g => g.First()).ToList();

    /// <summary>Crafter jobs that have a recipe for every quest item.</summary>
    public IReadOnlyList<uint> CraftJobs()
    {
        var items = Crafts.Select(static c => c.ItemId).Distinct().Count();
        return Crafts.GroupBy(static c => c.JobId)
            .Where(g => g.Select(static c => c.ItemId).Distinct().Count() == items && AllowsJob(g.Key))
            .Select(static g => g.Key).OrderBy(static j => j).ToList();
    }
}

/// <summary>Text matching for NPC menus (the quest list shows the quest names, sometimes with decorations).</summary>
public static class QuestMenuText
{
    /// <summary>Strips spaces, the 「」 brackets and private-use icon glyphs the game puts around quest names.</summary>
    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var chars = text.Where(static c => !char.IsWhiteSpace(c) && c is not ('「' or '」' or '『' or '』')
                                           && !(c >= '' && c <= '')).ToArray();
        return new string(chars);
    }

    /// <summary>Index of the menu entry naming the quest, or -1.</summary>
    public static int FindEntry(IReadOnlyList<string> entries, string questName)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var wanted = Normalize(questName);
        if (wanted.Length == 0)
            return -1;
        for (var i = 0; i < entries.Count; i++)
        {
            if (Normalize(entries[i]) == wanted)
                return i;
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = Normalize(entries[i]);
            if (entry.Length > 0 && entry.Contains(wanted, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    /// <summary>
    /// Picks the first offered quest (menu order) that <paramref name="canRun"/> accepts; null when
    /// none of the entries is a quest ruri can run.
    /// </summary>
    public static (int Index, RepeatableQuest Quest)? ChooseOffered(
        IReadOnlyList<string> entries, IEnumerable<RepeatableQuest> candidates, Func<RepeatableQuest, bool> canRun)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(canRun);
        (int Index, RepeatableQuest Quest)? best = null;
        foreach (var quest in candidates)
        {
            if (!canRun(quest))
                continue;
            var index = FindEntry(entries, quest.Name);
            if (index >= 0 && (best is null || index < best.Value.Index))
                best = (index, quest);
        }

        return best;
    }

    /// <summary>How many crafts the given materials in the bag allow (min over materials).</summary>
    public static int CraftsFromMaterials(QuestCraft craft, Func<uint, int> bagCount)
    {
        ArgumentNullException.ThrowIfNull(craft);
        ArgumentNullException.ThrowIfNull(bagCount);
        if (craft.MaterialsPerCraft.Count == 0)
            return 0;
        var crafts = int.MaxValue;
        foreach (var (item, perCraft) in craft.MaterialsPerCraft)
        {
            if (perCraft <= 0)
                continue;
            crafts = Math.Min(crafts, bagCount(item) / perCraft);
        }

        return crafts == int.MaxValue ? 0 : crafts;
    }
}
