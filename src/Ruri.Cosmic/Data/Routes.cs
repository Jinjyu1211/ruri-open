using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ruri.Cosmic.Config;

namespace Ruri.Cosmic.Data;

public sealed class Vec3Dto
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }

    public static Vec3Dto From(Vector3 v) => new() { X = v.X, Y = v.Y, Z = v.Z };

    [JsonIgnore] public Vector3 V => new(X, Y, Z);
}

/// <summary>One gathering node of a mission route. Sector angles: 0 = north (-Z), 90 = east (+X), clockwise.</summary>
public sealed class RouteNode
{
    public uint BaseId { get; set; }
    public Vec3Dto Position { get; set; } = new();
    public Vec3Dto? Stand { get; set; }
    public float SectorStart { get; set; }
    public float SectorEnd { get; set; } = 359;
    public float MinDistance { get; set; } = 1;
    public float MaxDistance { get; set; } = 2;

    /// <summary>True once the recorder measured the standable sector on the navmesh.</summary>
    public bool SectorRecorded { get; set; }

    [JsonIgnore] public bool FullCircle => SectorGeometry.Span(SectorStart, SectorEnd) >= 359.9f;
}

/// <summary>Route for one mission map marker (shared by every mission using that marker).</summary>
public sealed class GatherRoute
{
    public uint Id { get; set; }
    public ushort Territory { get; set; }
    public byte Job { get; set; }
    public string Author { get; set; } = "ruri";
    public DateTime Modified { get; set; }
    /// <summary>Null means a stub file (marker known, nodes not recorded yet).</summary>
    public List<RouteNode>? Nodes { get; set; }

    [JsonIgnore] public bool HasNodes => Nodes is { Count: > 0 };
}

/// <summary>
/// Route storage: embedded data first, then the user's route directory (same id overrides). Ruri
/// ships no upstream route files; routes are recorded by ruri itself (learned automatically from
/// the nodes it sees inside a mission's marker circle, or with the recording tool).
/// </summary>
public sealed class RouteStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNameCaseInsensitive = true,
    };

    private readonly Dictionary<uint, GatherRoute> _routes = [];
    private readonly string? _userDirectory;

    public RouteStore(string? userDirectory) => _userDirectory = userDirectory;

    public int Count => _routes.Count;

    public IEnumerable<GatherRoute> All => _routes.Values;

    public GatherRoute? Get(uint markerId) => _routes.TryGetValue(markerId, out var r) ? r : null;

    public void LoadEmbedded(IEnumerable<string> jsonDocuments, Action<string>? warn = null)
    {
        foreach (var json in jsonDocuments)
            foreach (var r in Parse(json, warn))
                _routes.TryAdd(r.Id, r);
    }

    public void LoadUserDirectory(Action<string>? warn = null)
    {
        if (_userDirectory == null || !Directory.Exists(_userDirectory))
            return;
        foreach (var file in Directory.EnumerateFiles(_userDirectory, "*.json"))
        {
            try
            {
                foreach (var r in Parse(File.ReadAllText(file), warn))
                    _routes[r.Id] = r;
            }
            catch (Exception ex)
            {
                warn?.Invoke($"路线文件 {Path.GetFileName(file)} 读取失败：{ex.Message}");
            }
        }
    }

    public static IEnumerable<GatherRoute> Parse(string json, Action<string>? warn = null)
    {
        json = json.TrimStart();
        if (json.StartsWith('['))
            return JsonSerializer.Deserialize<List<GatherRoute>>(json, JsonOptions) ?? [];
        var one = JsonSerializer.Deserialize<GatherRoute>(json, JsonOptions);
        return one == null ? [] : [one];
    }

    public void Put(GatherRoute route) => _routes[route.Id] = route;

    public void Save(GatherRoute route)
    {
        Put(route);
        if (_userDirectory == null)
            return;
        Directory.CreateDirectory(_userDirectory);
        var path = Path.Combine(_userDirectory, $"route_{route.Territory}_{route.Id}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(route, JsonOptions));
    }

    /// <summary>
    /// Learn nodes seen inside a mission marker circle. New BaseIds are appended (sector defaults to
    /// the full circle until the recorder computes it). Returns true when the route changed.
    /// </summary>
    public bool Learn(uint markerId, ushort territory, byte job, IEnumerable<(uint BaseId, Vector3 Position)> nodes)
    {
        var route = Get(markerId) ?? new GatherRoute { Id = markerId, Territory = territory, Job = job, Author = "ruri-learned" };
        route.Nodes ??= [];
        var changed = false;
        foreach (var (baseId, pos) in nodes)
        {
            if (route.Nodes.Any(n => n.BaseId == baseId && Vector3.DistanceSquared(n.Position.V, pos) < 4))
                continue;
            route.Nodes.Add(new RouteNode { BaseId = baseId, Position = Vec3Dto.From(pos), SectorStart = 0, SectorEnd = 359.95f, MinDistance = 1, MaxDistance = 2 });
            changed = true;
        }

        if (changed)
        {
            route.Modified = DateTime.UtcNow;
            route.Nodes = OrderAsLoop(route.Nodes);
            Save(route);
        }

        return changed;
    }

    /// <summary>Nearest-neighbour loop so the rotation walks the circle instead of zig-zagging.</summary>
    public static List<RouteNode> OrderAsLoop(List<RouteNode> nodes)
    {
        if (nodes.Count <= 2)
            return nodes;
        var left = nodes.ToList();
        var ordered = new List<RouteNode> { left[0] };
        left.RemoveAt(0);
        while (left.Count > 0)
        {
            var last = ordered[^1].Position.V;
            var next = left.OrderBy(n => Vector3.DistanceSquared(n.Position.V, last)).First();
            ordered.Add(next);
            left.Remove(next);
        }

        return ordered;
    }
}

