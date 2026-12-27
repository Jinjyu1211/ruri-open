using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Models;

/// <summary>Where a listing line's items are taken from.</summary>
public static class RetainerListingSource
{
    /// <summary><see cref="RetainerListingLine.RetainerId"/> value for the player's own bags.</summary>
    public const ulong PlayerBags = 0;
}

/// <summary>Quantity of one item / quality held in one place (non-collectable stacks only).</summary>
public readonly record struct ListableItemStack(uint ItemId, bool Hq, int Quantity, bool Marketable);

/// <summary>Last observed inventory of one retainer (captured while that retainer was open).</summary>
public sealed record RetainerInventoryCache(
    ulong RetainerId,
    string RetainerName,
    DateTimeOffset CapturedAtUtc,
    IReadOnlyList<ListableItemStack> Items);

/// <summary>A retainer of the current character as listed by the game.</summary>
public sealed record RetainerSummary(ulong RetainerId, string Name, int MarketItemCount, bool Available)
{
    public int FreeMarketSlots => Available
        ? Math.Max(0, RetainerListingAllocationPlanner.MaximumMarketSlots - MarketItemCount)
        : 0;
}

/// <summary>Everything the listing picker shows: the player's bags, the retainers and their cached inventories.</summary>
public sealed record ListingInventoryView(
    bool PlayerAvailable,
    string? PlayerUnavailableReason,
    IReadOnlyList<ListableItemStack> PlayerItems,
    bool RetainersKnown,
    IReadOnlyList<RetainerSummary> Retainers,
    IReadOnlyList<RetainerInventoryCache> RetainerInventories)
{
    public static ListingInventoryView Empty { get; } = new(
        false,
        "尚未读取背包。",
        Array.Empty<ListableItemStack>(),
        false,
        Array.Empty<RetainerSummary>(),
        Array.Empty<RetainerInventoryCache>());
}

/// <summary>One row of the listing picker: an item / quality in one source.</summary>
public sealed record ListingCandidate(
    string Key,
    uint ItemId,
    string Name,
    uint IconId,
    bool Hq,
    int Available,
    ulong RetainerId,
    string SourceName,
    bool Marketable);

public enum ListingSourceFilter
{
    All,
    PlayerBags,
    Retainers,
}

/// <summary>
/// Pure logic behind the listing picker: candidate rows from the inventory view, filtering, and turning
/// a selection into listing lines that the listing service can execute.
/// </summary>
public static class RetainerListingSelectionPolicy
{
    public const string PlayerSourceName = "背包";

    public static string KeyOf(uint itemId, bool hq, ulong retainerId) => $"{retainerId}:{itemId}:{(hq ? 1 : 0)}";

    public static IReadOnlyList<ListingCandidate> BuildCandidates(
        ListingInventoryView view,
        Func<uint, (string Name, uint IconId)> describe)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(describe);
        var result = new List<ListingCandidate>();
        if (view.PlayerAvailable)
            Add(result, view.PlayerItems, RetainerListingSource.PlayerBags, PlayerSourceName, describe);
        foreach (var retainer in view.RetainerInventories)
        {
            // Only retainers that still belong to the character are offered.
            var summary = view.Retainers.FirstOrDefault(r => r.RetainerId == retainer.RetainerId);
            if (view.RetainersKnown && summary is null)
                continue;
            Add(result, retainer.Items, retainer.RetainerId, summary?.Name ?? retainer.RetainerName, describe);
        }

