using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Ruri.Core.Catalog;
using Xunit;

namespace Ruri.Tests;

public sealed class VendorCatalogTests
{
    [Fact]
    public void BestGilOffer_PrefersUnlockedCheapestLocatedRow()
    {
        var catalog = new VendorCatalog(
        [
            Offer(5, 1, cost: 10, requiresUnlock: true),
            Offer(5, 2, cost: 12),
            Offer(5, 3, cost: 12, territory: "利姆萨·罗敏萨下层甲板"),
            Offer(5, 4, cost: 3, currency: VendorCurrencyKind.Item, costItemId: 28),
        ]);

        var best = catalog.BestGilOffer(5);

        Assert.NotNull(best);
        Assert.Equal(3u, best!.NpcId);
        Assert.True(catalog.IsSoldByVendor(5));
        Assert.False(catalog.IsSoldByVendor(6));
        Assert.Null(catalog.BestGilOffer(6));
    }

    [Fact]
    public void BestGilOffer_PrefersCityVendorOverHousingWard()
    {
        var catalog = new VendorCatalog(
        [
            Offer(5, 1, cost: 12, territory: "海雾村") with { TerritoryId = 339 },
            Offer(5, 2, cost: 12, territory: "利姆萨·罗敏萨下层甲板"),
        ]);

        Assert.Equal(2u, catalog.BestGilOffer(5)!.NpcId);
        Assert.Equal(2u, catalog.GetOffers(5)[0].NpcId);
        Assert.True(catalog.GetOffers(5)[1].IsHousingDistrict);
    }

    [Fact]
    public void CostFor_RoundsPartialBundlesUp()
    {
        var bundle = Offer(5, 1, cost: 30) with { ReceiveCount = 10 };

        Assert.Equal(0, bundle.CostFor(0));
        Assert.Equal(30, bundle.CostFor(1));
        Assert.Equal(30, bundle.CostFor(10));
        Assert.Equal(60, bundle.CostFor(11));
        Assert.Equal(3m, bundle.GilUnitPrice);
    }

    [Fact]
    public void Merge_FillsClientPositionsAndAddsOnlyNewKnownExchanges()
    {
        var client = new[]
        {
            Offer(5, 100, cost: 8),
            Offer(6, 100, cost: 9, territory: "格里达尼亚旧街") with { MapX = 1, MapY = 2 },
        };
        var exchanges = new[]
        {
            Offer(7, 200, cost: 5, currency: VendorCurrencyKind.Item, costItemId: 41785),
            Offer(8, 200, cost: 5, currency: VendorCurrencyKind.Item, costItemId: 41785),
            Offer(5, 100, cost: 99, currency: VendorCurrencyKind.Gil),
        };
        var locations = new Dictionary<uint, VendorNpcLocation>
        {
            [100] = new("材料商", "利姆萨·罗敏萨上层甲板", 11.1f, 12.2f),
        };

        var catalog = VendorCatalog.Merge(client, exchanges, locations, knownItem: id => id != 8);

        var filled = Assert.Single(catalog.GetOffers(5));
        Assert.Equal("利姆萨·罗敏萨上层甲板", filled.TerritoryName);
        Assert.Equal(11.1f, filled.MapX);
        Assert.Equal(8u, filled.Cost);
        Assert.Equal("格里达尼亚旧街", Assert.Single(catalog.GetOffers(6)).TerritoryName);
        Assert.Equal(41785u, Assert.Single(catalog.GetOffers(7)).CostItemId);
        Assert.Empty(catalog.GetOffers(8));
    }

    [Fact]
    public void DeferredCatalog_IsEmptyUntilPublished()
    {
        var deferred = new DeferredVendorCatalog();
        Assert.False(deferred.IsInitialized);
        Assert.Empty(deferred.GetOffers(5));

        deferred.Publish(new VendorCatalog([Offer(5, 1, cost: 2)]));

        Assert.True(deferred.IsInitialized);
        Assert.Single(deferred.GetOffers(5));
    }

