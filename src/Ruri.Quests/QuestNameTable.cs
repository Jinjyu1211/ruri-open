using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;

namespace Ruri.Quests;

/// <summary>A named aetheryte, aethernet shard or aethernet-only destination.</summary>
public readonly record struct QuestNamedAetheryte(uint Id, uint Territory);

/// <summary>Action ids of the data: the bit above 16 marks a GeneralAction row.</summary>
public static class QuestActionId
{
    public const uint GeneralFlag = 0x10000;

    public static (uint Id, bool General) Decode(uint id) =>
        id is >= GeneralFlag and < GeneralFlag * 2 ? (id - GeneralFlag, true) : (id, false);
}

/// <summary>Row ids of every name in the data (Data/quest-names.json); no game access.</summary>
public sealed class QuestNameTable : IQuestNameResolver
{
    /// <summary>Entrance to the Firmament offered by the Foundation aetheryte; not a sheet row.</summary>
    public const uint FirmamentEntrance = 100001;

    public const uint FirmamentTerritory = 886;

    /// <summary>Class names decided by the player's settings or by the quest; they resolve to nothing here.</summary>
    public static readonly IReadOnlySet<string> PlaceholderClasses = new HashSet<string>(StringComparer.Ordinal)
    {
        "ConfiguredCombatJob", "ConfiguredCraftingJob", "ConfiguredGatheringJob", "QuestStartJob",
    };

    private const string Resource = "Ruri.Quests.Data.quest-names.json";

    private readonly Dictionary<string, QuestNamedAetheryte> aetherytes;
    private readonly Dictionary<string, QuestNamedAetheryte> shards;
    private readonly Dictionary<string, IReadOnlyList<uint>> classJobs;
    private readonly Dictionary<string, uint> emotes;
    private readonly Dictionary<string, uint> actions;
    private readonly Dictionary<string, uint> statuses;

    private QuestNameTable(JsonElement root)
    {
        aetherytes = ReadMap(root, "aetherytes", ReadAetheryte);
        shards = ReadMap(root, "aethernetShards", ReadAetheryte);
        classJobs = ReadMap(root, "classJobs", static value => (IReadOnlyList<uint>)value.EnumerateArray().Select(static id => id.GetUInt32()).ToArray());
        emotes = ReadMap(root, "emotes", static value => value.GetUInt32());
        actions = ReadMap(root, "actions", static value => value.GetUInt32());
        statuses = ReadMap(root, "statuses", static value => value.GetUInt32());
        FirmamentPlaces = ReadMap(root, "firmamentPlaces", static value => value.GetUInt32()).ToDictionary(static e => Id(e.Key), static e => e.Value);
        Arrivals = ReadMap(root, "arrivals", ReadArrival).ToDictionary(static e => Id(e.Key), static e => e.Value);
    }

    /// <summary>PlaceName rows of the Firmament crystals (EObj rows).</summary>
    public IReadOnlyDictionary<uint, uint> FirmamentPlaces { get; }

    /// <summary>Where one arrives at aethernet destinations that have no crystal of their own.</summary>
    public IReadOnlyDictionary<uint, (uint Territory, Vector3 Position)> Arrivals { get; }

    public IEnumerable<KeyValuePair<string, QuestNamedAetheryte>> AllAetherytes => aetherytes.Concat(shards);

    public static QuestNameTable Load()
    {
        using var stream = typeof(QuestNameTable).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidDataException($"找不到内置数据 {Resource}");
        using var document = JsonDocument.Parse(stream);
        return new QuestNameTable(document.RootElement);
    }

    /// <summary>The Firmament crystals and its entrance are not Aetheryte rows.</summary>
    public bool IsFirmament(uint id) => id == FirmamentEntrance || FirmamentPlaces.ContainsKey(id);

    /// <summary>Id with the territory it stands in.</summary>
    public QuestNamedAetheryte? FindAetheryte(string name) => Find(aetherytes, name);

    public QuestNamedAetheryte? FindShard(string name) => Find(shards, name);

    public uint? Aetheryte(string name) => FindAetheryte(name)?.Id;

    public uint? AethernetShard(string name) => FindShard(name)?.Id;

    public uint? AethernetTerritory(string name) => FindShard(name)?.Territory;

    public IReadOnlyList<uint> ClassJobs(string name) => classJobs.GetValueOrDefault(name) ?? [];

    public uint? Emote(string name) => Find(emotes, name);

    /// <summary>See <see cref="QuestActionId"/> for general actions.</summary>
    public uint? Action(string name) => Find(actions, name);

    public uint? Status(string name) => Find(statuses, name);

    private static T? Find<T>(Dictionary<string, T> map, string name)
        where T : struct => map.TryGetValue(name, out var value) ? value : null;

    private static uint Id(string key) => uint.Parse(key, NumberStyles.None, CultureInfo.InvariantCulture);

    private static QuestNamedAetheryte ReadAetheryte(JsonElement value) => new(value[0].GetUInt32(), value[1].GetUInt32());

    private static (uint Territory, Vector3 Position) ReadArrival(JsonElement value) =>
        (value[0].GetUInt32(), new Vector3(value[1].GetSingle(), value[2].GetSingle(), value[3].GetSingle()));

    private static Dictionary<string, T> ReadMap<T>(JsonElement root, string name, Func<JsonElement, T> read) =>
        root.GetProperty(name).EnumerateObject().ToDictionary(static e => e.Name, e => read(e.Value), StringComparer.Ordinal);
}
