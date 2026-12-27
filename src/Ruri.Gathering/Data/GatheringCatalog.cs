using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;

namespace Ruri.Gathering.Data;

/// <summary>
/// Land gathering data read once from the client's sheets: items, nodes, territories and
/// aetherytes, indexed for O(1) lookups by item id, node base id and gathering point id.
/// </summary>
public sealed class GatheringCatalog
{
    public const uint DiademTerritory   = 939;
    public const uint FirmamentTerritory = 886;

    /// <summary>Diadem clouded node bases and the umbral weather that brings them up.</summary>
    private static readonly Dictionary<uint, uint> UmbralWeatherByBase = new()
    {
        [798] = 133, // Umbral Flare
        [799] = 135, // Umbral Levin
        [800] = 136, // Umbral Tempest
        [801] = 134, // Umbral Duststorms
    };

    private GatheringCatalog(
        FrozenDictionary<uint, GatherItemInfo> items,
        FrozenDictionary<uint, NodeInfo> nodes,
        FrozenDictionary<uint, NodeInfo> nodesByPoint,
        FrozenDictionary<uint, TerritoryInfo> territories,
        FrozenDictionary<uint, AetheryteInfo> aetherytes,
        FrozenSet<uint> reducible)
    {
        ReducibleItems = reducible;
        Items        = items;
        Nodes        = nodes;
        NodesByPoint = nodesByPoint;
        Territories  = territories;
        Aetherytes   = aetherytes;
    }

    public FrozenDictionary<uint, GatherItemInfo> Items        { get; }
    public FrozenDictionary<uint, NodeInfo>       Nodes        { get; }
    public FrozenDictionary<uint, NodeInfo>       NodesByPoint { get; }
    public FrozenDictionary<uint, TerritoryInfo>  Territories  { get; }
    public FrozenDictionary<uint, AetheryteInfo>  Aetherytes   { get; }

    /// <summary>Items that aetherial reduction accepts (as collectables).</summary>
    public FrozenSet<uint> ReducibleItems { get; }

