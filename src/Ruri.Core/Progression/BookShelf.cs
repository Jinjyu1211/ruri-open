using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Progression;

public enum BookKind
{
    /// <summary>传承录: legendary nodes and fish.</summary>
    Folklore,

    /// <summary>秘籍: master recipe books.</summary>
    MasterRecipe,
}

/// <summary>A 传承录 or 秘籍 and where the player stands with it.</summary>
/// <param name="Key">Unique over both kinds ("F12" / "M34").</param>
/// <param name="UnlockId">What the game keeps as read: the tome id, or the SecretRecipeBook row.</param>
/// <param name="JobId">The job it is for; 0 when unknown.</param>
/// <param name="CostItemId">Scrip (or other currency) item it is bought with; 0 when no exchange sells it.</param>
public sealed record BookEntry(
    string Key,
    BookKind Kind,
    uint UnlockId,
    uint ItemId,
    string Name,
    uint JobId,
    bool Read,
    bool InBag,
    uint CostItemId,
    string CostName,
    int Cost)
{
    public bool Buyable => CostItemId != 0 && Cost > 0;
}

/// <summary>What getting a set of books takes.</summary>
public sealed record BookPlan(
    IReadOnlyList<BookEntry> Books,
    IReadOnlyList<(uint CostItemId, string CostName, int Needed, int Have)> Costs,
    IReadOnlyList<BookEntry> NotSold)
{
    /// <summary>Currencies with less than the books cost.</summary>
    public IEnumerable<(uint CostItemId, string CostName, int Needed, int Have)> Short => Costs.Where(static c => c.Have < c.Needed);
}

public static class BookShelf
{
    /// <summary>The selected books still to be read, with what they cost (books already in the bag cost nothing).</summary>
    public static BookPlan Plan(IEnumerable<BookEntry> selected, Func<uint, int> balance)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(balance);
        var todo = selected.Where(static b => !b.Read).DistinctBy(static b => b.Key).ToList();
        var notSold = todo.Where(static b => !b.InBag && !b.Buyable).ToList();
        var costs = todo.Where(static b => !b.InBag && b.Buyable)
            .GroupBy(static b => (b.CostItemId, b.CostName))
            .Select(g => (g.Key.CostItemId, g.Key.CostName, g.Sum(static b => b.Cost), balance(g.Key.CostItemId)))
            .OrderBy(static c => c.CostItemId)
            .ToList();
        return new BookPlan(todo.Where(b => !notSold.Contains(b)).ToList(), costs, notSold);
    }

    /// <summary>Scrips to earn so the books can be bought: to the need, never past the cap.</summary>
    public static int ScripTarget(int needed, int have)
        => Math.Clamp(needed, 0, ScripIds.Cap) > have ? Math.Clamp(needed, 0, ScripIds.Cap) : 0;

    /// <summary>A job whose collectables pay the scrip: crafter scrips by a crafter, gatherer scrips by a gatherer.</summary>
    public static uint EarningJob(uint scripItemId, uint crafter, uint gatherer) => scripItemId switch
    {
        ScripIds.PurpleCrafter or ScripIds.OrangeCrafter => crafter,
        ScripIds.PurpleGatherer or ScripIds.OrangeGatherer => gatherer,
        _ => 0,
    };
}
