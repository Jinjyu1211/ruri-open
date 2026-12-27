using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Interfaces;

namespace Ruri.Core.Catalog;

/// <summary>
/// Pure search policy shared by catalog adapters. Name searches only expose items
/// that the order engine can dispatch; exact numeric lookups remain unrestricted.
/// </summary>
public static class ItemCatalogSearch
{
    private const int MaximumResults = 100;

    public static IReadOnlyList<ItemCatalogEntry> Search(
        IEnumerable<ItemCatalogEntry> entries,
        string? query,
        int limit = 50)
    {
        ArgumentNullException.ThrowIfNull(entries);

        if (limit <= 0 || string.IsNullOrWhiteSpace(query))
            return Array.Empty<ItemCatalogEntry>();

        var trimmedQuery = query.Trim();
        if (uint.TryParse(trimmedQuery, out var itemId))
        {
            var exactId = entries.FirstOrDefault(entry => entry.ItemId == itemId);
            return exactId is null ? Array.Empty<ItemCatalogEntry>() : [exactId];
        }

        return entries
            .Where(static entry => entry.HasAutomatedSource)
            .Select(entry => CreateMatch(entry, trimmedQuery))
            .Where(static match => match is not null)
            .Select(static match => match!.Value)
            .OrderBy(static match => match.Kind)
            .ThenBy(static match => match.MatchIndex)
            .ThenBy(static match => match.ExtraLength)
            .ThenBy(static match => match.Entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static match => match.Entry.ItemId)
            .Take(Math.Min(limit, MaximumResults))
            .Select(static match => match.Entry)
            .ToArray();
    }

    private static SearchMatch? CreateMatch(ItemCatalogEntry entry, string query)
    {
        var matchIndex = entry.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (matchIndex < 0)
            return null;

        var kind = entry.Name.Equals(query, StringComparison.OrdinalIgnoreCase)
            ? MatchKind.Exact
            : matchIndex == 0
                ? MatchKind.Prefix
                : MatchKind.Substring;

        return new SearchMatch(entry, kind, matchIndex, entry.Name.Length - query.Length);
    }

    private enum MatchKind
    {
        Exact,
        Prefix,
        Substring,
    }

    private readonly record struct SearchMatch(
        ItemCatalogEntry Entry,
        MatchKind Kind,
        int MatchIndex,
        int ExtraLength);
}
