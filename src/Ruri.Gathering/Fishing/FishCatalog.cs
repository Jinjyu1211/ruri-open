using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using Ruri.Gathering.Data;

namespace Ruri.Gathering.Fishing;

internal sealed class FishSpotRecord
{
    public required uint           Id          { get; init; }
    public required string         Name        { get; init; }
    public required TerritoryInfo  Territory   { get; init; }
    public required Vector2        MapPosition { get; init; }
    public required int            Radius      { get; init; }
    public required Vector3?       MarkerWorld { get; init; }
    public required uint[]         PointIds    { get; init; }
    public AetheryteInfo?          Aetheryte   { get; set; }
}

internal sealed class FishRecord
{
    public required uint   ItemId        { get; init; }
    public required string Name          { get; init; }
    public required bool   IsSpearfish   { get; init; }
    public required bool   IsCollectable { get; init; }
    public List<FishSpotRecord> Spots    { get; } = [];

    // Catch data from the bundled fish database (defaults when the fish has no entry).
    public uint   BaitId;
    public uint[] Mooch       = [];
    public FishHookSet HookSet;
    public FishBite    Bite;
    public uint[] Weather     = [];
    public uint[] Transition  = [];
    public (int Start, int End)? Time;
    public (uint ItemId, int Count)[] Predators = [];
    public int    Intuition;
    public bool?  Snagging;
    public FishLure Lure;
    public bool   Ocean;
    public byte   SpearSize;
    public ushort SpearSpeed;
}

/// <summary>
/// Fish, fishing spots and catch data: spots and items from the client's sheets, catch
/// knowledge (bait, mooch chain, windows, predators) from the bundled fish_data.json, which is
/// GatherBuddyReborn's fish database exported as data.
/// </summary>
internal sealed class FishCatalog
{
    private const uint SpearfishSpotFlag = 1u << 31;

    private readonly FrozenDictionary<uint, FishRecord> _fish;
    private readonly FrozenDictionary<uint, string>     _itemNames;
    private readonly WeatherForecast _weather;
    private readonly NodePositions   _positions;
    private readonly FishingSpotPositions _standPoints;

    private FishCatalog(FrozenDictionary<uint, FishRecord> fish, FrozenDictionary<uint, string> itemNames, WeatherForecast weather,
        NodePositions positions, FishingSpotPositions standPoints)
    {
        _fish        = fish;
        _itemNames   = itemNames;
        _weather     = weather;
        _positions   = positions;
        _standPoints = standPoints;
        var lineSpots = fish.Values.SelectMany(f => f.Spots).Where(s => (s.Id & SpearfishSpotFlag) == 0).Select(s => s.Id).ToHashSet();
        LineSpotCount  = lineSpots.Count;
        StandSpotCount = lineSpots.Count(id => standPoints.Get(id, null).Count > 0);
    }

    public int Count => _fish.Count;

    /// <summary>Line-fishing spots that have a fish, and how many of them have stand positions.</summary>
    public int LineSpotCount  { get; }
    public int StandSpotCount { get; }

