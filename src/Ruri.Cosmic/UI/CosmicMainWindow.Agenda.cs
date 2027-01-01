using System.Numerics;
using System.Text;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;
using Ruri.Cosmic.Runtime;

namespace Ruri.Cosmic.UI;

public sealed partial class CosmicMainWindow
{
    private const string AgendaExportPrefix = "RURICOSMIC-AGENDA:";
    private byte _newAgendaJob = CosmicJobs.Carpenter;
    private AgendaGoal _newAgendaGoal = AgendaGoal.None;
    private string _agendaSaveName = string.Empty;
    private string _agendaSaveDesc = string.Empty;
    private string _agendaImport = string.Empty;
    private int _selectedAgendaProfile = -1;
    private byte _logJob;


    private static readonly AgendaGoal[] AddableGoals =
    [
        AgendaGoal.None, AgendaGoal.SinusToolMax, AgendaGoal.PhaennaToolMax, AgendaGoal.OizysToolMax, AgendaGoal.AuxesiaToolMax,
        AgendaGoal.ToolXpFull, AgendaGoal.Mastery, AgendaGoal.ResearchStage, AgendaGoal.Cosmocredits, AgendaGoal.PlanetCredits,
        AgendaGoal.Dronebits, AgendaGoal.ClassLevel, AgendaGoal.ClassScore, AgendaGoal.AllGold,
    ];

    private PlayerFacts UiFacts()
    {
        var g = Engine.Game;
        var moon = MoonRegistry.ByTerritory(g.TerritoryId);
        return new PlayerFacts
        {
            TerritoryId = g.TerritoryId,
            JobLevel = g.JobLevel,
            ClassScore = g.ClassScore,
            Mastery = g.Mastery,
            Research = g.Research,
            Cosmocredits = g.ItemCount(MoonRegistry.CosmocreditItemId),
            PlanetCredits = moon == null ? null : g.ItemCount(moon.PlanetCreditItemId),
            Dronebits = moon is { HasCosmodrome: true } ? g.ItemCount(moon.DronebitItemId) : null,
            Completion = Engine.CompletionOf,
        };
    }

    private void DrawAgendaPage()
    {
        if (!ImGui.BeginTabBar("##agendatabs"))
            return;
        if (ImGui.BeginTabItem("当前议程"))
        {
            DrawCurrentAgenda();
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("已保存议程"))
        {
            DrawSavedAgendas();
            ImGui.EndTabItem();
        }

        if (ImGui.BeginTabItem("自定义任务循环"))
        {
            DrawMissionLoop();
            ImGui.EndTabItem();
        }
        ImGui.EndTabBar();
    }

    private void JobCombo(string id, ref byte job)
    {
        ImGui.SetNextItemWidth(130);
        if (!ImGui.BeginCombo(id, CosmicJobs.Name(job)))
            return;
        for (byte j = CosmicJobs.Carpenter; j <= CosmicJobs.Fisher; j++)
            if (ImGui.Selectable(CosmicJobs.Name(j), j == job))
                job = j;
        ImGui.EndCombo();
    }

