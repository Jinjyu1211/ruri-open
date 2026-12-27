using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Models;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Pure decisions for the native materia-extraction UI.  Keeping this separate from the
/// Dalamud adapter makes the destructive UI path small and regression-testable.
/// </summary>
public static class MateriaExtractionPolicy
{
    public const ushort FullySpiritbonded = 10_000;

    public static bool IsExtractableEquippedItem(uint itemId, ushort spiritbond)
        => itemId != 0 && spiritbond >= FullySpiritbonded;

    /// <summary>
    /// Whether the between-craft maintenance hook should open the native window: the feature
    /// is unlocked, the bag has a free slot for the materia, and some gear is fully spiritbonded.
    /// </summary>
    public static bool ShouldExtract(MateriaExtractionStatusSnapshot status)
        => status.IsUnlocked && status.FreeInventorySlots > 0 && status.Candidates.Count > 0;

    /// <summary>Upper bound on native categories walked through with the "next" arrow.</summary>
    public const int MaxCategories = 16;

    /// <summary>
    /// Bound on extraction rounds: every round must extract one item or step the native
    /// category, so anything past that plus a few retries means the observation is stuck.
    /// </summary>
    public static int MaxIterations(int initialCandidates)
        => Math.Max(0, initialCandidates) * 2 + MaxCategories + 8;

    /// <summary>
    /// Containers the native Materialize window can list: equipped gear (category 0) and the
    /// armoury chest (one category per slot group).  Gear in the main bags never shows up there.
    /// </summary>
    public static bool IsReachable(MateriaExtractionCandidate candidate)
        => IsListedContainer(candidate.Container);

    public static bool IsListedContainer(string container)
        => string.Equals(container, "EquippedItems", StringComparison.Ordinal)
           || container.StartsWith("Armory", StringComparison.Ordinal);

    /// <summary>
    /// The native row to click: the first row of the displayed list whose item is fully
    /// spiritbonded (and, for a targeted extraction, is that exact item).  The native list
    /// keeps every item of the category, including ones at 0% right after extraction, so
    /// clicking a fixed row would hit a non-full item ("精炼度未达") once the full ones run out.
    /// </summary>
    public static int FindReadyRow(IReadOnlyList<MaterializeListRow> rows, MateriaExtractionCandidate? target)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (!IsExtractableEquippedItem(row.ItemId, row.Spiritbond))
                continue;
            if (target is not null && !row.Is(target))
                continue;
            return i;
        }
        return -1;
    }

    /// <summary>
    /// Next step of the extraction loop given what the native window shows right now.
    /// <paramref name="visitedWithoutReady"/> holds the categories already shown since the
    /// last extraction that had no ready row; once the "next" arrow cycles back to one of
    /// them every category has been seen and the remaining candidates are not listed.
    /// </summary>
    public static MateriaExtractionStep NextStep(
        int displayedCategory,
        IReadOnlyList<MaterializeListRow> rows,
        IReadOnlyList<MateriaExtractionCandidate> candidates,
        MateriaExtractionCandidate? target,
        IReadOnlyCollection<int> visitedWithoutReady)
    {
        var remaining = 0;
        foreach (var candidate in candidates)
        {
            if (target is not null && !SameSlot(candidate, target))
                continue;
            if (IsReachable(candidate))
                remaining++;
        }
        if (remaining == 0)
            return MateriaExtractionStep.Done();

        var row = FindReadyRow(rows, target);
        if (row >= 0)
            return MateriaExtractionStep.Extract(row, rows[row]);

        // A candidate of the displayed page that the list does not show ready yet (the list
        // lags the inventory for a few frames after an extraction): wait, never click a row
        // that is not at 100%.
        foreach (var candidate in candidates)
        {
            if (target is not null && !SameSlot(candidate, target))
                continue;
            foreach (var current in rows)
            {
                if (current.Is(candidate))
                    return MateriaExtractionStep.WaitForList();
            }
        }

        if (visitedWithoutReady.Contains(displayedCategory) || visitedWithoutReady.Count >= MaxCategories)
            return MateriaExtractionStep.Done();
        return MateriaExtractionStep.NextCategory();
    }

    /// <summary>
    /// Whether one extraction has finished: the extracted item is no longer fully spiritbonded,
    /// the extraction dialog/animation is over, and the native list no longer shows it ready.
    /// </summary>
    public static bool IsSettled(bool targetStillCandidate, bool targetRowStillReady, bool dialogOpen, bool occupied)
        => !targetStillCandidate && !targetRowStillReady && !dialogOpen && !occupied;

    public static MateriaExtractionAction SelectAction(
        bool menuOpen,
        bool confirmationDialogOpen,
        bool occupied,
        int readyCount)
    {
        if (readyCount <= 0)
            return menuOpen ? MateriaExtractionAction.CloseMenu : MateriaExtractionAction.Complete;
        if (!menuOpen)
            return MateriaExtractionAction.OpenMenu;
        if (occupied)
            return MateriaExtractionAction.Wait;
        if (confirmationDialogOpen)
            return MateriaExtractionAction.ConfirmExtraction;
        return MateriaExtractionAction.TriggerTopRow;
    }

    public static bool SameSlot(MateriaExtractionCandidate a, MateriaExtractionCandidate b)
        => a.Slot == b.Slot && a.ItemId == b.ItemId && string.Equals(a.Container, b.Container, StringComparison.Ordinal);
}

/// <summary>One row of the native Materialize list, in display order.</summary>
public sealed record MaterializeListRow(string Container, short Slot, uint ItemId, ushort Spiritbond)
{
    public bool Is(MateriaExtractionCandidate candidate)
        => Slot == candidate.Slot
           && ItemId == candidate.ItemId
           && string.Equals(Container, candidate.Container, StringComparison.Ordinal);
}

public enum MateriaExtractionStepKind
{
    Done,
    Extract,
    NextCategory,
    WaitForList,
}

public readonly record struct MateriaExtractionStep(MateriaExtractionStepKind Kind, int Value, MaterializeListRow? Row)
{
    public static MateriaExtractionStep Done() => new(MateriaExtractionStepKind.Done, -1, null);
    public static MateriaExtractionStep Extract(int row, MaterializeListRow item) => new(MateriaExtractionStepKind.Extract, row, item);
    public static MateriaExtractionStep NextCategory() => new(MateriaExtractionStepKind.NextCategory, -1, null);
    public static MateriaExtractionStep WaitForList() => new(MateriaExtractionStepKind.WaitForList, -1, null);
}

public enum MateriaExtractionAction
{
    Complete,
    OpenMenu,
    ConfirmExtraction,
    Wait,
    TriggerTopRow,
    CloseMenu,
}
