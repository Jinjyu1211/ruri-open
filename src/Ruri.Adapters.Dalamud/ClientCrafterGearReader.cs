using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Ruri.Core.Catalog;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Reads every Disciple of the Hand / Land equipment piece and its stats from the client's
/// Item sheet (no Dalamud dependency; the offline export tool runs the same code).
/// </summary>
public static class ClientCrafterGearReader
{
    private static readonly (uint JobId, Func<ClassJobCategory, bool> Allowed)[] Jobs =
    [
        (8, static c => c.CRP), (9, static c => c.BSM), (10, static c => c.ARM), (11, static c => c.GSM),
        (12, static c => c.LTW), (13, static c => c.WVR), (14, static c => c.ALC), (15, static c => c.CUL),
        (16, static c => c.MIN), (17, static c => c.BTN), (18, static c => c.FSH),
    ];

    public static IReadOnlyList<CrafterGearItem> Read(ExcelModule excel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(excel);
        var baseParams = excel.GetSheet<BaseParam>();
        var result = new List<CrafterGearItem>();
        foreach (var item in excel.GetSheet<Item>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.RowId == 0 || item.Name.IsEmpty || item.LevelEquip == 0)
                continue;
            var slot = ToSlot(item.EquipSlotCategory.ValueNullable);
            if (slot == GearSlot.Unknown)
                continue;
            var category = item.ClassJobCategory.ValueNullable;
            if (category is null || HasCombatJob(category.Value))
                continue;
            var jobs = Jobs.Where(job => job.Allowed(category.Value)).Select(static job => job.JobId).ToArray();
            if (jobs.Length == 0)
                continue;

            result.Add(new CrafterGearItem
            {
                ItemId = item.RowId,
                Name = item.Name.ExtractText().Trim(),
                Slot = slot,
                EquipLevel = item.LevelEquip,
                ItemLevel = (int)item.LevelItem.RowId,
                ClassJobIds = jobs,
                Stats = ReadStats(item, baseParams),
                CanBeHq = item.CanBeHq,
                MateriaSlots = item.MateriaSlotCount,
                AdvancedMelding = item.IsAdvancedMeldingPermitted,
                IsUnique = item.IsUnique,
            });
        }

        return result;
    }

    /// <summary>All-class gear (glamour, event items) is not crafter/gatherer gear.</summary>
    private static bool HasCombatJob(ClassJobCategory c)
        => c.GLA || c.PGL || c.MRD || c.LNC || c.ARC || c.CNJ || c.THM || c.ACN || c.ROG
           || c.PLD || c.MNK || c.WAR || c.DRG || c.BRD || c.WHM || c.BLM || c.SMN || c.SCH
           || c.NIN || c.MCH || c.DRK || c.AST || c.SAM || c.RDM || c.BLU || c.GNB || c.DNC
           || c.RPR || c.SGE || c.VPR || c.PCT;

    private static IReadOnlyList<GearStat> ReadStats(Item item, ExcelSheet<BaseParam> baseParams)
    {
        var stats = new Dictionary<uint, (int Nq, int Bonus)>();
        for (var index = 0; index < item.BaseParam.Count && index < item.BaseParamValue.Count; index++)
        {
            var id = item.BaseParam[index].RowId;
            if (id == 0 || item.BaseParamValue[index] == 0)
                continue;
            var current = stats.GetValueOrDefault(id);
            stats[id] = (current.Nq + item.BaseParamValue[index], current.Bonus);
        }

        // BaseParamSpecial holds the HQ bonus (ItemSpecialBonus 1 = HQ) added to the NQ value.
        if (item.CanBeHq && item.ItemSpecialBonus.RowId == 1)
        {
            for (var index = 0; index < item.BaseParamSpecial.Count && index < item.BaseParamValueSpecial.Count; index++)
            {
                var id = item.BaseParamSpecial[index].RowId;
                if (id == 0 || item.BaseParamValueSpecial[index] == 0)
                    continue;
                var current = stats.GetValueOrDefault(id);
                stats[id] = (current.Nq, current.Bonus + item.BaseParamValueSpecial[index]);
            }
        }

        return stats
            .OrderBy(static pair => pair.Key)
            .Select(pair => new GearStat(
                pair.Key,
                baseParams.GetRowOrDefault(pair.Key)?.Name.ExtractText().Trim() ?? pair.Key.ToString(),
                pair.Value.Nq,
                pair.Value.Nq + pair.Value.Bonus))
            .ToArray();
    }

    public static GearSlot ToSlot(EquipSlotCategory? category)
    {
        if (category is not { } c)
            return GearSlot.Unknown;
        if (c.MainHand > 0) return GearSlot.MainHand;
        if (c.OffHand > 0) return GearSlot.OffHand;
        if (c.Head > 0) return GearSlot.Head;
        if (c.Body > 0) return GearSlot.Body;
        if (c.Gloves > 0) return GearSlot.Hands;
        if (c.Legs > 0) return GearSlot.Legs;
        if (c.Feet > 0) return GearSlot.Feet;
        if (c.Ears > 0) return GearSlot.Ears;
        if (c.Neck > 0) return GearSlot.Neck;
        if (c.Wrists > 0) return GearSlot.Wrists;
        if (c.FingerL > 0 || c.FingerR > 0) return GearSlot.Ring;
        return GearSlot.Unknown;
    }
}
