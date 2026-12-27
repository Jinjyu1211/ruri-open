using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lumina;
using Lumina.Data;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace Ruri.QuestExport;

/// <summary>
/// Usage: Ruri.QuestExport --sqpack PATH --out FILE
/// Exports every Disciple of the Hand / Land class quest (JournalCategory 能工巧匠职业任务 / 大地使者职业任务)
/// plus other single-job DoH/DoL quests, straight from the client sheets. Reference data only.
/// </summary>
public static class Program
{
    private static readonly string[] Jobs = { "CRP", "BSM", "ARM", "GSM", "LTW", "WVR", "ALC", "CUL", "MIN", "BTN", "FSH" };
    private static readonly string[] ClassCategories = { "能工巧匠职业任务", "大地使者职业任务" };

    public static int Main(string[] args)
    {
        string? sqpack = null;
        var output = "doh-dol-class-quests.json";
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--sqpack") sqpack = args[++i];
            else if (args[i] == "--out") output = args[++i];
        }
        if (sqpack is null) { Console.Error.WriteLine("--sqpack PATH is required"); return 2; }

        var data = new GameData(sqpack, new LuminaOptions { DefaultExcelLanguage = Language.ChineseSimplified });
        var excel = data.Excel;
        var quests = excel.GetSheet<Quest>();
        var classJobs = excel.GetSheet<ClassJob>();
        var items = excel.GetSheet<Item>();
        var npcs = excel.GetSheet<ENpcResident>();
        var eobjs = excel.GetSheet<EObjName>();
        var levels = excel.GetSheet<Level>();
        var jobProps = Jobs.Select(j => typeof(ClassJobCategory).GetProperty(j)!).ToArray();
        var jobIds = Jobs.ToDictionary(j => j, j => classJobs.First(c => c.Abbreviation.ExtractText() == j).RowId);
        var jobById = jobIds.ToDictionary(kv => kv.Value, kv => kv.Key);

        var allJobProps = typeof(ClassJobCategory).GetProperties().Where(p => p.PropertyType == typeof(bool) && p.Name.Length == 3 && p.Name.ToUpperInvariant() == p.Name).ToArray();

        // DoH/DoL jobs a category allows, or null when it also allows any combat job (or none).
        string[]? DohDolJobs(ClassJobCategory? c)
        {
            if (c is not { } cc) return null;
            var on = Jobs.Where((_, i) => (bool)jobProps[i].GetValue(cc)!).ToArray();
            var total = allJobProps.Count(p => (bool)p.GetValue(cc)!);
            return on.Length > 0 && on.Length == total ? on : null;
        }

        string? SingleJob(ClassJobCategory? c)
        {
            if (c is not { } cc) return null;
            var on = Jobs.Where((_, i) => (bool)jobProps[i].GetValue(cc)!).ToArray();
            return on.Length == 1 ? on[0] : null;
        }

        string? JobOf(Quest q)
        {
            return SingleJob(q.ClassJobCategory0.ValueNullable)
                ?? (jobById.TryGetValue(q.ClassJobUnlock.RowId, out var u) ? u : null)
                ?? (jobById.TryGetValue(q.ClassJobRequired.RowId, out var r) ? r : null)
                ?? Jobs.FirstOrDefault(j => q.JournalGenre.ValueNullable?.Name.ExtractText()
                       == classJobs.GetRow(jobIds[j]).Name.ExtractText() + "任务");
        }

        string ItemName(uint id) => items.GetRowOrDefault(id)?.Name.ExtractText() ?? string.Empty;

        string NpcName(uint id)
        {
            if (id >= 1000000 && id < 2000000) return npcs.GetRowOrDefault(id)?.Singular.ExtractText() ?? string.Empty;
            if (id >= 2000000) return eobjs.GetRowOrDefault(id)?.Singular.ExtractText() ?? string.Empty;
            return string.Empty;
        }

        object? Location(uint levelId)
        {
            if (levelId == 0 || levels.GetRowOrDefault(levelId) is not { } lv) return null;
            var map = lv.Map.ValueNullable;
            var territory = lv.Territory.ValueNullable;
            double? mx = null, my = null;
            if (map is { } m)
            {
                var scale = m.SizeFactor / 100.0;
                double Coord(float pos, short offset) => Math.Floor((41.0 / scale * (((pos + offset) * scale + 1024.0) / 2048.0) + 1.0) * 10 + 1e-6) / 10;
                mx = Coord(lv.X, m.OffsetX);
                my = Coord(lv.Z, m.OffsetY);
            }
            return new
            {
                levelId,
                territoryId = lv.Territory.RowId,
                zone = territory?.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty,
                mapId = lv.Map.RowId,
                mapX = mx,
                mapY = my,
                world = new { x = Math.Round(lv.X, 2), y = Math.Round(lv.Y, 2), z = Math.Round(lv.Z, 2) },
            };
        }

