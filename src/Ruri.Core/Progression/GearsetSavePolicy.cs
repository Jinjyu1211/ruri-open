using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Catalog;

namespace Ruri.Core.Progression;

/// <summary>One gear piece: base item id and quality (0 = empty slot).</summary>
public readonly record struct GearPiece(uint ItemId, bool Hq)
{
    public const uint HqOffset = 1_000_000;

    /// <summary>Saved gear set ids carry +1,000,000 for HQ.</summary>
    public static GearPiece FromGearset(uint rawItemId)
        => new(rawItemId % HqOffset, rawItemId / HqOffset == 1);
}

/// <summary>A piece ruri itself put on: what the slot held before and what it holds now.</summary>
public sealed record GearReplacement(int Slot, GearPiece Before, GearPiece After);

/// <summary>A copy of an item in the bag or the armoury chest.</summary>
public readonly record struct GearCopy(int Container, int Slot, bool Hq, int MateriaCount);

/// <summary>A saved gear set as seen by the set picker.</summary>
public readonly record struct GearsetCandidate(int Id, int Score, int ItemLevel, bool Missing);

/// <summary>
/// Guards around the player's saved gear sets: saving replaces every slot of the set with what is
/// worn, so it is only allowed when the rest of the set is exactly what the player saved.
/// </summary>
public static class GearsetSavePolicy
{
    public const int SlotCount = 14;
    private const int MainHand = 0;
    private const int Waist = 5;
    private const int FirstRing = 11;
    private const int SecondRing = 12;

    /// <summary>Equipment index of a slot (the order of the worn container and of a gear set), -1 when unknown.</summary>
    public static int SlotIndex(GearSlot slot, int ringIndex) => slot switch
    {
        GearSlot.MainHand => 0,
        GearSlot.OffHand => 1,
        GearSlot.Head => 2,
        GearSlot.Body => 3,
        GearSlot.Hands => 4,
        GearSlot.Legs => 6,
        GearSlot.Feet => 7,
        GearSlot.Ears => 8,
        GearSlot.Neck => 9,
        GearSlot.Wrists => 10,
        GearSlot.Ring => ringIndex == 0 ? FirstRing : SecondRing,
        _ => -1,
    };

    /// <summary>
    /// The first slot that must not be saved over, or null when saving is safe (-1: unreadable).
    /// Without <paramref name="replaced"/> only the main hand may differ from the set (a tool swap);
    /// with it exactly those pieces may differ, and only when the set still held the old piece.
    /// A slot that is empty in the set but worn counts as a difference. The two rings may be
    /// swapped, but both have to be there.
    /// </summary>
    public static int? Conflict(IReadOnlyList<GearPiece> saved, IReadOnlyList<GearPiece> worn, IReadOnlyCollection<GearReplacement>? replaced = null)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(worn);
        if (saved.Count < SlotCount || worn.Count < SlotCount)
            return -1;
        GearPiece Undone(int slot)
            => replaced?.FirstOrDefault(r => r.Slot == slot) is { } change && worn[slot] == change.After ? change.Before : worn[slot];

        for (var slot = replaced is null ? MainHand + 1 : MainHand; slot < SlotCount; slot++)
        {
            if (slot is Waist or FirstRing or SecondRing)
                continue;
            if (saved[slot] != worn[slot] && saved[slot] != Undone(slot))
                return slot;
        }

        return SamePair(saved[FirstRing], saved[SecondRing], worn[FirstRing], worn[SecondRing])
               || SamePair(saved[FirstRing], saved[SecondRing], Undone(FirstRing), Undone(SecondRing))
            ? null
            : FirstRing;
    }

    private static bool SamePair(GearPiece a, GearPiece b, GearPiece x, GearPiece y) => (a == x && b == y) || (a == y && b == x);

    /// <summary>The changes between two reads of the worn gear, limited to the slots ruri changed itself.</summary>
    public static IReadOnlyList<GearReplacement> Replacements(
        IReadOnlyList<EquippedPiece> before, IReadOnlyList<EquippedPiece> after, IReadOnlySet<int> changedSlots)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(changedSlots);
        var old = BySlot(before);
        var now = BySlot(after);
        return changedSlots.Where(slot => old.ContainsKey(slot) && now.ContainsKey(slot))
            .Order()
            .Select(slot => new GearReplacement(slot, old[slot], now[slot]))
            .ToArray();
    }

    private static Dictionary<int, GearPiece> BySlot(IReadOnlyList<EquippedPiece> pieces)
    {
        var result = new Dictionary<int, GearPiece>();
        var rings = 0;
        foreach (var piece in pieces)
        {
            var slot = SlotIndex(piece.Slot, piece.Slot == GearSlot.Ring ? rings++ : 0);
            if (slot >= 0)
                result[slot] = new GearPiece(piece.ItemId, piece.Hq);
        }

        return result;
    }

    /// <summary>The copy to wear: HQ first, then the one with most materia, then the first found.</summary>
    public static GearCopy? BestCopy(IEnumerable<GearCopy> copies)
    {
        ArgumentNullException.ThrowIfNull(copies);
        return copies.OrderByDescending(static c => c.Hq).ThenByDescending(static c => c.MateriaCount)
            .Select(static c => (GearCopy?)c).FirstOrDefault();
    }

    /// <summary>The job's best set: the best one with its main hand, else the best one without it (Id -1: none).</summary>
    public static GearsetCandidate BestSet(IEnumerable<GearsetCandidate> sets)
    {
        ArgumentNullException.ThrowIfNull(sets);
        return sets.OrderBy(static s => s.Missing).ThenByDescending(static s => s.Score)
            .DefaultIfEmpty(new GearsetCandidate(-1, 0, 0, true)).First();
    }
}
