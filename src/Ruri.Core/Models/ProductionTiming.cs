using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Models;

/// <summary>
/// One measured production time from the local history: what was done (craft / quick
/// synthesis per recipe, gather / fish per item), how many units the time covers, and the seconds.
/// </summary>
public readonly record struct ProductionTimingSample(string Kind, uint Id, int Units, double Seconds)
{
    public string Key => ProductionTimingKeys.Of(Kind, Id);
}

/// <summary>Per-unit time of one key (median of the most recent samples).</summary>
public readonly record struct ProductionTimingSummary(double SecondsPerUnit, int Samples);

public static class ProductionTimingKeys
{
    public const string Craft = "craft";
    public const string Quick = "quick";
    public const string Gather = "gather";
    public const string Fish = "fish";

    public static string Of(string kind, uint id) => $"{kind}:{id}";

    public static string ForCraft(uint recipeId, bool quickSynth) => Of(quickSynth ? Quick : Craft, recipeId);

    public static string ForGather(uint itemId, bool fish) => Of(fish ? Fish : Gather, itemId);

    /// <summary>The timing sample of a timed history entry, or null when the entry carries none.</summary>
    public static ProductionTimingSample? FromEntry(ProductionHistoryEntry entry, Func<uint, bool> isFish)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(isFish);
        if (entry.DurationSeconds is not > 0 || entry.ItemId == 0)
            return null;

        switch (entry.EventType)
        {
            case ProductionHistoryEventType.Craft when entry.RecipeId != 0:
                return new ProductionTimingSample(
                    entry.QuickSynth ? Quick : Craft,
                    entry.RecipeId,
                    Math.Max(1, entry.Operations),
                    entry.DurationSeconds.Value);
            case ProductionHistoryEventType.Gather:
                return new ProductionTimingSample(
                    isFish(entry.ItemId) ? Fish : Gather,
                    entry.ItemId,
                    Math.Max(1, entry.Operations > 0 ? entry.Operations : entry.Quantity),
                    entry.DurationSeconds.Value);
            default:
                return null;
        }
    }
}

/// <summary>Per-unit medians of the player's own timed history entries.</summary>
public static class ProductionTimings
{
    /// <summary>Only the newest samples per key count, so the estimate follows gear and rotation changes.</summary>
    public const int MaxSamplesPerKey = 50;

    public static Dictionary<string, ProductionTimingSummary> Summarize(
        IEnumerable<ProductionHistoryEntry> entries,
        IReadOnlySet<string> keys,
        Func<uint, bool> isFish)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(isFish);

        var samples = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        foreach (var entry in entries.OrderByDescending(static entry => entry.OccurredAtUtc))
        {
            if (ProductionTimingKeys.FromEntry(entry, isFish) is not { } sample || !keys.Contains(sample.Key))
                continue;
            if (!samples.TryGetValue(sample.Key, out var perUnit))
                samples[sample.Key] = perUnit = [];
            if (perUnit.Count < MaxSamplesPerKey)
                perUnit.Add(sample.Seconds / sample.Units);
        }

        return samples.ToDictionary(
            static pair => pair.Key,
            static pair => new ProductionTimingSummary(Median(pair.Value), pair.Value.Count),
            StringComparer.Ordinal);
    }

    private static double Median(List<double> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }
}