        // quest/<NNN>/<Id> text sheet: TODO_xx lines are the journal objectives, SEQ_xx the journal summary.
        // Item names in these texts are <sheet(Item,id,0)> / <sheet(ItemHQ,id,0)> macros; ExtractText drops them, so the
        // macro form is kept as well (it is the only client source for turn-in count, HQ and materia requirements).
        var textCache = new Dictionary<uint, (List<string> todos, List<string> journal, List<string> macroTodos, List<string> macroJournal)>();
        (List<string> todos, List<string> journal, List<string> macroTodos, List<string> macroJournal) Texts(Quest q)
        {
            if (textCache.TryGetValue(q.RowId, out var cached)) return cached;
            var id = q.Id.ExtractText();
            var result = (todos: new List<string>(), journal: new List<string>(), macroTodos: new List<string>(), macroJournal: new List<string>());
            textCache[q.RowId] = result;
            var m = Regex.Match(id, @"_(\d{5})$");
            if (!m.Success) return result;
            var path = $"quest/{m.Groups[1].Value[..3]}/{id}";
            try
            {
                var sheet = excel.GetSheet<RawRow>(null, path);
                foreach (var row in sheet)
                {
                    var key = row.ReadStringColumn(0).ExtractText();
                    var raw = row.ReadStringColumn(1);
                    var text = raw.ExtractText().Trim();
                    if (text.Length == 0 || text is "无" or "空栏") continue;
                    var macro = raw.ToMacroString().Trim();
                    if (key.Contains("_TODO_")) { result.todos.Add(text); result.macroTodos.Add(macro); }
                    else if (key.Contains("_SEQ_")) { result.journal.Add(text); result.macroJournal.Add(macro); }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"text sheet {path}: {ex.Message}");
            }
            return result;
        }

        var recipesByResult = excel.GetSheet<Recipe>().Where(r => r.ItemResult.RowId != 0)
            .GroupBy(r => r.ItemResult.RowId)
            .ToDictionary(g => g.Key, g => g.SelectMany(r => r.Ingredient.Select(i => i.RowId)).Where(i => i != 0).Distinct().ToArray());

        static int ParseCount(string s)
        {
            if (int.TryParse(s, out var n)) return n;
            const string digits = "零一二三四五六七八九";
            if (s == "两") return 2;
            var ten = s.IndexOf('十');
            if (ten >= 0)
            {
                var tens = ten == 0 ? 1 : digits.IndexOf(s[0]);
                var ones = ten == s.Length - 1 ? 0 : digits.IndexOf(s[ten + 1]);
                return tens * 10 + ones;
            }
            return digits.IndexOf(s[0]);
        }

        string ItemToken(uint id) => $@"<sheet\((?:Item|ItemHQ),\s*{id},\s*\d+\)>";
        const string CountWord = @"(\d+|[一两二三四五六七八九十]+)\s*[^\d<>，。、；\s]{0,2}";
        const string MateriaClause = @"(?:镶有(?:<sheet\(Item,\s*(\d+),\s*\d+\)>|([^<>，。、]{0,6}魔晶石))的)?";

