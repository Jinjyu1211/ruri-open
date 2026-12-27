using System.Collections.Generic;
using System.Linq;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Ruri.Core.Island;

namespace Ruri.Adapters.Dalamud.Island;

/// <summary>无人岛 data from the MJI* client sheets.</summary>
public static class IslandCatalogBuilder
{
    public static IslandCatalog Build(ExcelModule excel)
    {
        var items = excel.GetSheet<Item>();
        string Name(uint id) => items.GetRowOrDefault(id)?.Name.ExtractText().Trim() is { Length: > 0 } name ? name : id.ToString();

        // MJIDisposalShopItem: Unknown0 cowries, Unknown1 pouch row, Unknown2 paid in 绿岛币.
        var shop = new Dictionary<int, (int Cowries, bool Islander)>();
        foreach (var row in excel.GetSheet<MJIDisposalShopItem>())
        {
            if (row.Unknown0 > 0)
                shop.TryAdd(row.Unknown1, (row.Unknown0, row.Unknown2 != 0));
        }

        var rows = excel.GetSheet<MJIItemPouch>().Where(static r => r.Item.RowId != 0).ToList();
        var pouchOfItem = rows.GroupBy(static r => r.Item.RowId).ToDictionary(static g => g.Key, static g => (int)g.First().RowId);
        var pouch = rows.ToDictionary(
            static r => (int)r.RowId,
            r =>
            {
                var sold = shop.GetValueOrDefault((int)r.RowId);
                var crop = r.Crop.RowId == 0 ? 0 : r.Crop.ValueNullable?.Item.RowId ?? 0;
                return new IslandPouchItem(
                    (int)r.RowId,
                    r.Item.RowId,
                    Name(r.Item.RowId),
                    r.Category.RowId <= 10 ? (IslandPouchCategory)r.Category.RowId : IslandPouchCategory.Unknown,
                    sold.Cowries,
                    sold.Islander,
                    crop == 0 ? 0 : pouchOfItem.GetValueOrDefault(crop));
            });

        var products = excel.GetSheet<MJICraftworksObject>()
            .Where(static r => r.Item.RowId != 0 && r.CraftingTime > 0)
            .Select(r => new IslandProduct(
                (int)r.RowId,
                r.Item.RowId,
                Name(r.Item.RowId),
                r.Theme.Where(static t => t.RowId != 0).Select(static t => (int)t.RowId).ToArray(),
                r.Material.Zip(r.Amount).Where(static m => m.Second > 0).Select(static m => new IslandMaterial((int)m.First.RowId, m.Second)).ToArray(),
                r.LevelReq,
                r.CraftingTime,
                r.Value))
            .ToArray();

        var normal = excel.GetSubrowSheet<MJIStockyardManagementTable>()
            .ToDictionary(static r => r.RowId, static r => (IReadOnlyList<int>)r.Select(static s => (int)s.Material.RowId).ToArray());
        // MJIStockyardManagementArea.Area is a MJIName row (the generated sheet says MJIText, which gives building names).
        var areaNames = excel.GetSheet<MJIName>();
        var expeditions = excel.GetSheet<MJIStockyardManagementArea>()
            .Where(r => normal.ContainsKey(r.RowId))
            .Select(r => new IslandExpedition(
                (int)r.RowId,
                areaNames.GetRowOrDefault(r.Area.RowId)?.Singular.ExtractText().Trim() is { Length: > 0 } area ? area : $"区域{r.RowId}",
                (int)r.RareMaterial.RowId,
                normal[r.RowId]))
            .ToArray();

        var animals = excel.GetSheet<MJIAnimals>()
            .Where(r => r.BNpcBase.RowId != 0 && r.Reward.Count >= 2
                && pouchOfItem.ContainsKey(r.Reward[0].RowId) && pouchOfItem.ContainsKey(r.Reward[1].RowId))
            .Select(r => new IslandAnimalKind(
                (int)r.RowId, pouchOfItem[r.Reward[0].RowId], pouchOfItem[r.Reward[1].RowId], r.Size, r.Unknown0))
            .ToArray();

        // MJIGatheringItem.X / Y are world X / Z of the area on the gathering note.
        var areas = excel.GetSheet<MJIGatheringItem>()
            .Where(r => r.Item.RowId != 0 && pouchOfItem.ContainsKey(r.Item.RowId))
            .Select(r => new IslandGatherArea(
                (int)r.RowId, pouchOfItem[r.Item.RowId], Name(r.Item.RowId), r.X, r.Y, r.Radius, r.Unknown0, r.Unknown1 == 1))
            .ToArray();

        var popularity = excel.GetSheet<MJICraftworksPopularity>()
            .Select(static r => (IReadOnlyList<int>)r.Popularity.Select(static p => (int)p.RowId).ToArray())
            .ToArray();
        var rates = new IslandRates(
            excel.GetSheet<MJICraftworksPopularityType>().Select(static r => (int)r.Ratio).ToArray(),
            excel.GetSheet<MJICraftworksSupplyDefine>().Select(static r => new IslandSupplyTier(r.Ratio, r.Supply)).ToArray(),
            excel.GetSheet<MJICraftworksRankRatio>().Select(static r => (int)r.Ratio).ToArray(),
            excel.GetSheet<MJICraftworksTension>().Select(static r => (int)r.Unknown0).ToArray());
        return new IslandCatalog(products, pouch, expeditions, animals, areas, popularity, rates);
    }

    /// <summary>Cropland / pasture slots per building level (MJIFarmPastureRank, Unknown7).</summary>
    public static int? Slots(ExcelModule excel, bool pasture, int level)
    {
        if (excel.GetSheet<MJIFarmPastureRank>().GetRowOrDefault(pasture ? 1u : 0u) is not { } row || level < 0 || level >= row.RankData.Count)
            return null;
        return row.RankData[level].Unknown7;
    }
}
