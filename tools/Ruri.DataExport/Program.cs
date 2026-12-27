using System;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lumina;
using Lumina.Data;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Catalog;

namespace Ruri.DataExport;

/// <summary>
/// Usage: Ruri.DataExport --sqpack PATH --out DIR
/// Writes client-vendors.json and client-crafter-gear.json (same readers the plugin runs).
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        string? sqpack = null;
        string? garland = null;
        var output = ".";
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--sqpack": sqpack = args[++index]; break;
                case "--out": output = args[++index]; break;
                case "--garland": garland = args[++index]; break;
            }
        }

        if (sqpack is null)
        {
            Console.Error.WriteLine("--sqpack PATH is required");
            return 2;
        }

        var data = new GameData(sqpack, new LuminaOptions { DefaultExcelLanguage = Language.ChineseSimplified });
        Directory.CreateDirectory(output);
        var json = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Converters = { new JsonStringEnumConverter() },
        };

        var vendors = ClientVendorCatalogBuilder.Build(data.Excel);
        File.WriteAllText(Path.Combine(output, "client-vendors.json"), JsonSerializer.Serialize(vendors, json));
        Console.WriteLine($"vendor offers: {vendors.Count}, items: {vendors.Select(o => o.ItemId).Distinct().Count()}, "
                          + $"npcs: {vendors.Select(o => o.NpcId).Distinct().Count()}, "
                          + $"located: {vendors.Count(o => o.HasLocation)}");

        var itemSheet = data.Excel.GetSheet<Lumina.Excel.Sheets.Item>();
        var names = vendors.Select(o => o.ItemId).Distinct()
            .ToDictionary(id => id.ToString(), id => itemSheet.GetRowOrDefault(id)?.Name.ExtractText() ?? string.Empty);
        File.WriteAllText(Path.Combine(output, "client-vendor-item-names.json"), JsonSerializer.Serialize(names, json));

        var gear = ClientCrafterGearReader.Read(data.Excel);
        File.WriteAllText(Path.Combine(output, "client-crafter-gear.json"), JsonSerializer.Serialize(gear, json));
        Console.WriteLine($"crafter/gatherer gear: {gear.Count}");

        if (garland is not null)
        {
            // Same merge the plugin runs at load (GameCatalogLoader), against the bundled files.
            string? Name(uint id) => itemSheet.GetRowOrDefault(id)?.Name.ExtractText();
            bool Known(uint id) => itemSheet.GetRowOrDefault(id) is { } row && !row.Name.IsEmpty;
            using var vendorStream = File.OpenRead(Path.Combine(garland, "garland-vendors.json"));
            var snapshot = Ruri.Core.Catalog.GarlandSnapshot.ReadVendors(vendorStream, Name);
            var merged = Ruri.Core.Catalog.VendorCatalog.Merge(vendors, snapshot.ExchangeOffers, snapshot.NpcLocations, Known);
            var all = merged.AllOffers.ToArray();
            Console.WriteLine($"merged: {merged.ItemCount} items, {all.Length} offers, located {all.Count(o => o.HasLocation)}, "
                              + $"snapshot exchanges kept {all.Count(o => o.Origin == Ruri.Core.Catalog.VendorOfferOrigin.Garland)}");
            foreach (var id in new uint[] { 4850, 5497, 43858, 27897 })
            {
                var best = merged.BestGilOffer(id) ?? merged.GetOffers(id).FirstOrDefault();
                Console.WriteLine($"  {id} {Name(id)}: {merged.GetOffers(id).Count} offers; best {best?.NpcName} {best?.TerritoryName} "
                                  + $"({best?.MapX:0.0},{best?.MapY:0.0}) {best?.CostItemName} {best?.Cost}");
            }

            using var gearStream = File.OpenRead(Path.Combine(garland, "garland-crafter-gear.json"));
            var gearCatalog = Ruri.Core.Catalog.CrafterGearCatalog.Merge(
                gear.Where(g => g.Stats.Count > 0), Ruri.Core.Catalog.GarlandSnapshot.ReadGearSources(gearStream, Name));
            Console.WriteLine($"gear merged: {gearCatalog.All.Count}, with sources {gearCatalog.All.Count(g => g.Sources.Count > 0)}");
            var sample = gearCatalog.All.Where(g => g.ClassJobIds.Contains(8u)).OrderByDescending(g => g.ItemLevel).First();
            Console.WriteLine($"  top CRP: {sample.Name} {sample.Slot} ilvl {sample.ItemLevel} "
                              + string.Join(", ", sample.Stats.Select(s => $"{s.Name} {s.Nq}/{s.Hq}"))
                              + " | " + string.Join("; ", sample.Sources.Take(3).Select(s => $"{s.Kind} {s.Detail} {s.CostItemName} {s.Cost}")));
        }
        return 0;
    }
}