        // Turn-in requirements parsed from the journal macros: which RITEMs are handed over, how many, HQ, materia.
        List<TurnIn> TurnIns(Quest q, IReadOnlyList<uint> required)
        {
            var (_, _, macroTodos, macroJournal) = Texts(q);
            var all = macroJournal.Concat(macroTodos).ToList();
            var handIn = all.Where(t => Regex.IsMatch(t, "交给|交付|提交|交出|交还|筹备|上交"))
                .SelectMany(t => Regex.Matches(t, @"<sheet\((?:Item|ItemHQ),\s*(\d+),").Select(m => uint.Parse(m.Groups[1].Value)))
                .ToHashSet();
            var ids = required.Where(handIn.Contains).ToList();
            if (ids.Count == 0) ids = required.ToList();
            // Drop NPC-supplied materials (e.g. 手甲的材料) when another turn-in is crafted from them.
            var ingredients = ids.SelectMany(i => recipesByResult.TryGetValue(i, out var ing) ? ing : Array.Empty<uint>()).ToHashSet();
            if (ids.Any(i => !ingredients.Contains(i))) ids = ids.Where(i => !ingredients.Contains(i)).ToList();
            var list = new List<TurnIn>();
            foreach (var id in ids)
            {
                var token = ItemToken(id);
                var hq = all.Any(t => Regex.IsMatch(t, $@"<sheet\(ItemHQ,\s*{id},"));
                int? count = null;
                string countSource = "none";
                foreach (var t in all)
                {
                    var m = Regex.Match(t, CountWord + MateriaClause + token);
                    if (m.Success) { count = ParseCount(m.Groups[1].Value); countSource = "text"; break; }
                    m = Regex.Match(t, token + @"(?:(?:、|和|与|及)" + MateriaClause + @"<sheet\((?:Item|ItemHQ),\s*\d+,\s*\d+\)>)*各(\d+)");
                    if (m.Success) { count = ParseCount(m.Groups[m.Groups.Count - 1].Value); countSource = "text"; break; }
                    m = Regex.Match(t, token + @"\s*[×xX＊*]\s*(\d+)");
                    if (m.Success) { count = int.Parse(m.Groups[1].Value); countSource = "text"; break; }
                }
                uint materiaId = 0;
                string? materia = null;
                foreach (var t in all)
                {
                    var m = Regex.Match(t, @"镶有(?:<sheet\(Item,\s*(\d+),\s*\d+\)>|([^<>，。、]{0,6}魔晶石))的" + token);
                    if (!m.Success) continue;
                    if (m.Groups[1].Success) { materiaId = uint.Parse(m.Groups[1].Value); materia = ItemName(materiaId); }
                    else materia = m.Groups[2].Value == "魔晶石" ? "任意魔晶石" : m.Groups[2].Value;
                    break;
                }
                if (count is null) { count = 1; countSource = "default"; }
                list.Add(new TurnIn(id, ItemName(id), count, countSource, hq, materiaId, materia));
            }
            return list;
        }

        // Quest EXP = ParamGrow.QuestExpModifier * ExpFactor * levelFactor. levelFactor below 50 is (45 + 5 * level) / 100;
        // 50-59 and 60-69 bands were fitted against the in-game values of the 1-70 class quests (3.00 / 5.00 + 0.05 per
        // level, 70 -> 7.5). Above 70 the band is not verified, so exp is left null there.
        long? Exp(Quest q)
        {
            int level = q.ClassJobLevel[0];
            var grow = excel.GetSheet<ParamGrow>().GetRowOrDefault((uint)level);
            if (grow is not { } g || q.ExpFactor == 0) return q.ExpFactor == 0 ? 0 : null;
            double factor = level switch
            {
                < 50 => (45 + 5 * level) / 100.0,
                < 60 => 3.0 + 0.05 * (level - 50),
                < 70 => 5.0 + 0.05 * (level - 60),
                70 => 7.5,
                _ => double.NaN,
            };
            if (double.IsNaN(factor)) return null;
            return (long)Math.Floor(g.QuestExpModifier * q.ExpFactor * factor + 1e-6);
        }

        List<(uint id, string name, int count)> Crystals(Quest q) =>
            q.ItemCatalyst.Select((c, i) => (id: c.RowId, name: ItemName(c.RowId), count: (int)q.ItemCountCatalyst[i])).Where(c => c.id != 0).ToList();

        string Category(Quest q) => q.JournalGenre.ValueNullable?.JournalCategory.ValueNullable?.Name.ExtractText() ?? string.Empty;

        // class: 1-70 class quests; trade: 70+ Crystarium/Studium/Tuliyollal DoH-DoL quest lines; tribe: allied society quests;
        // side: other DoH/DoL-only quests; unlisted: JournalCategory 无效分类 (no journal genre, mostly removed or internal).
        string Kind(Quest q)
        {
            var c = Category(q);
            if (ClassCategories.Contains(c)) return "class";
            if (c.EndsWith("交易职业任务")) return "trade";
            if (c.EndsWith("族任务")) return "tribe";
            if (c == "无效分类") return "unlisted";
            return "side";
        }

