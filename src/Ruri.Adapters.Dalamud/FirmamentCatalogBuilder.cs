using System.Collections.Generic;
using System.Linq;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Ruri.Core.Firmament;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// 天穹街 data from the client sheets: HWDCrafterSupply (row = job - 7; the entries of the latest
/// term are the ones that still pay), HWDCrafterSupplyReward, the recipes that make them, and
/// HWDGathererInspection (raw GatheringItem / FishParameter → approved item, amount per inspection).
/// </summary>
public static class FirmamentCatalogBuilder
{
    public static IReadOnlyList<FirmamentSupplyEntry> SupplyEntries(ExcelModule excel)
    {
        var items = excel.GetSheet<Item>();
        var recipes = excel.GetSheet<Recipe>().Where(static r => r.ItemResult.RowId != 0).ToLookup(static r => r.ItemResult.RowId);
        var result = new List<FirmamentSupplyEntry>();
        foreach (var row in excel.GetSheet<HWDCrafterSupply>())
        {
            var job = row.RowId + 7;
            if (job is < 8 or > 15)
                continue;
            var entries = row.HWDCrafterSupplyParams.Select((p, i) => (p, i)).Where(static t => t.p.ItemTradeIn.RowId != 0).ToList();
            if (entries.Count == 0)
                continue;
            var term = entries.Max(static t => t.p.TermName.RowId);
            foreach (var (p, index) in entries.Where(t => t.p.TermName.RowId == term))
            {
                var recipe = recipes[p.ItemTradeIn.RowId].FirstOrDefault(r => r.CraftType.RowId + 8 == job);
                FirmamentReward Reward(HWDCrafterSupplyReward? r) => new(r?.ScriptRewardAmount ?? 0, (int)(r?.ExpReward ?? 0), r?.Points ?? 0);
                result.Add(new FirmamentSupplyEntry(
                    job,
                    p.ItemTradeIn.RowId,
                    items.GetRowOrDefault(p.ItemTradeIn.RowId)?.Name.ExtractText().Trim() ?? p.ItemTradeIn.RowId.ToString(),
                    recipe.RowId,
                    p.Level,
                    p.LevelMax,
                    // The 特供 entry is the one whose top tier gives sky points beyond the normal 80 one.
                    p.Level >= 80 && p.HighCollectableRating >= 1100,
                    [p.BaseCollectableRating, p.MidCollectableRating, p.HighCollectableRating],
                    [Reward(p.BaseCollectableReward.ValueNullable), Reward(p.MidCollectableReward.ValueNullable), Reward(p.HighCollectableReward.ValueNullable)],
                    index));
            }
        }

        return result;
    }

    public static IReadOnlyList<FirmamentInspection> Inspections(ExcelModule excel)
    {
        var items = excel.GetSheet<Item>();
        string Name(uint id) => items.GetRowOrDefault(id)?.Name.ExtractText().Trim() ?? id.ToString();
        var result = new Dictionary<uint, FirmamentInspection>();
        foreach (var row in excel.GetSheet<HWDGathererInspection>())
        {
            for (var i = 0; i < row.HWDGathererInspectionData.Count; i++)
            {
                try
                {
                    var d = row.HWDGathererInspectionData[i];
                    var received = d.ItemReceived.RowId;
                    if (received == 0)
                        continue;
                    var raw = d.RequiredItem.ValueNullable?.Item.RowId ?? 0;
                    if (raw == 0)
                        raw = d.FishParameter.ValueNullable?.Item.RowId ?? 0;
                    if (raw == 0)
                        continue;
                    var reward = d.Reward.Count > 0 ? d.Reward[0].ValueNullable : null;
                    result[raw] = new FirmamentInspection(raw, Name(raw), received, Name(received), d.AmountRequired, reward?.Scrips ?? 0, reward?.Points ?? 0);
                }
                catch (System.NullReferenceException)
                {
                    // Empty entries in the sheet.
                }
            }
        }

        return result.Values.ToList();
    }

    /// <summary>艾妮's SpecialShops (paid with 天穹街振兴票).</summary>
    public static IReadOnlyList<(uint ShopId, uint ItemId, string Name, int Cost)> ScripShop(ExcelModule excel)
    {
        var items = excel.GetSheet<Item>();
        var result = new List<(uint, uint, string, int)>();
        foreach (var shop in excel.GetSheet<SpecialShop>())
        {
            foreach (var entry in shop.Item)
            {
                try
                {
                    var costIndex = -1;
                    for (var i = 0; i < entry.ItemCosts.Count; i++)
                    {
                        if (entry.ItemCosts[i].ItemCost.RowId == FirmamentPlanner.ScripItemId && entry.ItemCosts[i].CurrencyCost > 0)
                        {
                            costIndex = i;
                            break;
                        }
                    }

                    if (costIndex < 0)
                        continue;
                    var receive = entry.ReceiveItems[0].Item.RowId;
                    if (receive != 0)
                        result.Add((shop.RowId, receive, items.GetRowOrDefault(receive)?.Name.ExtractText().Trim() ?? receive.ToString(), (int)entry.ItemCosts[costIndex].CurrencyCost));
                }
                catch (System.NullReferenceException)
                {
                }
            }
        }

        return result;
    }
}
