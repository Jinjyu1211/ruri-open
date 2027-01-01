using System.Numerics;
using Dalamud.Bindings.ImGui;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;
using Ruri.Cosmic.Runtime;

namespace Ruri.Cosmic.UI;

public sealed partial class CosmicMainWindow
{
    private static readonly (string Key, string Label)[] TypeChips =
        [("critical", "红警"), ("sequential", "序列"), ("weather", "天气"), ("timed", "限时"), ("master", "大师"), ("A", "A"), ("B", "B"), ("C", "C"), ("D", "D")];

    private string _presetName = string.Empty;

    private void DrawMissionsPage()
    {
        DrawMissionHeader();
        if (Engine.LoopProgress is { } progress)
            ImGui.TextWrapped(progress);
        else if (Cfg.Mode == RunMode.MissionLoop)
            ImGui.TextDisabled(ModeHelp(Cfg.Mode));
        ImGui.Separator();
        DrawTypeChips();
        DrawMissionTable();
    }

    public static string ModeHelp(RunMode m) => m switch
    {
        RunMode.Standard => "按 红警 → 临时 → 标准 A→D → 工具精通 的默认优先级，只做已勾选的任务。",
        RunMode.Research => "按工具研究经验的缺口自动挑选最有效的任务。",
        RunMode.Leveling => "按职业等级段自动挑选练级任务，铜牌即交。",
        RunMode.AllGold => "只做还没金牌的任务（含序列前后任务），无可做时等待临时/红警任务。",
        RunMode.MissionLoop => "在议程 → 自定义任务循环中设置职业、指定任务、次数和顺序。",
        RunMode.Agenda => "按议程列表依次达成目标。长时间挂机有风险，请留意。",
        _ => string.Empty,
    };

    private void DrawMissionHeader()
    {
        ImGui.TextColored(CosmicUiContext.Yellow, CosmicEngine.ModeName(Engine.EffectiveMode));
        if (Engine.EffectiveMode != Cfg.Mode)
            CosmicUiContext.Tooltip($"练级 / 肝武临时使用这个模式，结束后恢复你设的{CosmicEngine.ModeName(Cfg.Mode)}。");
        ImGui.SameLine();
        if (ImGui.Button("模式选择"))
            ImGui.OpenPopup("##modes");
        if (ImGui.BeginPopup("##modes"))
        {
            foreach (var m in Enum.GetValues<RunMode>())
            {
                if (ImGui.RadioButton(CosmicEngine.ModeName(m), Cfg.Mode == m))
                {
                    Cfg.Mode = m;
                    _ctx.Save();
                }

                CosmicUiContext.Tooltip(ModeHelp(m));
            }

            ImGui.EndPopup();
        }

        var stops = ActiveStopConditions();
        if (stops.Count > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(CosmicUiContext.Yellow, "⚠");
            CosmicUiContext.Tooltip(() => "已开启的停止条件（意外停止可能由此导致）：\n" + string.Join("\n", stops));
        }

        ImGui.SameLine();
        var canStart = Engine.CanStart(out var reason);
        ImGui.BeginDisabled(!canStart);
        if (ImGui.Button("开始", new Vector2(150, 0)))
            Engine.Start();
        ImGui.EndDisabled();
        if (!canStart && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(reason);

        ImGui.SameLine();
        ImGui.BeginDisabled(!Engine.IsRunning);
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.6f, 0.15f, 0.15f, 1f));
        if (ImGui.Button("停止", new Vector2(150, 0)))
            Engine.Stop("手动停止。");
        ImGui.PopStyleColor();
        ImGui.EndDisabled();

        ImGui.SameLine();
        if (ImGui.Button("任务设置"))
            ImGui.OpenPopup("##missionsettings");
        DrawMissionSettingsPopup();