        object Export(Quest q, string[] jobs)
        {
            var param = q.QuestParams.Where(p => p.ScriptInstruction.ExtractText().Length > 0)
                .Select(p => (key: p.ScriptInstruction.ExtractText(), arg: p.ScriptArg)).ToList();
            var requiredItems = param.Where(p => Regex.IsMatch(p.key, @"^RITEM\d+$")).Select(p => p.arg).Where(id => id != 0)
                .Distinct().Select(id => new { id, name = ItemName(id) }).ToList();
            var actors = param.Where(p => Regex.IsMatch(p.key, @"^(ACTOR|EOBJECT)\d+$")).Select(p => p.arg).Where(id => id != 0)
                .Distinct().Select(id => new { id, name = NpcName(id) }).ToList();
            var (todos, journal, _, _) = Texts(q);
            var turnIns = TurnIns(q, requiredItems.Select(r => r.id).ToList());
            var objectives = q.TodoParams.Where(t => t.ToDoCompleteSeq != 0)
                .Select((t, i) => new
                {
                    seq = t.ToDoCompleteSeq,
                    text = i < todos.Count ? todos[i] : string.Empty,
                    count = t.ToDoQty,
                    locations = t.ToDoLocation.Select(l => l.RowId).Where(l => l != 0).Select(Location).Where(l => l != null).ToList(),
                }).ToList();
            var rewardItems = new List<object>();
            for (var i = 0; i < q.Reward.Count; i++)
            {
                var r = q.Reward[i];
                if (r.RowId == 0 || !r.Is<Item>()) continue;
                rewardItems.Add(new { id = r.RowId, name = ItemName(r.RowId), count = q.ItemCountReward[i] });
            }
            var optionalRewards = q.OptionalItemReward.Select((r, i) => (r, i)).Where(t => t.r.RowId != 0)
                .Select(t => new { id = t.r.RowId, name = ItemName(t.r.RowId), count = q.OptionalItemCountReward[t.i], hq = q.OptionalItemIsHQReward[t.i] }).ToList();

            return new
            {
                kind = Kind(q),
                job = jobs.Length == 1 ? jobs[0] : null,
                jobs,
                classJobIds = jobs.Select(j => jobIds[j]).ToArray(),
                questId = q.RowId,
                questIdShort = q.RowId - 65536,
                key = q.Id.ExtractText(),
                name = q.Name.ExtractText(),
                level = q.ClassJobLevel[0],
                genre = q.JournalGenre.ValueNullable?.Name.ExtractText() ?? string.Empty,
                category = q.JournalGenre.ValueNullable?.JournalCategory.ValueNullable?.Name.ExtractText() ?? string.Empty,
                expansion = q.Expansion.ValueNullable?.Name.ExtractText() ?? string.Empty,
                isClassUnlock = q.ClassJobUnlock.RowId != 0,
                classJobUnlock = q.ClassJobUnlock.RowId,
                classJobRequired = q.ClassJobRequired.RowId,
                issuer = new { id = q.IssuerStart.RowId, name = NpcName(q.IssuerStart.RowId) },
                issuerLocation = Location(q.IssuerLocation.RowId),
                target = new { id = q.TargetEnd.RowId, name = NpcName(q.TargetEnd.RowId) },
                placeName = q.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty,
                previousQuests = q.PreviousQuest.Where(p => p.RowId != 0)
                    .Select(p => new { id = p.RowId, name = quests.GetRowOrDefault(p.RowId)?.Name.ExtractText() ?? string.Empty }).ToList(),
                previousQuestJoin = q.PreviousQuestJoin,
                questLock = q.QuestLock.Where(p => p.RowId != 0).Select(p => p.RowId).ToList(),
                questLockJoin = q.QuestLockJoin,
                grandCompany = q.GrandCompany.RowId,
                grandCompanyRank = q.GrandCompanyRank.RowId,
                requiredItems,
                // turnIns: parsed from the journal macro text (<sheet(ItemHQ,..)> = HQ required). countSource default = not stated, assumed 1.
                turnIns = turnIns.Select(t => new { id = t.Id, name = t.Name, count = t.Count, countSource = t.CountSource, hq = t.Hq, materiaId = t.MateriaId, materia = t.Materia }).ToList(),
                actors,
                objectives,
                journal,
                rewards = new
                {
                    gil = q.GilReward,
                    exp = Exp(q),
                    expFactor = q.ExpFactor,
                    crystals = Crystals(q).Select(c => new { id = c.id, name = c.name, count = c.count }).ToList(),
                    currency = q.CurrencyReward.RowId == 0 ? null : new { id = q.CurrencyReward.RowId, name = ItemName(q.CurrencyReward.RowId), count = q.CurrencyRewardCount },
                    items = rewardItems,
                    optionalItems = optionalRewards,
                },
                scriptParams = param.Where(p => !Regex.IsMatch(p.key, @"^(ACTION|EVENT_|SE_|SE\d|BGM|LCUT|NCUT|CUT_?SCENE|LOC_(POS|ACTION|BGM|SE|FACE|IDLE|MOTION|STAND|MARKER|MAN|ACT\d|CAM)|BIND_|HOW_?TO|UNLOCK_IMAGE|INVIS_|POPRANGE|EVENTRANGE|EVENTACTION)")).Select(p => new { p.key, p.arg }).ToList(),
            };
        }

