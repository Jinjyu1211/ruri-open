using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace Ruri.Gathering.Data;

/// <summary>A Diadem windmire: flying into <see cref="From"/> throws the player to <see cref="To"/>.</summary>
public readonly record struct Windmire(Vector3 From, Vector3 To);

/// <summary>Windmire positions (bundled data) and the shortcut decision.</summary>
public static class DiademWindmires
{
    private static IReadOnlyList<Windmire>? _all;

    public static IReadOnlyList<Windmire> All
        => _all ??= Load();

    /// <summary>
    /// The windmire to take from <paramref name="player"/> to <paramref name="destination"/>, or null.
    /// A windmire is only worth it when the route through it is less than half the direct distance.
    /// </summary>
    public static Windmire? Shortcut(Vector3 player, Vector3 destination, IReadOnlyList<Windmire> windmires)
    {
        Windmire? best = null;
        var bestDistance = float.MaxValue;
        foreach (var windmire in windmires)
        {
            var distance = Vector3.Distance(player, windmire.From) + Vector3.Distance(windmire.To, destination);
            if (distance < bestDistance)
            {
                best = windmire;
                bestDistance = distance;
            }
        }

        return best != null && bestDistance * 2f < Vector3.Distance(player, destination) ? best : null;
    }

    private static IReadOnlyList<Windmire> Load()
    {
        using var stream = typeof(DiademWindmires).Assembly.GetManifestResourceStream("Ruri.Gathering.Data.diadem_windmires.json")
         ?? throw new FileNotFoundException("diadem_windmires.json resource missing");
        using var doc = JsonDocument.Parse(stream);
        var list = new List<Windmire>();
        foreach (var pair in doc.RootElement.GetProperty("windmires").EnumerateArray())
            list.Add(new Windmire(Read(pair[0]), Read(pair[1])));
        return list;

        static Vector3 Read(JsonElement v)
            => new(v[0].GetSingle(), v[1].GetSingle(), v[2].GetSingle());
    }
}
