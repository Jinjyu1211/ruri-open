using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Progression;

namespace Ruri.Core.Firmament;

/// <summary>
/// How many copies a 天穹街 run may make and hand in. Copies the player already had are used only
/// in a run with a count (up to that count); a level run hands in nothing but its own copies.
/// </summary>
public static class FirmamentHandIn
{
    /// <summary>The lowest collectability 波特金 takes.</summary>
    public static int LowestThreshold(FirmamentSupplyEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Thresholds.Where(static t => t > 0).DefaultIfEmpty(1).Min();
    }

    /// <summary>
    /// Copies still to make. <paramref name="ready"/>: copies that can be handed in;
    /// <paramref name="mine"/>: those of them this run made.
    /// </summary>
    public static int ToCraft(int quantity, int ready, int mine, bool countRun) => Math.Max(0, quantity - Usable(ready, mine, countRun));

    /// <summary>The most copies to hand in now.</summary>
    public static int Limit(int quantity, int ready, int mine, bool countRun) => Math.Max(0, Math.Min(quantity, Usable(ready, mine, countRun)));

    /// <summary>Copies made by this run that are still there after a craft.</summary>
    public static int MineAfterCraft(int mineBefore, int readyBefore, int readyAfter)
        => Math.Min(readyAfter, mineBefore + Math.Max(0, readyAfter - readyBefore));

    private static int Usable(int ready, int mine, bool countRun) => Math.Max(0, countRun ? ready : Math.Min(mine, ready));

    /// <summary>Items of which more is owned now than before.</summary>
    public static IReadOnlyList<uint> Gained(IEnumerable<BagStack> before, IEnumerable<BagStack> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var old = before.GroupBy(static s => s.ItemId).ToDictionary(static g => g.Key, static g => g.Sum(static s => s.Quantity));
        return after.GroupBy(static s => s.ItemId)
            .Where(g => g.Sum(static s => s.Quantity) > old.GetValueOrDefault(g.Key))
            .Select(static g => g.Key)
            .ToArray();
    }
}
