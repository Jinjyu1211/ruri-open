using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Models;

namespace Ruri.Ui.Policy;

/// <summary>
/// Single-level undo for destructive list edits (删除一行 / 清空). The snapshot keeps the
/// exact item instances in order, so undo restores the list byte-for-byte; it expires
/// after <see cref="Lifetime"/> or when any other edit happens (the caller invalidates).
/// </summary>
internal sealed class UndoBuffer<T>
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(12);

    private List<T>? _snapshot;
    private DateTimeOffset _expiresAt;

    public string Description { get; private set; } = string.Empty;

    public bool CanUndo(DateTimeOffset now) => _snapshot is not null && now < _expiresAt;

    /// <summary>Records the list before a destructive edit.</summary>
    public void Capture(IReadOnlyList<T> before, string description, DateTimeOffset now)
    {
        _snapshot = [.. before];
        Description = description;
        _expiresAt = now + Lifetime;
    }

    /// <summary>Replaces <paramref name="target"/> with the captured snapshot.</summary>
    public bool TryUndo(List<T> target, DateTimeOffset now)
    {
        if (!CanUndo(now) || _snapshot is null)
            return false;
        target.Clear();
        target.AddRange(_snapshot);
        Invalidate();
        return true;
    }

    public void Invalidate()
    {
        _snapshot = null;
        Description = string.Empty;
    }
}

/// <summary>Row reordering guards shared by the order table and preset editor.</summary>
internal static class ListReorderPolicy
{
    public static bool CanMoveUp(int index, int count) => index > 0 && index < count;

    public static bool CanMoveDown(int index, int count) => index >= 0 && index < count - 1;

    /// <summary>Moves one element; returns false (no change) for out-of-range requests.</summary>
    public static bool Move<T>(List<T> list, int from, int to)
    {
        if (from < 0 || from >= list.Count || to < 0 || to >= list.Count || from == to)
            return false;
        var item = list[from];
        list.RemoveAt(from);
        list.Insert(to, item);
        return true;
    }
}

/// <summary>How a preset's orders enter the current batch.</summary>
internal enum PresetLoadMode
{
    Replace,
    Append,
}

internal static class PresetLoadPolicy
{
    /// <summary>Loading over an existing, non-empty plan must ask first (it used to wipe it silently).</summary>
    public static bool NeedsConfirmation(int currentOrderCount) => currentOrderCount > 0;
}

/// <summary>Text filter for the production history table.</summary>
internal static class HistoryFilterPolicy
{
    public static bool Matches(ProductionHistoryEntry entry, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;
        var q = query.Trim();
        return Contains(entry.ItemName, q)
            || Contains(entry.TradePartner, q)
            || Contains(entry.WorldName, q)
            || entry.ItemId.ToString().Contains(q, StringComparison.Ordinal);
    }

    public static IReadOnlyList<ProductionHistoryEntry> Filter(IReadOnlyList<ProductionHistoryEntry> entries, string query)
        => string.IsNullOrWhiteSpace(query) ? entries : entries.Where(entry => Matches(entry, query)).ToArray();

    private static bool Contains(string? value, string query)
        => !string.IsNullOrEmpty(value) && value.Contains(query, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Totals for the purchase confirmation dialog.</summary>
internal static class PurchaseSummaryPolicy
{
    public readonly record struct Totals(int ItemCount, long Units, long BudgetUpperBound, int UnboundedCount, int HqCount);

    /// <summary>
    /// Sums quantities and the worst-case spend (quantity × per-unit cap) of capped lines.
    /// Lines without a cap (price 0) are counted separately so the UI never presents a
    /// partial sum as the full budget.
    /// </summary>
    public static Totals Summarize(IReadOnlyList<PurchaseConfirmationItem> items)
    {
        long units = 0;
        long budget = 0;
        var unbounded = 0;
        var hq = 0;
        foreach (var item in items)
        {
            units += Math.Max(0, item.Quantity);
            if (item.RequireHq)
                hq++;
            if (item.MaxUnitPrice > 0)
                budget += (long)Math.Max(0, item.Quantity) * item.MaxUnitPrice;
            else
                unbounded++;
        }

        return new Totals(items.Count, units, budget, unbounded, hq);
    }
}
