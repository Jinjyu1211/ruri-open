using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Models;

public enum ProductionHistoryEventType
{
    Purchase,
    Craft,
    Sale,
    Trade,
    Gather,
}

public enum ProductionHistoryQuality
{
    Nq,
    Hq,
    Collectable,
}

/// <summary>One confirmed production-related inventory event.</summary>
public sealed record ProductionHistoryEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid? OperationId { get; init; }
    public ProductionHistoryEventType EventType { get; init; }
    public uint ItemId { get; init; }
    public string ItemName { get; init; } = string.Empty;
    public int Quantity { get; init; }
    public ProductionHistoryQuality Quality { get; init; } = ProductionHistoryQuality.Nq;
    public long? GilCost { get; init; }
    public string? WorldName { get; init; }
    public string? TradePartner { get; init; }
    public DateTimeOffset OccurredAtUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Measured wall time of the work that produced this event (crafts, gathering), if known.</summary>
    public double? DurationSeconds { get; init; }

    /// <summary>Recipe of a craft event (0 when not a craft).</summary>
    public uint RecipeId { get; init; }

    /// <summary>What <see cref="DurationSeconds"/> covers: syntheses for a craft, items gathered for a gather (0 = unknown).</summary>
    public int Operations { get; init; }

    /// <summary>The craft was a quick synthesis.</summary>
    public bool QuickSynth { get; init; }
}

/// <summary>Projects durable raw events into rows suitable for the history table.</summary>
public static class ProductionHistoryDisplay
{
    public static IReadOnlyList<ProductionHistoryEntry> Aggregate(
        IEnumerable<ProductionHistoryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        return entries
            .GroupBy(entry => new DisplayKey(
                IsOperation: entry.OperationId.HasValue,
                Identity: entry.OperationId ?? entry.Id,
                entry.EventType,
                entry.ItemId,
                entry.Quality,
                entry.WorldName,
                entry.TradePartner))
            .Select(group =>
            {
                var latest = group.MaxBy(entry => entry.OccurredAtUtc)!;
                var quantity = group.Sum(entry => (long)entry.Quantity);
                var knownGil = group.Where(entry => entry.GilCost.HasValue)
                    .Select(entry => (decimal)entry.GilCost!.Value)
                    .ToArray();
                var durations = group.Where(static entry => entry.DurationSeconds is > 0)
                    .Select(static entry => entry.DurationSeconds!.Value)
                    .ToArray();
                return latest with
                {
                    Quantity = (int)Math.Min(quantity, int.MaxValue),
                    GilCost = knownGil.Length == 0
                        ? null
                        : (long)Math.Clamp(knownGil.Sum(), long.MinValue, long.MaxValue),
                    DurationSeconds = durations.Length == 0 ? null : durations.Sum(),
                };
            })
            .OrderByDescending(entry => entry.OccurredAtUtc)
            .ToArray();
    }

    private readonly record struct DisplayKey(
        bool IsOperation,
        Guid Identity,
        ProductionHistoryEventType EventType,
        uint ItemId,
        ProductionHistoryQuality Quality,
        string? WorldName,
        string? TradePartner);
}

public sealed record ProductionHistoryQuery(
    ProductionHistoryEventType? EventType = null,
    int? Limit = null);

public interface IProductionHistoryStore
{
    IReadOnlyList<ProductionHistoryEntry> Query(ProductionHistoryQuery? query = null);
    long TotalKnownGilCost(ProductionHistoryQuery? query = null);
    void Append(ProductionHistoryEntry entry);
    void Clear();
}
