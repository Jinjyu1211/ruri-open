using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Ruri.Core.Catalog;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Reads NPC shop offers from the client's Excel sheets (no Dalamud dependency, so the
/// offline data-export tool runs the same code): ENpcBase → GilShop / SpecialShop, directly
/// or through TopicSelect and PreHandler menus; NPC position from Level (type 8).
/// Exchange rows whose cost is an abstract currency index (scrips, tomestones) are skipped:
/// the bundled Garland snapshot names those currencies.
/// </summary>
public static class ClientVendorCatalogBuilder
{
    // Row-id ranges of the sheets an ENpcBase.ENpcData entry can point at.
    private const uint GilShopFirst = 0x40000, GilShopLast = 0x4FFFF;
    private const uint SpecialShopFirst = 0x1B0000, SpecialShopLast = 0x1BFFFF;
    private const uint TopicSelectFirst = 0x320000, TopicSelectLast = 0x32FFFF;
    private const uint PreHandlerFirst = 0x360000, PreHandlerLast = 0x36FFFF;

    /// <summary>Cost item ids below this are currency indices, not real items.</summary>
    private const uint FirstRealCostItemId = 100;

    private const byte NpcLevelType = 8;

    public static IReadOnlyList<VendorOffer> Build(ExcelModule excel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(excel);
        var items = excel.GetSheet<Item>();
        var npcs = excel.GetSheet<ENpcBase>();
        var residents = excel.GetSheet<ENpcResident>();
        var gilShops = excel.GetSheet<GilShop>();
        var gilShopItems = excel.GetSubrowSheet<GilShopItem>();
        var specialShops = excel.GetSheet<SpecialShop>();
        var topics = excel.GetSheet<TopicSelect>();
        var preHandlers = excel.GetSheet<PreHandler>();
        var locations = ReadNpcLocations(excel, cancellationToken);

        var offers = new List<VendorOffer>();
        foreach (var npc in npcs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var shopIds = new HashSet<uint>();
            foreach (var data in npc.ENpcData)
                CollectShops(data.RowId, topics, preHandlers, shopIds, depth: 0);
            if (shopIds.Count == 0)
                continue;

            var npcName = residents.GetRowOrDefault(npc.RowId)?.Singular.ExtractText().Trim() ?? string.Empty;
            locations.TryGetValue(npc.RowId, out var location);
            foreach (var shopId in shopIds)
            {
                if (shopId is >= GilShopFirst and <= GilShopLast)
                {
                    if (!gilShopItems.TryGetRow(shopId, out var rows))
                        continue;
                    var shopName = gilShops.GetRowOrDefault(shopId)?.Name.ExtractText().Trim() ?? string.Empty;
                    var shopGated = gilShops.GetRowOrDefault(shopId)?.Quest.RowId is > 0;
                    foreach (var row in rows)
                    {
                        var item = row.Item.ValueNullable;
                        if (item is null || row.Item.RowId == 0 || item.Value.PriceMid == 0)
                            continue;
                        offers.Add(Offer(
                            row.Item.RowId, npc.RowId, npcName, shopName, location,
                            VendorCurrencyKind.Gil, VendorOffer.GilItemId, "金币",
                            item.Value.PriceMid, 1,
                            shopGated
                            || row.AchievementRequired.RowId != 0
                            || row.QuestRequired.Any(static quest => quest.RowId != 0)));
                    }
                }
                else if (shopId is >= SpecialShopFirst and <= SpecialShopLast)
                {
                    var shop = specialShops.GetRowOrDefault(shopId);
                    if (shop is null)
                        continue;
                    var shopName = shop.Value.Name.ExtractText().Trim();
                    var shopGated = shop.Value.Quest.RowId != 0
                                    || shop.Value.RequiredContentFinderCondition.RowId != 0
                                    || shop.Value.RequiredFestival.RowId != 0;
                    foreach (var entry in shop.Value.Item)
                    {
                        // Single-cost, single-reward rows only: bundles are not one item's price.
                        var receives = entry.ReceiveItems.Where(static r => r.Item.RowId != 0 && r.ReceiveCount > 0).ToArray();
                        var costs = entry.ItemCosts.Where(static c => c.ItemCost.RowId != 0 && c.CurrencyCost > 0).ToArray();
                        if (receives.Length != 1 || costs.Length != 1 || receives[0].ReceiveHq)
                            continue;
                        var cost = costs[0];
                        if (cost.ItemCost.RowId < FirstRealCostItemId || cost.CollectabilityCost != 0)
                            continue;
                        var costName = items.GetRowOrDefault(cost.ItemCost.RowId)?.Name.ExtractText().Trim() ?? string.Empty;
                        offers.Add(Offer(
                            receives[0].Item.RowId, npc.RowId, npcName, shopName, location,
                            VendorCurrencyKind.Item, cost.ItemCost.RowId, costName,
                            cost.CurrencyCost, receives[0].ReceiveCount,
                            shopGated || entry.Quest.RowId != 0 || entry.AchievementUnlock.RowId != 0));
                    }
                }
            }
        }

        return offers;
    }