    public static FishCatalog Load(IDataManager data, GatheringCatalog catalog, WeatherForecast weather, NodePositions positions,
        FishingSpotPositions standPoints)
    {
        var itemSheet = data.GetExcelSheet<Item>();
        var fish      = new Dictionary<uint, FishRecord>();
        foreach (var row in data.GetExcelSheet<FishParameter>())
        {
            var itemId = row.Item.RowId;
            if (itemId == 0 || itemId >= 1_000_000 || !itemSheet.TryGetRow(itemId, out var item))
                continue;
            fish.TryAdd(itemId, new FishRecord
            {
                ItemId        = itemId,
                Name          = item.Name.ExtractText(),
                IsSpearfish   = false,
                IsCollectable = item.IsCollectable,
            });
        }

        var spearByRow = new Dictionary<uint, FishRecord>();
        foreach (var row in data.GetExcelSheet<SpearfishingItem>())
        {
            var itemId = row.Item.RowId;
            if (itemId == 0 || !itemSheet.TryGetRow(itemId, out var item))
                continue;
            var record = new FishRecord
            {
                ItemId        = itemId,
                Name          = item.Name.ExtractText(),
                IsSpearfish   = true,
                IsCollectable = item.IsCollectable,
            };
            fish.TryAdd(itemId, record);
            spearByRow[row.RowId] = fish[itemId];
        }

        foreach (var row in data.GetExcelSheet<FishingSpot>())
        {
            if (!((row.PlaceName.RowId != 0 || row.RowId >= 10_017) && (row.TerritoryType.RowId > 0 || row.RowId == 10_000 || row.RowId >= 10_017)))
                continue;
            if (!catalog.Territories.TryGetValue(SpotTerritory(row.RowId, row.TerritoryType.RowId), out var territory))
                continue;

            var spot = MakeSpot(row.RowId, row.PlaceName.ValueNullable?.Name.ExtractText() ?? territory.Name, territory, row.X, row.Z, row.Radius, []);
            foreach (var itemRef in row.Item)
                if (itemRef.RowId != 0 && fish.TryGetValue(itemRef.RowId, out var record) && !record.IsSpearfish)
                    record.Spots.Add(spot);
        }

        var pointsByBase = new Dictionary<uint, List<uint>>();
        foreach (var point in data.GetExcelSheet<GatheringPoint>())
        {
            if (!pointsByBase.TryGetValue(point.GatheringPointBase.RowId, out var list))
                pointsByBase[point.GatheringPointBase.RowId] = list = [];
            list.Add(point.RowId);
        }

        foreach (var row in data.GetExcelSheet<SpearfishingNotebook>())
        {
            if (!catalog.Territories.TryGetValue(row.TerritoryType.RowId, out var territory))
                continue;
            var nodeBase = row.GatheringPointBase.ValueNullable;
            var points   = pointsByBase.TryGetValue(row.GatheringPointBase.RowId, out var p) ? p.ToArray() : [];
            var spot     = MakeSpot(row.RowId | SpearfishSpotFlag, row.PlaceName.ValueNullable?.Name.ExtractText() ?? territory.Name, territory, row.X, row.Y, row.Radius, points);
            if (nodeBase == null)
                continue;
            foreach (var itemRef in nodeBase.Value.Item)
                if (spearByRow.TryGetValue(itemRef.RowId, out var record))
                    record.Spots.Add(spot);
        }

        ApplyCatchData(fish);

        var names = new Dictionary<uint, string>();
        foreach (var record in fish.Values)
            if (record.BaitId != 0 && !names.ContainsKey(record.BaitId) && itemSheet.TryGetRow(record.BaitId, out var bait))
                names[record.BaitId] = bait.Name.ExtractText();

        return new FishCatalog(
            fish.Where(kv => kv.Value.Spots.Count > 0).ToFrozenDictionary(),
            names.ToFrozenDictionary(),
            weather,
            positions,
            standPoints);
    }

    public bool TryGet(uint itemId, bool preferBestWindow, DateTimeOffset now, out FishInfo? info, out string detail)
    {
        info = null;
        if (!_fish.TryGetValue(itemId, out var fish))
        {
            detail = $"鱼类数据中没有物品 {itemId}。";
            return false;
        }

        var spots = new FishSpotInfo[fish.Spots.Count];
        FishSpotInfo? best = null;
        var bestWindow = UptimeWindow.Never;
        for (var i = 0; i < fish.Spots.Count; i++)
        {
            var window = NextWindow(fish, fish.Spots[i], now);
            spots[i] = ToInfo(fish.Spots[i]) with { Window = window };
            if (preferBestWindow && (best == null || IsBetter(window, bestWindow, now, spots[i].StandPoints.Count > 0, best.StandPoints.Count > 0)))
            {
                best       = spots[i];
                bestWindow = window;
            }
        }

        info = new FishInfo(
            fish.ItemId,
            fish.Name,
            fish.BaitId,
            _itemNames.GetValueOrDefault(fish.BaitId, string.Empty),
            best ?? spots[0],
            spots)
        {
            Bite             = fish.Bite,
            HookSet          = fish.HookSet,
            MoochChain       = fish.Mooch,
            Predators        = fish.Predators,
            IntuitionSeconds = fish.Intuition,
            RequiresSnagging = fish.Snagging,
            Lure             = fish.Lure,
            IsSpearfish      = fish.IsSpearfish,
            IsCollectable    = fish.IsCollectable,
            SpearfishSize    = fish.IsSpearfish ? fish.SpearSize : (byte)0,
            SpearfishSpeed   = fish.IsSpearfish ? fish.SpearSpeed : (ushort)0,
        };
        detail = $"{fish.Name}：{spots.Length} 个钓场";
        return true;
    }

