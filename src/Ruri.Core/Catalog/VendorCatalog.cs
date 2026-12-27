using System;
using System.Collections.Generic;
using System.Linq;

namespace Ruri.Core.Catalog;

public enum VendorCurrencyKind
{
    /// <summary>Gil shop (GilShop): the unit cost is the item's client PriceMid.</summary>
    Gil,

    /// <summary>Exchange shop (SpecialShop): paid with another item such as scrips or seals.</summary>
    Item,
}

/// <summary>Where a vendor offer was learned.</summary>
public enum VendorOfferOrigin
{
    /// <summary>Read from the running client's Excel sheets (runtime truth).</summary>
    Client,

    /// <summary>From the bundled garlandtools.cn snapshot (fills currency and coordinates).</summary>
    Garland,
}

/// <summary>One way to buy an item from an NPC.</summary>
public sealed record VendorOffer
{
    public required uint ItemId { get; init; }
    public required uint NpcId { get; init; }
    public string NpcName { get; init; } = string.Empty;
    public string ShopName { get; init; } = string.Empty;
    public uint TerritoryId { get; init; }
    public string TerritoryName { get; init; } = string.Empty;

    /// <summary>In-game map coordinates (the "X: 11.1 Y: 16.3" flag numbers); 0 when unknown.</summary>
    public float MapX { get; init; }

    public float MapY { get; init; }
    public VendorCurrencyKind Currency { get; init; }

    /// <summary>1 (gil) for gil shops; the paid item for exchange shops.</summary>
    public uint CostItemId { get; init; } = GilItemId;

    public string CostItemName { get; init; } = "金币";

    /// <summary>Cost paid for <see cref="ReceiveCount"/> items.</summary>
    public uint Cost { get; init; }

    public uint ReceiveCount { get; init; } = 1;

    /// <summary>The shop row needs a quest, achievement or other unlock the player may lack.</summary>
    public bool RequiresUnlock { get; init; }

    public VendorOfferOrigin Origin { get; init; }

    public const uint GilItemId = 1;

    /// <summary>
    /// The vendor stands in a housing district (Mist, Lavender Beds, Goblet, Shirogane,
    /// Empyreum). Every ward has the same vendors, but Omni cannot path inside a ward
    /// ("AutoPathUnavailable", 2026-11-22), so city vendors are preferred.
    /// </summary>
    public bool IsHousingDistrict
        => TerritoryId is 339 or 340 or 341 or 641 or 979
           || TerritoryName is "海雾村" or "薰衣草苗圃" or "高脚孤丘" or "白银乡" or "穹顶皓天";

    public bool HasLocation => TerritoryId != 0 || !string.IsNullOrWhiteSpace(TerritoryName);

    /// <summary>Cost for <paramref name="quantity"/> items, rounding partial bundles up.</summary>
    public long CostFor(int quantity)
    {
        if (quantity <= 0)
            return 0;
        var bundle = Math.Max(1u, ReceiveCount);
        var bundles = (quantity + bundle - 1) / bundle;
        return checked((long)bundles * Cost);
    }

    /// <summary>Gil per item, or null for exchange shops (scrips are not priced in gil).</summary>
    public decimal? GilUnitPrice
        => Currency == VendorCurrencyKind.Gil ? (decimal)Cost / Math.Max(1u, ReceiveCount) : null;
}

/// <summary>Where an NPC stands, from the bundled snapshot.</summary>
public sealed record VendorNpcLocation(string NpcName, string TerritoryName, float MapX, float MapY);

/// <summary>NPC shop index: which items NPCs sell, where, and for what.</summary>
public interface IVendorCatalog
{
    bool IsInitialized { get; }

    /// <summary>All known offers for the item, best (cheapest gil, unlocked, located) first.</summary>
    IReadOnlyList<VendorOffer> GetOffers(uint itemId);
}

public static class VendorCatalogExtensions
{
    public static bool IsSoldByVendor(this IVendorCatalog catalog, uint itemId)
        => catalog.GetOffers(itemId).Count > 0;

    /// <summary>The cheapest gil offer the planner can price; unlock-gated rows only as a last resort.</summary>
    public static VendorOffer? BestGilOffer(this IVendorCatalog catalog, uint itemId)
        => catalog.GetOffers(itemId)
            .Where(static offer => offer.Currency == VendorCurrencyKind.Gil && offer.Cost > 0)
            .OrderBy(static offer => offer.RequiresUnlock)
            .ThenBy(static offer => offer.GilUnitPrice)
            .ThenBy(static offer => offer.IsHousingDistrict)
            .ThenByDescending(static offer => offer.HasLocation)
            .FirstOrDefault();
}

