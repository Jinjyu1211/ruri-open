using System;
using System.Collections.Generic;
using Ruri.Core.Catalog;
using Ruri.Core.Models;

namespace Ruri.Core.Crafting;

/// <summary>One equipped piece of a saved gear set (item id without the HQ offset).</summary>
public sealed record GearsetPiece(uint ItemId, bool Hq, IReadOnlyList<(uint BaseParamId, int Value)> Materia);

/// <summary>
/// Estimates a crafting job's unbuffed stats from a saved gear set, so the plan check can
/// simulate recipes of a job the player has not switched to since installing Ruri. The sum
/// ignores materia caps (overmelds are rare on crafter gear), so it is an upper estimate; the
/// per-craft preflight always uses live stats.
/// </summary>
public static class GearsetStatsEstimator
{
    /// <summary>Every Disciple of the Hand has 180 CP before gear.</summary>
    public const int BaseCraftingPoints = 180;

    public static CrafterStatsSnapshot? Estimate(
        ulong characterId,
        uint classJobId,
        int level,
        IEnumerable<GearsetPiece> pieces,
        Func<uint, CrafterGearItem?> gearLookup,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(pieces);
        ArgumentNullException.ThrowIfNull(gearLookup);
        if (!CrafterStatsSnapshot.IsCrafterJob(classJobId) || level <= 0 || characterId == 0)
            return null;

        int craftsmanship = 0, control = 0, cp = BaseCraftingPoints, known = 0;
        foreach (var piece in pieces)
        {
            if (piece.ItemId == 0)
                continue;
            if (gearLookup(piece.ItemId) is { } gear)
            {
                known++;
                craftsmanship += gear.GetStat(CrafterGearItem.CraftsmanshipId, piece.Hq);
                control += gear.GetStat(CrafterGearItem.ControlId, piece.Hq);
                cp += gear.GetStat(CrafterGearItem.CpId, piece.Hq);
            }

            foreach (var (baseParam, value) in piece.Materia)
            {
                if (baseParam == CrafterGearItem.CraftsmanshipId) craftsmanship += value;
                else if (baseParam == CrafterGearItem.ControlId) control += value;
                else if (baseParam == CrafterGearItem.CpId) cp += value;
            }
        }

        // A gear set without any crafter gear (main hand alone gives craftsmanship) says nothing.
        if (known == 0 || craftsmanship <= 0 || control <= 0)
            return null;

        var snapshot = new CrafterStatsSnapshot
        {
            CharacterId = characterId,
            ClassJobId = classJobId,
            Level = level,
            Craftsmanship = craftsmanship,
            Control = control,
            CraftingPoints = cp,
            UnlockedManipulation = level >= 65,
            Specialist = false,
            IsBaseStats = true,
            IsGearsetEstimate = true,
            ObservedAtUtc = nowUtc,
        };
        return snapshot.IsUsable ? snapshot : null;
    }
}
