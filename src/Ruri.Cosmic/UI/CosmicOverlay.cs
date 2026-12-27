using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Runtime;

namespace Ruri.Cosmic.UI;

/// <summary>Compact overlay: controls, current mission, weather/timed missions, scores and research.</summary>
public sealed class CosmicOverlay : Window
{
    private readonly CosmicUiContext _ctx;

    public CosmicOverlay(CosmicUiContext ctx)
        : base("琉璃宇宙探索覆盖层##RuriCosmicOverlay", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoCollapse)
    {
        _ctx = ctx;
        RespectCloseHotkey = false;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(260, 80), MaximumSize = new Vector2(900, 900) };
    }

    private CosmicEngine Engine => _ctx.Engine;
    private OverlaySettings O => _ctx.Config.Overlay;

    private IDisposable? _style;

    public override void PostDraw() => CosmicUiContext.EndWindowStyle(ref _style);

    public override void PreDraw()
    {
        _style = _ctx.BeginWindowStyle();
        Flags = O.AutoSize
            ? ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize
            : ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoCollapse;
    }

    public override void Draw()
    {
        DrawControls();
        if (_ctx.RedAlertText?.Invoke() is { } alert)
            ImGui.TextColored(CosmicUiContext.Red, alert);
        ImGui.Separator();
        DrawWeatherAndTimed();
        DrawScores();
        DrawResearch();
    }

    private void DrawControls()
    {
        if (ImGui.Button(O.GearIcon ? "⚙" : "主页"))
            _ctx.OpenMainPage?.Invoke("missions");
        CosmicUiContext.Tooltip("打开主窗口");
        ImGui.SameLine();
        if (ImGui.Button("模式"))
            ImGui.OpenPopup("##ovmode");
        if (ImGui.BeginPopup("##ovmode"))
        {
            foreach (var m in Enum.GetValues<RunMode>())
            {
                if (ImGui.RadioButton(CosmicEngine.ModeName(m), _ctx.Config.Mode == m))
                {
                    _ctx.Config.Mode = m;
                    _ctx.Save();
                }
            }

            ImGui.EndPopup();
        }

        var moon = MoonRegistry.ByTerritory(Engine.Game.TerritoryId);
        if (moon is { HasCosmodrome: true })
        {
            ImGui.SameLine();
            var droning = Engine.DroneSearchOnly && Engine.IsRunning;
            ImGui.PushStyleColor(ImGuiCol.Button, droning ? new Vector4(0.2f, 0.6f, 0.3f, 1) : ImGui.GetStyle().Colors[(int)ImGuiCol.Button]);
            if (ImGui.Button("无人机"))
            {
                if (droning) Engine.Stop("手动停止。"); else Engine.Start(droneSearchOnly: true);
            }

            ImGui.PopStyleColor();
        }

        ImGui.SameLine();
        ImGui.Text($"{CosmicEngine.ModeName(Engine.EffectiveMode)} - {Engine.StatusText}");

        if (Engine.IsRunning)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.2f, 0.6f, 0.3f, 1));
            if (ImGui.Button("停止"))
                Engine.Stop("手动停止。");
            ImGui.PopStyleColor();
        }
        else if (ImGui.Button("开始"))
        {
            Engine.Start();
        }

        ImGui.SameLine();
        ImGui.PushStyleColor(ImGuiCol.Button, Engine.StopAfterCurrent ? new Vector4(0.85f, 0.5f, 0.1f, 1) : ImGui.GetStyle().Colors[(int)ImGuiCol.Button]);
        if (ImGui.Button("完成后停"))
            Engine.StopAfterCurrent = !Engine.StopAfterCurrent;
        ImGui.PopStyleColor();
        CosmicUiContext.Tooltip(Engine.StopAfterCurrent ? "完成当前任务后停止：开" : "完成当前任务后停止：关");
        ImGui.SameLine();
        if (Engine.CurrentMission is { } cur)
        {
            var text = $"[{cur.Id}] {cur.Name}";
            ImGui.Text(text.Length > 35 ? text[..35] + "…" : text);
        }
        else if (Engine.DroneSearchOnly && moon != null)
        {
            ImGui.Text($"能源包：{Engine.Game.ItemCount(moon.DroneBoxItemId)}");
        }
        else
        {
            ImGui.TextDisabled("无任务");
        }
    }

    private IEnumerable<MoonInfo> Moons()
    {
        var f = _ctx.Config.Ui.MoonFilter;
        return MoonRegistry.All.Where(m => f.Count == 0 || f.Contains(m.TerritoryId));
    }

    /// <summary>Timed-mission sets for one planet, valid for one ET hour under the current job filter.</summary>
    private sealed class TimedCache
    {
        public int Hour = -1;
        public MissionInfo[] Now = [];
        public MissionInfo[]? Next;
        public int NextAhead;
        public int NextHour;
    }

    private readonly Dictionary<uint, TimedCache> _timed = [];
    private readonly Dictionary<(IReadOnlyList<MissionInfo>, uint), MissionInfo[]> _tokenMissions = [];
    private readonly Dictionary<uint, Lumina.Excel.Sheets.Weather?> _weatherRows = [];
    private MissionCatalog? _filterCatalog;
    private bool _filterOnlyCurrent;
    private byte _filterJob;
    private byte[] _filterJobs = [];

    /// <summary>Drops the filter-dependent caches when the catalog, job or job filter changed.</summary>
    private void ValidateFilterCaches()
    {
        var o = O;
        var job = o.OnlyCurrentJob ? Engine.Game.JobId : (byte)0;
        if (ReferenceEquals(_filterCatalog, Engine.Catalog) && _filterOnlyCurrent == o.OnlyCurrentJob && _filterJob == job && SameJobs(o.JobFilter))
            return;
        _filterCatalog = Engine.Catalog;
        _filterOnlyCurrent = o.OnlyCurrentJob;
        _filterJob = job;
        _filterJobs = o.JobFilter.ToArray();
        _timed.Clear();
        _tokenMissions.Clear();
    }

    private bool SameJobs(List<byte> jobs)
    {
        if (jobs.Count != _filterJobs.Length)
            return false;
        for (var i = 0; i < jobs.Count; i++)
            if (jobs[i] != _filterJobs[i])
                return false;
        return true;
    }

    private bool JobOk(MissionInfo m)
    {
        if (_filterOnlyCurrent)
            return m.InvolvesJob(_filterJob);
        if (_filterJobs.Length == 0)
            return true;
        foreach (var j in m.Jobs)
            if (Array.IndexOf(_filterJobs, j) >= 0)
                return true;
        return false;
    }

    private MissionInfo[] TimedAt(IReadOnlyList<MissionInfo> missions, int hour)
        => missions.Where(m => m.Has(MissionTraits.TimeBound) && JobOk(m) && CosmicRules.IsHourInWindow(hour, m.StartHour, m.EndHour)).ToArray();

    private TimedCache Timed(uint territory, IReadOnlyList<MissionInfo> missions, int hour)
    {
        if (!_timed.TryGetValue(territory, out var c))
            _timed[territory] = c = new TimedCache();
        if (c.Hour == hour)
            return c;
        c.Hour = hour;
        c.Now = TimedAt(missions, hour);
        c.Next = null;
        var currentIds = c.Now.Select(m => m.Id).ToHashSet();
        for (var ahead = 1; ahead <= 24; ahead++)
        {
            var h = (hour + ahead) % 24;
            var set = TimedAt(missions, h);
            if (set.Select(m => m.Id).ToHashSet().SetEquals(currentIds))
                continue;
            c.Next = set;
            c.NextAhead = ahead;
            c.NextHour = h;
            break;
        }

        return c;
    }

    private void DrawWeatherAndTimed()
    {
        Engine.UpdateForecast(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (!ImGui.BeginTable("##wt", 4, ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.SizingFixedFit))
            return;
        ImGui.TableSetupColumn("星球");
        ImGui.TableSetupColumn("类");
        ImGui.TableSetupColumn("当前");
        ImGui.TableSetupColumn("之后");
        var now = DateTimeOffset.UtcNow;
        var es = EorzeaClock.EorzeaSeconds(now);
        var hour = EorzeaClock.Hour(es);
        ValidateFilterCaches();
        foreach (var moon in Moons())
        {
            var missions = Engine.Catalog.OnTerritory(moon.TerritoryId);
            // Weather row (forecast only for the planet the player is on).
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Text(moon.ChineseName.Replace("行星", string.Empty));
            ImGui.TableNextColumn();
            ImGui.Text("天气");
            if (moon.TerritoryId == Engine.Game.TerritoryId && Engine.Forecast.Entries.Count > 0)
            {
                ImGui.TableNextColumn();
                DrawWeatherIcon(Engine.Forecast.Entries[0], missions, now);
                ImGui.TableNextColumn();
                foreach (var e in Engine.Forecast.Entries.Skip(1).Take(5))
                {
                    DrawWeatherIcon(e, missions, now);
                    ImGui.SameLine();
                }

                ImGui.NewLine();
            }
            else
            {
                ImGui.TableNextColumn();
                ImGui.TextDisabled("-");
                ImGui.TableNextColumn();
            }

            // Timed row.
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TableNextColumn();
            ImGui.Text("限时");
            ImGui.TableNextColumn();
            var timed = Timed(moon.TerritoryId, missions, hour);
            DrawTimedJobs(timed.Now, m => $"剩余 {TimeSpan.FromSeconds(EorzeaClock.SecondsLeftInWindow(es, m.StartHour, m.EndHour)):mm\\:ss}");
            ImGui.TableNextColumn();
            if (timed.Next is { } set)
            {
                var h = timed.NextHour;
                var ahead = timed.NextAhead;
                var wait = EorzeaClock.SecondsUntilHour(es, h);
                DrawTimedJobs(set, _ => ahead == 1 ? $"{TimeSpan.FromSeconds(wait):mm\\:ss} 后开始" : $"约 {wait / 3600:0.0} 小时后（ET {h:00}:00）");
            }
        }

        ImGui.EndTable();
    }

    private void DrawWeatherIcon(ForecastEntry e, IReadOnlyList<MissionInfo> missions, DateTimeOffset now)
    {
        if (!_weatherRows.TryGetValue(e.WeatherId, out var weather))
            _weatherRows[e.WeatherId] = weather = _ctx.Data.GetExcelSheet<Lumina.Excel.Sheets.Weather>().GetRowOrDefault(e.WeatherId);
        var icon = (uint)(weather?.Icon ?? 0);
        var start = ImGui.GetCursorScreenPos();
        var hovered = _ctx.Icon(icon, ImGui.GetTextLineHeight() * 1.3f);
        if (_tokenMissions.Count > 256)
            _tokenMissions.Clear();
        if (!_tokenMissions.TryGetValue((missions, e.WeatherId), out var tokenMissions))
            _tokenMissions[(missions, e.WeatherId)] = tokenMissions =
                missions.Where(m => m.Has(MissionTraits.WeatherBound) && m.WeatherId == e.WeatherId && m.Rank >= 6 && m.TokenCount > 0 && JobOk(m)).ToArray();
        if (O.HighlightTokenWeather && tokenMissions.Length > 0)
        {
            var size = ImGui.GetTextLineHeight() * 1.3f;
            ImGui.GetWindowDrawList().AddCircle(start + new Vector2(size / 2), size / 2 + 1, ImGui.GetColorU32(CosmicUiContext.Yellow), 16, 2);
        }

        if (!hovered)
            return;
        ImGui.BeginTooltip();
        var startsIn = e.StartUnixSeconds - now.ToUnixTimeSeconds();
        ImGui.Text($"{weather?.Name.ExtractText()}{(startsIn > 0 ? $"（{TimeSpan.FromSeconds(startsIn):mm\\:ss} 后）" : "（当前）")}");
        foreach (var m in tokenMissions)
            ImGui.TextColored(CosmicUiContext.Yellow, $"[{m.Id}] {m.Name} ({m.TokenCount})");
        if (O.WeatherHoverEnabledMissions)
            foreach (var m in missions.Where(m => m.WeatherId == e.WeatherId && _ctx.Config.IsEnabled(m.Id)))
                ImGui.Text($"已启用：[{m.Id}] {m.Name}");
        ImGui.EndTooltip();
    }

    private void DrawTimedJobs(IReadOnlyList<MissionInfo> set, Func<MissionInfo, string> tip)
    {
        if (set.Count == 0)
        {
            ImGui.TextDisabled("-");
            return;
        }

        foreach (var m in set)
        {
            if (_ctx.Icon(CosmicUiContext.JobIcon(m.FirstJob), ImGui.GetTextLineHeight()))
                ImGui.SetTooltip($"[{m.Id}] {m.Name}\n{tip(m)}");
            ImGui.SameLine(0, 2);
        }

        ImGui.NewLine();
    }

    private void DrawScores()
    {
        var g = Engine.Game;
        if (O.ShowClassScore)
        {
            var jobs = Engine.CurrentMission?.Jobs ?? (CosmicJobs.IsCosmicJob(g.JobId) ? [g.JobId] : []);
            foreach (var j in jobs)
                ImGui.Text($"{CosmicJobs.Name(j)} 职业积分：{g.ClassScore(j) ?? 0:N0} / 500,000");
        }

        if (O.ShowTotalScore)
        {
            var scores = Enumerable.Range(CosmicJobs.Carpenter, CosmicJobs.Count).Select(j => g.ClassScore((byte)j) ?? 0).ToArray();
            var full = scores.Count(s => s >= 500000);
            var text = full == CosmicJobs.Count
                ? $"总积分：{scores.Sum():N0}"
                : $"总积分：{scores.Sum(s => Math.Min(s, 500000)):N0} / 5,500,000 [{full}/11]";
            ImGui.Text(text);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(string.Join("\n", scores.Select((s, i) => $"{CosmicJobs.ChineseNames[i]}: {s:N0}")));
        }

        if (O.ShowMastery && CosmicJobs.IsCosmicJob(g.JobId))
            ImGui.Text($"熟练度：{_ctx.Mastery(g.JobId) ?? 0:N0} / 500,000");
    }

    private void DrawResearch()
    {
        if (!O.ShowXp)
            return;
        var job = Engine.Game.JobId;
        var r = _ctx.Research(job);
        if (O.HideXpWhenFull && r.IsKnown && r.Types.All(t => t.Current >= t.Needed))
            return;
        ImGui.SetNextItemOpen(O.ResearchExpanded, ImGuiCond.Always);
        var open = ImGui.CollapsingHeader("研究工具经验");
        if (open != O.ResearchExpanded)
        {
            O.ResearchExpanded = open;
            _ctx.Save();
        }

        if (!open)
            return;
        var s = _ctx.Config.Stop;
        var on = s.ResearchStage;
        if (ImGui.Checkbox("研究阶段达到停止", ref on))
        {
            s.ResearchStage = on;
            _ctx.Save();
        }

        ImGui.SameLine();
        var stage = s.ResearchStageTarget;
        ImGui.SetNextItemWidth(120);
        if (ImGui.SliderInt("##ovstage", ref stage, 1, 20))
        {
            s.ResearchStageTarget = stage;
            _ctx.Save();
        }

        CosmicMainWindow.DrawXp(_ctx, job);
    }
}