/// <summary>
/// Immutable vendor index. Client offers are authoritative; the bundled Garland snapshot only
/// adds what the client rows cannot express (scrip/tomestone exchanges, NPC positions).
/// </summary>
public sealed class VendorCatalog : IVendorCatalog
{
    public static VendorCatalog Empty { get; } = new([]);

    private readonly Dictionary<uint, VendorOffer[]> _byItem;

    public VendorCatalog(IEnumerable<VendorOffer> offers)
    {
        ArgumentNullException.ThrowIfNull(offers);
        _byItem = offers
            .Where(static offer => offer.ItemId != 0 && offer.NpcId != 0 && offer.Cost > 0)
            .GroupBy(static offer => offer.ItemId)
            .ToDictionary(
                static group => group.Key,
                static group => Order(Deduplicate(group)).ToArray());
        IsInitialized = true;
    }

    public bool IsInitialized { get; }

    public int ItemCount => _byItem.Count;

    public IEnumerable<VendorOffer> AllOffers => _byItem.Values.SelectMany(static offers => offers);

    public IReadOnlyList<VendorOffer> GetOffers(uint itemId)
        => _byItem.TryGetValue(itemId, out var offers) ? offers : [];

    /// <summary>
    /// Client offers first, with a missing position filled from <paramref name="npcLocations"/>
    /// (the client's Level sheet does not place most vendors). Snapshot exchange offers are
    /// added only where the client has no row for the same item, NPC and currency, and only
    /// for items <paramref name="knownItem"/> accepts (still present in this client).
    /// </summary>
    public static VendorCatalog Merge(
        IEnumerable<VendorOffer> client,
        IEnumerable<VendorOffer> snapshotExchange,
        IReadOnlyDictionary<uint, VendorNpcLocation> npcLocations,
        Func<uint, bool>? knownItem = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(snapshotExchange);
        ArgumentNullException.ThrowIfNull(npcLocations);
        var merged = new List<VendorOffer>();
        var clientKeys = new HashSet<(uint, uint, uint)>();
        foreach (var offer in client)
        {
            clientKeys.Add((offer.ItemId, offer.NpcId, offer.CostItemId));
            merged.Add(!offer.HasLocation && npcLocations.TryGetValue(offer.NpcId, out var location)
                ? offer with
                {
                    TerritoryName = location.TerritoryName,
                    MapX = location.MapX,
                    MapY = location.MapY,
                    NpcName = string.IsNullOrWhiteSpace(offer.NpcName) ? location.NpcName : offer.NpcName,
                }
                : offer);
        }

        foreach (var offer in snapshotExchange)
        {
            if (clientKeys.Contains((offer.ItemId, offer.NpcId, offer.CostItemId)))
                continue;
            if (knownItem is not null && !knownItem(offer.ItemId))
                continue;
            merged.Add(offer);
        }

        return new VendorCatalog(merged);
    }

    private static IEnumerable<VendorOffer> Deduplicate(IEnumerable<VendorOffer> offers)
        => offers
            .GroupBy(static offer => (offer.NpcId, offer.CostItemId, offer.Cost, offer.ReceiveCount))
            .Select(static group => group
                .OrderBy(static offer => offer.Origin)
                .ThenByDescending(static offer => offer.HasLocation)
                .First());

    private static IEnumerable<VendorOffer> Order(IEnumerable<VendorOffer> offers)
        => offers
            .OrderBy(static offer => offer.Currency)
            .ThenBy(static offer => offer.RequiresUnlock)
            .ThenBy(static offer => offer.GilUnitPrice ?? decimal.MaxValue)
            .ThenBy(static offer => offer.IsHousingDistrict)
            .ThenByDescending(static offer => offer.HasLocation)
            .ThenBy(static offer => offer.NpcId);
}

/// <summary>
/// Stand-in handed to planners at plugin construction; the game-data load publishes the
/// real catalog later. Until then no item is known as vendor-sold.
/// </summary>
public sealed class DeferredVendorCatalog : IVendorCatalog
{
    private volatile VendorCatalog? _current;

    public bool IsInitialized => _current is not null;

    public VendorCatalog? Current => _current;

    public void Publish(VendorCatalog catalog) => _current = catalog ?? throw new ArgumentNullException(nameof(catalog));

    public IReadOnlyList<VendorOffer> GetOffers(uint itemId) => _current?.GetOffers(itemId) ?? [];
}