    public static GatheringCatalog Load(IDataManager data)
    {
        var territories = LoadTerritories(data);
        var aetherytes  = LoadAetherytes(data, territories);

        // Gathering items, keyed by GatheringItem row id. The Diadem has several rows per item;
        // the newest row wins.
        var itemSheet = data.GetExcelSheet<Item>();
        var byGatheringId = new Dictionary<uint, GatherItemInfo>();
        var byItemId      = new Dictionary<uint, GatherItemInfo>();
        var reducible     = new HashSet<uint>();
        foreach (var row in data.GetExcelSheet<GatheringItem>())
        {
            var itemId = row.Item.RowId;
            if (itemId == 0 || itemId >= 1_000_000 || !itemSheet.TryGetRow(itemId, out var item) || item.Name.IsEmpty)
                continue;
            if (item.AetherialReduce != 0)
                reducible.Add(itemId);

            var info = new GatherItemInfo
            {
                ItemId          = itemId,
                GatheringItemId = row.RowId,
                Name            = item.Name.ExtractText(),
                Level           = row.GatheringItemLevel.ValueNullable?.GatheringItemLevel ?? 0,
                Hidden          = row.IsHidden,
                Collectable     = item.IsCollectable,
                Crystal         = item.FilterGroup == 11,
                TreasureMap     = item.FilterGroup == 18,
            };
            if (byItemId.TryGetValue(itemId, out var existing) && existing.GatheringItemId > row.RowId)
                info = existing;
            byItemId[itemId]          = info;
            byGatheringId[row.RowId]  = info;
        }

        // Gathering point rows grouped by their base. Invalid territories are skipped.
        var pointsByBase   = new Dictionary<uint, List<GatheringPoint>>();
        foreach (var point in data.GetExcelSheet<GatheringPoint>())
        {
            var territory = point.TerritoryType.RowId;
            if (territory < 2)
                continue;
            if (!pointsByBase.TryGetValue(point.GatheringPointBase.RowId, out var list))
                pointsByBase[point.GatheringPointBase.RowId] = list = [];
            list.Add(point);
        }

        var hiddenItemsByPoint = new Dictionary<uint, List<uint>>();
        foreach (var subrows in data.GetSubrowExcelSheet<GatheringItemPoint>())
        foreach (var row in subrows)
        {
            if (!hiddenItemsByPoint.TryGetValue(row.GatheringPoint.RowId, out var list))
                hiddenItemsByPoint[row.GatheringPoint.RowId] = list = [];
            list.Add(row.RowId);
        }

        var exported   = data.GetExcelSheet<ExportedGatheringPoint>();
        var transients = data.GetExcelSheet<GatheringPointTransient>();
        var nodes        = new Dictionary<uint, NodeInfo>();
        var nodesByPoint = new Dictionary<uint, NodeInfo>();
        foreach (var nodeBase in data.GetExcelSheet<GatheringPointBase>())
        {
            var type = nodeBase.GatheringType.RowId;
            if (type > 3 || !pointsByBase.TryGetValue(nodeBase.RowId, out var points))
                continue;

            // The Diadem of earlier phases (901, 929) cannot be entered any more; the current one lists the
            // materials that are still gathered there itself.
            var first       = points[0];
            var territoryId = first.TerritoryType.RowId;
            if (territoryId is 901 or 929)
                continue;
            if (!territories.TryGetValue(territoryId, out var territory))
                continue;

            var (kind, uptime) = ReadUptime(first, transients);
            Vector2? center = exported.TryGetRow(nodeBase.RowId, out var coords) ? new Vector2(coords.X, coords.Y) : null;
            var node = new NodeInfo
            {
                BaseId    = nodeBase.RowId,
                Job       = type <= 1 ? GatherJob.Miner : GatherJob.Botanist,
                Level     = nodeBase.GatheringLevel,
                Kind      = kind,
                Uptime    = uptime,
                Territory = territory,
                PlaceName = first.PlaceName.ValueNullable?.Name.ExtractText() ?? territory.Name,
                PointIds  = points.Select(p => p.RowId).ToArray(),
                Center    = center,
                Radius    = coords.RowId == nodeBase.RowId && center != null ? coords.Radius : 10,
                UmbralWeather = kind == NodeKind.Clouded ? UmbralWeatherByBase.GetValueOrDefault(nodeBase.RowId) : 0,
            };

            foreach (var gatheringItem in nodeBase.Item)
                AddItem(node, gatheringItem.RowId, byGatheringId);
            foreach (var point in points)
                if (hiddenItemsByPoint.TryGetValue(point.RowId, out var hidden))
                    foreach (var gatheringItemId in hidden)
                        if (!(kind == NodeKind.Ephemeral && byGatheringId.TryGetValue(gatheringItemId, out var g) && g.Crystal))
                            AddItem(node, gatheringItemId, byGatheringId);

            if (node.Items.Count == 0)
                continue;

            node.ClosestAetheryte = ClosestAetheryte(node);
            nodes[node.BaseId] = node;
            foreach (var pointId in node.PointIds)
                nodesByPoint[pointId] = node;
        }

        foreach (var item in byItemId.Values)
            item.Nodes.Sort((a, b) => a.Kind.CompareTo(b.Kind));

        return new GatheringCatalog(
            byItemId.Where(kv => kv.Value.Nodes.Count > 0).ToFrozenDictionary(),
            nodes.ToFrozenDictionary(),
            nodesByPoint.ToFrozenDictionary(),
            territories.ToFrozenDictionary(),
            aetherytes.ToFrozenDictionary(),
            reducible.ToFrozenSet());
    }

    private static void AddItem(NodeInfo node, uint gatheringItemId, Dictionary<uint, GatherItemInfo> byGatheringId)
    {
        if (gatheringItemId == 0 || !byGatheringId.TryGetValue(gatheringItemId, out var item) || node.Items.Contains(item))
            return;
        node.Items.Add(item);
        item.Nodes.Add(node);
    }