    [Fact]
    public void GarlandSnapshot_ReadsNpcPositionsAndExchanges()
    {
        const string json = """
            {"source":"x","fetched":"2026-10-27",
             "npcs":{"1027892":{"n":"广域交易商 哈尔登","z":"安穆·艾兰","x":10.7,"y":17.2},"5":{"n":"无坐标","z":"","x":0,"y":0}},
             "offers":[[27897,1027892,26807,350,1,"Shop"],[0,1,2,3,1,"bad"],[44,1027892,1,90,3,"gil bundle"]]}
            """;

        var data = GarlandSnapshot.ReadVendors(
            new MemoryStream(Encoding.UTF8.GetBytes(json)),
            id => id == 26807 ? "双色宝石" : null);

        Assert.Equal("2026-10-27", data.FetchedOn);
        var location = Assert.Single(data.NpcLocations).Value;
        Assert.Equal("安穆·艾兰", location.TerritoryName);
        Assert.Equal(2, data.ExchangeOffers.Count);
        var exchange = data.ExchangeOffers.Single(offer => offer.ItemId == 27897);
        Assert.Equal(VendorCurrencyKind.Item, exchange.Currency);
        Assert.Equal("双色宝石", exchange.CostItemName);
        Assert.Equal(10.7f, exchange.MapX);
        Assert.Equal(VendorOfferOrigin.Garland, exchange.Origin);
        Assert.Equal(VendorCurrencyKind.Gil, data.ExchangeOffers.Single(offer => offer.ItemId == 44).Currency);
    }

    [Fact]
    public void GarlandSnapshot_ReadsGearSources()
    {
        const string json = """
            {"items":{"43620":[{"k":"Craft","d":"ALC","l":84},{"k":"Exchange","d":"工票交易员","npc":1048386,"z":"图莱尤拉","x":16.3,"y":11.2,"ci":41784,"c":250},{"k":"Weird"}]}}
            """;

        var sources = GarlandSnapshot.ReadGearSources(new MemoryStream(Encoding.UTF8.GetBytes(json)), _ => "紫色工票");

        var list = sources[43620];
        Assert.Equal(3, list.Count);
        Assert.Equal(GearAcquisitionKind.Craft, list[0].Kind);
        Assert.Equal(84, list[0].Level);
        Assert.Equal(GearAcquisitionKind.Exchange, list[1].Kind);
        Assert.Equal(250u, list[1].Cost);
        Assert.Equal("紫色工票", list[1].CostItemName);
        Assert.Equal(GearAcquisitionKind.Other, list[2].Kind);
    }

    [Fact]
    public void CrafterGear_HqStatsAndMergeKeepClientRows()
    {
        var gear = new CrafterGearItem
        {
            ItemId = 1,
            Slot = GearSlot.Head,
            EquipLevel = 90,
            ItemLevel = 640,
            ClassJobIds = [8, 9],
            CanBeHq = true,
            Stats = [new GearStat(CrafterGearItem.CraftsmanshipId, "作业精度", 100, 120), new GearStat(CrafterGearItem.CpId, "制作力", 5, 6)],
        };
        var catalog = CrafterGearCatalog.Merge(
            [gear, gear with { ItemId = 2, CanBeHq = false, EquipLevel = 100, Slot = GearSlot.Head, ClassJobIds = [8] }],
            new Dictionary<uint, IReadOnlyList<GearAcquisition>>
            {
                [1] = [new GearAcquisition { Kind = GearAcquisitionKind.Craft, Detail = "CRP", Level = 90 }],
                [99] = [new GearAcquisition { Kind = GearAcquisitionKind.Vendor }],
            });

        Assert.Equal(120, catalog.Get(1)!.GetStat(CrafterGearItem.CraftsmanshipId, hq: true));
        Assert.Equal(100, catalog.Get(1)!.GetStat(CrafterGearItem.CraftsmanshipId, hq: false));
        Assert.Equal(100, catalog.Get(2)!.GetStat(CrafterGearItem.CraftsmanshipId, hq: true));
        Assert.Single(catalog.Get(1)!.Sources);
        Assert.Null(catalog.Get(99));
        Assert.Equal([1u], catalog.ForJob(9, 90, GearSlot.Head).Select(item => item.ItemId));
        Assert.Equal(2, catalog.ForJob(8, 100, GearSlot.Head).Count);
    }

    private static VendorOffer Offer(
        uint itemId,
        uint npcId,
        uint cost,
        bool requiresUnlock = false,
        string territory = "",
        VendorCurrencyKind currency = VendorCurrencyKind.Gil,
        uint costItemId = VendorOffer.GilItemId)
        => new()
        {
            ItemId = itemId,
            NpcId = npcId,
            Cost = cost,
            RequiresUnlock = requiresUnlock,
            TerritoryName = territory,
            Currency = currency,
            CostItemId = costItemId,
        };
}