public static class SectorGeometry
{
    /// <summary>Angle span with wrap (end &lt; start crosses 0°).</summary>
    public static float Span(float start, float end)
    {
        var s = Normalize(start);
        var e = Normalize(end);
        var span = e >= s ? e - s : 360 - s + e;
        return span;
    }

    public static float Normalize(float deg)
    {
        deg %= 360f;
        return deg < 0 ? deg + 360f : deg;
    }

    /// <summary>Compass bearing (0 = north/-Z, 90 = east/+X) from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static float Bearing(Vector3 from, Vector3 to)
    {
        var dx = to.X - from.X;
        var dz = to.Z - from.Z;
        var deg = MathF.Atan2(dx, -dz) * 180f / MathF.PI;
        return Normalize(deg);
    }

    public static bool InSector(float angle, float start, float end)
    {
        if (Span(start, end) >= 359.9f)
            return true;
        var a = Normalize(angle);
        var s = Normalize(start);
        var e = Normalize(end);
        return s <= e ? a >= s && a <= e : a >= s || a <= e;
    }

    /// <summary>Point at <paramref name="distance"/> from the node along compass <paramref name="angleDeg"/>.</summary>
    public static Vector3 PointAt(Vector3 node, float angleDeg, float distance)
    {
        var rad = angleDeg * MathF.PI / 180f;
        return new Vector3(node.X + distance * MathF.Sin(rad), node.Y, node.Z - distance * MathF.Cos(rad));
    }

    /// <summary>
    /// Stance around a node: a random angle in a sub-arc of width <paramref name="range"/> centred on
    /// the node→player bearing (clamped into the node's sector), at a random distance.
    /// </summary>
    public static Vector3 Stance(RouteNode node, Vector3 player, float range, Random rng)
    {
        var start = Normalize(node.SectorStart);
        var span = Span(node.SectorStart, node.SectorEnd);
        float angle;
        if (span >= 359.9f && range >= 359.9f)
        {
            angle = (float)(rng.NextDouble() * 360);
        }
        else
        {
            var width = Math.Min(Math.Max(range, 1f), span);
            var toPlayer = Bearing(node.Position.V, player);
            // Offset of the player's bearing inside the sector; outside → nearest edge.
            var offset = Normalize(toPlayer - start);
            if (offset > span)
                offset = offset - span < 360 - offset ? span : 0;
            var lo = Math.Clamp(offset - width / 2, 0, span - width);
            angle = start + lo + (float)(rng.NextDouble() * width);
        }

        var dist = node.MinDistance + (float)(rng.NextDouble() * Math.Max(0, node.MaxDistance - node.MinDistance));
        return PointAt(node.Position.V, angle, dist);
    }

