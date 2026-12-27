using System.Collections.Generic;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using ActionRow = Lumina.Excel.Sheets.Action;
using Ruri.Gathering.Data;

namespace Ruri.Gathering.Runtime;

/// <summary>
/// Botanist/miner action ids for each <see cref="GatherSkill"/>. Ids are the client's Action
/// rows; level requirement and GP cost are read from the same rows at load, and a skill whose
/// row is missing or empty is treated as unavailable rather than guessed.
/// </summary>
internal sealed class SkillBook
{
    public const uint ProspectStatus        = 225; // Prospect (miner)
    public const uint TriangulateStatus     = 217; // Triangulate (botanist)
    public const uint TruthMountainsStatus  = 222;
    public const uint TruthForestsStatus    = 221;
    public const uint YieldBuffStatus       = 219; // King's Yield / Blessed Harvest
    public const uint BountifulBuffStatus   = 1286;
    public const uint ScrutinyStatus        = 757;
    public const uint CollectorsStandard    = 2418;
    public const uint CollectorsHighStandard = 3911;

    private static readonly Dictionary<GatherSkill, (uint Botanist, uint Miner)> Ids = new()
    {
        [GatherSkill.KingsYield1]     = (222, 239),
        [GatherSkill.KingsYield2]     = (224, 241),
        [GatherSkill.BountifulYield2] = (273, 272),
        [GatherSkill.SolidReason]     = (215, 232),
        [GatherSkill.WiseToTheWorld]  = (26522, 26521),
        [GatherSkill.TwelvesBounty]   = (282, 280),
        [GatherSkill.GivingLand]      = (4590, 4589),
        [GatherSkill.Luck]            = (4095, 4081),
        [GatherSkill.Collect]         = (815, 240),
        [GatherSkill.Scour]           = (22186, 22182),
        [GatherSkill.Brazen]          = (22187, 22183),
        [GatherSkill.Meticulous]      = (22188, 22184),
        [GatherSkill.Scrutiny]        = (22189, 22185),
    };

    /// <summary>Area-reveal and node-type revealing buffs, per job.</summary>
    public static readonly (uint Botanist, uint Miner) Prospect = (210, 227);
    public static readonly (uint Botanist, uint Miner) Truth    = (221, 238);

    private readonly Dictionary<(GatherSkill, GatherJob), (uint Id, int Level, int Cost)> _skills = [];

    public SkillBook(IDataManager data)
    {
        var actions = data.GetExcelSheet<ActionRow>();
        var jobs    = data.GetExcelSheet<ClassJob>();
        MinerLevelIndex    = jobs.TryGetRow((uint)GatherJob.Miner, out var minerJob) ? minerJob.ExpArrayIndex : -1;
        BotanistLevelIndex = jobs.TryGetRow((uint)GatherJob.Botanist, out var botanistJob) ? botanistJob.ExpArrayIndex : -1;
        foreach (var (skill, (botanist, miner)) in Ids)
        {
            Add(skill, GatherJob.Botanist, botanist);
            Add(skill, GatherJob.Miner, miner);
        }

        void Add(GatherSkill skill, GatherJob job, uint id)
        {
            if (actions.TryGetRow(id, out var row) && !row.Name.IsEmpty)
                _skills[(skill, job)] = (id, row.ClassJobLevel, row.PrimaryCostValue);
        }
    }

    public int MissingCount => Ids.Count * 2 - _skills.Count;

    /// <summary>Index into the player's class/job level array for each gathering job.</summary>
    public int MinerLevelIndex    { get; }
    public int BotanistLevelIndex { get; }

    public bool TryGet(GatherSkill skill, GatherJob job, out uint actionId, out int level, out int cost)
    {
        if (_skills.TryGetValue((skill, job), out var entry))
        {
            (actionId, level, cost) = entry;
            return true;
        }

        actionId = 0;
        level    = int.MaxValue;
        cost     = int.MaxValue;
        return false;
    }

    public static uint For((uint Botanist, uint Miner) pair, GatherJob job)
        => job == GatherJob.Botanist ? pair.Botanist : pair.Miner;
}