        if (Engine.CurrentMission?.HasFisherJob == true && Engine.IsRunning)
            ImGui.TextDisabled(Engine.Fisher.Status);
        if (Engine.Fisher.UnavailableReason is { } fishWhy)
            ImGui.TextColored(CosmicUiContext.Red, $"钓鱼引擎不可用：{fishWhy}（钓鱼任务会转为手动模式）");
        if (Engine.Crafter.UnavailableReason is { } craftWhy)
            ImGui.TextColored(CosmicUiContext.Red, $"制作求解器不可用：{craftWhy}");
        if (!Engine.LiveEnabled)
            ImGui.TextColored(CosmicUiContext.Yellow, "Live 尚未开启：宇宙探索的游戏操作未经国服实测，默认关闭（杂项设置 → 安全）。");
        if (Engine.EffectiveMode == RunMode.Leveling && MoonRegistry.IsCosmicTerritory(Engine.Game.TerritoryId)
            && !ManualTables.HasLevelingMissions(Engine.Catalog, Engine.Game.TerritoryId, Engine.Game.JobId))
            ImGui.TextColored(CosmicUiContext.Red, "当前星球没有该职业的练级任务。");
        if (Engine.DisplayStopReason is { } last && !Engine.IsRunning)
            ImGui.TextDisabled($"上次停止：{last}");
        if (Engine.CurrentMission is { } cur)
            ImGui.Text($"当前任务：{cur}  评级 {Engine.Game.CurrentRank}  分数 {Engine.Game.CurrentScore}");
    }

    private List<string> ActiveStopConditions()
    {
        var s = Cfg.Stop;
        var list = new List<string>();
        if (s.Level) list.Add($"等级达到 {s.LevelTarget}");
        if (s.Cosmocredits) list.Add($"宇宙信用点 ≥ {s.CosmocreditCap}");
        if (s.PlanetCredits) list.Add($"星球信用点 ≥ {s.PlanetCreditCap}");
        if (s.ClassScore) list.Add($"职业宇宙分 ≥ {s.ClassScoreCap}");
        if (s.ResearchComplete) list.Add("研究完成");
        if (s.ResearchStage) list.Add($"研究阶段 ≥ {s.ResearchStageTarget}");
        if (s.Mastery) list.Add($"熟练度 ≥ {s.MasteryCap}");
        if (s.AllStandardGold) list.Add("标准任务全金");
        if (Engine.StopAfterCurrent) list.Add("完成当前任务后停止");
        return list;
    }

    private void DrawMissionSettingsPopup()
    {
        if (!ImGui.BeginPopup("##missionsettings"))
            return;
        var changed = false;
        var b = Cfg.ProvisionalAllJobs;
        if (ImGui.Checkbox("临时任务允许所有职业", ref b)) { Cfg.ProvisionalAllJobs = b; changed = true; }
        CosmicUiContext.Tooltip("除了起始职业，也做其他职业的天气/限时/序列任务。");
        b = Cfg.CriticalAllJobs;
        if (ImGui.Checkbox("红警允许所有职业", ref b)) { Cfg.CriticalAllJobs = b; changed = true; }
        b = Cfg.DisableAfterGold;
        if (ImGui.Checkbox("金牌后取消启用", ref b)) { Cfg.DisableAfterGold = b; changed = true; }
        ImGui.SameLine();
        b = Cfg.KeepRankAAndBelow;
        if (ImGui.Checkbox("保留 A 级及以下", ref b)) { Cfg.KeepRankAAndBelow = b; changed = true; }
        var stopAfter = Engine.StopAfterCurrent;
        if (ImGui.Checkbox("完成当前任务后停止", ref stopAfter))
            Engine.StopAfterCurrent = stopAfter;
        b = Cfg.AutoResearchTurnIn;
        if (ImGui.Checkbox("研究完成后交付", ref b)) { Cfg.AutoResearchTurnIn = b; changed = true; }
        CosmicUiContext.Tooltip("按当前实际职业判定；工具须未装备才能全自动交付；优先于“研究完成停止”；制作职交付后返回原制作点。");
        b = Cfg.ResearchAllowsCritical;
        if (ImGui.Checkbox("研究模式允许红警", ref b)) { Cfg.ResearchAllowsCritical = b; changed = true; }
        b = Cfg.ResearchOnlyEnabled;
        if (ImGui.Checkbox("研究模式仅限已勾选", ref b)) { Cfg.ResearchOnlyEnabled = b; changed = true; }
        if (ImGui.Button("职业切换设置…"))
            OpenPage("character");

        ImGui.Separator();
        ImGui.SetNextItemWidth(160);
        ImGui.InputText("##presetname", ref _presetName, 64);
        ImGui.SameLine();
        if (ImGui.Button("保存当前任务预设") && !string.IsNullOrWhiteSpace(_presetName))
        {
            MissionToggles.SavePreset(Cfg, _presetName);
            changed = true;
        }

        if (Cfg.EnablePresets.Count > 0 && ImGui.BeginTable("##presets", 3, ImGuiTableFlags.Borders))
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (ImGui.Button("全部清除"))
            {
                MissionToggles.ClearAll(Cfg);
                changed = true;
            }

            foreach (var (name, ids) in Cfg.EnablePresets.ToArray())
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                if (ImGui.Button($"载入##{name}"))
                {
                    MissionToggles.LoadPreset(Cfg, Engine.Catalog, name);
                    changed = true;
                }

                ImGui.SameLine();
                ImGui.Text(name);
                ImGui.TableNextColumn();
                ImGui.Text($"{ids.Count} 个");
                ImGui.TableNextColumn();
                if (ImGui.Button($"删除##{name}"))
                {
                    Cfg.EnablePresets.Remove(name);
                    changed = true;
                }
            }

            ImGui.EndTable();
        }

        if (changed)
            _ctx.Save();
        ImGui.EndPopup();
    }

    private void DrawTypeChips()
    {
        if (!ImGui.BeginChild("##chips", new Vector2(0, ImGui.GetFrameHeightWithSpacing() + 6), false, ImGuiWindowFlags.HorizontalScrollbar))
        {
            ImGui.EndChild();
            return;
        }

        foreach (var (key, label) in TypeChips)
        {
            var on = Cfg.Ui.TypeChips.Count == 0 || Cfg.Ui.TypeChips.Contains(key);
            ImGui.PushStyleColor(ImGuiCol.Button, on ? new Vector4(0.25f, 0.45f, 0.7f, 1f) : new Vector4(0.2f, 0.2f, 0.2f, 1f));
            if (ImGui.Button(label))
            {
                if (Cfg.Ui.TypeChips.Count == 0)
                    foreach (var (k, _) in TypeChips)
                        Cfg.Ui.TypeChips.Add(k);
                if (!Cfg.Ui.TypeChips.Remove(key))
                    Cfg.Ui.TypeChips.Add(key);
                if (Cfg.Ui.TypeChips.Count == TypeChips.Length)
                    Cfg.Ui.TypeChips.Clear();
                _ctx.Save();
            }

            ImGui.PopStyleColor();
            ImGui.SameLine();
        }

        ImGui.EndChild();
    }

    private static string ChipOf(MissionInfo m) => m.Bucket switch
    {
        MissionBucket.Critical => "critical",
        MissionBucket.Sequential => "sequential",
        MissionBucket.Weather => "weather",
        MissionBucket.Timed => "timed",
        MissionBucket.Master => "master",
        MissionBucket.Ex or MissionBucket.A => "A",
        MissionBucket.B => "B",
        MissionBucket.C => "C",
        _ => "D",
    };

    private IEnumerable<MissionInfo> FilteredMissions()
    {
        foreach (var m in Engine.Catalog.All)
        {
            if (Cfg.Ui.MoonFilter.Count > 0 && !Cfg.Ui.MoonFilter.Contains(m.TerritoryId))
                continue;
            if (Cfg.Ui.JobFilter.Count > 0 && !m.Jobs.Any(Cfg.Ui.JobFilter.Contains))
                continue;
            if (Cfg.Ui.TypeChips.Count > 0 && !Cfg.Ui.TypeChips.Contains(ChipOf(m)))
                continue;
            if (Cfg.Ui.HideUnsupported && Engine.Unsupported.Contains(m.Id))
                continue;
            if (!PassesColumnFilters(m))
                continue;
            yield return m;
        }
    }

    private bool PassesColumnFilters(MissionInfo m)
    {
        var f = Cfg.Ui.TableFilters;
        if (f.Count == 0)
            return true;
        var settings = Cfg.MissionOrDefault(m.Id);
        var completion = Engine.CompletionOf(m.Id);
        if (f.Contains("en:" + (settings.Enabled ? "on" : "off")))
            return false;
        if (f.Contains("st:" + completion))
            return false;
        if (f.Contains("goal:" + settings.Goal))
            return false;
        if (f.Contains("token:" + (m.TokenCount > 0 ? "yes" : "no")))
            return false;
        if (m.Research.Count > 0 && m.Research.All(r => f.Contains("xp:" + r.Type)))
            return false;
        var note = NoteKind(m);
        if (f.Contains("note:" + note))
            return false;
        return true;
    }

    private string NoteKind(MissionInfo m)
    {
        if (ManualTables.UnlockPrerequisites.ContainsKey(m.Id))
            return "unlock";
        if (m.Predecessors.Length + m.Successors.Length > 0)
            return "sequence";
        if (Cfg.MissionOrDefault(m.Id).Stats.Completed > 0)
            return "efficiency";
        return "none";
    }

    private static void FilterOption(HashSet<string> set, string key, string label, ref bool changed)
    {
        var on = !set.Contains(key);
        if (ImGui.Checkbox(label, ref on))
        {
            if (on) set.Remove(key); else set.Add(key);
            changed = true;
        }
    }

    private void HeaderFilterPopup(string id, (string Key, string Label)[] options)
    {
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
        {
            foreach (var (k, _) in options)
                Cfg.Ui.TableFilters.Remove(k);
            _ctx.Save();
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Middle))
            ImGui.OpenPopup(id);
        if (!ImGui.BeginPopup(id))
            return;
        var changed = false;
        var all = options.All(o => !Cfg.Ui.TableFilters.Contains(o.Key));
        if (ImGui.Checkbox("全部", ref all))
        {
            foreach (var (k, _) in options)
                if (all) Cfg.Ui.TableFilters.Remove(k); else Cfg.Ui.TableFilters.Add(k);
            changed = true;
        }

        foreach (var (k, l) in options)
            FilterOption(Cfg.Ui.TableFilters, k, l, ref changed);
        if (changed)
            _ctx.Save();
        ImGui.EndPopup();
    }

    private enum Col
    {
        Enabled, Status, Id, Moon, Jobs, Rank, Name, ClassScore, Cosmo, Planet, Drone, Token, Spm, Goal, Xp,
        Xp1, Xp2, Xp3, Xp4, Xp5, Xp6, Xp7, Profile, Notes,
    }

    private void DrawMissionTable()
    {
        const ImGuiTableFlags flags = ImGuiTableFlags.Sortable | ImGuiTableFlags.Hideable | ImGuiTableFlags.Reorderable
            | ImGuiTableFlags.Resizable | ImGuiTableFlags.Borders | ImGuiTableFlags.ScrollY | ImGuiTableFlags.ScrollX
            | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit;
        var columns = Enum.GetValues<Col>();
        if (!ImGui.BeginTable("##missiontable", columns.Length, flags))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        void Setup(string name, Col c, ImGuiTableColumnFlags extra = ImGuiTableColumnFlags.None, float w = 0)
            => ImGui.TableSetupColumn(name, extra, w, (uint)c);
        Setup("启用", Col.Enabled);
        Setup("状态", Col.Status);
        Setup("ID", Col.Id, ImGuiTableColumnFlags.DefaultSort);
        Setup("月球", Col.Moon);
        Setup("职业", Col.Jobs);
        Setup("等级", Col.Rank);
        Setup("名称", Col.Name, ImGuiTableColumnFlags.WidthStretch);
        Setup("宇宙分", Col.ClassScore);
        Setup("宇宙信用点", Col.Cosmo);
        Setup("星球信用点", Col.Planet);
        Setup("晶片", Col.Drone);
        Setup("代币", Col.Token);
        Setup("SPM", Col.Spm);
        Setup("交付目标", Col.Goal);
        Setup("经验", Col.Xp);
        for (var i = 1; i <= 7; i++)
            Setup($"经验{CosmicUiContext.ResearchTypeName((byte)i)}", Col.Xp1 + (i - 1), ImGuiTableColumnFlags.DefaultHide);
        Setup("配置档", Col.Profile);
        Setup("备注", Col.Notes);

        // Header row with filter popups (middle-click to open, right-click to clear).
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        for (var c = 0; c < columns.Length; c++)
        {
            if (!ImGui.TableSetColumnIndex(c))
                continue;
            ImGui.TableHeader(ImGui.TableGetColumnName(c));
            switch ((Col)c)
            {
                case Col.Enabled: HeaderFilterPopup("##f-en", [("en:on", "已启用"), ("en:off", "未启用")]); break;
                case Col.Status: HeaderFilterPopup("##f-st", [("st:None", "未完成"), ("st:Completed", "已完成"), ("st:Gold", "已金")]); break;
                case Col.Goal: HeaderFilterPopup("##f-goal", [("goal:Gold", "金"), ("goal:Silver", "银"), ("goal:Bronze", "铜")]); break;
                case Col.Token: HeaderFilterPopup("##f-token", [("token:yes", "有代币"), ("token:no", "无代币")]); break;
                case Col.Xp: HeaderFilterPopup("##f-xp", Enumerable.Range(1, 7).Select(i => ($"xp:{i}", $"经验 {CosmicUiContext.ResearchTypeName((byte)i)}")).ToArray()); break;
                case Col.Notes: HeaderFilterPopup("##f-note", [("note:efficiency", "有效率参考"), ("note:sequence", "序列"), ("note:unlock", "需要解锁"), ("note:none", "无备注")]); break;
            }

            CosmicUiContext.Tooltip("中键打开筛选，右键清空筛选");
        }

        var rows = MissionRows();
        var current = Engine.Game.CurrentMissionId;
        var boards = UiBoards();
        var clipper = new ImGuiListClipper();
        clipper.Begin(rows.Count);
        while (clipper.Step())
        {
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                DrawMissionRow(rows[i], current, boards);
        }

        clipper.End();
        ImGui.EndTable();
    }

    // Filtered + sorted rows, rebuilt when the sort spec, config version or catalog changes and at least every 250 ms.
    private List<MissionInfo> _rows = [];
    private long _rowsAt = long.MinValue;
    private int _rowsVersion = -1;
    private MissionCatalog? _rowsCatalog;
    private (int Count, uint Column, ImGuiSortDirection Direction) _rowsSort = (-1, 0, default);
    private MissionBoards _boards = MissionBoards.Empty;
    private long _boardsAt = long.MinValue;

    private MissionBoards UiBoards()
    {
        if (!Engine.Game.MissionAgentActive)
            return MissionBoards.Empty;
        var now = Environment.TickCount64;
        if (now - _boardsAt >= 250)
        {
            _boards = Engine.Game.ReadBoards(false);
            _boardsAt = now;
        }

        return _boards;
    }

    private List<MissionInfo> MissionRows()
    {
        var sort = ImGui.TableGetSortSpecs();
        var sortKey = sort.SpecsCount > 0 ? (sort.SpecsCount, sort.Specs.ColumnUserID, sort.Specs.SortDirection) : (0, 0u, default(ImGuiSortDirection));
        var now = Environment.TickCount64;
        if (now - _rowsAt < 250 && sortKey == _rowsSort && _rowsVersion == Engine.Store.Version && ReferenceEquals(_rowsCatalog, Engine.Catalog))
            return _rows;
        _rowsAt = now;
        _rowsSort = sortKey;
        _rowsVersion = Engine.Store.Version;
        _rowsCatalog = Engine.Catalog;

        var rows = FilteredMissions().ToList();
        if (sort.SpecsCount > 0)
        {
            var spec = sort.Specs;
            var col = (Col)spec.ColumnUserID;
            var desc = spec.SortDirection == ImGuiSortDirection.Descending;
            Func<MissionInfo, IComparable> key = col switch
            {
                Col.Enabled => m => Cfg.IsEnabled(m.Id),
                Col.Status => m => Engine.CompletionOf(m.Id),
                Col.Moon => m => m.TerritoryId,
                Col.Jobs => m => m.FirstJob,
                Col.Rank => m => RankWeight(m),
                Col.Name => m => m.Name,
                Col.ClassScore => m => Engine.Scores.ClassScore(m.Id, Cfg.LearnedScores),
                Col.Cosmo => m => m.CosmoCredits,
                Col.Planet => m => m.PlanetCredits,
                Col.Drone => m => m.Dronebits,
                Col.Token => m => m.TokenCount,
                Col.Spm => m => MissionStatistics.BestScorePerMinute(m, Cfg.MissionOrDefault(m.Id).Stats, Engine.Scores.ClassScore(m.Id, Cfg.LearnedScores)).Value,
                Col.Goal => m => Cfg.MissionOrDefault(m.Id).Goal,
                Col.Xp => m => m.Research.Count == 0 ? 0 : m.Research.Min(r => r.Type) * 100000 + m.Research.First().Amount,
                >= Col.Xp1 and <= Col.Xp7 => m => m.Research.FirstOrDefault(r => r.Type == (byte)(col - Col.Xp1 + 1)).Amount,
                Col.Profile => m => m.FirstJob,
                _ => m => m.Id,
            };
            rows = desc ? rows.OrderByDescending(key).ToList() : rows.OrderBy(key).ToList();
        }

        _rows = rows;
        return rows;
    }

    private static int RankWeight(MissionInfo m) => m.Bucket switch
    {
        MissionBucket.Critical => 10,
        MissionBucket.Sequential => 9,
        MissionBucket.Weather => 8,
        MissionBucket.Timed => 7,
        MissionBucket.Master => 6,
        _ => m.Rank,
    };

    private bool ShowEnableCheckbox()
        => Cfg.Mode is RunMode.Standard or RunMode.Agenda || (Cfg.Mode == RunMode.Research && Cfg.ResearchOnlyEnabled);

    private void DrawMissionRow(MissionInfo m, ushort current, MissionBoards boards)
    {
        var s = Cfg.MissionOrDefault(m.Id);
        ImGui.TableNextRow();
        if (m.Id == current || boards.Any(m.Id))
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, ImGui.GetColorU32(new Vector4(0, 1, 0.2f, 0.25f)));

        if (ImGui.TableNextColumn() && ShowEnableCheckbox())
        {
            var en = s.Enabled;
            if (ImGui.Checkbox($"##en{m.Id}", ref en))
            {
                MissionToggles.SetEnabled(Cfg, Engine.Catalog, m.Id, en);
                _ctx.Save();
            }
        }

        if (ImGui.TableNextColumn())
        {
            switch (Engine.CompletionOf(m.Id))
            {
                case CompletionState.Gold: _ctx.GoldMedal(ImGui.GetTextLineHeight()); break;
                case CompletionState.Completed: ImGui.TextColored(CosmicUiContext.Green, "✓"); break;
                default: ImGui.TextColored(CosmicUiContext.Red, "×"); break;
            }
        }

        if (ImGui.TableNextColumn())
            ImGui.Text(m.Id.ToString());
        if (ImGui.TableNextColumn())
            ImGui.Text(CosmicUiContext.MoonName(m.TerritoryId).Replace("行星", string.Empty));
        if (ImGui.TableNextColumn())
        {
            foreach (var j in m.Jobs)
            {
                _ctx.Icon(CosmicUiContext.JobIcon(j), ImGui.GetTextLineHeight());
                CosmicUiContext.Tooltip(CosmicJobs.Name(j));
                ImGui.SameLine(0, 2);
            }

            ImGui.NewLine();
        }

        if (ImGui.TableNextColumn())
            DrawRankCell(m);
        if (ImGui.TableNextColumn())
            DrawNameCell(m);
        if (ImGui.TableNextColumn())
            ImGui.Text(Engine.Scores.ClassScore(m.Id, Cfg.LearnedScores) is var cs and > 0 ? cs.ToString() : "-");
        if (ImGui.TableNextColumn())
            ImGui.Text(m.CosmoCredits.ToString());
        if (ImGui.TableNextColumn())
            ImGui.Text(m.PlanetCredits.ToString());
        if (ImGui.TableNextColumn())
            ImGui.Text(m.Dronebits > 0 ? m.Dronebits.ToString() : "-");
        if (ImGui.TableNextColumn())
        {
            ImGui.Text(m.TokenCount > 0 ? m.TokenCount.ToString() : "-");
            if (m.TokenCount > 0)
                CosmicUiContext.Tooltip(_ctx.ItemName(m.TokenItemId));
        }

        if (ImGui.TableNextColumn())
            DrawSpmCell(m, s);
        if (ImGui.TableNextColumn())
            DrawGoalCell(m, s);
        if (ImGui.TableNextColumn())
            DrawXpPills(m);
        for (byte t = 1; t <= 7; t++)
        {
            if (!ImGui.TableNextColumn())
                continue;
            var amount = m.Research.FirstOrDefault(r => r.Type == t).Amount;
            if (amount > 0)
                ImGui.TextColored(CosmicUiContext.ResearchColor(t), amount.ToString());
        }

        if (ImGui.TableNextColumn())
            DrawProfileCell(m, s);
        if (ImGui.TableNextColumn())
            DrawNotesCell(m);
    }

    private void DrawRankCell(MissionInfo m)
    {
        switch (m.Bucket)
        {
            case MissionBucket.Critical:
                ImGui.TextColored(CosmicUiContext.Red, "红警");
                break;
            case MissionBucket.Weather:
                if (m.WeatherIconId != 0)
                    _ctx.Icon(m.WeatherIconId, ImGui.GetTextLineHeight());
                else
                    ImGui.Text("天气");
                break;
            case MissionBucket.Timed:
                ImGui.Text("⏱");
                CosmicUiContext.Tooltip($"{m.StartHour:00}:00 - {m.EndHour:00}:00");
                break;
            case MissionBucket.Sequential:
                ImGui.Text("序列");
                CosmicUiContext.Tooltip(() => ChainText(m));
                break;
            default:
                ImGui.Text(m.Rank switch { 6 => "M", 5 or 4 => "A", 3 => "B", 2 => "C", 1 => "D", _ => "?" });
                break;
        }
    }

    private string ChainText(MissionInfo m)
    {
        var parts = new List<string>();
        if (m.Predecessors.Length > 0)
            parts.Add("前置：" + string.Join(" → ", m.Predecessors.Select(id => $"[{id}] {Engine.Catalog.Get(id)?.Name}")));
        if (m.Successors.Length > 0)
            parts.Add("后续：" + string.Join(" → ", m.Successors.Select(id => $"[{id}] {Engine.Catalog.Get(id)?.Name}")));
        return parts.Count == 0 ? "-" : string.Join("\n", parts);
    }

    private void DrawNameCell(MissionInfo m)
    {
        if (Engine.Unsupported.Contains(m.Id))
        {
            ImGui.TextColored(CosmicUiContext.Red, "⚠");
            CosmicUiContext.Tooltip("运行时找不到路线或钓场，被标记为不支持（接取后进入手动模式）。");
            ImGui.SameLine();
        }
        else if (m.HasFisherJob && !FishingStrategies.Has(m.Id))
        {
            ImGui.TextColored(CosmicUiContext.Yellow, "⚠");
            CosmicUiContext.Tooltip("没有内置鱼饵数据，会使用背包中第一个月面鱼饵。");
            ImGui.SameLine();
        }

        if ((m.Has(MissionTraits.Collectable) || m.Has(MissionTraits.Reduction)) && !Engine.Game.IsUnlocked(UnlockKind.Collectables) && Engine.Game.PlayerAvailable)
        {
            ImGui.TextColored(CosmicUiContext.Yellow, "⚠");
            CosmicUiContext.Tooltip("需要先解锁收藏品（摩杜纳的收藏品任务）。");
            ImGui.SameLine();
        }

        if (ImGui.Selectable($"{m.Name}##name{m.Id}", false, ImGuiSelectableFlags.None))
            _ctx.OpenDetail?.Invoke(m.Id);
        if ((m.HasLandGatherJob || m.HasFisherJob) && m.MarkerRadius > 0)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton($"旗##flag{m.Id}"))
                Engine.Game.ShowMissionCircle(m, m.IsCritical);
            CosmicUiContext.Tooltip(() => $"在地图上标出任务区域（X {m.MarkerX:0} / Z {m.MarkerZ:0}）");
        }
    }

    private void DrawSpmCell(MissionInfo m, MissionSettings s)
    {
        var classScore = Engine.Scores.ClassScore(m.Id, Cfg.LearnedScores);
        var (tier, value) = MissionStatistics.BestScorePerMinute(m, s.Stats, classScore);
        if (value <= 0)
        {
            ImGui.TextDisabled("-");
            return;
        }

        ImGui.PushStyleColor(ImGuiCol.Button, CosmicUiContext.TierColor(tier));
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.1f, 0.1f, 0.1f, 1f));
        if (ImGui.SmallButton($"{value:0.0}##spm{m.Id}"))
            _ctx.OpenDetail?.Invoke(m.Id);
        ImGui.PopStyleColor(2);
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            foreach (var t in MissionStatistics.TiersFor(m))
            {
                var avg = t is TurnInTier.Critical or TurnInTier.Master ? MissionStatistics.AverageSeconds(s.Stats) : MissionStatistics.AverageSeconds(s.Stats, t);
                ImGui.TextColored(CosmicUiContext.TierColor(t),
                    $"{CosmicUiContext.TierName(t)}: {s.Stats.CountFor(t)} 次  分/分钟 {MissionStatistics.PerMinute(classScore, t, avg):0.0}"
                    + $"  信用点/分钟 {MissionStatistics.PerMinute(m.CosmoCredits, t, avg):0.0}");
            }

            ImGui.Text($"完成 {s.Stats.Completed} / 尝试 {s.Stats.Attempts}");
            ImGui.EndTooltip();
        }
    }

    private void DrawGoalCell(MissionInfo m, MissionSettings s)
    {
        if (m.IsCritical || (m.Has(MissionTraits.TimeScored) && !m.IsMaster))
        {
            ImGui.TextDisabled("自动");
            return;
        }

        if (m.IsMaster)
        {
            if (ImGui.SmallButton($"{CosmicUiContext.GoalName(s.Goal)}##goal{m.Id}"))
                ImGui.OpenPopup($"##master{m.Id}");
            if (ImGui.BeginPopup($"##master{m.Id}"))
            {
                var changed = false;
                foreach (var g in new[] { TurnInGoal.MasterGold, TurnInGoal.MasterScore, TurnInGoal.MasterTimer, TurnInGoal.MasterCraftCount })
                {
                    if (g == TurnInGoal.MasterCraftCount && !m.HasCrafterJob)
                        continue;
                    if (ImGui.RadioButton(CosmicUiContext.GoalName(g), s.Goal == g))
                    {
                        s.Goal = g;
                        changed = true;
                    }
                }

                var score = s.MasterScoreTarget;
                if (s.Goal == TurnInGoal.MasterScore && ImGui.InputInt("分数", ref score, 50))
                {
                    s.MasterScoreTarget = Math.Max(0, score);
                    changed = true;
                }

                var count = s.MasterCraftTarget;
                if (s.Goal == TurnInGoal.MasterCraftCount && ImGui.InputInt("件数", ref count, 1))
                {
                    s.MasterCraftTarget = Math.Max(1, count);
                    changed = true;
                }

                if (changed)
                    _ctx.Save();
                ImGui.EndPopup();
            }

            return;
        }

        foreach (var (goal, color) in new[] { (TurnInGoal.Bronze, CosmicUiContext.Bronze), (TurnInGoal.Silver, CosmicUiContext.Silver), (TurnInGoal.Gold, CosmicUiContext.Gold) })
        {
            var lit = goal switch
            {
                TurnInGoal.Bronze => true,
                TurnInGoal.Silver => s.Goal is TurnInGoal.Silver or TurnInGoal.Gold,
                _ => s.Goal == TurnInGoal.Gold,
            };
            ImGui.PushStyleColor(ImGuiCol.Text, lit ? color : CosmicUiContext.Grey);
            if (ImGui.SmallButton($"杯##{goal}{m.Id}"))
            {
                s.Goal = goal;
                _ctx.Save();
            }

            ImGui.PopStyleColor();
            CosmicUiContext.Tooltip(CosmicUiContext.GoalName(goal));
            ImGui.SameLine(0, 2);
        }

        ImGui.NewLine();
    }

    private static void DrawXpPills(MissionInfo m)
    {
        if (m.Research.Count == 0)
        {
            ImGui.TextDisabled("-");
            return;
        }

        foreach (var r in m.Research)
        {
            ImGui.TextColored(CosmicUiContext.ResearchColor(r.Type), $"{CosmicUiContext.ResearchTypeName(r.Type)}:{r.Amount}");
            ImGui.SameLine();
        }

        ImGui.NewLine();
    }

    private void DrawProfileCell(MissionInfo m, MissionSettings s)
    {
        if (m.HasCrafterJob && !m.IsDualClass)
        {
            if (ImGui.SmallButton($"制作##cp{m.Id}"))
                ImGui.OpenPopup($"##craftprof{m.Id}");
            if (ImGui.BeginPopup($"##craftprof{m.Id}"))
            {
                DrawRecipeSettings(m, s, ImGui.GetIO().KeyShift);
                ImGui.EndPopup();
            }

            return;
        }

        if (!m.HasFisherJob && (m.Has(MissionTraits.Collectable) || m.Has(MissionTraits.Reduction)))
        {
            ImGui.TextDisabled("收藏品/自动");
            return;
        }

        if (m.HasFisherJob)
        {
            if (ImGui.SmallButton($"钓鱼##fp{m.Id}"))
                ImGui.OpenPopup($"##fishprof{m.Id}");
            if (ImGui.BeginPopup($"##fishprof{m.Id}"))
            {
                ImGui.BeginDisabled(Engine.IsRunning);
                var force = s.ForceRuriFishing;
                if (ImGui.Checkbox("此任务固定使用 Ruri 内置钓鱼", ref force))
                {
                    s.ForceRuriFishing = force;
                    _ctx.Save();
                }
                ImGui.BeginDisabled(force || Cfg.FishingEngine == CosmicFishingEngine.BuiltIn);
                var preset = s.FishingPresetName;
                ImGui.SetNextItemWidth(240);
                if (ImGui.InputText("MF 预设名", ref preset, 128))
                {
                    s.FishingPresetName = preset;
                    _ctx.Save();
                }
                ImGui.TextDisabled($"留空自动匹配当前任务（/mf cosmic），也可指定 stell{m.Id} 等已有预设。");
                ImGui.EndDisabled();

                var baits = FishingStrategies.For(m.Id)?.Baits ?? [];
                ImGui.TextDisabled(baits.Length == 0 ? "没有指定鱼饵（使用背包里第一个月面鱼饵）" : "鱼饵：" + string.Join("、", baits.Select(_ctx.ItemName)));
                if (ImGui.Button("恢复全局设置"))
                {
                    s.ForceRuriFishing = false;
                    s.FishingPresetName = string.Empty;
                    _ctx.Save();
                }
                ImGui.EndDisabled();

                ImGui.EndPopup();
            }

            return;
        }

        if (m.HasLandGatherJob)
        {
            var name = Cfg.GatherProfile(s.GatherProfileId).Name;
            if (ImGui.SmallButton($"{(s.GatherProfileId == 0 ? "默认" : name)}##gp{m.Id}"))
                ImGui.OpenPopup($"##gatherprof{m.Id}");
            if (ImGui.BeginPopup($"##gatherprof{m.Id}"))
            {
                foreach (var p in Cfg.Gathering.Profiles)
                {
                    if (ImGui.RadioButton($"{p.Name}##{p.Id}", s.GatherProfileId == p.Id))
                    {
                        s.GatherProfileId = p.Id;
                        _ctx.Save();
                    }
                }

                ImGui.EndPopup();
            }
        }
    }

    /// <summary>Per-recipe solver settings; with Shift held the change is applied to similar missions.</summary>
    public void DrawRecipeSettings(MissionInfo m, MissionSettings s, bool applySimilar)
    {
        foreach (var r in m.Products.Concat(m.PreCrafts))
        {
            ImGui.PushID((int)r.RecipeId);
            if (!s.Recipes.TryGetValue(r.RecipeId, out var rs))
                s.Recipes[r.RecipeId] = rs = new RecipeSettings();
            ImGui.Text($"{_ctx.ItemName(r.ItemId)} ×{r.Required}{(r.IsExpert ? "（专家）" : string.Empty)}");
            var changed = false;
            var useGlobal = rs.UseGlobal;
            if (ImGui.Checkbox("沿用全局", ref useGlobal))
            {
                rs.UseGlobal = useGlobal;
                changed = true;
            }

            if (!rs.UseGlobal)
                changed |= DrawCraftProfile(rs.Profile);
            if (m.TemporaryActionId is CraftTempActionPolicy.MaterialMiracle or CraftTempActionPolicy.CosmicSteadyHand)
            {
                var label = m.TemporaryActionId == CraftTempActionPolicy.MaterialMiracle ? "奇迹之材" : "宇宙稳手";
                var maxUses = rs.TemporaryActionMaxUses;
                ImGui.SetNextItemWidth(100);
                if (ImGui.InputInt($"{label}最多使用次数（-1 用完）", ref maxUses))
                {
                    rs.TemporaryActionMaxUses = Math.Max(-1, maxUses);
                    changed = true;
                }

                var minStep = rs.MaterialMiracleMinStep;
                ImGui.SetNextItemWidth(100);
                if (ImGui.InputInt($"{label}最早第几步使用（-1 第 1 步）", ref minStep))
                {
                    rs.MaterialMiracleMinStep = Math.Max(-1, minStep);
                    changed = true;
                }

                ImGui.TextDisabled($"共 {m.TemporaryActionCharges} 次；求解器按使用后的实际状态重新规划。");
            }

            if (changed)
            {
                if (applySimilar)
                    ApplyToSimilar(m, r, rs);
                _ctx.Save();
            }

            ImGui.Separator();
            ImGui.PopID();
        }

        ImGui.TextDisabled("按住 Shift 修改可应用到同类任务。");
    }

    private void ApplyToSimilar(MissionInfo source, CraftRecipeInfo recipe, RecipeSettings rs)
    {
        foreach (var other in Engine.Catalog.All.Where(o => o.FirstJob == source.FirstJob && o.Rank == source.Rank && o.HasCrafterJob))
        {
            var os = Cfg.MissionOrDefault(other.Id);
            foreach (var r in other.Products.Concat(other.PreCrafts).Where(x => x.IsExpert == recipe.IsExpert))
                os.Recipes[r.RecipeId] = new RecipeSettings { UseGlobal = rs.UseGlobal, Profile = rs.Profile.Clone(), MaterialMiracleMinStep = rs.MaterialMiracleMinStep, TemporaryActionMaxUses = rs.TemporaryActionMaxUses };
        }
    }

    public static string StrategyName(CraftStrategy s) => s switch
    {
        CraftStrategy.Default => "默认",
        CraftStrategy.Standard => "标准",
        CraftStrategy.ProgressOnly => "仅进展",
        CraftStrategy.Expert => "专家",
        CraftStrategy.MaximizeQuality => "最大化品质",
        _ => s.ToString(),
    };

    private bool DrawCraftProfile(CraftProfile p)
    {
        var changed = false;
        if (ImGui.BeginCombo("求解策略", StrategyName(p.Strategy)))
        {
            foreach (var s in Enum.GetValues<CraftStrategy>())
            {
                if (ImGui.Selectable(StrategyName(s), p.Strategy == s))
                {
                    p.Strategy = s;
                    changed = true;
                }
            }

            ImGui.EndCombo();
        }

        if (DrawConsumableCombo("食物 ID", p.FoodId, p.FoodHq, allowHq: true, CosmicConsumableKind.Food, out var foodId, out var foodHq))
        {
            p.FoodId = foodId;
            p.FoodHq = foodHq;
            changed = true;
        }

        ImGui.SameLine();
        var hq = p.FoodHq;
        if (ImGui.Checkbox("HQ##food", ref hq))
        {
            p.FoodHq = hq;
            changed = true;
        }

        if (DrawConsumableCombo("药水 ID", p.MedicineId, p.MedicineHq, allowHq: true, CosmicConsumableKind.Medicine, out var medId, out var medHq))
        {
            p.MedicineId = medId;
            p.MedicineHq = medHq;
            changed = true;
        }

        ImGui.SameLine();
        hq = p.MedicineHq;
        if (ImGui.Checkbox("HQ##med", ref hq))
        {
            p.MedicineHq = hq;
            changed = true;
        }

        if (DrawConsumableCombo("指南 ID", p.ManualId, hq: false, allowHq: false, CosmicConsumableKind.Manual, out var manualId, out _))
        {
            p.ManualId = manualId;
            changed = true;
        }

        if (DrawConsumableCombo("军票指南 ID", p.SquadronManualId, hq: false, allowHq: false, CosmicConsumableKind.Manual, out var squadronId, out _))
        {
            p.SquadronManualId = squadronId;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Consumable picker fed by the player's actual main bags, listing only the requested kind
    /// (food / medicine / manual). Selecting an entry sets the item id (and the HQ flag when
    /// <paramref name="allowHq"/>); the raw typed id survives as a trailing entry when it is not
    /// in the bags, so a configured item bought later is not lost.
    /// </summary>
    private bool DrawConsumableCombo(string label, uint itemId, bool hq, bool allowHq, CosmicConsumableKind kind, out uint newId, out bool newHq)
    {
        newId = itemId;
        newHq = hq;
        var changed = false;
        ImGui.SetNextItemWidth(120);
        var preview = itemId == 0
            ? "无"
            : $"{_ctx.ItemName(itemId)}{(hq && allowHq ? " HQ" : string.Empty)}";
        if (!ImGui.BeginCombo(label, preview))
            return false;

        if (ImGui.Selectable("无", itemId == 0) && itemId != 0)
        {
            newId = 0;
            newHq = false;
            changed = true;
        }

        var held = _ctx.Engine.Game.ListHeldConsumables()
            .Where(c => c.Kind == kind)
            .OrderBy(x => x.Name)
            .ThenByDescending(x => x.IsHq);
        foreach (var c in held)
        {
            var selected = c.ItemId == itemId && (!allowHq || c.IsHq == hq);
            if (ImGui.Selectable($"{c.Name}{(c.IsHq ? " HQ" : string.Empty)} ×{c.Count}", selected))
            {
                newId = c.ItemId;
                if (allowHq)
                    newHq = c.IsHq;
                changed = true;
            }
        }

        if (itemId != 0 && held.All(c => c.ItemId != itemId))
        {
            ImGui.Separator();
            ImGui.TextDisabled($"{_ctx.ItemName(itemId)}（不在背包）");
        }
        ImGui.EndCombo();
        return changed;
    }

    private void DrawNotesCell(MissionInfo m)
    {
        var s = Cfg.MissionOrDefault(m.Id);
        if (s.Stats.Completed > 0)
        {
            var (_, spm) = MissionStatistics.BestScorePerMinute(m, s.Stats, Engine.Scores.ClassScore(m.Id, Cfg.LearnedScores));
            ImGui.TextColored(CosmicUiContext.Gold, "杯");
            CosmicUiContext.Tooltip(() => $"实测最佳每分钟收益 {spm:0.0}（基于 {s.Stats.Completed} 次完成）。");
            ImGui.SameLine();
        }

        if (m.Predecessors.Length + m.Successors.Length > 0)
        {
            ImGui.Text("链");
            CosmicUiContext.Tooltip(() => ChainText(m));
            ImGui.SameLine();
        }

        if (ManualTables.UnlockPrerequisites.TryGetValue(m.Id, out var req))
        {
            ImGui.TextColored(CosmicUiContext.Yellow, "锁");
            CosmicUiContext.Tooltip(() => "需先金牌：\n" + string.Join("\n", req.Select(id => $"[{id}] {Engine.Catalog.Get(id)?.Name} — {Engine.CompletionOf(id)}")));
            ImGui.SameLine();
        }

        ImGui.NewLine();
    }
}