        var named = quests.Where(q => q.Name.ExtractText().Length > 0).ToList();
        var classQuests = named
            .Where(q => ClassCategories.Contains(q.JournalGenre.ValueNullable?.JournalCategory.ValueNullable?.Name.ExtractText()))
            .Select(q => (q, job: JobOf(q))).ToList();
        foreach (var miss in classQuests.Where(t => t.job is null))
            Console.Error.WriteLine($"unmapped class quest {miss.q.RowId} {miss.q.Name}");
        var classIds = classQuests.Select(t => t.q.RowId).ToHashSet();
        // Everything else restricted to DoH/DoL jobs only (Crystarium / Studium / Tuliyollal trade-job quests, Ishgard, side quests...).
        var related = named.Where(q => !classIds.Contains(q.RowId))
            .Select(q => (q, jobs: DohDolJobs(q.ClassJobCategory0.ValueNullable))).Where(t => t.jobs != null && Kind(t.q) == "trade").ToList();

        int Order(string j) => Array.IndexOf(Jobs, j);
        var verFile = Path.Combine(sqpack, "..", "ffxivgame.ver");
        var result = new
        {
            source = "CN client sqpack (Lumina), ChineseSimplified",
            exportedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            gameVersion = File.Exists(verFile) ? File.ReadAllText(verFile).Trim() : string.Empty,
            jobs = Jobs.Select(j => new { abbreviation = j, classJobId = jobIds[j], name = classJobs.GetRow(jobIds[j]).Name.ExtractText() }).ToList(),
            classQuests = classQuests.Where(t => t.job != null)
                .OrderBy(t => Order(t.job!)).ThenBy(t => t.q.ClassJobLevel[0]).ThenBy(t => t.q.RowId)
                .Select(t => Export(t.q, new[] { t.job! })).ToList(),
            tradeQuests = related.OrderBy(t => t.jobs!.Length == 1 ? Order(t.jobs[0]) : -1).ThenBy(t => t.q.ClassJobLevel[0]).ThenBy(t => t.q.RowId)
                .Select(t => Export(t.q, t.jobs!)).ToList(),
        };
        File.WriteAllText(output, JsonSerializer.Serialize(result, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));
        Console.WriteLine($"class quests: {result.classQuests.Count}, trade: {result.tradeQuests.Count} -> {output}");
        // Human-readable tables, one per job, in the same shape as the wiki class-quest tables.
        string Cell(string s) => s.Replace("|", "\\|").Replace("\r", "").Replace("\n", " ");
        string LocText(Quest q)
        {
            if (levels.GetRowOrDefault(q.IssuerLocation.RowId) is not { } lv || lv.Map.ValueNullable is not { } m) return string.Empty;
            var scale = m.SizeFactor / 100.0;
            double C(float pos, short offset) => Math.Floor((41.0 / scale * (((pos + offset) * scale + 1024.0) / 2048.0) + 1.0) * 10 + 1e-6) / 10;
            var zone = lv.Territory.ValueNullable?.PlaceName.ValueNullable?.Name.ExtractText() ?? string.Empty;
            return $"{zone} X:{C(lv.X, m.OffsetX):0.0}, Y:{C(lv.Z, m.OffsetY):0.0}";
        }
        string Row(int index, Quest q, string jobText)
        {
            var param = q.QuestParams.Where(p => p.ScriptInstruction.ExtractText().Length > 0)
                .Select(p => (key: p.ScriptInstruction.ExtractText(), arg: p.ScriptArg)).ToList();
            var required = param.Where(p => Regex.IsMatch(p.key, @"^RITEM\d+$")).Select(p => p.arg).Where(id => id != 0).Distinct().ToList();
            var turnIns = TurnIns(q, required).Select(t =>
                (t.Hq ? "HQ " : "") + t.Name + (t.Count is { } c ? $" ×{c}" + (t.CountSource == "default" ? "*" : "") : "") + (t.Materia is null ? "" : $"（镶有{t.Materia}）"));
            var rewards = new List<string>();
            var exp = Exp(q);
            if (q.ExpFactor > 0) rewards.Add(exp is { } e ? $"经验值 {e}" : $"经验系数 {q.ExpFactor}（70 级以上未换算）");
            if (q.GilReward > 0) rewards.Add($"金币 {q.GilReward}");
            rewards.AddRange(Crystals(q).Select(c => $"{c.name} ×{c.count}"));
            if (q.CurrencyReward.RowId != 0) rewards.Add($"{ItemName(q.CurrencyReward.RowId)} ×{q.CurrencyRewardCount}");
            for (var i = 0; i < q.Reward.Count; i++)
                if (q.Reward[i].RowId != 0 && q.Reward[i].Is<Item>())
                    rewards.Add($"{ItemName(q.Reward[i].RowId)}" + (q.ItemCountReward[i] > 1 ? $" ×{q.ItemCountReward[i]}" : ""));
            var optional = q.OptionalItemReward.Select((r, i) => (r, i)).Where(t => t.r.RowId != 0)
                .Select(t => (q.OptionalItemIsHQReward[t.i] ? "HQ " : "") + ItemName(t.r.RowId) + (q.OptionalItemCountReward[t.i] > 1 ? $" ×{q.OptionalItemCountReward[t.i]}" : "")).ToList();
            if (optional.Count > 0) rewards.Add("选项：" + string.Join(" / ", optional));
            return $"| {index} | {Cell(q.Name.ExtractText())} | {jobText} {q.ClassJobLevel[0]}级 | {Cell(NpcName(q.IssuerStart.RowId))} | {Cell(LocText(q))} | "
                   + $"{Cell(string.Join("<br>", turnIns))} | {Cell(string.Join("<br>", rewards))} | {q.RowId} |";
        }
        string JobName(string j) => classJobs.GetRow(jobIds[j]).Name.ExtractText();
        var md = new System.Text.StringBuilder();
        md.AppendLine("# 生产 / 采集职业任务一览");
        md.AppendLine();
        md.AppendLine($"自动生成：`tools/Ruri.QuestExport`，来源国服客户端 {result.gameVersion}。数据同 `doh-dol-class-quests.json`。");
        md.AppendLine("“HQ” 表示任务文字要求优质品。数量取自任务文字；带 * 的是文字没写数量、按 1 个算的。");
        md.AppendLine();
        const string header = "| # | 任务 | 职业 等级 | 开始NPC | 地点 | 任务需要物品 | 任务奖励 | 任务ID |\n|---|---|---|---|---|---|---|---|";
        foreach (var job in Jobs)
        {
            md.AppendLine($"## {JobName(job)}（{job}）");
            md.AppendLine();
            md.AppendLine("### 职业任务 1–70");
            md.AppendLine();
            md.AppendLine(header);
            var n = 0;
            foreach (var t in classQuests.Where(t => t.job == job).OrderBy(t => t.q.ClassJobLevel[0]).ThenBy(t => t.q.ClassJobRequired.RowId == 0 ? 0 : 1).ThenBy(t => t.q.RowId))
            {
                var shared = t.q.ClassJobRequired.RowId == 0;
                md.AppendLine(Row(++n, t.q, shared ? "所有职业" : JobName(job)));
            }
            md.AppendLine();
            var trade = related.Where(t => t.jobs!.Contains(job)).OrderBy(t => t.q.ClassJobLevel[0]).ThenBy(t => t.q.RowId).ToList();
            if (trade.Count > 0)
            {
                md.AppendLine("### 70 级以后（交易职业任务）");
                md.AppendLine();
                md.AppendLine(header);
                n = 0;
                foreach (var t in trade)
                    md.AppendLine(Row(++n, t.q, t.jobs!.Length == Jobs.Length ? "所有生产采集职业" : string.Join("/", t.jobs.Select(JobName))));
                md.AppendLine();
            }
        }
        var mdPath = Path.ChangeExtension(output, ".md");
        File.WriteAllText(mdPath, md.ToString());
        Console.WriteLine($"tables -> {mdPath}");
        foreach (var g in classQuests.Where(t => t.job != null).GroupBy(t => t.job))
            Console.WriteLine($"  {g.Key}: {g.Count()} (lv {g.Min(t => t.q.ClassJobLevel[0])}-{g.Max(t => t.q.ClassJobLevel[0])})");
        return 0;
    }
}

internal sealed record TurnIn(uint Id, string Name, int? Count, string CountSource, bool Hq, uint MateriaId, string? Materia);