    /// <summary>Map flag coordinates (the numbers the game shows) from a world position.</summary>
    public static float ToMapCoordinate(float worldValue, ushort sizeFactor, short offset)
        => sizeFactor == 0
            ? 0
            : (0.02f * offset) + (2048f / sizeFactor) + (0.02f * worldValue) + 1.0f;

    private static void CollectShops(
        uint rowId,
        ExcelSheet<TopicSelect> topics,
        ExcelSheet<PreHandler> preHandlers,
        HashSet<uint> shopIds,
        int depth)
    {
        if (rowId == 0 || depth > 3)
            return;
        if (rowId is >= GilShopFirst and <= GilShopLast or >= SpecialShopFirst and <= SpecialShopLast)
        {
            shopIds.Add(rowId);
        }
        else if (rowId is >= TopicSelectFirst and <= TopicSelectLast)
        {
            if (topics.GetRowOrDefault(rowId) is { } topic)
            {
                foreach (var shop in topic.Shop)
                    CollectShops(shop.RowId, topics, preHandlers, shopIds, depth + 1);
            }
        }
        else if (rowId is >= PreHandlerFirst and <= PreHandlerLast)
        {
            if (preHandlers.GetRowOrDefault(rowId) is { } handler)
                CollectShops(handler.Target.RowId, topics, preHandlers, shopIds, depth + 1);
        }
    }

    private static Dictionary<uint, NpcLocation> ReadNpcLocations(ExcelModule excel, CancellationToken cancellationToken)
    {
        var result = new Dictionary<uint, NpcLocation>();
        foreach (var level in excel.GetSheet<Level>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (level.Type != NpcLevelType || level.Object.RowId == 0 || result.ContainsKey(level.Object.RowId))
                continue;
            var map = level.Map.ValueNullable;
            var territory = level.Territory.ValueNullable;
            if (map is null || territory is null || level.Territory.RowId == 0)
                continue;
            var placeName = territory.Value.PlaceName.ValueNullable?.Name.ExtractText().Trim() ?? string.Empty;
            result[level.Object.RowId] = new NpcLocation(
                level.Territory.RowId,
                placeName,
                ToMapCoordinate(level.X, map.Value.SizeFactor, map.Value.OffsetX),
                ToMapCoordinate(level.Z, map.Value.SizeFactor, map.Value.OffsetY));
        }

        return result;
    }

    private static VendorOffer Offer(
        uint itemId,
        uint npcId,
        string npcName,
        string shopName,
        NpcLocation location,
        VendorCurrencyKind currency,
        uint costItemId,
        string costItemName,
        uint cost,
        uint receiveCount,
        bool requiresUnlock)
        => new()
        {
            ItemId = itemId,
            NpcId = npcId,
            NpcName = npcName,
            ShopName = shopName,
            TerritoryId = location.TerritoryId,
            TerritoryName = location.TerritoryName,
            MapX = MathF.Round(location.MapX, 1),
            MapY = MathF.Round(location.MapY, 1),
            Currency = currency,
            CostItemId = costItemId,
            CostItemName = costItemName,
            Cost = cost,
            ReceiveCount = receiveCount,
            RequiresUnlock = requiresUnlock,
            Origin = VendorOfferOrigin.Client,
        };

    private readonly record struct NpcLocation(uint TerritoryId, string TerritoryName, float MapX, float MapY);
}
