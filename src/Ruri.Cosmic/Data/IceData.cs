using System.Numerics;
using System.Text.Json;

namespace Ruri.Cosmic.Data;

/// <summary>A red alert event spot and the red alert NPC menu entry that leads there.</summary>
public sealed record CriticalSpot(uint MarkerId, Vector3 Position, int NpcOptionIndex);

/// <summary>
/// Readers for the game-fact data exported from upstream (see Data/ice/NOTICE.md:
/// coordinates, ids and base scores only, no code). Checked against the
/// CN sheets: every route id is a gathering map marker used by a mission, every node BaseId is a
/// GatheringPoint row inside its marker circle, all 36 fishing areas match a marker centre and all
/// 40 red alert spots are icon-63886 markers. Positions remain Pending Manual Validation.
/// </summary>
public static class IceData
{
    private static Vector3 V(JsonElement e) => new(e.GetProperty("x").GetSingle(), e.GetProperty("y").GetSingle(), e.GetProperty("z").GetSingle());

    private static bool Has(JsonElement e, string name, out JsonElement value)
        => e.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;

    public static IReadOnlyList<GatherRoute> ParseRoutes(string json)
    {
        var routes = new List<GatherRoute>();
        using var doc = JsonDocument.Parse(json);
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            var route = new GatherRoute
            {
                Id = r.GetProperty("route_id").GetUInt32(),
                Territory = (ushort)r.GetProperty("territory_id").GetUInt32(),
                Job = (byte)r.GetProperty("gathering_job_id").GetUInt32(),
                Author = "ice-data",
            };
            if (Has(r, "nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
            {
                route.Nodes = [];
                foreach (var n in nodes.EnumerateArray())
                {
                    route.Nodes.Add(new RouteNode
                    {
                        BaseId = n.GetProperty("node_base_id").GetUInt32(),
                        Position = Vec3Dto.From(V(n.GetProperty("position"))),
                        Stand = Has(n, "land_zone", out var land) ? Vec3Dto.From(V(land)) : null,
                        SectorStart = n.GetProperty("radius_start").GetSingle(),
                        SectorEnd = n.GetProperty("radius_end").GetSingle(),
                        MinDistance = n.GetProperty("min_distance").GetSingle(),
                        MaxDistance = n.GetProperty("max_distance").GetSingle(),
                        SectorRecorded = true,
                    });
                }
            }

            routes.Add(route);
        }

        return routes;
    }

    public sealed record FishingAreaData(ushort Territory, float CenterX, float CenterZ, IReadOnlyList<FishingSpot> Spots);

    public static IReadOnlyList<FishingAreaData> ParseFishing(string json)
    {
        var list = new List<FishingAreaData>();
        using var doc = JsonDocument.Parse(json);
        foreach (var a in doc.RootElement.EnumerateArray())
        {
            var c = a.GetProperty("mission_area_center_xz");
            var spots = a.GetProperty("spots").EnumerateArray().Select(s => new FishingSpot
            {
                Stand = Vec3Dto.From(V(s.GetProperty("fishing_position"))),
                Face = Vec3Dto.From(V(s.GetProperty("face_position"))),
                Tolerance = s.TryGetProperty("rotation_tolerance", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetSingle() : 0.1f,
            }).ToArray();
            list.Add(new FishingAreaData((ushort)a.GetProperty("territory_id").GetUInt32(), c[0].GetSingle(), c[1].GetSingle(), spots));
        }

        return list;
    }

    /// <summary>Attach fishing areas to mission markers by centre (fishing missions only).</summary>
    public static IEnumerable<FishingArea> MatchFishingAreas(IEnumerable<FishingAreaData> areas, MissionCatalog catalog)
    {
        foreach (var a in areas)
        {
            var m = catalog.OnTerritory(a.Territory).FirstOrDefault(x => x.HasFisherJob && x.GatherMarkerId != 0
                && MathF.Abs(x.MarkerX - a.CenterX) < 0.6f && MathF.Abs(x.MarkerZ - a.CenterZ) < 0.6f);
            if (m == null)
                continue;
            yield return new FishingArea { MarkerId = m.GatherMarkerId, Territory = a.Territory, CenterX = a.CenterX, CenterZ = a.CenterZ, Spots = a.Spots.ToList() };
        }
    }

    public static IReadOnlyDictionary<uint, CriticalSpot> ParseCriticalSpots(string json)
    {
        var map = new Dictionary<uint, CriticalSpot>();
        using var doc = JsonDocument.Parse(json);
        foreach (var s in doc.RootElement.EnumerateArray())
        {
            var id = s.GetProperty("map_marker_row_id").GetUInt32();
            map[id] = new CriticalSpot(id, V(s.GetProperty("position")), s.GetProperty("npc_option_index").GetInt32());
        }

        return map;
    }

    /// <summary>mission_id,class,name,bronze_base_score — id is the first column, score the last (names may hold commas or quotes).</summary>
    public static MissionScoreTable ParseScoresCsv(string csv)
    {
        var table = new Dictionary<ushort, int>();
        foreach (var raw in csv.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0)
                continue;
            var first = line.IndexOf(',');
            var last = line.LastIndexOf(',');
            if (first <= 0 || last <= first)
                continue;
            if (ushort.TryParse(line[..first].Trim().Trim('"'), out var id) && int.TryParse(line[(last + 1)..].Trim().Trim('"'), out var score) && score >= 0)
                table[id] = score;
        }

        return new MissionScoreTable(table);
    }
}