    private void DrawCurrentAgenda()
    {
        ImGui.Text($"当前模式：{CosmicEngine.ModeName(Cfg.Mode)}");
        ImGui.SameLine();
        if (Cfg.Mode != RunMode.Agenda && ImGui.Button("切换到议程模式"))
        {
            Cfg.Mode = RunMode.Agenda;
            _ctx.Save();
        }

        JobCombo("##agendajob", ref _newAgendaJob);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(170);
        if (ImGui.BeginCombo("##agendagoal", CosmicUiContext.AgendaGoalName(_newAgendaGoal)))
        {
            foreach (var g in AddableGoals)
                if (ImGui.Selectable(CosmicUiContext.AgendaGoalName(g), g == _newAgendaGoal))
                    _newAgendaGoal = g;
            ImGui.EndCombo();
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(_newAgendaGoal == AgendaGoal.None);
        if (ImGui.Button("添加到议程"))
        {
            Cfg.Agenda.Add(new AgendaEntry { Goal = _newAgendaGoal, Job = _newAgendaJob, Mode = AgendaRules.DefaultModeFor(_newAgendaGoal) is RunMode.AllGold ? RunMode.AllGold : AgendaRules.DefaultModeFor(_newAgendaGoal) });
            _ctx.Save();
        }

        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(Cfg.Agenda.Count == 0);
        if (ImGui.Button("保存为收藏"))
            ImGui.OpenPopup("##agendasave");
        ImGui.EndDisabled();
        if (ImGui.BeginPopup("##agendasave"))
        {
            ImGui.InputText("名称", ref _agendaSaveName, 64);
            ImGui.InputTextMultiline("描述", ref _agendaSaveDesc, 512, new Vector2(300, 60));
            ImGui.BeginDisabled(string.IsNullOrWhiteSpace(_agendaSaveName));
            if (ImGui.Button("保存"))
            {
                Cfg.SavedAgendas.Add(new AgendaProfile { Name = _agendaSaveName.Trim(), Description = _agendaSaveDesc, Entries = Cfg.Agenda.Select(e => e.Clone()).ToList() });
                _agendaSaveName = _agendaSaveDesc = string.Empty;
                _ctx.Save();
                ImGui.CloseCurrentPopup();
            }

            ImGui.EndDisabled();
            ImGui.EndPopup();
        }

        if (!ImGui.BeginTable("##agenda", 7, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable))
            return;
        ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 40);
        ImGui.TableSetupColumn("职业");
        ImGui.TableSetupColumn("目标");
        ImGui.TableSetupColumn("运行直到");
        ImGui.TableSetupColumn("模式");
        ImGui.TableSetupColumn("删除", ImGuiTableColumnFlags.WidthFixed, 50);
        ImGui.TableSetupColumn("进度");
        ImGui.TableHeadersRow();

        var facts = UiFacts();
        int? moveFrom = null, moveTo = null, remove = null;
        for (var i = 0; i < Cfg.Agenda.Count; i++)
        {
            var e = Cfg.Agenda[i];
            ImGui.PushID(i);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Selectable($"≡ {i + 1}");
            if (ImGui.BeginDragDropSource())
            {
                ImGui.SetDragDropPayload("AGENDA", ReadOnlySpan<byte>.Empty);
                _dragAgenda = i;
                ImGui.Text($"#{i + 1}");
                ImGui.EndDragDropSource();
            }

            if (ImGui.BeginDragDropTarget())
            {
                if (Accepted("AGENDA") && _dragAgenda >= 0)
                {
                    moveFrom = _dragAgenda;
                    moveTo = i;
                }

                ImGui.EndDragDropTarget();
            }

            ImGui.TableNextColumn();
            var job = e.Job;
            JobCombo("##job", ref job);
            if (job != e.Job)
            {
                e.Job = job;
                _ctx.Save();
            }

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(-1);
            if (ImGui.BeginCombo("##goal", CosmicUiContext.AgendaGoalName(e.Goal)))
            {
                foreach (var g in AddableGoals.Skip(1))
                {
                    if (ImGui.Selectable(CosmicUiContext.AgendaGoalName(g), g == e.Goal))
                    {
                        e.Goal = g;
                        _ctx.Save();
                    }
                }

                ImGui.EndCombo();
            }

            ImGui.TableNextColumn();
            DrawAgendaValue(e, facts);
            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(-1);
            if (ImGui.BeginCombo("##mode", CosmicEngine.ModeName(e.Mode)))
            {
                foreach (var m in new[] { RunMode.Standard, RunMode.Research, RunMode.Leveling })
                {
                    if (ImGui.Selectable(CosmicEngine.ModeName(m), e.Mode == m))
                    {
                        e.Mode = m;
                        _ctx.Save();
                    }

                    CosmicUiContext.Tooltip(ModeHelp(m));
                }

                ImGui.EndCombo();
            }

            if (e.Mode == RunMode.Standard && !Engine.Catalog.OnTerritory(Engine.Game.TerritoryId)
                    .Any(m => m.InvolvesJob(e.Job) && !m.IsProvisional && !m.IsCritical && Cfg.IsEnabled(m.Id)))
            {
                ImGui.SameLine();
                ImGui.TextColored(CosmicUiContext.Yellow, "⚠");
                CosmicUiContext.Tooltip("当前星球该职业没有启用任何标准任务，没有天气/限时任务时可能卡住。");
            }

            ImGui.TableNextColumn();
            if (ImGui.SmallButton("删除"))
                remove = i;
            ImGui.TableNextColumn();
            var state = AgendaRules.Evaluate(e, facts, Engine.Catalog);
            var progress = AgendaRules.Progress(e, facts);
            ImGui.ProgressBar((float)progress, new Vector2(-1, 0), state switch
            {
                AgendaState.Reached => "已达成",
                AgendaState.Unknown => "未知",
                _ => $"{progress:P0}",
            });
            ImGui.PopID();
        }

        ImGui.EndTable();
        if (moveFrom is { } f && moveTo is { } t && f != t)
        {
            var item = Cfg.Agenda[f];
            Cfg.Agenda.RemoveAt(f);
            Cfg.Agenda.Insert(t, item);
            _ctx.Save();
        }

        if (remove is { } r)
        {
            Cfg.Agenda.RemoveAt(r);
            _ctx.Save();
        }
    }