    /// <summary>
    /// Recorder: longest contiguous arc of reachable angles. <paramref name="reachable"/>[i] tells whether
    /// angle i (1° steps) was reachable at every sampled distance.
    /// </summary>
    public static (float Start, float End)? LongestArc(IReadOnlyList<bool> reachable)
    {
        var n = reachable.Count;
        if (n == 0 || !reachable.Any(r => r))
            return null;
        if (reachable.All(r => r))
            return (0, 359.95f);
        int bestStart = 0, bestLen = 0;
        for (var i = 0; i < n; i++)
        {
            if (!reachable[i] || reachable[(i - 1 + n) % n])
                continue;
            var len = 0;
            while (len < n && reachable[(i + len) % n])
                len++;
            if (len > bestLen)
            {
                bestLen = len;
                bestStart = i;
            }
        }

        var step = 360f / n;
        return (bestStart * step, Normalize((bestStart + bestLen - 1) * step));
    }
}

/// <summary>Node rotation state for one mission (reset on accept).</summary>
public sealed class NodeCursor
{
    public uint RouteId { get; private set; }
    public int Index { get; set; }
    public int Visited { get; set; }

    public void Reset()
    {
        RouteId = 0;
        Index = 0;
        Visited = 0;
    }

    /// <summary>
    /// Pick the node to work. <paramref name="objects"/>: loaded gathering points (BaseId, position,
    /// targetable). First entry to a route starts at the nearest targetable node.
    /// </summary>
    public int Choose(GatherRoute route, Vector3 player, IReadOnlyList<(uint BaseId, Vector3 Position, bool Targetable)> objects, bool preferNearest)
    {
        var nodes = route.Nodes!;
        int Nearest(bool requireTargetable)
        {
            var best = -1;
            var bestD = float.MaxValue;
            for (var i = 0; i < nodes.Count; i++)
            {
                var obj = Match(nodes[i], objects);
                if (requireTargetable && obj is not { Targetable: true })
                    continue;
                if (!requireTargetable && obj is { Targetable: false })
                    continue;
                var d = Vector3.DistanceSquared(nodes[i].Position.V, player);
                if (d < bestD)
                {
                    bestD = d;
                    best = i;
                }
            }

            return best;
        }

        if (RouteId != route.Id)
        {
            RouteId = route.Id;
            Index = 0;
            Index = PickNearestOrRoute();
            return Index;
        }

        if (Index >= nodes.Count)
            Index = 0;
        var near = -1;
        for (var i = 0; i < nodes.Count; i++)
            if (Vector3.Distance(nodes[i].Position.V, player) <= 5)
            {
                near = i;
                break;
            }

        if (near >= 0)
        {
            var obj = Match(nodes[near], objects);
            if (obj is { Targetable: true })
                Index = near;
            else if (preferNearest)
            {
                Index = PickNearestOrRoute();
                if (Index == near)
                    Index = NextAvailable(near);
            }
            else
                Index = NextAvailable(near);
            return Index;
        }

        if (preferNearest)
            Index = PickNearestOrRoute();
        else if (Match(nodes[Index], objects) is { Targetable: false })
            Index = NextAvailable(Index);
        return Index;

        int NextAvailable(int from)
        {
            // Keep the route order. Unloaded points may still be usable.
            for (var step = 1; step < nodes.Count; step++)
            {
                var candidate = (from + step) % nodes.Count;
                if (Match(nodes[candidate], objects) is not { Targetable: false })
                    return candidate;
            }
            return from;
        }

        int PickNearestOrRoute()
        {
            var t = Nearest(true);
            if (t >= 0)
                return t;
            var any = Nearest(false);
            return any >= 0 ? any : Index;
        }
    }

    public static (uint BaseId, Vector3 Position, bool Targetable)? Match(RouteNode node, IReadOnlyList<(uint BaseId, Vector3 Position, bool Targetable)> objects)
    {
        foreach (var o in objects)
            if (o.BaseId == node.BaseId && Vector3.DistanceSquared(o.Position, node.Position.V) < 9)
                return o;
        return null;
    }
}

