using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using Ruri.Quests.Data;
using Ruri.Quests.Model;

namespace Ruri.Quests;

/// <summary>All quest paths and gathering points. Immutable once loaded.</summary>
public sealed class QuestPathLibrary
{
    private const string QuestResource = "Ruri.Quests.Data.quest-steps.json.gz";
    private const string GatheringResource = "Ruri.Quests.Data.gathering-points.json.gz";

    private readonly Dictionary<QuestElementId, QuestPath> quests;
    private readonly Dictionary<uint, QuestGatheringPoint> gatheringPoints;
    private readonly ILookup<uint, QuestStepRef> gatherSteps;
    private readonly ILookup<uint, uint> questItemPoints;

    private QuestPathLibrary(
        Dictionary<QuestElementId, QuestPath> quests,
        Dictionary<string, string> unloadableQuests,
        Dictionary<uint, QuestGatheringPoint> gatheringPoints,
        Dictionary<string, string> unloadableGatheringPoints)
    {
        this.quests = quests;
        this.gatheringPoints = gatheringPoints;
        UnloadableQuests = unloadableQuests;
        UnloadableGatheringPoints = unloadableGatheringPoints;
        gatherSteps = AllSteps()
            .SelectMany(static entry => entry.Step.ItemsToGather.Select(item => (item.ItemId, entry.Ref)))
            .ToLookup(static entry => entry.ItemId, static entry => entry.Ref);
        questItemPoints = gatheringPoints.Values
            .SelectMany(static point => point.ExtraQuestItems.Select(item => (Item: item, point.Id)))
            .ToLookup(static entry => entry.Item, static entry => entry.Id);
    }

    public IReadOnlyCollection<QuestPath> Quests => quests.Values;

    public IReadOnlyCollection<QuestGatheringPoint> GatheringPoints => gatheringPoints.Values;

    /// <summary>Data keys that could not be read, with the reason.</summary>
    public IReadOnlyDictionary<string, string> UnloadableQuests { get; }

    /// <summary>Data keys that could not be read, with the reason.</summary>
    public IReadOnlyDictionary<string, string> UnloadableGatheringPoints { get; }

    /// <summary>Loads the embedded data. Takes a few hundred milliseconds; call it off the main thread.</summary>
    public static QuestPathLibrary Load()
    {
        using var questStream = OpenResource(QuestResource);
        using var gatheringStream = OpenResource(GatheringResource);
        return Load(questStream, gatheringStream);
    }

    /// <summary>Loads from uncompressed JSON.</summary>
    public static QuestPathLibrary Load(Stream questJson, Stream gatheringJson)
    {
        var quests = new Dictionary<QuestElementId, QuestPath>();
        var unloadableQuests = new Dictionary<string, string>(StringComparer.Ordinal);
        ReadEntries(questJson, "quests", unloadableQuests, (key, element) =>
        {
            var path = QuestDataReader.ReadQuest(key, element);
            if (!quests.TryAdd(path.Id, path))
                throw new QuestDataException("任务编号重复");
        });
        var points = new Dictionary<uint, QuestGatheringPoint>();
        var unloadablePoints = new Dictionary<string, string>(StringComparer.Ordinal);
        ReadEntries(gatheringJson, "gatheringPoints", unloadablePoints, (key, element) =>
        {
            var point = QuestDataReader.ReadGatheringPoint(key, element);
            if (!points.TryAdd(point.Id, point))
                throw new QuestDataException("采集点编号重复");
        });
        return new QuestPathLibrary(quests, unloadableQuests, points, unloadablePoints);
    }

    public QuestPath? Get(QuestElementId id) => quests.GetValueOrDefault(id);

    public bool TryGet(QuestElementId id, out QuestPath path) => quests.TryGetValue(id, out path!);

    /// <summary>Steps of a sequence; empty when there is no path, sequence or step list.</summary>
    public IReadOnlyList<QuestStep> StepsOf(QuestElementId id, int sequence) => Get(id)?.StepsOf(sequence) ?? [];

    public QuestStep? Get(QuestStepRef step) =>
        StepsOf(step.Quest, step.Sequence).ElementAtOrDefault(step.Index);

    public bool TryGetGatheringPoint(uint id, out QuestGatheringPoint point) =>
        gatheringPoints.TryGetValue(id, out point!);

    /// <summary>Steps whose itemsToGather name the item.</summary>
    public IEnumerable<QuestStepRef> StepsGathering(uint itemId) => gatherSteps[itemId];

    /// <summary>Gathering points that list the (quest) item under extraQuestItems.</summary>
    public IEnumerable<uint> GatheringPointsWithQuestItem(uint itemId) => questItemPoints[itemId];

    /// <summary>Whether the path can be used on this client; see <see cref="QuestAvailability"/>.</summary>
    public QuestAvailability CheckAvailability(QuestElementId id, Func<uint, bool> questRowExists)
    {
        if (TryGet(id, out var path))
            return QuestAvailability.Check(path, questRowExists);
        return UnloadableQuests.TryGetValue(id.ToString(), out var reason)
            ? QuestAvailability.No($"任务路径数据读不出来：{reason}")
            : QuestAvailability.No("没有这个任务的路径数据");
    }

    public IEnumerable<(QuestStepRef Ref, QuestStep Step)> AllSteps() =>
        from path in quests.Values
        from sequence in path.Sequences
        from entry in sequence.Steps.Select((step, index) => (Step: step, Index: index))
        select (new QuestStepRef(path.Id, sequence.Sequence, entry.Index), entry.Step);

    /// <summary>Every name an <see cref="IQuestNameResolver"/> has to know.</summary>
    public QuestNameSet CollectNames()
    {
        var names = new QuestNameSet();
        foreach (var step in AllSteps().Select(static entry => entry.Step)
                     .Concat(gatheringPoints.Values.SelectMany(static point => point.Steps)))
            names.Add(step);
        return names;
    }

    private static Stream OpenResource(string name)
    {
        var stream = typeof(QuestPathLibrary).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"找不到内置数据 {name}");
        return new GZipStream(stream, CompressionMode.Decompress);
    }

    private static void ReadEntries(
        Stream stream, string root, Dictionary<string, string> unloadable, Action<string, JsonElement> read)
    {
        using var document = JsonDocument.Parse(stream);
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty(root, out var entries)
            || entries.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"数据文件缺少 {root}");
        foreach (var entry in entries.EnumerateObject())
        {
            try
            {
                read(entry.Name, entry.Value);
            }
            catch (QuestDataException error)
            {
                unloadable[entry.Name] = error.Message;
            }
        }
    }
}
