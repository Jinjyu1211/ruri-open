using Dalamud.Bindings.ImGui;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.UI;

public sealed partial class CosmicMainWindow
{
    private byte _loopJob = CosmicJobs.Carpenter;
    private string _loopSearch = "";
    private int _loopFilter;

    private string LoopConditions(MissionInfo m)
    {
        if (!m.RequiresLoopCheck) return "普通";
        var parts = new List<string>();
        if (m.Has(MissionTraits.TimeBound))
            parts.Add($"限时 ET {m.StartHour:00}:00–{m.EndHour:00}:00" +
                (EorzeaClock.IsAvailable(m, EorzeaClock.Hour(DateTimeOffset.UtcNow)) ? "" : " · 未开放"));
        if (m.Has(MissionTraits.WeatherBound))
        {
            var name = _ctx.Data.GetExcelSheet<Lumina.Excel.Sheets.Weather>().GetRowOrDefault(m.WeatherId)?.Name.ExtractText();
            var current = Engine.Game.CurrentWeatherId;
            parts.Add($"天气 {name ?? m.WeatherId.ToString()}" +
                (current != 0 && current != m.WeatherId ? " · 不符" : ""));
        }
        if (m.Has(MissionTraits.Sequential)) parts.Add($"序列 · 前置 {m.PreviousMissionId}");
        if (m.IsCritical) parts.Add("红警活动");
        if (m.IsMaster) parts.Add("工具精通 · 需解锁");
        return string.Join(" / ", parts);
    }

