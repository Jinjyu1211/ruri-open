using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ruri.Core.Relic;

/// <summary>
/// Steps of the relic tool quests (天钢 / 莫雯卓越), which the upstream quest data does not have. Written
/// from the CN client sheets 2026.11: issuer, TodoParams targets and their Level positions, and the
/// questions of the quest scripts (game_script/quest). Same format as the quest engine's data, so the
/// engine runs them like any other quest.
/// </summary>
public static class RelicQuestPaths
{
    private const string Group = "ruri - relic tools";

    private const uint Crystarium = 819;
    private const uint Eulmore = 820;
    private const uint Foundation = 418;
    private const uint Firmament = 886;

    private static readonly (string From, string To) ToCrystallineMean = ("[Crystarium] Aetheryte Plaza", "[Crystarium] The Crystalline Mean");
    private static readonly (string From, string To) ToSkysteel = ("[Ishgard] Aetheryte Plaza", "[Ishgard] Skysteel Manufactory");
    private static readonly (string From, string To) ToBrume = ("[Ishgard] Aetheryte Plaza", "[Ishgard] The Brume");
    private static readonly (string From, string To) ToFirmament = ("[Ishgard] Aetheryte Plaza", "[Ishgard] Firmament");

    private sealed record Npc(uint Id, uint Territory, float X, float Y, float Z, string? Aetheryte = null, (string From, string To)? Aethernet = null);

    private static readonly Npc Chora = new(1045068, Crystarium, -33.1153f, 19.9998f, -173.317f, "Crystarium", ToCrystallineMean);
    private static readonly Npc Grenoldt = new(1045067, Crystarium, -35.1287f, 19.9998f, -172.801f, "Crystarium", ToCrystallineMean);
    private static readonly Npc Neillemard = new(1032898, Foundation, -163.454f, 16.9796f, -29.2914f, "Ishgard", ToSkysteel);
    private static readonly Npc Nimie = new(1032899, Foundation, -165.308f, 16.9796f, -30.5179f, "Ishgard", ToSkysteel);
    private static readonly Npc Emeny = new(1035012, Firmament, -72.656f, -10f, 169.119f, "Ishgard", ToFirmament);

    /// <summary>Quest sheet rows that have a path here.</summary>
    public static IReadOnlyCollection<uint> QuestIds { get; } =
        [70266, 70267, 70268, 70303, 70304, 70305, 70306, 70338, 70339, 70340, 69384, 69385, 69428, 69429, 69430, 69518, 69519];

    /// <summary>The paths, by the quest's short id.</summary>
    public static JsonObject Quests()
    {
        var result = new JsonObject();
        // 贴近工匠需求的新工具 … 决心与无与伦比的杰作 (the one-time quests of the 莫雯卓越 line).
        Add(result, 4730, "AKTKCT101", [("Q2_000_000", "A2_000_001")],
            (0, "AcceptQuest", new Npc(1045070, Crystarium, -167.681f, 0f, 9.99457f, "Crystarium")),
            (1, "Interact", new Npc(1045071, Crystarium, -45.243f, 19.9998f, -155.169f, "Crystarium", ToCrystallineMean)),
            (255, "CompleteQuest", new Npc(1045073, Crystarium, -35.1287f, 19.9998f, -172.801f, "Crystarium", ToCrystallineMean)));
        Add(result, 4767, "AKTKCT201", [("Q2_000_000", "A2_000_001")],
            (0, "AcceptQuest", Grenoldt),
            (1, "Interact", new Npc(1027544, Eulmore, 12.9942f, 82.0477f, -25.1989f, "Eulmore")),
            (255, "CompleteQuest", Grenoldt));
        Add(result, 4770, "AKTKCT204", [], (0, "AcceptQuest", Grenoldt), (255, "CompleteQuest", Grenoldt));
        Add(result, 4802, "AKTKCT301", [("Q1_000_000", "A1_000_001")],
            (0, "AcceptQuest", Grenoldt),
            (1, "Interact", new Npc(2013557, Crystarium, 11.431f, 0f, -12.7086f, "Crystarium")),
            (255, "CompleteQuest", Grenoldt));

        // The upgrade quests: "要改良…工具吗？" is asked before the quest is offered; the first answer gives up.
        Add(result, 4731, "AKTKCT102", [("Q1_000_000", "A1_000_002")], (0, "AcceptQuest", Chora), (255, "CompleteQuest", Chora));
        Add(result, 4732, "AKTKCT103", [("Q1_000_000", "A1_000_002"), ("Q2_000_000", "A2_000_001")], (0, "AcceptQuest", Chora), (255, "CompleteQuest", Chora));
        Add(result, 4768, "AKTKCT202", [("Q1_000_000", "A1_000_002")], (0, "AcceptQuest", Chora), (255, "CompleteQuest", Chora));
        Add(result, 4769, "AKTKCT203", [("Q1_000_000", "A1_000_002")], (0, "AcceptQuest", Chora), (255, "CompleteQuest", Chora));
        Add(result, 4803, "AKTKCT302", [("Q1_000_000", "A1_000_002"), ("Q2_000_000", "A2_000_001")], (0, "AcceptQuest", Chora), (255, "CompleteQuest", Chora));
        Add(result, 4804, "AKTKCT303", [("Q1_000_000", "A1_000_002")], (0, "AcceptQuest", Chora), (255, "CompleteQuest", Chora));

        // 天钢: 沉睡于工房的陈旧工具, 改良天钢工具 (shown wearing the 龙诗 tool), 来者不善, 改良工具的最终阶段.
        Add(result, 3848, "LUCKHT001", [("Q1_000_000", "A1_000_000"), ("Q2_000_000", "A2_000_001")],
            (0, "AcceptQuest", new Npc(1032897, Foundation, 151.488f, -20f, 65.9305f, "Ishgard", ToBrume)),
            (255, "CompleteQuest", Neillemard));
        Add(result, 3849, "LUCKHT002", [], (0, "AcceptQuest", Neillemard), (255, "CompleteQuest", Nimie));
        Add(result, 3892, "LUCKHT011", [], (0, "AcceptQuest", Neillemard), (255, "CompleteQuest", Nimie));
        Add(result, 3982, "LUCKHT021", [], (0, "AcceptQuest", Neillemard), (255, "CompleteQuest", Emeny));
        Add(result, 3893, "LUCKHT012", [("Q1_000_000", "A2_000_000")], (0, "AcceptQuest", Nimie), (255, "CompleteQuest", Nimie));
        Add(result, 3894, "LUCKHT013", [("Q1_000_000", "A2_000_000")], (0, "AcceptQuest", Nimie), (255, "CompleteQuest", Nimie));
        Add(result, 3983, "LUCKHT022", [("Q1_000_000", "A2_000_000")], (0, "AcceptQuest", Emeny), (255, "CompleteQuest", Emeny));
        return result;
    }

