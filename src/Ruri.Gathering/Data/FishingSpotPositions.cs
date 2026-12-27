using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;

namespace Ruri.Gathering.Data;

/// <summary>Where a player stands to fish a spot, and which way they face.</summary>
public readonly record struct FishingStandPoint(Vector3 Position, float Rotation, int Records, bool Learned = false);

/// <summary>
/// Stand positions for line-fishing spots. Seeded from GatherBuddyReborn's catch records
/// (bundled fishing_spot_positions.json); positions where this client actually landed a fish
/// are learned, saved to the plugin config directory, and tried first.
/// </summary>
public sealed class FishingSpotPositions
{
    public const string ResourceName = "Ruri.Gathering.Data.fishing_spot_positions.json";
    private const string LearnedFileName = "ruri-fishing-positions.json";

    /// <summary>Recorded points further than this beyond the closest one to the spot marker belong to another spot.</summary>
    internal const float MarkerSlack = 120f;

    /// <summary>Without a marker, keep points this close to the most used one.</summary>
    internal const float ClusterRadius = 120f;

    private const float SamePointEpsilon = 2f;
    private const int MaxLearnedPerSpot = 6;

    private readonly Dictionary<uint, FishingStandPoint[]> _bundled;
    private readonly Dictionary<uint, List<FishingStandPoint>> _learned = [];
    private readonly string? _learnedPath;
    private bool _dirty;

    private FishingSpotPositions(Dictionary<uint, FishingStandPoint[]> bundled, string? learnedPath)
    {
        _bundled     = bundled;
        _learnedPath = learnedPath;
    }

    public int SpotCount => _bundled.Count;

    public static FishingSpotPositions Load(DirectoryInfo? configDirectory)
    {
        using var stream = typeof(FishingSpotPositions).Assembly.GetManifestResourceStream(ResourceName)
         ?? throw new FileNotFoundException("fishing_spot_positions.json resource missing");
        var learnedPath = configDirectory == null ? null : Path.Combine(configDirectory.FullName, LearnedFileName);
        return Load(stream, learnedPath);
    }

    public static FishingSpotPositions Load(Stream bundled, string? learnedPath)
    {
        var result = new FishingSpotPositions(ReadBundled(bundled), learnedPath);
        if (learnedPath == null || !File.Exists(learnedPath))
            return result;

        try
        {
            using var stream = File.OpenRead(learnedPath);
            using var doc    = JsonDocument.Parse(stream);
            foreach (var spot in doc.RootElement.EnumerateObject())
            {
                if (!uint.TryParse(spot.Name, out var id))
                    continue;
                foreach (var p in spot.Value.EnumerateArray())
                    result.Learn(id, new Vector3(p[0].GetSingle(), p[1].GetSingle(), p[2].GetSingle()), p[3].GetSingle(), markDirty: false);
            }
        }
        catch (Exception)
        {
            // A corrupt learned file only loses learned points; bundled data still works.
        }

        return result;
    }

    /// <summary>
    /// Stand points for <paramref name="spotId"/>, learned ones first, then recorded ones by how
    /// often they were used. Recorded points that belong to another spot (GBR records sometimes
    /// carry a wrong spot id) are dropped by distance from <paramref name="marker"/>.
    /// </summary>
    public IReadOnlyList<FishingStandPoint> Get(uint spotId, Vector3? marker)
    {
        var bundled = _bundled.TryGetValue(spotId, out var points) ? Filter(points, marker) : [];
        if (!_learned.TryGetValue(spotId, out var learned) || learned.Count == 0)
            return bundled;

        var result = new List<FishingStandPoint>(learned.Count + bundled.Length);
        result.AddRange(learned);
        foreach (var point in bundled)
            if (!learned.Any(l => Vector3.Distance(l.Position, point.Position) < SamePointEpsilon))
                result.Add(point);
        return result;
    }

    /// <summary>Remembers where a fish was landed. Returns true when it was new.</summary>
    public bool Learn(uint spotId, Vector3 position, float rotation)
        => Learn(spotId, position, rotation, markDirty: true);

    public void SaveLearned()
    {
        if (!_dirty || _learnedPath == null)
            return;
        try
        {
            var doc = _learned.ToDictionary(
                kv => kv.Key.ToString(),
                kv => kv.Value.Select(p => new[] { p.Position.X, p.Position.Y, p.Position.Z, p.Rotation }).ToArray());
            File.WriteAllText(_learnedPath, JsonSerializer.Serialize(doc));
            _dirty = false;
        }
        catch (Exception)
        {
            // Learned points are a convenience; losing them is not an error.
        }
    }

    internal static FishingStandPoint[] Filter(IReadOnlyList<FishingStandPoint> points, Vector3? marker)
    {
        if (points.Count == 0)
            return [];

        if (marker is not { } m)
        {
            var anchor = points[0].Position;
            return points.Where(p => Horizontal(p.Position, anchor) <= ClusterRadius).ToArray();
        }

        var closest = points.Min(p => Horizontal(p.Position, m));
        return points.Where(p => Horizontal(p.Position, m) <= closest + MarkerSlack).ToArray();
    }

    private bool Learn(uint spotId, Vector3 position, float rotation, bool markDirty)
    {
        if (spotId == 0 || !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z) || !float.IsFinite(rotation))
            return false;
        if (!_learned.TryGetValue(spotId, out var list))
            _learned[spotId] = list = [];

        var index = list.FindIndex(p => Vector3.Distance(p.Position, position) < SamePointEpsilon);
        if (index >= 0)
        {
            // Seen again: move it to the front so the last working point is tried first.
            var known = list[index];
            list.RemoveAt(index);
            list.Insert(0, known);
            return false;
        }

        list.Insert(0, new FishingStandPoint(position, rotation, 1, Learned: true));
        if (list.Count > MaxLearnedPerSpot)
            list.RemoveAt(list.Count - 1);
        _dirty |= markDirty;
        return true;
    }

    private static float Horizontal(Vector3 a, Vector3 b)
        => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));

    private static Dictionary<uint, FishingStandPoint[]> ReadBundled(Stream stream)
    {
        using var doc    = JsonDocument.Parse(stream);
        var       result = new Dictionary<uint, FishingStandPoint[]>();
        foreach (var spot in doc.RootElement.GetProperty("spots").EnumerateObject())
        {
            if (!uint.TryParse(spot.Name, out var id))
                continue;
            result[id] = spot.Value.EnumerateArray()
                .Select(p => new FishingStandPoint(
                    new Vector3(p[0].GetSingle(), p[1].GetSingle(), p[2].GetSingle()),
                    p[3].GetSingle(),
                    p[4].GetInt32()))
                .ToArray();
        }

        return result;
    }
}