    private int _dragAgenda = -1;

    private static unsafe bool Accepted(string type) => ImGui.AcceptDragDropPayload(type).Handle != null;

    private void DrawAgendaValue(AgendaEntry e, PlayerFacts facts)
    {
        ImGui.SetNextItemWidth(-1);
        var changed = false;
        int v;
        switch (e.Goal)
        {
            case AgendaGoal.ResearchStage:
                v = e.ResearchStage;
                changed = ImGui.SliderInt("##v", ref v, 1, 20);
                e.ResearchStage = v;
                break;
            case AgendaGoal.Cosmocredits:
                v = e.Cosmocredits;
                changed = ImGui.InputInt("##v", ref v, 1000);
                e.Cosmocredits = Math.Max(0, v);
                break;
            case AgendaGoal.PlanetCredits:
                v = e.PlanetCredits;
                changed = ImGui.InputInt("##v", ref v, 1000);
                e.PlanetCredits = Math.Max(0, v);
                break;
            case AgendaGoal.Dronebits:
                v = e.Dronebits;
                changed = ImGui.InputInt("##v", ref v, 100);
                e.Dronebits = Math.Max(0, v);
                break;
            case AgendaGoal.ClassLevel:
                v = e.ClassLevel;
                changed = ImGui.SliderInt("##v", ref v, 1, 100);
                e.ClassLevel = v;
                break;
            case AgendaGoal.ClassScore:
                v = e.ClassScore;
                changed = ImGui.InputInt("##v", ref v, 10000);
                e.ClassScore = Math.Max(0, v);
                CosmicUiContext.Tooltip($"当前：{facts.ClassScore(e.Job)?.ToString() ?? "未知"}");
                break;
            case AgendaGoal.Mastery:
                v = e.Mastery;
                changed = ImGui.InputInt("##v", ref v, 10000);
                e.Mastery = Math.Max(0, v);
                CosmicUiContext.Tooltip($"当前：{facts.Mastery(e.Job)?.ToString() ?? "未知"}");
                break;
            default:
                ImGui.TextDisabled("-");
                break;
        }

        if (changed)
            _ctx.Save();
    }

