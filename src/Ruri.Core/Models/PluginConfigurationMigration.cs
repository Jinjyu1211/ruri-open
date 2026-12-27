using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Market;

namespace Ruri.Core.Models;

public static class PluginConfigurationMigration
{
    public static bool Apply(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var changed = DeduplicateJobLists(configuration);

        if (configuration.Version < 3)
        {
            configuration.UseConsumables = true;
            configuration.Version = 3;
            changed = true;
        }

        if (configuration.Version < 4)
        {
            configuration.MarketPurchaseScope = MarketPurchaseScope.SameDataCenter;
            configuration.Version = 4;
            changed = true;
        }

        // A hand-edited or truncated config can carry null for these objects.
        if (configuration.CraftFood is null)
        {
            configuration.CraftFood = new();
            changed = true;
        }

        if (configuration.CraftMedicine is null)
        {
            configuration.CraftMedicine = new();
            changed = true;
        }

        changed |= configuration.RepairQuestSettings();
        changed |= configuration.RepairRepriceSettings();

        return changed;
    }

    /// <summary>
    /// Until 2026-11-23 the config loader put the saved entries of a list behind its default entries,
    /// so lists with defaults grew on every load (defaults, saved, saved ...). Takes the defaults in
    /// front away again (what follows is what the player saved) and then the copies, keeping the
    /// first one. A list without copies is left alone.
    /// </summary>
    public static bool DeduplicateJobLists(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var defaults = new PluginConfiguration();
        var changed = false;
        foreach (var property in typeof(PluginConfiguration).GetProperties())
        {
            if (property.PropertyType == typeof(List<uint>) && property.GetValue(configuration) is List<uint> list)
                changed |= RemoveAppended(list, (List<uint>?)property.GetValue(defaults) ?? []);
        }

        return changed;
    }

    private static bool RemoveAppended(List<uint> list, List<uint> defaults)
    {
        var before = list.Count;
        while (defaults.Count > 0 && list.Count > defaults.Count
               && list.Distinct().Count() < list.Count
               && list.Take(defaults.Count).SequenceEqual(defaults))
            list.RemoveRange(0, defaults.Count);
        var seen = new HashSet<uint>();
        list.RemoveAll(id => !seen.Add(id));
        return list.Count != before;
    }
}
