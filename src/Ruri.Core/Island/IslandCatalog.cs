using System;
using System.Collections.Generic;

namespace Ruri.Core.Island;

/// <summary>A pouch material and how many one craft uses (MJICraftworksObject.Material / Amount, MJIItemPouch row).</summary>
public readonly record struct IslandMaterial(int PouchId, int Amount);

/// <summary>One 海岛产品 (MJICraftworksObject row).</summary>
public sealed record IslandProduct(
    int Id,
    uint ItemId,
    string Name,
    IReadOnlyList<int> Themes,
    IReadOnlyList<IslandMaterial> Materials,
    int RankRequired,
    int Hours,
    int BaseValue)
{
    /// <summary>The next craft is efficient when it is another product that shares a theme.</summary>
    public bool ChainsInto(IslandProduct next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (next.Id == Id)
            return false;
        foreach (var theme in Themes)
        {
            foreach (var other in next.Themes)
            {
                if (theme == other)
                    return true;
            }
        }

        return false;
    }
}

public enum IslandPouchCategory
{
    Unknown = 0,
    Material = 1,
    RareMaterial = 2,
    Seed = 3,
    Produce = 4,
    Leavings = 5,
    Feed = 6,
    CaptureTool = 7,
    Voucher = 10,
}

/// <param name="Id">MJIItemPouch row.</param>
/// <param name="ExportValue">MJIDisposalShopItem cowries for one, 0 when it cannot be exported.</param>
/// <param name="ExportsForIslander">True: 绿岛币 (gathered materials), false: 青船币.</param>
/// <param name="CropPouchId">For a seed: the pouch row of its crop, otherwise 0.</param>
public sealed record IslandPouchItem(
    int Id,
    uint ItemId,
    string Name,
    IslandPouchCategory Category,
    int ExportValue,
    bool ExportsForIslander,
    int CropPouchId);

/// <summary>One 屯货仓库 expedition area (MJIStockyardManagementArea + Table).</summary>
public sealed record IslandExpedition(int Id, string Name, int RarePouchId, IReadOnlyList<int> NormalPouchIds);

/// <summary>One pasture animal (MJIAnimals); the two leavings as pouch rows.</summary>
public sealed record IslandAnimalKind(int Id, int Leaving1PouchId, int Leaving2PouchId, int Size, int Rarity);

/// <summary>Where a gathered item is found (MJIGatheringItem): world X / Z centre of its area and the radius.</summary>
/// <param name="Tool">MJIGatheringItem.Unknown0, an index into MJIGatheringTool; 0 is bare hands.</param>
public sealed record IslandGatherArea(int Id, int PouchId, string Name, float X, float Z, float Radius, int Tool, bool Underground);

/// <summary>MJICraftworksSupplyDefine row: the price ratio and the demand (9 - supply) it starts at.</summary>
public readonly record struct IslandSupplyTier(int Ratio, int MinimumDemand);

/// <summary>The price tables of the workshops. All ratios are percent, as in the sheets.</summary>
public sealed record IslandRates(
    IReadOnlyList<int> PopularityRatios,
    IReadOnlyList<IslandSupplyTier> SupplyTiers,
    IReadOnlyList<int> WorkshopRankRatios,
    IReadOnlyList<int> GrooveCaps)
{
    /// <summary>CN client 2026.11.03 values.</summary>
    public static IslandRates Default { get; } = new(
        [0, 140, 120, 100, 80],
        [new(160, 18), new(130, 10), new(100, 2), new(80, -6), new(60, -999)],
        [0, 100, 110, 120, 130, 140],
        [10, 15, 20, 25, 35, 45]);

    /// <summary>Price ratio for a supply value (0 at season start, +1 per exported product).</summary>
    public int SupplyRatio(int supply)
    {
        var demand = IslandDemand.DemandOffset - supply;
        foreach (var tier in SupplyTiers)
        {
            if (demand >= tier.MinimumDemand)
                return tier.Ratio;
        }

        return SupplyTiers.Count == 0 ? 0 : SupplyTiers[^1].Ratio;
    }

    /// <param name="level">Building level counted from 1 (开拓工房 I = 1).</param>
    public int WorkshopRatio(int level)
        => level <= 0 || level >= WorkshopRankRatios.Count ? 0 : WorkshopRankRatios[level];

    public int GrooveCap(int landmarks)
        => GrooveCaps.Count == 0 ? 0 : GrooveCaps[Math.Clamp(landmarks, 0, GrooveCaps.Count - 1)];
}

/// <summary>Everything the planners need from the client sheets.</summary>
public sealed record IslandCatalog(
    IReadOnlyList<IslandProduct> Products,
    IReadOnlyDictionary<int, IslandPouchItem> Pouch,
    IReadOnlyList<IslandExpedition> Expeditions,
    IReadOnlyList<IslandAnimalKind> Animals,
    IReadOnlyList<IslandGatherArea> GatherAreas,
    IReadOnlyList<IReadOnlyList<int>> Popularity,
    IslandRates Rates)
{
    /// <summary>Popularity ratio (percent) of a product in a popularity row; 0 when the row does not know it.</summary>
    public int PopularityRatio(int popularityRow, int productId)
    {
        if (popularityRow < 0 || popularityRow >= Popularity.Count)
            return 0;
        var row = Popularity[popularityRow];
        if (productId < 0 || productId >= row.Count)
            return 0;
        var type = row[productId];
        return type < 0 || type >= Rates.PopularityRatios.Count ? 0 : Rates.PopularityRatios[type];
    }

    public string PouchName(int id) => Pouch.TryGetValue(id, out var item) ? item.Name : $"#{id}";
}