    /// <summary>
    /// The window in which the fish can be caught at <paramref name="spot"/>: weather of the
    /// current period, weather of the previous period and the Eorzean time of day must all match.
    /// Ocean fish (voyage-only) and fish without restrictions report Always.
    /// </summary>
    internal UptimeWindow NextWindow(FishRecord fish, FishSpotRecord spot, DateTimeOffset now)
    {
        if (fish.Ocean || fish.Weather.Length == 0 && fish.Transition.Length == 0 && fish.Time == null)
            return UptimeWindow.Always;

        var rateId = spot.Territory.WeatherRateId;
        var period = WeatherForecast.PeriodStart(now);
        var previousWeather = _weather.WeatherAt(rateId, period.AddMilliseconds(-WeatherForecast.PeriodMilliseconds));
        // Search ~10 real days of weather periods; rare fish windows are well inside that.
        for (var i = 0; i < 620; i++)
        {
            var currentWeather = _weather.WeatherAt(rateId, period);
            var weatherOk = (fish.Weather.Length == 0 || Array.IndexOf(fish.Weather, currentWeather) >= 0)
             && (fish.Transition.Length == 0 || Array.IndexOf(fish.Transition, previousWeather) >= 0);
            if (weatherOk)
            {
                var periodEnd = period.AddMilliseconds(WeatherForecast.PeriodMilliseconds);
                var window = fish.Time is { } time
                    ? EorzeaTime.FirstTimeOverlap(period, periodEnd, time.Start, time.End, now)
                    : new UptimeWindow(period, periodEnd);
                if (!window.IsNever && window.End > now)
                    return window;
            }

            previousWeather = currentWeather;
            period = period.AddMilliseconds(WeatherForecast.PeriodMilliseconds);
        }

        return UptimeWindow.Never;
    }

    /// <summary>
    /// Open windows beat closed ones; between equally open spots one with known stand positions
    /// wins (navigation to a bare map marker is a guess), then the longer / sooner window.
    /// </summary>
    internal static bool IsBetter(UptimeWindow candidate, UptimeWindow current, DateTimeOffset now, bool candidateHasStand = false,
        bool currentHasStand = false)
    {
        var candidateActive = candidate.Contains(now) || candidate.IsAlways;
        var currentActive   = current.Contains(now) || current.IsAlways;
        if (candidateActive != currentActive)
            return candidateActive;
        if (candidateHasStand != currentHasStand)
            return candidateHasStand;
        if (candidateActive)
            return candidate.End > current.End;
        return candidate.Start < current.Start;
    }

    private static FishSpotRecord MakeSpot(uint id, string name, TerritoryInfo territory, float x, float z, ushort radius, uint[] points)
    {
        Vector3? marker = x == 0 && z == 0
            ? null
            : new Vector3((x - 1024f) / territory.SizeFactor - territory.MapOffsetX, 0, (z - 1024f) / territory.SizeFactor - territory.MapOffsetY);
        var mapPosition = new Vector2(2f * x / territory.SizeFactor + 100f, 2f * z / territory.SizeFactor + 100f);
        return new FishSpotRecord
        {
            Id          = id,
            Name        = name,
            Territory   = territory,
            MapPosition = mapPosition,
            Radius      = radius / 7,
            MarkerWorld = marker,
            PointIds    = points,
            Aetheryte   = territory.Aetherytes.Count == 0
                ? null
                : territory.Aetherytes.MinBy(a => Vector2.DistanceSquared(a.MapPosition, mapPosition)),
        };
    }

    private FishSpotInfo ToInfo(FishSpotRecord spot)
        => new(
            spot.Id,
            spot.Name,
            spot.Territory.Id,
            spot.Territory.Name,
            spot.Territory.MapId,
            (int)spot.MapPosition.X,
            (int)spot.MapPosition.Y,
            spot.Radius,
            spot.Aetheryte?.Id ?? 0,
            spot.Aetheryte?.Name ?? string.Empty,
            spot.PointIds.SelectMany(_positions.Get).ToArray(),
            spot.MarkerWorld)
        {
            StandPoints = (spot.Id & SpearfishSpotFlag) == 0 ? _standPoints.Get(spot.Id, spot.MarkerWorld) : [],
        };

    /// <summary>Client sheets list some newer spots under placeholder territories; these are their real zones.</summary>
    private static uint SpotTerritory(uint row, uint sheetTerritory)
        => row switch
        {
            10_000                => 759,
            > 10_016 and < 10_026 => GatheringCatalog.DiademTerritory,
            > 10_025 and < 10_031 => 1073,
            > 10_030 and < 10_040 => 1237,
            > 10_042 and < 10_094 => 1237,
            10_096                => 1237,
            > 10_107 and < 10_136 => 1291,
            > 10_136 and < 10_145 => 1291,
            > 10_146 and < 10_156 => 1291,
            > 10_162 and < 10_193 => 1310,
            > 10_200 and < 10_231 => 1319,
            _                     => sheetTerritory,
        };