        return result
            .OrderByDescending(static c => c.Marketable)
            .ThenBy(static c => c.RetainerId == RetainerListingSource.PlayerBags ? 0 : 1)
            .ThenBy(static c => c.SourceName, StringComparer.Ordinal)
            .ThenBy(static c => c.ItemId)
            .ThenByDescending(static c => c.Hq)
            .ToArray();
    }

    private static void Add(
        List<ListingCandidate> result,
        IReadOnlyList<ListableItemStack> stacks,
        ulong retainerId,
        string sourceName,
        Func<uint, (string Name, uint IconId)> describe)
    {
        foreach (var group in stacks
                     .Where(static s => s.ItemId != 0 && s.Quantity > 0)
                     .GroupBy(static s => (s.ItemId, s.Hq)))
        {
            var (name, icon) = describe(group.Key.ItemId);
            // Copies the market refuses (spiritbonded, crested, glamoured) do not count towards
            // what can be listed; the row is unsellable only when no copy is sellable.
            var sellable = group.Where(static s => s.Marketable).Sum(static s => s.Quantity);
            result.Add(new ListingCandidate(
                KeyOf(group.Key.ItemId, group.Key.Hq, retainerId),
                group.Key.ItemId,
                string.IsNullOrWhiteSpace(name) ? $"物品 {group.Key.ItemId}" : name,
                icon,
                group.Key.Hq,
                sellable > 0 ? sellable : group.Sum(static s => s.Quantity),
                retainerId,
                sourceName,
                sellable > 0));
        }
    }

    public static IReadOnlyList<ListingCandidate> Filter(
        IReadOnlyList<ListingCandidate> candidates,
        string? query,
        ListingSourceFilter source,
        bool marketableOnly)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var text = query?.Trim() ?? string.Empty;
        return candidates.Where(c =>
                (!marketableOnly || c.Marketable)
                && source switch
                {
                    ListingSourceFilter.PlayerBags => c.RetainerId == RetainerListingSource.PlayerBags,
                    ListingSourceFilter.Retainers => c.RetainerId != RetainerListingSource.PlayerBags,
                    _ => true,
                }
                && (text.Length == 0
                    || c.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                    || c.SourceName.Contains(text, StringComparison.OrdinalIgnoreCase)
                    || (uint.TryParse(text, out var id) && c.ItemId == id)))
            .ToArray();
    }

    /// <summary>
    /// Lines for the selected rows. Quantities are clamped to what the source holds; unsellable or
    /// vanished rows are skipped and reported.
    /// </summary>
    public static IReadOnlyList<RetainerListingLine> BuildLines(
        IReadOnlyList<ListingCandidate> candidates,
        IReadOnlyDictionary<string, int> selection,
        out IReadOnlyList<string> skipped)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(selection);
        var byKey = candidates.ToDictionary(static c => c.Key, StringComparer.Ordinal);
        var lines = new List<RetainerListingLine>();
        var notes = new List<string>();
        foreach (var (key, requested) in selection)
        {
            if (requested <= 0)
                continue;
            if (!byKey.TryGetValue(key, out var candidate))
            {
                notes.Add("有选中的物品已不在原来的位置，已跳过。");
                continue;
            }

            if (!candidate.Marketable)
            {
                notes.Add($"{candidate.Name} 不能在市场出售，已跳过。");
                continue;
            }

            var quantity = Math.Min(requested, candidate.Available);
            lines.Add(new RetainerListingLine(candidate.ItemId, candidate.Name, quantity, candidate.Hq, candidate.RetainerId));
        }

        skipped = notes.Distinct().ToArray();
        return lines
            .OrderBy(static l => l.RetainerId)
            .ThenBy(static l => l.ItemId)
            .ThenByDescending(static l => l.Hq)
            .ToArray();
    }

    /// <summary>Free market slots usable for each line group: any retainer for bag items, the holder for retainer items.</summary>
    public static IReadOnlyList<string> CapacityWarnings(
        IReadOnlyList<RetainerListingLine> lines,
        ListingInventoryView view)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(view);
        var warnings = new List<string>();
        if (!view.RetainersKnown)
            return warnings;

        var bagLines = lines.Count(static l => l.RetainerId == RetainerListingSource.PlayerBags);
        var heldByRetainer = lines.Where(static l => l.RetainerId != RetainerListingSource.PlayerBags)
            .GroupBy(static l => l.RetainerId)
            .ToDictionary(static g => g.Key, static g => g.Count());
        foreach (var (retainerId, count) in heldByRetainer)
        {
            var retainer = view.Retainers.FirstOrDefault(r => r.RetainerId == retainerId);
            if (retainer is null)
                warnings.Add("有物品所在的雇员已不存在。");
            else if (!retainer.Available)
                warnings.Add($"雇员 {retainer.Name} 当前不可用（可能正在探险或未签约）。");
            else if (retainer.FreeMarketSlots < count)
                warnings.Add($"雇员 {retainer.Name} 只剩 {retainer.FreeMarketSlots} 个出售栏位，选了 {count} 种他持有的物品。");
        }

        var freeTotal = view.Retainers.Sum(static r => r.FreeMarketSlots)
            - heldByRetainer.Sum(pair => Math.Min(pair.Value, view.Retainers.FirstOrDefault(r => r.RetainerId == pair.Key)?.FreeMarketSlots ?? 0));
        if (bagLines > 0 && freeTotal < bagLines)
            warnings.Add($"所有雇员合计只剩 {Math.Max(0, freeTotal)} 个出售栏位，背包里选了 {bagLines} 种物品。");
        return warnings;
    }
}