    private void DrawMissionLoop()
    {
        var plans = Cfg.MissionLoops;
        if (plans.Count == 0)
            plans.Add(new());
        Cfg.MissionLoopIndex = Math.Clamp(Cfg.MissionLoopIndex, 0, plans.Count - 1);
        if (Engine.LoopProgress is { } progress)
        {
            if (ImGui.Button("停止循环"))
                Engine.Stop("手动停止。");
            ImGui.SameLine();
            ImGui.TextWrapped(progress);
        }
        ImGui.BeginDisabled(Engine.IsRunning);
        ImGui.SetNextItemWidth(180);
        if (ImGui.BeginCombo("##loopplan", Cfg.SelectedLoop!.Name))
        {
            for (var i = 0; i < plans.Count; i++)
                if (ImGui.Selectable($"{plans[i].Name}##plan{i}", i == Cfg.MissionLoopIndex))
                {
                    Cfg.MissionLoopIndex = i;
                    _ctx.Save();
                }
            ImGui.EndCombo();
        }
        var plan = Cfg.SelectedLoop!;
        ImGui.SameLine();
        var create = ImGui.Button("新建");
        ImGui.SameLine();
        if (ImGui.Button("复制方案") || create)
        {
            plan = create ? new() { Name = $"方案 {plans.Count + 1}" }
                : new() { Name = plan.Name + " 副本", Rounds = plan.Rounds, Entries = [.. plan.Entries] };
            Cfg.MissionLoopIndex = plans.Count;
            plans.Add(plan);
            _ctx.Save();
        }
        ImGui.SameLine();
        if (ImGui.Button("删除方案"))
            ImGui.OpenPopup("##deleteplan");
        if (ImGui.BeginPopup("##deleteplan"))
        {
            if (ImGui.Button($"确认删除 {plan.Name}？"))
            {
                plans.RemoveAt(Cfg.MissionLoopIndex);
                if (plans.Count == 0)
                    plans.Add(new());
                Cfg.MissionLoopIndex = 0;
                plan = plans[0];
                _ctx.Save();
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }
        var name = plan.Name;
        ImGui.SetNextItemWidth(180);
        if (ImGui.InputText("方案名", ref name, 64))
        {
            plan.Name = name;
            _ctx.Save();
        }
        ImGui.SameLine();
        var rounds = plan.Rounds;
        ImGui.SetNextItemWidth(110);
        if (ImGui.InputInt("轮数（0 无限）", ref rounds, 1))
        {
            plan.Rounds = Math.Max(0, rounds);
            _ctx.Save();
        }

        ImGui.Separator();
        JobCombo("##loopjob", ref _loopJob);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(150);
        ImGui.InputText("名称或 ID", ref _loopSearch, 80);
        ImGui.SameLine();
        if (ImGui.Button("添加任务"))
            ImGui.OpenPopup("##loopadd");
        if (ImGui.BeginPopup("##loopadd"))
        {
            if (ImGui.RadioButton("全部", _loopFilter == 0)) _loopFilter = 0;
            ImGui.SameLine();
            if (ImGui.RadioButton("仅普通", _loopFilter == 1)) _loopFilter = 1;
            ImGui.SameLine();
            if (ImGui.RadioButton("非常驻 / 需解锁", _loopFilter == 2)) _loopFilter = 2;
            ImGui.Separator();
            var missions = Engine.Catalog.OnTerritory(Engine.Game.TerritoryId)
                .Where(m => m.InvolvesJob(_loopJob) && (_loopFilter == 0 || m.RequiresLoopCheck == (_loopFilter == 2)))
                .Select(m => (Mission: m, Label: $"[{m.Id}] {m.Name} · {LoopConditions(m)}"))
                .Where(x => x.Label.Contains(_loopSearch.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToArray();
            foreach (var group in missions.GroupBy(x => x.Mission.RequiresLoopCheck).OrderBy(g => g.Key))
            {
                ImGui.TextColored(CosmicUiContext.Yellow, group.Key
                    ? $"非常驻 / 需解锁（{group.Count()}）· 不可接时自动跳过"
                    : $"普通任务（{group.Count()}）");
                foreach (var (m, label) in group)
                {
                    if (ImGui.Selectable(label))
                    {
                        plan.Entries.Add(new(_loopJob, m.Id, SkipUnavailable: m.RequiresLoopCheck));
                        _ctx.Save();
                    }
                }
            }
            if (missions.Length == 0)
                ImGui.TextDisabled("当前职业和筛选条件下没有匹配的任务");
            ImGui.EndPopup();
        }
        ImGui.TextWrapped("普通任务可选等待或跳过。限时、天气、序列、红警和工具精通任务不可接时强制跳过本轮剩余次数。可按条件名称搜索。");
        var ready = Engine.CanStart(RunMode.MissionLoop, out var reason);
        ImGui.BeginDisabled(!ready || Engine.RunOverrides?.Mode != null);
        if (ImGui.Button("开始循环"))
        {
            Cfg.Mode = RunMode.MissionLoop;
            _ctx.Save();
            Engine.Start();
        }
        ImGui.EndDisabled();
        if (!Engine.IsRunning && !ready)
        {
            ImGui.SameLine();
            ImGui.TextWrapped(reason);
        }

        var entries = plan.Entries;
        for (var i = 0; i < entries.Count; i++)
        {
            var item = entries[i];
            ImGui.PushID(i);
            ImGui.Separator();
            var mission = Engine.Catalog.Get(item.MissionId);
            var conditional = mission?.RequiresLoopCheck == true;
            ImGui.TextWrapped($"{i + 1}. {CosmicJobs.Name(item.Job)}   [{item.MissionId}] {mission?.Name}");
            if (conditional)
                ImGui.TextColored(CosmicUiContext.Yellow, LoopConditions(mission!));
            var count = item.Count;
            var skip = conditional || item.SkipUnavailable;
            ImGui.SetNextItemWidth(110);
            var changed = ImGui.InputInt("次数", ref count, 1);
            ImGui.SameLine();
            ImGui.BeginDisabled(conditional);
            changed |= ImGui.Checkbox("不可接时跳过", ref skip);
            ImGui.EndDisabled();
            if (changed)
            {
                entries[i] = item with { Count = Math.Max(1, count), SkipUnavailable = skip };
                _ctx.Save();
            }
            ImGui.SameLine();
            ImGui.BeginDisabled(i == 0);
            var up = ImGui.Button("上移");
            ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.BeginDisabled(i == entries.Count - 1);
            var down = ImGui.Button("下移");
            ImGui.EndDisabled();
            ImGui.SameLine();
            var remove = ImGui.Button("移除");
            ImGui.PopID();
            if (remove || up || down)
            {
                entries.RemoveAt(i);
                if (!remove)
                    entries.Insert(up ? i - 1 : i + 1, item);
                _ctx.Save();
                break;
            }
        }
        ImGui.EndDisabled();
    }
}
