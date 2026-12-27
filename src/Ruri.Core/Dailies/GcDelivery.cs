using System;
using System.Collections.Generic;

namespace Ruri.Core.Dailies;

/// <summary>One row of the expert delivery list as the window shows it.</summary>
public readonly record struct GcWindowRow(int InventoryType, int Slot, uint ItemId);

/// <summary>Last checks before something is handed in at the personnel officer.</summary>
public static class GcDelivery
{
    /// <summary>Confirmations about the seal cap.</summary>
    public static readonly IReadOnlyList<string> SealCapWarnings = ["上限", "超出", "超过"];

    /// <summary>Confirmations about HQ items ( is the game's HQ mark).</summary>
    public static readonly IReadOnlyList<string> HqWarnings = ["HQ", "ＨＱ", "", "优质", "高品质"];

    /// <summary>Confirmations about melded materia.</summary>
    public static readonly IReadOnlyList<string> MateriaWarnings = ["魔晶石", "镶嵌"];

    /// <summary>
    /// Words that make ruri answer no. HQ is only confirmed when this very hand-in is meant to be HQ
    /// (made HQ by this run, or the player allowed HQ gear), materia only when the player allowed it.
    /// </summary>
    public static string[] RefuseWords(bool hqExpected, bool materiaExpected)
    {
        var words = new List<string>(SealCapWarnings);
        if (!hqExpected)
            words.AddRange(HqWarnings);
        if (!materiaExpected)
            words.AddRange(MateriaWarnings);
        return [.. words];
    }

    /// <summary>True when the HQ copies a daily need hands in can only be ones this run made.</summary>
    public static bool HqMadeByRun(bool preferHq, int hqOwnedBefore) => preferHq && hqOwnedBefore == 0;

    /// <summary>The only window row of the item in that container slot, or -1 (none, or more than one).</summary>
    public static int FindRow(IReadOnlyList<GcWindowRow> rows, int inventoryType, int slot, uint itemId)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var found = -1;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].ItemId == 0 || !SameItem(rows[i].ItemId, itemId) || rows[i].InventoryType != inventoryType || rows[i].Slot != slot)
                continue;
            if (found >= 0)
                return -1;
            found = i;
        }

        return found;
    }

    /// <summary>Why the piece in the slot must not be sent, or null. Checked again in the frame it is sent.</summary>
    public static string? SendProblem(uint expectedItemId, uint itemId, bool hq, int materiaCount, bool allowHq, bool allowMateria)
    {
        if (expectedItemId == 0 || itemId == 0 || !SameItem(itemId, expectedItemId))
            return "格子里的东西变了";
        if (hq && !allowHq)
            return "是优质品";
        if (materiaCount > 0 && !allowMateria)
            return "镶了魔晶石";
        return null;
    }

    /// <summary>Same item, HQ offset ignored.</summary>
    public static bool SameItem(uint a, uint b) => a % 1_000_000 == b % 1_000_000;
}
