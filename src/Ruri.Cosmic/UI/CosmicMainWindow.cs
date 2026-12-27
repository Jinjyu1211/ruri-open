using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;
using Ruri.Cosmic.Runtime;

namespace Ruri.Cosmic.UI;

/// <summary>Cosmic exploration main window: sidebar navigation + content pages.</summary>
public sealed partial class CosmicMainWindow : Window
{
    private readonly CosmicUiContext _ctx;

    private static readonly (string Group, (string Key, string Label)[] Pages)[] Groups =
    [
        ("宇宙助手", [("missions", "任务设置"), ("agenda", "议程"), ("log", "探索日志")]),
        ("Hub 活动", [("shop", "信用点购物"), ("lottery", "抽奖设置"), ("drone", "无人机"), ("tokens", "坐骑代币")]),
        ("设置", [("stop", "停止条件"), ("gather", "采集配置"), ("priority", "任务优先级"), ("travel", "移动与寻路"), ("character", "角色设置"), ("misc", "杂项设置")]),
        ("帮助", [("deps", "依赖插件"), ("logs", "插件日志")]),
    ];

    public CosmicMainWindow(CosmicUiContext ctx)
        : base("琉璃宇宙探索##RuriCosmicMain", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        _ctx = ctx;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(640, 520), MaximumSize = new Vector2(float.MaxValue) };
        Size = new Vector2(1100, 720);
        SizeCondition = ImGuiCond.FirstUseEver;
        AllowPinning = true;
        AllowClickthrough = true;
    }

    private CosmicConfiguration Cfg => _ctx.Config;
    private CosmicEngine Engine => _ctx.Engine;

    private IDisposable? _style;

    public override void PreDraw() => _style = _ctx.BeginWindowStyle();

    public override void PostDraw() => CosmicUiContext.EndWindowStyle(ref _style);

    public void OpenPage(string page)
    {
        Cfg.Ui.Page = page;
        IsOpen = true;
        BringToFront();
    }

    public override void Draw()
    {
        var avail = ImGui.GetContentRegionAvail();
        var scale = ImGui.GetIO().FontGlobalScale;
        var sidebar = Math.Min(220 * scale, Math.Max(140, avail.X * 0.35f));
        if (avail.X - sidebar < 280)
            sidebar = Math.Max(140, avail.X - 280);

        if (ImGui.BeginChild("##sidebar", new Vector2(sidebar, 0), true))
            DrawSidebar();
        ImGui.EndChild();
        ImGui.SameLine();
        if (ImGui.BeginChild("##content", Vector2.Zero, true))
            DrawPage();
        ImGui.EndChild();
    }

    private void DrawSidebar()
    {
        ImGui.TextColored(CosmicUiContext.Yellow, "琉璃宇宙探索");
        ImGui.TextDisabled(Engine.IsRunning ? $"{CosmicEngine.ModeName(Engine.SelectionMode)} · {Engine.StatusText}" : "空闲");
        ImGui.Separator();

        foreach (var (group, pages) in Groups)
        {
            if (group == "设置")
            {
                DrawMoonFilter();
                DrawJobFilter();
            }

            var open = !Cfg.Ui.CollapsedGroups.Contains(group);
            ImGui.SetNextItemOpen(open, ImGuiCond.Always);
            if (ImGui.CollapsingHeader(group))
            {
                if (!open)
                {
                    Cfg.Ui.CollapsedGroups.Remove(group);
                    _ctx.Save();
                }

                foreach (var (key, label) in pages)
                {
                    if (key == "drone" && !DroneVisible())
                        continue;
                    if (ImGui.Selectable(label, Cfg.Ui.Page == key))
                    {
                        Cfg.Ui.Page = key;
                        _ctx.Save();
                    }
                }
            }
            else if (open)
            {
                Cfg.Ui.CollapsedGroups.Add(group);
                _ctx.Save();
            }
        }

        if (ImGui.CollapsingHeader("当前工具经验"))
            DrawXpTable(Engine.Game.JobId);
        ImGui.Spacing();
        if (ImGui.Button("刷新职业信息", new Vector2(-1, 0)))
            Engine.RefreshAllCompletion();
    }

    private bool DroneVisible()
    {
        var t = Engine.Game.TerritoryId;
        return !MoonRegistry.IsCosmicTerritory(t) || MoonRegistry.ByTerritory(t)?.HasCosmodrome == true;
    }

    private void DrawMoonFilter()
    {
        if (!ImGui.CollapsingHeader("星球选择"))
            return;
        var auto = Cfg.Ui.MoonAuto;
        if (ImGui.Checkbox("自动选择##moonauto", ref auto))
        {
            Cfg.Ui.MoonAuto = auto;
            _ctx.Save();
        }

        CosmicUiContext.HelpMarker("筛选任务列表和覆盖层显示的星球；自动选择时只显示当前所在星球。");
        if (Cfg.Ui.MoonAuto && MoonRegistry.IsCosmicTerritory(Engine.Game.TerritoryId))
        {
            Cfg.Ui.MoonFilter.Clear();
            Cfg.Ui.MoonFilter.Add((ushort)Engine.Game.TerritoryId);
        }

        foreach (var moon in MoonRegistry.All)
        {
            var on = Cfg.Ui.MoonFilter.Count == 0 || Cfg.Ui.MoonFilter.Contains(moon.TerritoryId);
            if (ImGui.Checkbox(moon.ChineseName, ref on))
            {
                Cfg.Ui.MoonAuto = false;
                if (Cfg.Ui.MoonFilter.Count == 0)
                    foreach (var m in MoonRegistry.All)
                        Cfg.Ui.MoonFilter.Add(m.TerritoryId);
                if (on)
                    Cfg.Ui.MoonFilter.Add(moon.TerritoryId);
                else
                    Cfg.Ui.MoonFilter.Remove(moon.TerritoryId);
                _ctx.Save();
            }
        }
    }

    private void DrawJobFilter()
    {
        if (!ImGui.CollapsingHeader("职业选择"))
            return;
        var auto = Cfg.Ui.JobAuto;
        if (ImGui.Checkbox("自动选择职业", ref auto))
        {
            Cfg.Ui.JobAuto = auto;
            _ctx.Save();
        }

        var current = Engine.Game.JobId;
        if (Cfg.Ui.JobAuto && CosmicJobs.IsCosmicJob(current))
        {
            Cfg.Ui.JobFilter.Clear();
            Cfg.Ui.JobFilter.Add(current);
        }

        var i = 0;
        for (byte job = CosmicJobs.Carpenter; job <= CosmicJobs.Fisher; job++)
        {
            var on = Cfg.Ui.JobFilter.Count == 0 || Cfg.Ui.JobFilter.Contains(job);
            if (_ctx.IconButton($"##job{job}", CosmicUiContext.JobIcon(job), 28, !on))
            {
                Cfg.Ui.JobAuto = false;
                if (Cfg.Ui.JobFilter.Count == 0)
                    for (byte j = CosmicJobs.Carpenter; j <= CosmicJobs.Fisher; j++)
                        Cfg.Ui.JobFilter.Add(j);
                if (!Cfg.Ui.JobFilter.Remove(job))
                    Cfg.Ui.JobFilter.Add(job);
                _ctx.Save();
            }

            CosmicUiContext.Tooltip(CosmicJobs.Name(job));
            if (++i % 4 != 0)
                ImGui.SameLine();
        }

        ImGui.NewLine();
    }

    private void DrawPage()
    {
        switch (Cfg.Ui.Page)
        {
            case "missions": DrawMissionsPage(); break;
            case "agenda": DrawAgendaPage(); break;
            case "log": DrawExplorationLog(); break;
            case "shop": DrawShopPage(); break;
            case "lottery": DrawLotteryPage(); break;
            case "drone": DrawDronePage(); break;
            case "tokens": DrawTokensPage(); break;
            case "stop": DrawStopPage(); break;
            case "gather": DrawGatherPage(); break;
            case "priority": DrawPriorityPage(); break;
            case "travel": DrawTravelPage(); break;
            case "character": DrawCharacterPage(); break;
            case "misc": DrawMiscPage(); break;
            case "deps": DrawDependencies(); break;
            case "logs": DrawLogs(); break;
            default: DrawMissionsPage(); break;
        }
    }

    // ---------------------------------------------------------------- shared widgets

    /// <summary>XP table: stage line, then one bar per research type (hover shows current/needed/max).</summary>
    public void DrawXpTable(byte job) => DrawXp(_ctx, job);

    public static void DrawXp(CosmicUiContext ctx, byte job)
    {
        if (!CosmicJobs.IsCosmicJob(job))
        {
            ImGui.TextDisabled("当前不是生产/采集职业。");
            return;
        }

        var r = ctx.Research(job);
        if (!r.IsKnown)
        {
            ImGui.TextDisabled("研究进度暂不可读。");
            return;
        }

        ImGui.Text($"研究阶段 {r.Stage} / {r.NextStage}{(r.IsMaxed ? " [MAX]" : string.Empty)}");
        foreach (var t in r.Types)
            XpBar(t, r.AtCap);
    }

    public static void XpBar(ResearchXp t, bool atCap)
    {
        var width = ImGui.GetContentRegionAvail().X;
        var pos = ImGui.GetCursorScreenPos();
        var height = ImGui.GetTextLineHeight() + 2;
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(pos, pos + new Vector2(width, height), ImGui.GetColorU32(new Vector4(0.15f, 0.15f, 0.15f, 1f)), 3);
        var gold = ImGui.GetColorU32(CosmicUiContext.Gold);
        var blue = ImGui.GetColorU32(new Vector4(0.25f, 0.55f, 0.95f, 1f));
        var green = ImGui.GetColorU32(new Vector4(0.35f, 0.9f, 0.55f, 1f));
        string label;
        if (atCap || t.Needed == 0)
        {
            var frac = t.Max > 0 ? Math.Clamp((float)t.Current / t.Max, 0, 1) : 0;
            if (width * frac >= 1f)
                draw.AddRectFilled(pos, pos + new Vector2(width * frac, height), gold, 3);
            label = $"{CosmicUiContext.ResearchTypeName(t.Type)}: {t.Current} / {t.Max}";
        }
        else if (t.Current <= t.Needed)
        {
            var frac = Math.Clamp((float)t.Current / t.Needed, 0, 1);
            if (t.Needed == t.Max && t.Current >= t.Max)
                draw.AddRectFilled(pos, pos + new Vector2(width, height), gold, 3);
            else if (width * frac >= 1f)
                // A zero-width multi-colour rect (a type with 0 data, e.g. VII right after stage
                // 18) crashed the client while the overlay was up (2026-11-23, four crashes).
                draw.AddRectFilledMultiColor(pos, pos + new Vector2(width * frac, height), blue, green, green, blue);
            label = $"{CosmicUiContext.ResearchTypeName(t.Type)}: {t.Current} / {t.Needed}";
        }
        else
        {
            draw.AddRectFilledMultiColor(pos, pos + new Vector2(width, height), blue, green, green, blue);
            var over = t.Max > t.Needed ? Math.Clamp((float)(t.Current - t.Needed) / (t.Max - t.Needed), 0, 1) : 1;
            if (width * over >= 1f)
                draw.AddRectFilled(pos, pos + new Vector2(width * over, height), gold, 3);
            label = $"{CosmicUiContext.ResearchTypeName(t.Type)}: {t.Current} / {t.Needed}";
        }

        draw.AddText(pos + new Vector2(4, 1), ImGui.GetColorU32(Vector4.One), label);
        ImGui.Dummy(new Vector2(width, height));
        CosmicUiContext.Tooltip($"当前 {t.Current} / 所需 {t.Needed} / 上限 {t.Max}");
    }
}