    private void DrawSavedAgendas()
    {
        if (ImGui.Button("导出到剪贴板") && _selectedAgendaProfile >= 0 && _selectedAgendaProfile < Cfg.SavedAgendas.Count)
        {
            var json = JsonSerializer.Serialize(Cfg.SavedAgendas[_selectedAgendaProfile], CosmicConfigStore.JsonOptions);
            ImGui.SetClipboardText(AgendaExportPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)));
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(260);
        ImGui.InputText("##agendaimport", ref _agendaImport, 65536);
        ImGui.SameLine();
        if (ImGui.Button("导入"))
        {
            try
            {
                var text = _agendaImport.Trim();
                if (text.StartsWith(AgendaExportPrefix, StringComparison.Ordinal))
                    text = text[AgendaExportPrefix.Length..];
                var profile = JsonSerializer.Deserialize<AgendaProfile>(Encoding.UTF8.GetString(Convert.FromBase64String(text)), CosmicConfigStore.JsonOptions)
                    ?? throw new InvalidDataException();
                Cfg.SavedAgendas.Add(profile);
                _agendaImport = string.Empty;
                _ctx.Save();
            }
            catch
            {
                Engine.Game.PrintError("导入串无效。");
            }
        }

        if (Cfg.SavedAgendas.Count == 0)
        {
            ImGui.TextDisabled("还没有保存的议程。在“当前议程”页编排好后点“保存为收藏”。");
            return;
        }

        if (ImGui.BeginChild("##agendalist", new Vector2(200, 0), true))
        {
            for (var i = 0; i < Cfg.SavedAgendas.Count; i++)
                if (ImGui.Selectable($"{(i == _selectedAgendaProfile ? "▶ " : string.Empty)}{Cfg.SavedAgendas[i].Name}##ap{i}", i == _selectedAgendaProfile))
                    _selectedAgendaProfile = i;
        }

