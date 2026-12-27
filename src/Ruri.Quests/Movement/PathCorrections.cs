using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;

namespace Ruri.Quests.Movement;

/// <summary>One rule of the table; a rule without replacement is an area and pushes points out of its sphere.</summary>
public sealed record PathCorrection
{
    public required uint Territory { get; init; }

    public required Vector3 Center { get; init; }

    public Vector3? Replacement { get; init; }

    public float CheckDistance { get; init; } = 0.05f;

    public float MinDistance { get; init; }

    public float MaxDistance { get; init; }

    /// <summary>Cut the path at the corrected point and search again from there.</summary>
    public bool Recalculate { get; init; }

    /// <summary>The corrected point, or null when the rule does not apply to it.</summary>
    internal Vector3? Correct(Vector3 point)
    {
        var distance = Vector3.Distance(point, Center);
        if (Replacement is { } replacement)
            return distance <= CheckDistance ? replacement : null;
        if (distance < MinDistance || distance > MaxDistance || distance <= float.Epsilon)
            return null;
        return Center + (point - Center) / distance * MaxDistance;
    }
}

/// <param name="Recalculate">The path was cut; search again from its last point.</param>
public readonly record struct CorrectedPath(IReadOnlyList<Vector3> Points, bool Recalculate);

/// <summary>Known bad waypoints of ground paths, by territory (Data/path-corrections.json).</summary>
public sealed class PathCorrections
{
    private const string ResourceName = "Ruri.Quests.Data.path-corrections.json";
    private static readonly Lazy<PathCorrections> Embedded = new(LoadEmbedded);
    private readonly ILookup<uint, PathCorrection> _byTerritory;

    public PathCorrections(IEnumerable<PathCorrection> rules)
    {
        Rules = rules.ToArray();
        _byTerritory = Rules.ToLookup(static rule => rule.Territory);
    }

    public static PathCorrections None { get; } = new([]);

    public static PathCorrections Default => Embedded.Value;

    public IReadOnlyList<PathCorrection> Rules { get; }

    /// <summary>Applies the rules of a territory in table order; the first recalculating hit ends the walk.</summary>
    public CorrectedPath Apply(uint territory, IReadOnlyList<Vector3> path)
    {
        Vector3[]? points = null;
        foreach (var rule in _byTerritory[territory])
        {
            for (var i = 0; i < path.Count; i++)
            {
                if (rule.Correct((points ?? path)[i]) is not { } corrected)
                    continue;
                points ??= path.ToArray();
                points[i] = corrected;
                if (rule.Recalculate)
                    return new CorrectedPath(points[..(i + 1)], true);
            }
        }

        return new CorrectedPath(points ?? path, false);
    }

    public static PathCorrections Parse(Stream json)
    {
        using var document = JsonDocument.Parse(json);
        return new PathCorrections(document.RootElement.EnumerateArray().Select(ReadRule).ToArray());
    }

    private static PathCorrection ReadRule(JsonElement element)
    {
        var rule = new PathCorrection
        {
            Territory = element.GetProperty("territory").GetUInt32(),
            Center = ReadVector(element.GetProperty("center")),
            Recalculate = element.TryGetProperty("recalculate", out var recalculate) && recalculate.GetBoolean(),
        };
        return element.GetProperty("type").GetString() switch
        {
            "point" => rule with
            {
                Replacement = ReadVector(element.GetProperty("replacement")),
                CheckDistance = element.TryGetProperty("checkDistance", out var check) ? check.GetSingle() : rule.CheckDistance,
            },
            "area" => rule with
            {
                MinDistance = element.GetProperty("minDistance").GetSingle(),
                MaxDistance = element.GetProperty("maxDistance").GetSingle(),
            },
            var type => throw new InvalidDataException($"Unknown path correction type '{type}'."),
        };
    }

    private static Vector3 ReadVector(JsonElement element)
        => new(element[0].GetSingle(), element[1].GetSingle(), element[2].GetSingle());

    private static PathCorrections LoadEmbedded()
    {
        using var stream = typeof(PathCorrections).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing resource {ResourceName}.");
        return Parse(stream);
    }
}