    private static (NodeKind, HourMask) ReadUptime(GatheringPoint point, Lumina.Excel.ExcelSheet<GatheringPointTransient> transients)
    {
        if (point.Type == 8)
            return (NodeKind.Clouded, HourMask.AllDay);
        if (!transients.TryGetRow(point.RowId, out var transient))
            return (NodeKind.Regular, HourMask.AllDay);

        if (transient.GatheringRarePopTimeTable.RowId == 0)
        {
            var mask = HourMask.FromHhmm(transient.EphemeralStartTime, transient.EphemeralEndTime);
            return mask.IsAlwaysUp ? (NodeKind.Regular, mask) : (NodeKind.Ephemeral, mask);
        }

        var table  = transient.GatheringRarePopTimeTable.Value;
        var bits   = 0u;
        var starts = table.StartTime.ToArray();
        var spans  = table.Duration.ToArray();
        for (var i = 0; i < Math.Min(starts.Length, spans.Length); i++)
        {
            if (spans[i] == 0)
                continue;

            // Durations are written like clock values (160 = 1h60m = 2h).
            var minutes = spans[i] / 100 * 60 + spans[i] % 100;
            var startMinutes = starts[i] / 100 * 60 + starts[i] % 100;
            var endMinutes = (startMinutes + minutes) % 1440;
            bits |= HourMask.FromHhmm(starts[i], endMinutes / 60 * 100 + endMinutes % 60).Bits;
        }

        var rare = new HourMask(bits);
        if (rare.IsAlwaysUp)
            return (NodeKind.Regular, rare);

        var legendary = point.GatheringSubCategory.ValueNullable?.Item.RowId is > 0;
        return (legendary ? NodeKind.Legendary : NodeKind.Unspoiled, rare);
    }

    private static AetheryteInfo? ClosestAetheryte(NodeInfo node)
    {
        if (node.Territory.Aetherytes.Count == 0)
            return null;
        if (node.Center is not { } center)
            return node.Territory.Aetherytes[0];

        var mapPos = node.Territory.WorldToMap(center);
        return node.Territory.Aetherytes.MinBy(a => Vector2.DistanceSquared(a.MapPosition, mapPos));
    }

    private static Dictionary<uint, TerritoryInfo> LoadTerritories(IDataManager data)
    {
        var result = new Dictionary<uint, TerritoryInfo>();
        foreach (var row in data.GetExcelSheet<TerritoryType>())
        {
            if (row.RowId < 2)
                continue;
            var map = row.Map.ValueNullable;
            result[row.RowId] = new TerritoryInfo
            {
                Id               = row.RowId,
                Name             = row.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty,
                MapId            = row.Map.RowId,
                SizeFactor       = (map?.SizeFactor ?? 100) / 100f,
                MapOffsetX       = map?.OffsetX ?? 0,
                MapOffsetY       = map?.OffsetY ?? 0,
                AetherCurrentSet = row.AetherCurrentCompFlgSet.RowId,
                WeatherRateId    = row.WeatherRate.RowId,
            };
        }

        return result;
    }

    private static Dictionary<uint, AetheryteInfo> LoadAetherytes(IDataManager data, Dictionary<uint, TerritoryInfo> territories)
    {
        // One pass over map markers instead of a search per aetheryte.
        var markers = new Dictionary<uint, Vector2>();
        foreach (var subrows in data.GetSubrowExcelSheet<MapMarker>())
        foreach (var marker in subrows)
            if (marker.DataType == 3 && marker.DataKey.RowId != 0)
                markers.TryAdd(marker.DataKey.RowId, new Vector2(marker.X, marker.Y));

        var result = new Dictionary<uint, AetheryteInfo>();
        foreach (var row in data.GetExcelSheet<Aetheryte>())
        {
            if (!row.IsAetheryte || row.RowId <= 1 || row.PlaceName.RowId == 0)
                continue;
            if (!territories.TryGetValue(row.Territory.RowId, out var territory))
                continue;

            var mapPosition = markers.TryGetValue(row.RowId, out var marker)
                ? new Vector2(2f * marker.X / territory.SizeFactor + 100f, 2f * marker.Y / territory.SizeFactor + 100f)
                : Vector2.Zero;
            var info = new AetheryteInfo
            {
                Id          = row.RowId,
                Name        = row.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty,
                TerritoryId = territory.Id,
                MapPosition = mapPosition,
                // Map markers are texture pixels: pixel = (world + offset) * size + 1024.
                WorldPosition = markers.TryGetValue(row.RowId, out var pixel)
                    ? new Vector2(
                        (pixel.X - 1024f) / territory.SizeFactor - territory.MapOffsetX,
                        (pixel.Y - 1024f) / territory.SizeFactor - territory.MapOffsetY)
                    : null,
            };
            result[row.RowId] = info;
            territory.Aetherytes.Add(info);
        }

        return result;
    }
}
