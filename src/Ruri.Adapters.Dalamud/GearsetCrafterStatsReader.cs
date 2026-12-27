using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;
using Ruri.Core.Catalog;
using Ruri.Core.Crafting;
using Ruri.Core.Models;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Sums the stats of each crafting job's best saved gear set, so the plan check has an
/// estimate for jobs the player has not switched to yet. Read-only; must run on the framework
/// thread (gear set module and player state are game memory).
/// </summary>
public static class GearsetCrafterStatsReader
{
    private const uint HqOffset = 1_000_000;

    public static IReadOnlyList<CrafterStatsSnapshot> ReadEstimates(
        ulong characterId,
        IDataManager dataManager,
        ICrafterGearCatalog gear,
        DateTimeOffset nowUtc)
    {
        var result = new List<CrafterStatsSnapshot>();
        if (characterId == 0 || !gear.IsInitialized)
            return result;
        var materiaSheet = dataManager.GetExcelSheet<Materia>();
        unsafe
        {
            var module = RaptureGearsetModule.Instance();
            var player = PlayerState.Instance();
            if (module == null || player == null)
                return result;

            for (uint job = 8; job <= 15; job++)
            {
                var (id, _, _, missing) = GearsetSelector.FindBest(job);
                if (id < 0 || missing)
                    continue;
                var entry = module->GetGearset(id);
                if (entry == null)
                    continue;
                var level = player->GetClassJobLevel((int)job, false);
                var pieces = new List<GearsetPiece>();
                foreach (var item in entry->Items)
                {
                    if (item.ItemId == 0)
                        continue;
                    var hq = item.ItemId > HqOffset;
                    var itemId = hq ? item.ItemId - HqOffset : item.ItemId;
                    var materia = new List<(uint, int)>();
                    for (var slot = 0; slot < item.Materia.Length && slot < item.MateriaGrades.Length; slot++)
                    {
                        var type = item.Materia[slot];
                        if (type == 0 || materiaSheet.GetRowOrDefault(type) is not { } row)
                            continue;
                        var grade = item.MateriaGrades[slot];
                        if (grade < row.Value.Count)
                            materia.Add((row.BaseParam.RowId, row.Value[grade]));
                    }

                    pieces.Add(new GearsetPiece(itemId, hq, materia));
                }

                if (GearsetStatsEstimator.Estimate(characterId, job, level, pieces, gear.Get, nowUtc) is { } estimate)
                    result.Add(estimate);
            }
        }

        return result;
    }
}
