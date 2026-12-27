using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Lumina.Excel.Sheets;
using Ruri.Core.Travel;
using Ruri.Quests;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>The aethernets of the cities.</summary>
public sealed partial class DalamudQuestGame
{
    private const uint FoundationMain = 70;
    private const uint FirmamentNetwork = 1000;

    // TerritoryType.TerritoryIntendedUse. The gates lead into the open world and are often locked.
    private const uint OpenWorld = 1;

    private readonly ConcurrentDictionary<uint, IReadOnlyList<CityCrystal>> _cities = new();

    public async Task<IReadOnlyList<CityCrystal>> CityCrystalsAsync(uint territory, CancellationToken ct)
    {
        if (!_cities.TryGetValue(territory, out var known))
            known = _cities[territory] = await Task.Run(() => ReadCityAsync(territory, ct), ct).ConfigureAwait(false);
        return known.Count == 0
            ? known
            : await Run<IReadOnlyList<CityCrystal>>(
                () => _clientState.IsLoggedIn ? [.. known.Select(c => c with { Attuned = IsAttuned(c.Id) })] : [], ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<CityCrystal>> ReadCityAsync(uint territory, CancellationToken ct)
    {
        var sheet = _data.GetExcelSheet<Aetheryte>();
        var firmament = territory == QuestNameTable.FirmamentTerritory;
        // Into the Firmament one comes from Foundation.
        HashSet<byte> groups = firmament
            ? [sheet.GetRow(FoundationMain).AethernetGroup]
            : [.. sheet.Where(row => row.Territory.RowId == territory && IsCityRow(row)).Select(static row => row.AethernetGroup)];
        var result = new List<CityCrystal>();
        foreach (var row in sheet.Where(row => IsCityRow(row) && groups.Contains(row.AethernetGroup)))
        {
            var place = row.Territory.RowId;
            if (!(await AetherytePositionsAsync(place, ct).ConfigureAwait(false)).TryGetValue(row.RowId, out var position))
                continue;
            // Hidden rows have no crystal: airship landings and the like.
            result.Add(new CityCrystal(row.RowId, place, position, row.AethernetGroup, row.IsAetheryte, false)
            {
                CanBoard = !row.Invisible,
                Name = AethernetName(row),
            });
        }

        if (!firmament || result.Find(static c => c.Id == FoundationMain) is not { } foundation)
            return result;
        var places = _data.GetExcelSheet<PlaceName>();
        foreach (var (id, position) in await AetherytePositionsAsync(territory, ct).ConfigureAwait(false))
        {
            if (id == QuestNameTable.FirmamentEntrance)
            {
                result.Add(new CityCrystal(id, territory, position, foundation.Network, false, false)
                {
                    CanBoard = false,
                    OnlyFrom = FoundationMain,
                    Name = FirmamentEntry,
                });
            }
            else if (_names.FirmamentPlaces.TryGetValue(id, out var place))
            {
                result.Add(new CityCrystal(id, territory, position, FirmamentNetwork, false, false)
                {
                    Name = places.GetRowOrDefault(place)?.Name.ExtractText() ?? FirmamentEntry,
                });
            }
        }

        return result;
    }

    private static bool IsCityRow(Aetheryte row)
        => row.AethernetGroup != 0 && row.Territory.ValueNullable is { RowId: > 1, TerritoryIntendedUse.RowId: not OpenWorld };

    private static string AethernetName(Aetheryte row)
        => row.AethernetName.ValueNullable?.Name.ExtractText() is { Length: > 0 } name ? name : $"以太之晶 {row.RowId}";
}