        ImGui.EndChild();
        ImGui.SameLine();
        if (ImGui.BeginChild("##agendadetail", Vector2.Zero, true) && _selectedAgendaProfile >= 0 && _selectedAgendaProfile < Cfg.SavedAgendas.Count)
        {
            var p = Cfg.SavedAgendas[_selectedAgendaProfile];
            ImGui.TextColored(CosmicUiContext.Yellow, p.Name);
            ImGui.TextWrapped(p.Description);
            var shift = ImGui.GetIO().KeyShift;
            ImGui.BeginDisabled(!shift);
            if (ImGui.Button("应用到议程（按住 Shift）"))
            {
                Cfg.Agenda = p.Entries.Select(e => e.Clone()).ToList();
                _ctx.Save();
            }

            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.BeginDisabled(!ImGui.GetIO().KeyCtrl);
            if (ImGui.Button("删除配置档（按住 Ctrl）"))
            {
                Cfg.SavedAgendas.RemoveAt(_selectedAgendaProfile);
                _selectedAgendaProfile = -1;
                _ctx.Save();
            }

            ImGui.EndDisabled();
            if (_selectedAgendaProfile >= 0 && ImGui.BeginTable("##apentries", 4, ImGuiTableFlags.Borders))
            {
                ImGui.TableSetupColumn("职业");
                ImGui.TableSetupColumn("目标");
                ImGui.TableSetupColumn("运行直到");
                ImGui.TableSetupColumn("模式");
                ImGui.TableHeadersRow();
                foreach (var e in p.Entries)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.Text(CosmicJobs.Name(e.Job));
                    ImGui.TableNextColumn();
                    ImGui.Text(CosmicUiContext.AgendaGoalName(e.Goal));
                    ImGui.TableNextColumn();
                    ImGui.Text(e.Goal switch
                    {
                        AgendaGoal.ResearchStage => e.ResearchStage.ToString(),
                        AgendaGoal.Cosmocredits => e.Cosmocredits.ToString(),
                        AgendaGoal.PlanetCredits => e.PlanetCredits.ToString(),
                        AgendaGoal.Dronebits => e.Dronebits.ToString(),
                        AgendaGoal.ClassLevel => e.ClassLevel.ToString(),
                        AgendaGoal.ClassScore => e.ClassScore.ToString(),
                        AgendaGoal.Mastery => e.Mastery.ToString(),
                        _ => "-",
                    });
                    ImGui.TableNextColumn();
                    ImGui.Text(CosmicEngine.ModeName(e.Mode));
                }

                ImGui.EndTable();
            }
        }

        ImGui.EndChild();
    }

    // ---------------------------------------------------------------- exploration log

    private void DrawExplorationLog()
    {
        if (ImGui.BeginChild("##logjobs", new Vector2(200, 0), true))
        {
            if (ImGui.Selectable("全部职业", _logJob == 0))
                _logJob = 0;
            for (byte j = CosmicJobs.Carpenter; j <= CosmicJobs.Fisher; j++)
            {
                _ctx.Icon(CosmicUiContext.JobIcon(j), ImGui.GetTextLineHeight());
                ImGui.SameLine();
                if (ImGui.Selectable(CosmicJobs.Name(j), _logJob == j))
                    _logJob = j;
            }
        }

        ImGui.EndChild();
        ImGui.SameLine();
        if (!ImGui.BeginChild("##logbody", Vector2.Zero, true))
        {
            ImGui.EndChild();
            return;
        }

        var hide = Cfg.Ui.HideCompletedInLog;
        if (ImGui.Checkbox("隐藏已完成", ref hide))
        {
            Cfg.Ui.HideCompletedInLog = hide;
            _ctx.Save();
        }

        if (ImGui.BeginTabBar("##logtabs"))
        {
            if (ImGui.BeginTabItem("职业进度"))
            {

                if (_logJob == 0)
                    DrawAllJobsProgress();
                else
                    DrawOneJobProgress(_logJob);
                ImGui.EndTabItem();
            }

            foreach (var moon in MoonRegistry.All)
            {
                var missions = LogMissions(moon.TerritoryId);
                var golds = missions.Count(m => Engine.CompletionOf(m.Id) == CompletionState.Gold);
                if (ImGui.BeginTabItem($"{moon.ChineseName} {golds}/{missions.Length}"))
                {
                    DrawLogMissionTable(missions);
                    ImGui.EndTabItem();
                }
            }

            ImGui.EndTabBar();
        }

        ImGui.EndChild();
    }

    private void DrawLogMissionTable(IReadOnlyList<MissionInfo> missions)
    {
        var shown = new List<MissionInfo>();
        var ids = new HashSet<ushort>();
        foreach (var m in missions)
        {
            if (Cfg.Ui.HideCompletedInLog && Engine.CompletionOf(m.Id) == CompletionState.Gold)
                continue;
            foreach (var p in m.Predecessors)
                if (ids.Add(p) && Engine.Catalog.Get(p) is { } pm)
                    shown.Add(pm);
            if (ids.Add(m.Id))
                shown.Add(m);
        }

        if (!ImGui.BeginTable("##logmissions", 6, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY))
            return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("启用");
        ImGui.TableSetupColumn("职业");
        ImGui.TableSetupColumn("等级");
        ImGui.TableSetupColumn("ID");
        ImGui.TableSetupColumn("状态");
        ImGui.TableSetupColumn("名称", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();
        var clipper = new ImGuiListClipper();
        clipper.Begin(shown.Count);
        while (clipper.Step())
        {
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                DrawLogMissionRow(shown[i]);
        }

        clipper.End();
        ImGui.EndTable();
    }

    private readonly Dictionary<uint, MissionInfo[]> _logMissions = [];
    private (byte Job, MissionCatalog? Catalog) _logMissionsKey;
    private readonly Dictionary<ushort, string> _jobAbbreviations = [];

    private MissionInfo[] LogMissions(uint territoryId)
    {
        if (_logMissionsKey.Job != _logJob || !ReferenceEquals(_logMissionsKey.Catalog, Engine.Catalog))
        {
            _logMissions.Clear();
            _logMissionsKey = (_logJob, Engine.Catalog);
            _jobAbbreviations.Clear();
        }

        if (!_logMissions.TryGetValue(territoryId, out var missions))
            _logMissions[territoryId] = missions = Engine.Catalog.OnTerritory(territoryId).Where(m => _logJob == 0 || m.InvolvesJob(_logJob)).ToArray();
        return missions;
    }

    private string JobAbbreviations(MissionInfo m)
    {
        if (!_jobAbbreviations.TryGetValue(m.Id, out var s))
            _jobAbbreviations[m.Id] = s = string.Join("/", m.Jobs.Select(CosmicJobs.Abbreviation));
        return s;
    }

    private void DrawLogMissionRow(MissionInfo m)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var en = Cfg.IsEnabled(m.Id);
        if (ImGui.Checkbox($"##len{m.Id}", ref en))
        {
            MissionToggles.SetEnabled(Cfg, Engine.Catalog, m.Id, en);
            _ctx.Save();
        }

        ImGui.TableNextColumn();
        ImGui.Text(JobAbbreviations(m));
        ImGui.TableNextColumn();
        DrawRankCell(m);
        ImGui.TableNextColumn();
        ImGui.Text(m.Id.ToString());
        ImGui.TableNextColumn();
        if (Engine.CompletionOf(m.Id) == CompletionState.Gold) _ctx.GoldMedal(ImGui.GetTextLineHeight()); else ImGui.Text(Engine.CompletionOf(m.Id) == CompletionState.Completed ? "✓" : "×");
        ImGui.TableNextColumn();
        if (ImGui.Selectable($"{m.Name}##log{m.Id}"))
            _ctx.OpenDetail?.Invoke(m.Id);
    }

    private void DrawAllJobsProgress()
    {
        foreach (var moon in MoonRegistry.All)
        {
            var count = 0;
            for (byte j = CosmicJobs.Carpenter; j <= CosmicJobs.Fisher; j++)
                if (_ctx.Research(j).Stage >= moon.MaxResearchStage)
                    count++;
            ImGui.Text($"{moon.ChineseName}：{count}/11");
            ImGui.SameLine();
        }

        ImGui.NewLine();
        if (!ImGui.BeginTable("##jobprogress", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg))
            return;
        ImGui.TableSetupColumn("职业");
        ImGui.TableSetupColumn("研究阶段");
        ImGui.TableSetupColumn("宇宙分");
        ImGui.TableSetupColumn("熟练度");
        ImGui.TableSetupColumn("研究进度", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();
        for (byte j = CosmicJobs.Carpenter; j <= CosmicJobs.Fisher; j++)
        {
            var r = _ctx.Research(j);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Text(CosmicJobs.Name(j));
            ImGui.TableNextColumn();
            var full = r.IsKnown && r.Stage >= MoonRegistry.GlobalMaxResearchStage ? $"{MoonRegistry.GlobalMaxResearchStage}.{r.Types.Count(t => t.Current >= t.Max)}" : r.Stage.ToString();
            ImGui.Text(full);
            ImGui.TableNextColumn();
            var score = Engine.Game.ClassScore(j) ?? 0;
            ImGui.ProgressBar(score / 500000f, new Vector2(120, 0), score.ToString());
            ImGui.TableNextColumn();
            var mastery = _ctx.Mastery(j) ?? 0;
            ImGui.ProgressBar(mastery / 500000f, new Vector2(120, 0), mastery.ToString());
            ImGui.TableNextColumn();
            ImGui.ProgressBar(r.Stage / (MoonRegistry.GlobalMaxResearchStage + 0.6f), new Vector2(-1, 0), $"{r.Stage}");
            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                DrawXp(_ctx, j);
                ImGui.EndTooltip();
            }
        }

        ImGui.EndTable();
    }

    private void DrawOneJobProgress(byte job)
    {
        var score = Engine.Game.ClassScore(job) ?? 0;
        var mastery = _ctx.Mastery(job) ?? 0;
        ImGui.Text("宇宙分");
        ImGui.ProgressBar(score / 500000f, new Vector2(-1, 0), $"{score} / 500,000");
        ImGui.Text("熟练度");
        ImGui.ProgressBar(mastery / 500000f, new Vector2(-1, 0), $"{mastery} / 500,000");
        var r = _ctx.Research(job);
        var cap = MoonRegistry.StageCap(Engine.Game.TerritoryId);
        ImGui.Text("研究阶段");
        ImGui.ProgressBar(cap == 0 ? 0 : (float)r.Stage / cap, new Vector2(-1, 0), $"{r.Stage} / {cap}");
        DrawXp(_ctx, job);
    }
}
