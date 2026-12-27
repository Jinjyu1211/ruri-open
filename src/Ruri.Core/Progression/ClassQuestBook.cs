using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ruri.Core.Progression;

public sealed record ClassQuestTurnIn(uint ItemId, int Count, bool Hq);

/// <summary>One DoH/DoL class quest (exported from the CN client sheets).</summary>
public sealed record ClassQuest
{
    public required uint QuestId { get; init; }
    public required uint ClassJobId { get; init; }
    public required int Level { get; init; }
    public string Name { get; init; } = string.Empty;
    public IReadOnlyList<uint> PreviousQuestIds { get; init; } = [];
    public IReadOnlyList<ClassQuestTurnIn> TurnIns { get; init; } = [];
    public uint IssuerNpcId { get; init; }
    public uint IssuerTerritoryId { get; init; }
    public Vector3 IssuerPosition { get; init; }
    public string IssuerZone { get; init; } = string.Empty;

    /// <summary>
    /// 70–100 trade quest (水晶都 中庸工艺馆 / 萨雷安魔法大学 / 图莱尤拉): one quest shared by a group of
    /// jobs, listed once per job; done once for all of them.
    /// </summary>
    public bool IsTrade { get; init; }

    /// <summary>Every job that may do the quest (trade quests); the quest's own job otherwise.</summary>
    public IReadOnlyList<uint> ClassJobIds { get; init; } = [];
}

/// <summary>
/// The 242 DoH/DoL class quests (lv1–70, 22 per job) and the 91 trade quests (lv70–100) embedded in
/// Ruri.Core, in chain order.
/// </summary>
public sealed class ClassQuestBook
{
    public const string ResourceName = "Ruri.Core.Progression.class-quests.json";

    private readonly Dictionary<uint, ClassQuest> _byId;

    public ClassQuestBook(IEnumerable<ClassQuest> quests, string gameVersion = "")
    {
        ArgumentNullException.ThrowIfNull(quests);
        All = quests.OrderBy(static quest => quest.ClassJobId).ThenBy(static quest => quest.Level)
            .ThenBy(static quest => quest.QuestId).ToArray();
        // Trade quests are listed once per job: one entry per id is enough for lookups.
        _byId = All.GroupBy(static quest => quest.QuestId).ToDictionary(static g => g.Key, static g => g.First());
        GameVersion = gameVersion;
    }

    public IReadOnlyList<ClassQuest> All { get; }

    /// <summary>True when the id is one of the book's quests (class or trade).</summary>
    public bool Contains(uint questId) => _byId.ContainsKey(questId);

    public string GameVersion { get; }

    public ClassQuest? Get(uint questId) => _byId.GetValueOrDefault(questId);

    public IReadOnlyList<ClassQuest> ForJob(uint classJobId) => All.Where(quest => quest.ClassJobId == classJobId).ToArray();

    /// <summary>The quest and every class quest before it in its chain (oldest first).</summary>
    public IReadOnlyList<ClassQuest> ChainTo(uint questId)
    {
        var result = new List<ClassQuest>();
        var seen = new HashSet<uint>();
        void Visit(uint id)
        {
            if (!seen.Add(id) || Get(id) is not { } quest)
                return;
            foreach (var previous in quest.PreviousQuestIds)
                Visit(previous);
            result.Add(quest);
        }

        Visit(questId);
        return result.OrderBy(static quest => quest.Level).ThenBy(static quest => quest.QuestId).ToArray();
    }

    public const string TradeResourceName = "Ruri.Core.Progression.trade-quests.json";

    /// <summary>Class quests plus (unless <paramref name="includeTrade"/> is off) the 70–100 trade quests.</summary>
    public static ClassQuestBook LoadEmbedded(bool includeTrade = true)
    {
        var assembly = typeof(ClassQuestBook).Assembly;
        using var stream = assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"缺少内置资源 {ResourceName}");
        var book = Load(stream);
        if (!includeTrade)
            return book;
        using var trade = assembly.GetManifestResourceStream(TradeResourceName)
            ?? throw new InvalidOperationException($"缺少内置资源 {TradeResourceName}");
        return new ClassQuestBook(book.All.Concat(Load(trade).All), book.GameVersion);
    }

    public static ClassQuestBook Load(Stream stream)
    {
        var file = JsonSerializer.Deserialize<FileDto>(stream) ?? throw new InvalidDataException("职业任务数据为空");
        return new ClassQuestBook(file.Quests.SelectMany(static dto =>
        {
            var jobs = dto.Js is { Length: > 0 } list ? list : [dto.J];
            return jobs.Select(job => new ClassQuest
            {
                QuestId = dto.Q,
                ClassJobId = job,
                Level = dto.L,
                Name = dto.N ?? string.Empty,
                PreviousQuestIds = dto.P ?? [],
                TurnIns = (dto.I ?? []).Select(static item => new ClassQuestTurnIn(item.Id, Math.Max(1, item.C), item.Hq != 0)).ToArray(),
                IssuerNpcId = dto.Npc,
                IssuerTerritoryId = dto.T,
                IssuerPosition = new Vector3(dto.X, dto.Y, dto.Z),
                IssuerZone = dto.Zone ?? string.Empty,
                IsTrade = dto.Js is { Length: > 0 },
                ClassJobIds = jobs,
            });
        }), file.GameVersion ?? string.Empty);
    }

    private sealed class FileDto
    {
        [JsonPropertyName("gameVersion")] public string? GameVersion { get; set; }
        [JsonPropertyName("quests")] public List<QuestDto> Quests { get; set; } = [];
    }

    private sealed class QuestDto
    {
        [JsonPropertyName("q")] public uint Q { get; set; }
        [JsonPropertyName("j")] public uint J { get; set; }
        [JsonPropertyName("js")] public uint[]? Js { get; set; }
        [JsonPropertyName("l")] public int L { get; set; }
        [JsonPropertyName("n")] public string? N { get; set; }
        [JsonPropertyName("p")] public uint[]? P { get; set; }
        [JsonPropertyName("i")] public List<TurnInDto>? I { get; set; }
        [JsonPropertyName("npc")] public uint Npc { get; set; }
        [JsonPropertyName("t")] public uint T { get; set; }
        [JsonPropertyName("x")] public float X { get; set; }
        [JsonPropertyName("y")] public float Y { get; set; }
        [JsonPropertyName("z")] public float Z { get; set; }
        [JsonPropertyName("zone")] public string? Zone { get; set; }
    }

    private sealed class TurnInDto
    {
        [JsonPropertyName("id")] public uint Id { get; set; }
        [JsonPropertyName("c")] public int C { get; set; }
        [JsonPropertyName("hq")] public int Hq { get; set; }
    }
}
