using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Ruri.Core.Catalog;

/// <summary>
/// Reads the bundled garlandtools.cn snapshot written by <c>tools/garland-data/fetch_garland.py</c>
/// (MIT, Copyright (c) 2018 Chris Faulhaber; see NOTICE). It is offline data: nothing here
/// touches the network, and the client sheets stay the runtime truth.
/// </summary>
public static class GarlandSnapshot
{
    public sealed record VendorData(
        IReadOnlyDictionary<uint, VendorNpcLocation> NpcLocations,
        IReadOnlyList<VendorOffer> ExchangeOffers,
        string FetchedOn);

    /// <summary>
    /// <c>{"npcs":{"id":{"n","z","x","y"}},"offers":[[item,npc,costItem,cost,count,shop],...]}</c>.
    /// Cost item names are resolved through <paramref name="itemName"/> (the client's names).
    /// </summary>
    public static VendorData ReadVendors(Stream stream, Func<uint, string?>? itemName = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var locations = new Dictionary<uint, VendorNpcLocation>();
        if (root.TryGetProperty("npcs", out var npcs))
        {
            foreach (var npc in npcs.EnumerateObject())
            {
                if (!uint.TryParse(npc.Name, out var id))
                    continue;
                var value = npc.Value;
                var zone = Text(value, "z");
                var x = Number(value, "x");
                var y = Number(value, "y");
                if (zone.Length == 0 && x == 0 && y == 0)
                    continue;
                locations[id] = new VendorNpcLocation(Text(value, "n"), zone, x, y);
            }
        }

        var offers = new List<VendorOffer>();
        if (root.TryGetProperty("offers", out var rows))
        {
            foreach (var row in rows.EnumerateArray())
            {
                if (row.GetArrayLength() < 5)
                    continue;
                var itemId = row[0].GetUInt32();
                var npcId = row[1].GetUInt32();
                var costItemId = row[2].GetUInt32();
                var cost = row[3].GetUInt32();
                var count = Math.Max(1u, row[4].GetUInt32());
                if (itemId == 0 || npcId == 0 || costItemId == 0 || cost == 0)
                    continue;
                locations.TryGetValue(npcId, out var location);
                offers.Add(new VendorOffer
                {
                    ItemId = itemId,
                    NpcId = npcId,
                    NpcName = location?.NpcName ?? string.Empty,
                    ShopName = row.GetArrayLength() > 5 ? row[5].GetString() ?? string.Empty : string.Empty,
                    TerritoryName = location?.TerritoryName ?? string.Empty,
                    MapX = location?.MapX ?? 0,
                    MapY = location?.MapY ?? 0,
                    Currency = costItemId == VendorOffer.GilItemId ? VendorCurrencyKind.Gil : VendorCurrencyKind.Item,
                    CostItemId = costItemId,
                    CostItemName = itemName?.Invoke(costItemId) ?? costItemId.ToString(),
                    Cost = cost,
                    ReceiveCount = count,
                    Origin = VendorOfferOrigin.Garland,
                });
            }
        }

        return new VendorData(locations, offers, Text(root, "fetched"));
    }

    /// <summary><c>{"items":{"id":[{"k","d","l","npc","z","x","y","ci","c"}]}}</c>.</summary>
    public static IReadOnlyDictionary<uint, IReadOnlyList<GearAcquisition>> ReadGearSources(
        Stream stream,
        Func<uint, string?>? itemName = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var document = JsonDocument.Parse(stream);
        var result = new Dictionary<uint, IReadOnlyList<GearAcquisition>>();
        if (!document.RootElement.TryGetProperty("items", out var items))
            return result;
        foreach (var item in items.EnumerateObject())
        {
            if (!uint.TryParse(item.Name, out var itemId))
                continue;
            var sources = new List<GearAcquisition>();
            foreach (var source in item.Value.EnumerateArray())
            {
                if (!Enum.TryParse<GearAcquisitionKind>(Text(source, "k"), out var kind))
                    kind = GearAcquisitionKind.Other;
                var costItemId = (uint)Number(source, "ci");
                sources.Add(new GearAcquisition
                {
                    Kind = kind,
                    Detail = Text(source, "d"),
                    Level = (int)Number(source, "l"),
                    NpcId = (uint)Number(source, "npc"),
                    TerritoryName = Text(source, "z"),
                    MapX = Number(source, "x"),
                    MapY = Number(source, "y"),
                    CostItemId = costItemId,
                    CostItemName = costItemId == 0
                        ? string.Empty
                        : costItemId == VendorOffer.GilItemId ? "金币" : itemName?.Invoke(costItemId) ?? costItemId.ToString(),
                    Cost = (uint)Number(source, "c"),
                });
            }

            if (sources.Count > 0)
                result[itemId] = sources;
        }

        return result;
    }

    private static string Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static float Number(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? (float)value.GetDouble()
            : 0f;
}
