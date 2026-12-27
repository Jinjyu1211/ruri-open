using System;
using System.Collections.Generic;
using Ruri.Quests.Model;

namespace Ruri.Quests;

/// <summary>Turns the English names used in the data into row ids of the current client.</summary>
public interface IQuestNameResolver
{
    /// <summary>Aetheryte row of e.g. "Ultima Thule - Base Omicron"; null = unknown.</summary>
    uint? Aetheryte(string name);

    /// <summary>Aetheryte row of a shard, e.g. "[Ul'dah] Weavers' Guild"; null = unknown.</summary>
    uint? AethernetShard(string name);

    /// <summary>Territory a shard stands in; null = unknown.</summary>
    uint? AethernetTerritory(string name);

    /// <summary>
    /// ClassJob rows of a class name, or of a category ("DoH", "DoW", "DoM"); empty = unknown.
    /// "ConfiguredCombatJob", "ConfiguredCraftingJob", "ConfiguredGatheringJob" and
    /// "QuestStartJob" depend on settings and the quest.
    /// </summary>
    IReadOnlyList<uint> ClassJobs(string name);

    /// <summary>Emote row of a command word, e.g. "soothe"; null = unknown.</summary>
    uint? Emote(string name);

    /// <summary>Action row of e.g. "Heavy Shot"; null = unknown.</summary>
    uint? Action(string name);

    /// <summary>Status row of e.g. "Hidden"; null = unknown.</summary>
    uint? Status(string name);
}

/// <summary>Names that occur in the data.</summary>
public sealed class QuestNameSet
{
    public SortedSet<string> Aetherytes { get; } = new(StringComparer.Ordinal);

    public SortedSet<string> AethernetShards { get; } = new(StringComparer.Ordinal);

    public SortedSet<string> ClassJobs { get; } = new(StringComparer.Ordinal);

    public SortedSet<string> Emotes { get; } = new(StringComparer.Ordinal);

    public SortedSet<string> Actions { get; } = new(StringComparer.Ordinal);

    public SortedSet<string> Statuses { get; } = new(StringComparer.Ordinal);

    internal void Add(QuestStep step)
    {
        AddName(Aetherytes, step.AetheryteShortcut);
        AddName(Aetherytes, step.Aetheryte);
        AddName(AethernetShards, step.AethernetShard);
        AddName(AethernetShards, step.AethernetShortcut?.From);
        AddName(AethernetShards, step.AethernetShortcut?.To);
        AddName(ClassJobs, step.TargetClass);
        ClassJobs.UnionWith(step.RequiredCurrentJob);
        ClassJobs.UnionWith(step.RequiredQuestAcceptedJob);
        AddName(Emotes, step.Emote);
        AddName(Actions, step.Action);
        AddName(Statuses, step.Status);
        Add(step.SkipConditions?.StepIf);
        Add(step.SkipConditions?.AetheryteShortcutIf);
        Add(step.SkipConditions?.AethernetShortcutIf);
    }

    private void Add(QuestSkipCondition? condition)
    {
        AddName(Aetherytes, condition?.AetheryteUnlocked);
        AddName(Aetherytes, condition?.AetheryteLocked);
    }

    private static void AddName(SortedSet<string> set, string? name)
    {
        if (name is not null)
            set.Add(name);
    }
}
