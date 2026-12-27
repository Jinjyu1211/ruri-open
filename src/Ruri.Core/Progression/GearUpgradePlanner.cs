using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Catalog;

namespace Ruri.Core.Progression;

/// <summary>An equipped piece (item id without the HQ offset).</summary>
public sealed record EquippedPiece(GearSlot Slot, uint ItemId, bool Hq);

/// <summary>One NPC purchase that improves a slot.</summary>
public sealed record GearUpgrade(GearSlot Slot, CrafterGearItem Item, uint CurrentItemId, int ScoreGain, uint VendorNpcId, uint CostItemId, int Cost);

public static class GearUpgradePlanner
{
    /// <summary>Stat score of a piece for a job: crafters sum craftsmanship/control/CP×2, gatherers gathering/perception/GP×2.</summary>
    public static int Score(CrafterGearItem item, uint classJobId, bool hq)
        => JobNames.IsCrafter(classJobId)
            ? item.GetStat(CrafterGearItem.CraftsmanshipId, hq) + item.GetStat(CrafterGearItem.ControlId, hq) + 2 * item.GetStat(CrafterGearItem.CpId, hq)
            : item.GetStat(CrafterGearItem.GatheringId, hq) + item.GetStat(CrafterGearItem.PerceptionId, hq) + 2 * item.GetStat(CrafterGearItem.GpId, hq);

    /// <summary>
    /// For each slot, the best NPC-sold (gil) piece the job can wear at its level when it beats
    /// what is equipped. Rings: both ring slots are compared, unique rings are bought once.
    /// </summary>
    public static IReadOnlyList<GearUpgrade> Plan(
        ICrafterGearCatalog catalog,
        uint classJobId,
        int jobLevel,
        IReadOnlyList<EquippedPiece> equipped,
        int minimumGain = 1)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(equipped);
        var result = new List<GearUpgrade>();
        var slots = equipped.Select(static piece => piece.Slot).Concat(AllSlots).Distinct().ToArray();
        var ringPieces = equipped.Where(static piece => piece.Slot == GearSlot.Ring).ToList();
        while (ringPieces.Count < 2)
            ringPieces.Add(new EquippedPiece(GearSlot.Ring, 0, false));

        foreach (var slot in slots)
        {
            if (slot is GearSlot.Unknown or GearSlot.Ring)
                continue;
            var current = equipped.FirstOrDefault(piece => piece.Slot == slot) ?? new EquippedPiece(slot, 0, false);
            if (BestVendorPiece(catalog, classJobId, jobLevel, slot, current, minimumGain, exclude: null) is { } upgrade)
                result.Add(upgrade);
        }

        uint? boughtUniqueRing = null;
        foreach (var ring in ringPieces.OrderBy(piece => PieceScore(catalog, classJobId, piece)))
        {
            var upgrade = BestVendorPiece(catalog, classJobId, jobLevel, GearSlot.Ring, ring, minimumGain, boughtUniqueRing);
            if (upgrade is null)
                continue;
            result.Add(upgrade);
            if (upgrade.Item.IsUnique)
                boughtUniqueRing = upgrade.Item.ItemId;
        }

        return result;
    }

    private static readonly GearSlot[] AllSlots =
    [
        GearSlot.MainHand, GearSlot.OffHand, GearSlot.Head, GearSlot.Body, GearSlot.Hands, GearSlot.Legs,
        GearSlot.Feet, GearSlot.Ears, GearSlot.Neck, GearSlot.Wrists,
    ];

    private static int PieceScore(ICrafterGearCatalog catalog, uint classJobId, EquippedPiece piece)
        => catalog.Get(piece.ItemId) is { } item ? Score(item, classJobId, piece.Hq) : 0;

    private static GearUpgrade? BestVendorPiece(
        ICrafterGearCatalog catalog,
        uint classJobId,
        int jobLevel,
        GearSlot slot,
        EquippedPiece current,
        int minimumGain,
        uint? exclude)
    {
        var currentScore = PieceScore(catalog, classJobId, current);
        GearUpgrade? best = null;
        foreach (var item in catalog.All)
        {
            if (item.Slot != slot || item.EquipLevel > jobLevel || !item.CanEquip(classJobId) || item.ItemId == exclude)
                continue;
            var vendor = item.Sources.FirstOrDefault(static source => source.Kind == GearAcquisitionKind.Vendor
                && source.NpcId != 0 && (source.CostItemId is 0 or 1));
            if (vendor is null)
                continue;
            var gain = Score(item, classJobId, hq: false) - currentScore;
            if (gain < minimumGain || (best is not null && gain <= best.ScoreGain))
                continue;
            best = new GearUpgrade(slot, item, current.ItemId, gain, vendor.NpcId, vendor.CostItemId == 0 ? 1 : vendor.CostItemId, (int)vendor.Cost);
        }

        return best;
    }
}
