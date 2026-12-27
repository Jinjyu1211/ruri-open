using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Leveling;
using Ruri.Core.Progression;

namespace Ruri.Core.Models;

/// <summary>Rotation plugin that fights in quests. Persisted as a number.</summary>
public enum QuestCombatPlugin
{
    /// <summary>The first one that is loaded and can play the current job.</summary>
    Automatic = 0,

    /// <summary>Fights are left to the player.</summary>
    None = 1,
    PromeRotation = 2,
    RotationSolver = 3,
    BossMod = 4,
    Wrath = 5,
    AEAssist = 6,
}

/// <summary>Plugin that plays the solo duties of quests. Persisted as a number.</summary>
public enum QuestSoloDutyPlugin
{
    /// <summary>MasterPlayer when it knows the duty, else BossMod.</summary>
    Automatic = 0,

    /// <summary>Solo duties are left to the player.</summary>
    None = 1,
    MasterPlayer = 2,
    BossMod = 3,
}

// ---- 任务 (quest engine) ----
public sealed partial class PluginConfiguration
{
    /// <summary>Battle job for quests that leave it open; 0 = the highest one with a gear set.</summary>
    public uint QuestCombatJob { get; set; }

    /// <summary>Crafter for quests that leave it open; 0 = the highest one with a gear set.</summary>
    public uint QuestCraftingJob { get; set; }

    /// <summary>Gatherer (16–17) for quests that leave it open; 0 = the highest one with a gear set.</summary>
    public uint QuestGatheringJob { get; set; }

    public bool QuestNeverFly { get; set; }

    public bool QuestSkipCutscenes { get; set; } = true;

    public QuestCombatPlugin QuestCombatPlugin { get; set; } = QuestCombatPlugin.Automatic;

    public QuestSoloDutyPlugin QuestSoloDutyPlugin { get; set; } = QuestSoloDutyPlugin.Automatic;

    /// <summary>GrandCompany row the main scenario joins; 0 = not chosen, the player joins one.</summary>
    public byte QuestGrandCompany { get; set; }

    /// <summary>A quest of the list that does not work out does not end the run.</summary>
    public bool QuestListGoOn { get; set; }

    /// <summary>Quest sheet rows on the run list that are not done, in order.</summary>
    public List<uint> QuestListIds { get; set; } = [];

    /// <summary>Puts quest settings that cannot be used (hand-edited, from another version) back to their defaults.</summary>
    internal bool RepairQuestSettings()
    {
        var before = (QuestCombatJob, QuestCraftingJob, QuestGatheringJob, QuestCombatPlugin, QuestSoloDutyPlugin, QuestGrandCompany);
        if (QuestCombatJob != 0 && LevelingJobs.All.All(job => job.Id != QuestCombatJob))
            QuestCombatJob = 0;
        if (!JobNames.IsCrafter(QuestCraftingJob))
            QuestCraftingJob = 0;
        if (!JobNames.LandGatherers.Contains(QuestGatheringJob))
            QuestGatheringJob = 0;
        if (!Enum.IsDefined(QuestCombatPlugin))
            QuestCombatPlugin = QuestCombatPlugin.Automatic;
        if (!Enum.IsDefined(QuestSoloDutyPlugin))
            QuestSoloDutyPlugin = QuestSoloDutyPlugin.Automatic;
        if (QuestGrandCompany > 3)
            QuestGrandCompany = 0;
        var changed = before != (QuestCombatJob, QuestCraftingJob, QuestGatheringJob, QuestCombatPlugin, QuestSoloDutyPlugin, QuestGrandCompany);
        if (QuestListIds is null)
        {
            QuestListIds = [];
            changed = true;
        }

        return changed;
    }
}
