using System.Collections.Generic;

namespace Ruri.Core.Interfaces;

/// <summary>
/// Read-only item metadata used by the order editor. Implementations must publish an
/// immutable snapshot so UI searches never race Lumina initialization.
/// </summary>
public interface IItemCatalog
{
    bool IsInitialized { get; }

    ItemCatalogEntry? Find(uint itemId);

    /// <summary>
    /// Searches automatable items by localized name. A numeric query is treated as an
    /// exact item ID lookup and may return an item without an automated source.
    /// </summary>
    IReadOnlyList<ItemCatalogEntry> Search(string query, int limit = 50);
}

public sealed record ItemCatalogEntry(
    uint ItemId,
    string Name,
    uint IconId,
    bool IsCraftable,
    bool IsGatherable,
    bool IsFish,
    bool IsCollectable = false)
{
    public bool HasAutomatedSource => IsCraftable || IsGatherable;
}
