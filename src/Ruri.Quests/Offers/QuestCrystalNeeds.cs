using System;
using System.Collections.Generic;
using Ruri.Quests.Model;

namespace Ruri.Quests.Offers;

/// <summary>Crystals a path travels by.</summary>
public static class QuestCrystalNeeds
{
    /// <summary>In step order, without those the path attunes before it uses them.</summary>
    public static IReadOnlyList<uint> Of(IEnumerable<QuestStep> steps, IQuestNameResolver names)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(names);
        var attuned = new HashSet<uint>();
        var needed = new List<uint>();
        void Need(uint? id)
        {
            if (id is { } known && !attuned.Contains(known) && !needed.Contains(known))
                needed.Add(known);
        }

        foreach (var step in steps)
        {
            if (step is { Type: QuestStepType.AttuneAetheryte, Aetheryte: { } aetheryte } && names.Aetheryte(aetheryte) is { } row)
                attuned.Add(row);
            if (step is { Type: QuestStepType.AttuneAethernetShard, AethernetShard: { } shard } && names.AethernetShard(shard) is { } crystal)
                attuned.Add(crystal);
            // A shortcut the data skips while locked is not needed.
            if (step.AetheryteShortcut is { } shortcut && step.SkipConditions?.AetheryteShortcutIf?.AetheryteLocked != shortcut)
                Need(names.Aetheryte(shortcut));
            if (step.AethernetShortcut is { } trip)
            {
                Need(names.AethernetShard(trip.From));
                Need(names.AethernetShard(trip.To));
            }
        }

        return needed;
    }
}