    /// <summary>
    /// The quest engine's data (gzipped JSON) with these quests added, uncompressed. A quest the data
    /// already has stays as it is.
    /// </summary>
    public static MemoryStream Merge(Stream compressedQuestData)
    {
        ArgumentNullException.ThrowIfNull(compressedQuestData);
        JsonNode root;
        using (var gzip = new GZipStream(compressedQuestData, CompressionMode.Decompress, leaveOpen: true))
            root = JsonNode.Parse(gzip) ?? throw new InvalidDataException("任务路径数据是空的。");
        var quests = root["quests"] as JsonObject ?? throw new InvalidDataException("任务路径数据里没有 quests。");
        foreach (var (id, path) in Quests())
        {
            if (!quests.ContainsKey(id))
                quests[id] = path?.DeepClone();
        }

        var merged = new MemoryStream();
        using (var writer = new Utf8JsonWriter(merged))
            root.WriteTo(writer);
        merged.Position = 0;
        return merged;
    }

    private static void Add(
        JsonObject quests, uint shortId, string script, (string Prompt, string Answer)[] answers, params (int Sequence, string Type, Npc Npc)[] steps)
    {
        var sequences = new JsonArray();
        foreach (var (sequence, type, npc) in steps)
        {
            var step = new JsonObject
            {
                ["target"] = npc.Id,
                ["position"] = new JsonArray(npc.X, npc.Y, npc.Z),
                ["territory"] = npc.Territory,
                ["type"] = type,
            };
            if (npc.Aetheryte is { } aetheryte)
                step["aetheryteShortcut"] = aetheryte;
            if (npc.Aethernet is { } aethernet)
                step["aethernetShortcut"] = new JsonArray(aethernet.From, aethernet.To);
            if (answers.Length > 0)
            {
                // Which scene asks is the script's business: every step knows every answer.
                var choices = new JsonArray();
                foreach (var (prompt, answer) in answers)
                {
                    choices.Add(new JsonObject
                    {
                        ["type"] = "List",
                        ["prompt"] = $"TEXT_{script}_{shortId:00000}_{prompt}",
                        ["answer"] = $"TEXT_{script}_{shortId:00000}_{answer}",
                    });
                }

                step["dialogueChoices"] = choices;
            }

            sequences.Add(new JsonObject { ["sequence"] = sequence, ["steps"] = new JsonArray(step) });
        }

        quests[shortId.ToString()] = new JsonObject { ["questSequence"] = sequences, ["nameEn"] = script, ["group"] = Group };
    }
}