/// <summary>A recorded fishing spot (stand point + a water point to face).</summary>
public sealed class FishingSpot
{
    public Vec3Dto Stand { get; set; } = new();
    public Vec3Dto Face { get; set; } = new();

    /// <summary>Allowed heading error (radians) when facing <see cref="Face"/>.</summary>
    public float Tolerance { get; set; } = 0.1f;

    /// <summary>Heading (game rotation, radians) from the stand point towards the face point.</summary>
    [JsonIgnore] public float Heading => MathF.Atan2(Face.X - Stand.X, Face.Z - Stand.Z);
}

/// <summary>Fishing area of one mission marker (keyed by marker id) with recorded or learned spots.</summary>
public sealed class FishingArea
{
    public uint MarkerId { get; set; }
    public ushort Territory { get; set; }
    public float CenterX { get; set; }
    public float CenterZ { get; set; }
    public List<FishingSpot> Spots { get; set; } = [];
}

/// <summary>Fishing spots: embedded (none shipped), user personal spots, and spots learned when a cast succeeded.</summary>
public sealed class FishingSpotStore
{
    private readonly Dictionary<uint, FishingArea> _areas = [];
    private readonly string? _path;

    public FishingSpotStore(string? path)
    {
        _path = path;
        if (path != null && File.Exists(path))
        {
            try
            {
                foreach (var a in JsonSerializer.Deserialize<List<FishingArea>>(File.ReadAllText(path), RouteStore.JsonOptions) ?? [])
                    _areas[a.MarkerId] = a;
            }
            catch
            {
                // corrupt file: start empty
            }
        }
    }

    private readonly Dictionary<uint, FishingArea> _builtIn = [];

    /// <summary>Learned spots first, then the built-in recorded spots of the same area.</summary>
    public FishingArea? Get(uint markerId)
    {
        _areas.TryGetValue(markerId, out var learned);
        _builtIn.TryGetValue(markerId, out var builtIn);
        if (learned == null || builtIn == null)
            return learned ?? builtIn;
        return new FishingArea
        {
            MarkerId = markerId,
            Territory = learned.Territory,
            CenterX = learned.CenterX,
            CenterZ = learned.CenterZ,
            Spots = learned.Spots.Concat(builtIn.Spots).ToList(),
        };
    }

    public IEnumerable<FishingArea> All => _areas.Values;

    public int BuiltInCount => _builtIn.Count;

    public void LoadBuiltIn(IEnumerable<FishingArea> areas)
    {
        foreach (var a in areas)
            _builtIn[a.MarkerId] = a;
    }

    public bool HasSpots(uint markerId) => Get(markerId) is { Spots.Count: > 0 };

    public void Learn(MissionInfo m, Vector3 stand, Vector3 face)
    {
        if (!_areas.TryGetValue(m.GatherMarkerId, out var a))
            _areas[m.GatherMarkerId] = a = new FishingArea { MarkerId = m.GatherMarkerId, Territory = m.TerritoryId, CenterX = m.MarkerX, CenterZ = m.MarkerZ };
        if (a.Spots.Any(s => Vector3.Distance(s.Stand.V, stand) < 3))
            return;
        a.Spots.Add(new FishingSpot { Stand = Vec3Dto.From(stand), Face = Vec3Dto.From(face) });
        Save();
    }

    public void Save()
    {
        if (_path == null)
            return;
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(_areas.Values.ToList(), RouteStore.JsonOptions));
        }
        catch
        {
            // best effort
        }
    }

    public static FishingSpotRecord? Personal(CosmicConfiguration cfg, MissionInfo m)
        => cfg.PersonalFishingSpots.FirstOrDefault(p => p.TerritoryId == m.TerritoryId && p.MarkerId == m.GatherMarkerId);

    /// <summary>
    /// Next spot when casting is impossible: the spot after the one within 2 y (looping), or the
    /// first spot when standing at none.
    /// </summary>
    public static FishingSpot? NextSpot(FishingArea area, Vector3 player)
    {
        if (area.Spots.Count == 0)
            return null;
        for (var i = 0; i < area.Spots.Count; i++)
            if (Vector3.Distance(area.Spots[i].Stand.V, player) <= 2)
                return area.Spots[(i + 1) % area.Spots.Count];
        return area.Spots[0];
    }
}
