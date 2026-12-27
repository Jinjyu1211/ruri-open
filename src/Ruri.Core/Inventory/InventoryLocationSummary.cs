using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Inventory;

/// <summary>Formats a read-only item-location diagnostic from game inventory containers.</summary>
public static class InventoryLocationSummary
{
    public static string Format(uint itemId, IEnumerable<InventoryContainerObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);

        var matches = observations
            .Where(observation => observation.Quantity > 0
                && (observation.ItemId == itemId || observation.BaseItemId == itemId))
            .ToArray();
        var exactTotal = matches
            .Where(observation => observation.ItemId == itemId)
            .Sum(observation => observation.Quantity);
        var baseTotal = matches
            .Where(observation => observation.BaseItemId == itemId)
            .Sum(observation => observation.Quantity);

        var detail = matches
            .GroupBy(observation => observation.ContainerName, StringComparer.Ordinal)
            .Select(group => new
            {
                Name = group.Key,
                Exact = group.Where(observation => observation.ItemId == itemId).Sum(observation => observation.Quantity),
                Base = group.Where(observation => observation.BaseItemId == itemId).Sum(observation => observation.Quantity),
            })
            .Select(group => $"{group.Name}：{group.Exact}（按基础物品 {group.Base}）");

        return $"物品 {itemId}：共 {exactTotal}（按基础物品 {baseTotal}）" +
               (matches.Length == 0 ? string.Empty : $"；{string.Join("；", detail)}");
    }
}

public readonly record struct InventoryContainerObservation(
    string ContainerName,
    uint ItemId,
    uint BaseItemId,
    int Quantity);
