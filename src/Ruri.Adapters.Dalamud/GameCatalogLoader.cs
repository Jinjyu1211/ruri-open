using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Dalamud.Plugin.Services;
using Ruri.Core.Catalog;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Builds the NPC shop and crafter/gatherer gear catalogs at game-data load: client sheets
/// first (runtime truth, follows every patch), then the bundled garlandtools.cn snapshot for
/// what the client rows cannot express (scrip exchanges, vendor positions, gear sources).
/// </summary>
public static class GameCatalogLoader
{
    internal const string VendorResource = "Ruri.Adapters.Dalamud.Data.garland-vendors.json";
    internal const string GearResource = "Ruri.Adapters.Dalamud.Data.garland-crafter-gear.json";

    public sealed record Result(VendorCatalog Vendors, CrafterGearCatalog Gear, string Summary);

    public static Result Load(
        IDataManager dataManager,
        Func<uint, string?> itemName,
        Func<uint, bool> knownItem,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataManager);
        var clientOffers = ClientVendorCatalogBuilder.Build(dataManager.Excel, cancellationToken);
        var snapshot = ReadVendorSnapshot(itemName);
        var vendors = VendorCatalog.Merge(
            clientOffers,
            snapshot?.ExchangeOffers ?? [],
            snapshot?.NpcLocations ?? new Dictionary<uint, VendorNpcLocation>(),
            knownItem);

        var clientGear = ClientCrafterGearReader.Read(dataManager.Excel, cancellationToken)
            .Where(static item => item.Stats.Count > 0)
            .ToArray();
        var gear = CrafterGearCatalog.Merge(clientGear, ReadGearSnapshot(itemName));

        var located = vendors.AllOffers.Count(static offer => offer.HasLocation);
        var summary = $"NPC shops: {vendors.ItemCount} items, {vendors.AllOffers.Count()} offers "
                      + $"({located} located; client {clientOffers.Count}, snapshot "
                      + $"{snapshot?.ExchangeOffers.Count ?? 0} exchanges from {snapshot?.FetchedOn ?? "-"}); "
                      + $"crafter/gatherer gear: {gear.All.Count} ({gear.All.Count(static g => g.Sources.Count > 0)} with sources).";
        return new Result(vendors, gear, summary);
    }

    private static GarlandSnapshot.VendorData? ReadVendorSnapshot(Func<uint, string?> itemName)
    {
        using var stream = Open(VendorResource);
        return stream is null ? null : GarlandSnapshot.ReadVendors(stream, itemName);
    }

    private static IReadOnlyDictionary<uint, IReadOnlyList<GearAcquisition>> ReadGearSnapshot(Func<uint, string?> itemName)
    {
        using var stream = Open(GearResource);
        return stream is null
            ? new Dictionary<uint, IReadOnlyList<GearAcquisition>>()
            : GarlandSnapshot.ReadGearSources(stream, itemName);
    }

    private static Stream? Open(string name) => typeof(GameCatalogLoader).Assembly.GetManifestResourceStream(name);
}
