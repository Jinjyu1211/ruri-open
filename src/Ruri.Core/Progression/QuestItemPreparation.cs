using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Progression;

/// <summary>How an item can be had without a quest.</summary>
/// <param name="Untradable">Not on the market.</param>
/// <param name="Gatherable">Comes from a gathering node.</param>
/// <param name="Sold">A vendor sells it for something the player can spend.</param>
public readonly record struct ItemSources(bool Untradable, bool Gatherable, bool Sold);

/// <summary>A craft step of a quest path.</summary>
public readonly record struct QuestCraftStep(int Sequence, uint ItemId, int Count);

/// <summary>
/// Which quest items can be made before the quest is accepted. Every trade quest story item, and the
/// 63–70 class quest items, need a material the NPC hands out after the quest is accepted
/// (2026-11-24: preparing those first failed and the quest was skipped); the collectables of
/// the Studium and Wachumeqimeqi deliveries need ordinary materials and are made ahead in one batch.
/// </summary>
public static class QuestItemPreparation
{
    private const int MaxDepth = 8;

    /// <param name="ingredients">Ingredients of the item's recipe, null when it has none.</param>
    public static bool CanMakeNow(uint itemId, Func<uint, IReadOnlyList<uint>?> ingredients, Func<uint, ItemSources> sources)
    {
        ArgumentNullException.ThrowIfNull(ingredients);
        ArgumentNullException.ThrowIfNull(sources);
        return ingredients(itemId) is { Count: > 0 } list && list.All(id => CanGet(id, ingredients, sources, 0));
    }

    /// <summary>Gathered before the quest: only what ordinary nodes give everyone.</summary>
    public static bool CanGatherNow(uint itemId, Func<uint, ItemSources> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        return sources(itemId) is { Gatherable: true, Untradable: false };
    }

    /// <summary>
    /// What the quest asks for from <paramref name="sequence"/> on (0 = not accepted): the book's turn-ins
    /// and the path's craft steps, without what earlier steps already handed over.
    /// </summary>
    public static IReadOnlyList<ClassQuestTurnIn> Wanted(ClassQuest quest, IReadOnlyCollection<QuestCraftStep> crafts, int sequence)
    {
        ArgumentNullException.ThrowIfNull(quest);
        ArgumentNullException.ThrowIfNull(crafts);
        var wanted = new Dictionary<uint, ClassQuestTurnIn>();
        foreach (var step in crafts.Where(step => step.Sequence >= sequence))
            wanted[step.ItemId] = new ClassQuestTurnIn(step.ItemId, step.Count, false);
        foreach (var turnIn in quest.TurnIns)
        {
            if (!wanted.TryGetValue(turnIn.ItemId, out var known))
            {
                if (crafts.All(step => step.ItemId != turnIn.ItemId))
                    wanted[turnIn.ItemId] = turnIn;
                continue;
            }

            wanted[turnIn.ItemId] = new ClassQuestTurnIn(turnIn.ItemId, Math.Max(known.Count, turnIn.Count), turnIn.Hq);
        }

        return wanted.Values.ToArray();
    }

    private static bool CanGet(uint itemId, Func<uint, IReadOnlyList<uint>?> ingredients, Func<uint, ItemSources> sources, int depth)
    {
        var known = sources(itemId);
        if (!known.Untradable || known.Gatherable || known.Sold)
            return true;
        return depth < MaxDepth && ingredients(itemId) is { Count: > 0 } list
            && list.All(id => CanGet(id, ingredients, sources, depth + 1));
    }

    /// <summary>
    /// The quests a job does next, in order: the open one, then those that open once it is done.
    /// Quests another job's line has to finish first end the list.
    /// </summary>
    public static IReadOnlyList<ClassQuest> Upcoming(
        ClassQuestBook book, uint classJobId, int level, IReadOnlySet<uint> completed, IReadOnlySet<uint> skipped, bool tradeOnly = true)
    {
        ArgumentNullException.ThrowIfNull(book);
        ArgumentNullException.ThrowIfNull(completed);
        ArgumentNullException.ThrowIfNull(skipped);
        var done = completed.ToHashSet();
        var result = new List<ClassQuest>();
        var quests = book.ForJob(classJobId).Where(quest => quest.Level <= level && (quest.IsTrade || !tradeOnly)).ToList();
        while (quests.FirstOrDefault(quest => !done.Contains(quest.QuestId) && !skipped.Contains(quest.QuestId)
                   && quest.PreviousQuestIds.All(done.Contains)) is { } next)
        {
            result.Add(next);
            done.Add(next.QuestId);
        }

        return result;
    }
}
