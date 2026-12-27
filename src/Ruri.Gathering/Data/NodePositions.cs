using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace Ruri.Gathering.Data;

/// <summary>
/// Known world positions of gathering points (keyed by gathering point id, which game objects
/// report as BaseId) and better standing spots next to nodes. Seeded from the bundled data
/// files; positions seen in game are added and saved to the plugin config directory.
/// </summary>
public sealed class NodePositions
{
    private const string LearnedFileName = "ruri-gathering-positions.json";
    private const float  SamePointEpsilon = 1.5f;

    private readonly Dictionary<uint, List<Vector3>> _positions;
    private readonly Dictionary<Vector3, Vector3>    _standOffsets;
    private readonly Dictionary<uint, List<Vector3>> _learned = [];
    private readonly string? _learnedPath;
    private bool _dirty;

    private NodePositions(Dictionary<uint, List<Vector3>> positions, Dictionary<Vector3, Vector3> standOffsets, string? learnedPath)
    {
        _positions    = positions;
        _standOffsets = standOffsets;
        _learnedPath  = learnedPath;
    }

    public static NodePositions Load(DirectoryInfo? configDirectory)
    {
        var assembly  = typeof(NodePositions).Assembly;
        var positions = ReadPositions(assembly.GetManifestResourceStream("Ruri.Gathering.Data.world_locations.json")
         ?? throw new FileNotFoundException("world_locations.json resource missing"));
        var offsets = new Dictionary<Vector3, Vector3>();
        using (var stream = assembly.GetManifestResourceStream("Ruri.Gathering.Data.node_offsets.json")
                ?? throw new FileNotFoundException("node_offsets.json resource missing"))
        using (var doc = JsonDocument.Parse(stream))
        {
            foreach (var pair in doc.RootElement.EnumerateArray())
                offsets.TryAdd(ReadVector(pair.GetProperty("Original")), ReadVector(pair.GetProperty("Offset")));
        }

        var learnedPath = configDirectory == null ? null : Path.Combine(configDirectory.FullName, LearnedFileName);
        var result = new NodePositions(positions, offsets, learnedPath);
        if (learnedPath != null && File.Exists(learnedPath))
        {
            try
            {
                using var stream = File.OpenRead(learnedPath);
                foreach (var (id, list) in ReadPositions(stream))
                foreach (var position in list)
                    result.Learn(id, position, markDirty: false);
            }
            catch (Exception)
            {
                // A corrupt learned file only loses learned points; bundled data still works.
            }
        }

        return result;
    }

    public int PointCount => _positions.Count;

    public IReadOnlyList<Vector3> Get(uint gatheringPointId)
        => _positions.TryGetValue(gatheringPointId, out var list) ? list : [];

    /// <summary>Where to stand to gather a node at <paramref name="nodePosition"/>, if a better spot is known.</summary>
    public Vector3 StandingSpot(Vector3 nodePosition)
        => _standOffsets.TryGetValue(nodePosition, out var stand) ? stand : nodePosition;

    /// <summary>Records a gathering point seen in game; returns true when it was new.</summary>
    public bool Learn(uint gatheringPointId, Vector3 position)
        => Learn(gatheringPointId, position, markDirty: true);

    private bool Learn(uint id, Vector3 position, bool markDirty)
    {
        if (!_positions.TryGetValue(id, out var list))
            _positions[id] = list = [];
        foreach (var known in list)
            if (Vector3.DistanceSquared(known, position) < SamePointEpsilon * SamePointEpsilon)
                return false;

        list.Add(position);
        if (!_learned.TryGetValue(id, out var learned))
            _learned[id] = learned = [];
        learned.Add(position);
        _dirty |= markDirty;
        return true;
    }

    /// <summary>Writes newly learned points; call rarely (e.g. when a run ends).</summary>
    public void SaveLearned()
    {
        if (!_dirty || _learnedPath == null)
            return;

        _dirty = false;
        try
        {
            var temp = _learnedPath + ".tmp";
            using (var stream = File.Create(temp))
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var (id, list) in _learned)
                {
                    writer.WriteStartArray(id.ToString());
                    foreach (var p in list)
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("X", p.X);
                        writer.WriteNumber("Y", p.Y);
                        writer.WriteNumber("Z", p.Z);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            File.Move(temp, _learnedPath, overwrite: true);
        }
        catch (Exception)
        {
            _dirty = true;
        }
    }

    private static Dictionary<uint, List<Vector3>> ReadPositions(Stream stream)
    {
        using var doc = JsonDocument.Parse(stream);
        var result = new Dictionary<uint, List<Vector3>>();
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            if (!uint.TryParse(property.Name, out var id))
                continue;
            var list = new List<Vector3>(property.Value.GetArrayLength());
            foreach (var element in property.Value.EnumerateArray())
                list.Add(ReadVector(element));
            result[id] = list;
        }

        stream.Dispose();
        return result;
    }

    private static Vector3 ReadVector(JsonElement element)
        => new(element.GetProperty("X").GetSingle(), element.GetProperty("Y").GetSingle(), element.GetProperty("Z").GetSingle());
}