    private static void ApplyCatchData(Dictionary<uint, FishRecord> fish)
    {
        using var stream = typeof(FishCatalog).Assembly.GetManifestResourceStream("Ruri.Gathering.Data.fish_data.json")
         ?? throw new FileNotFoundException("fish_data.json resource missing");
        using var doc = JsonDocument.Parse(stream);
        foreach (var entry in doc.RootElement.GetProperty("fish").EnumerateArray())
        {
            if (!fish.TryGetValue(entry.GetProperty("id").GetUInt32(), out var record))
                continue;

            if (entry.TryGetProperty("bait", out var bait))
                record.BaitId = bait.GetUInt32();
            if (entry.TryGetProperty("mooch", out var mooch))
                record.Mooch = mooch.EnumerateArray().Select(m => m.GetUInt32()).ToArray();
            if (entry.TryGetProperty("hookSet", out var hook))
                record.HookSet = hook.GetString() switch { "Precise" => FishHookSet.Precise, "Powerful" => FishHookSet.Powerful, _ => FishHookSet.Unknown };
            if (entry.TryGetProperty("bite", out var bite))
                record.Bite = bite.GetString() switch { "Weak" => FishBite.Weak, "Strong" => FishBite.Strong, "Legendary" => FishBite.Legendary, _ => FishBite.Unknown };
            if (entry.TryGetProperty("weather", out var weather))
                record.Weather = weather.EnumerateArray().Select(w => w.GetUInt32()).ToArray();
            if (entry.TryGetProperty("transition", out var transition))
                record.Transition = transition.EnumerateArray().Select(w => w.GetUInt32()).ToArray();
            if (entry.TryGetProperty("time", out var time))
                record.Time = (time[0].GetInt32(), time[1].GetInt32());
            if (entry.TryGetProperty("predators", out var predators))
                record.Predators = predators.EnumerateArray().Select(p => (p[0].GetUInt32(), p[1].GetInt32())).ToArray();
            if (entry.TryGetProperty("intuition", out var intuition))
                record.Intuition = intuition.GetInt32();
            if (entry.TryGetProperty("snagging", out var snag))
                record.Snagging = snag.GetString() switch { "Required" => true, "None" => false, _ => null };
            if (entry.TryGetProperty("lure", out var lure))
                record.Lure = lure.GetString() switch { "Ambitious" => FishLure.Ambitious, "Modest" => FishLure.Modest, _ => FishLure.None };
            record.Ocean = entry.TryGetProperty("oceanTime", out _);
            if (entry.TryGetProperty("spearSize", out var size))
                record.SpearSize = size.GetString() switch { "Small" => 1, "Average" => 2, "Large" => 3, _ => 0 };
            if (entry.TryGetProperty("spearSpeed", out var speed))
                record.SpearSpeed = speed.GetString() switch
                {
                    "SuperSlow"     => 100,
                    "ExtremelySlow" => 150,
                    "VerySlow"      => 200,
                    "Slow"          => 250,
                    "Average"       => 300,
                    "Fast"          => 350,
                    "VeryFast"      => 400,
                    "ExtremelyFast" => 450,
                    "SuperFast"     => 500,
                    "HyperFast"     => 550,
                    "LynFast"       => 600,
                    _               => 0,
                };
        }

        // A "bait" that is itself a fish means mooching: walk the chain down to real tackle.
        foreach (var record in fish.Values)
            ResolveMoochChain(record, fish, depth: 0);
    }

    private static (uint Bait, uint[] Chain) ResolveMoochChain(FishRecord record, Dictionary<uint, FishRecord> fish, int depth)
    {
        if (depth > 8)
            return (0, []);
        if (record.BaitId != 0 && fish.ContainsKey(record.BaitId))
        {
            record.Mooch  = [record.BaitId];
            record.BaitId = 0;
        }

        if (record.BaitId != 0 || record.Mooch.Length == 0)
            return (record.BaitId, record.Mooch);
        if (!fish.TryGetValue(record.Mooch[0], out var first))
            return (record.BaitId, record.Mooch);

        var (bait, chain) = ResolveMoochChain(first, fish, depth + 1);
        if (bait == 0)
            return (0, record.Mooch);

        record.BaitId = bait;
        record.Mooch  = chain.Concat(record.Mooch).Distinct().ToArray();
        return (record.BaitId, record.Mooch);
    }
}
