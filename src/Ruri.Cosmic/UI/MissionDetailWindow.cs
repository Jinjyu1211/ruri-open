using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;

namespace Ruri.Cosmic.UI;

/// <summary>Mission details: rewards, thresholds, areas, attributes, craft settings and completion stats.</summary>
public sealed class MissionDetailWindow : Window
{
    private readonly CosmicUiContext _ctx;
    private readonly CosmicMainWindow _main;
    private ushort _missionId;
    private bool _statsTab;

    public MissionDetailWindow(CosmicUiContext ctx, CosmicMainWindow main)
        : base("琉璃宇宙探索 任务详情##RuriCosmicDetail")
    {
        _ctx = ctx;
        _main = main;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(500, 500), MaximumSize = new Vector2(float.MaxValue) };
    }

    private IDisposable? _style;

    public override void PreDraw() => _style = _ctx.BeginWindowStyle();

    public override void PostDraw() => CosmicUiContext.EndWindowStyle(ref _style);

    public void Show(ushort missionId, bool statsTab = false)
    {
        _missionId = missionId;
        _statsTab = statsTab;
        IsOpen = true;
        Collapsed = false;
        BringToFront();
    }

    public override void Draw()
    {
        if (_ctx.Catalog.Get(_missionId) is not { } m)
        {
            ImGui.TextDisabled("未选择任务。");
            return;
        }

        ImGui.TextColored(CosmicUiContext.Yellow, $"任务: [{m.Id}] {m.Name}");
        if (!ImGui.BeginTabBar("##detailtabs"))
            return;
        if (ImGui.BeginTabItem("详情"))
        {
            DrawDetails(m);
            ImGui.EndTabItem();
        }

        if (m.HasCrafterJob && ImGui.BeginTabItem("制作详情"))
        {
            _main.DrawRecipeSettings(m, _ctx.Config.MissionOrDefault(m.Id), ImGui.GetIO().KeyShift);
            ImGui.EndTabItem();
        }

        var flags = _statsTab ? ImGuiTabItemFlags.SetSelected : ImGuiTabItemFlags.None;
        _statsTab = false;
        if (ImGui.BeginTabItem("完成统计", flags))
        {
            DrawStats(m);
            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }

    private void Row(string name, Action value)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.Text(name);
        ImGui.TableNextColumn();
        value();
    }

    private void DrawDetails(MissionInfo m)
    {
        if (!ImGui.BeginTable("##details", 2, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg))
            return;
        ImGui.TableSetupColumn("项", ImGuiTableColumnFlags.WidthFixed, 140);
        ImGui.TableSetupColumn("值", ImGuiTableColumnFlags.WidthStretch);
        var moon = MoonRegistry.ByTerritory(m.TerritoryId);
        if (m.CosmoCredits > 0)
            Row("宇宙信用点", () => ImGui.Text(m.CosmoCredits.ToString()));
        if (m.PlanetCredits > 0)
            Row("星球信用点", () => ImGui.Text($"{m.PlanetCredits}（{_ctx.ItemName(moon?.PlanetCreditItemId ?? 0)}）"));
        if (m.Dronebits > 0)
            Row("无人机晶片", () => ImGui.Text(m.Dronebits.ToString()));
        if (m.TokenCount > 0)
            Row("代币", () => ImGui.Text($"{_ctx.ItemName(m.TokenItemId)} × {m.TokenCount}"));
        if (m.Research.Count > 0)
            Row("研究经验", () =>
            {
                foreach (var r in m.Research)
                {
                    ImGui.TextColored(CosmicUiContext.ResearchColor(r.Type), $"{CosmicUiContext.ResearchTypeName(r.Type)}: {r.Amount}");
                    ImGui.SameLine();
                }

                ImGui.NewLine();
            });
        var score = _ctx.Engine.Scores.ClassScore(m.Id, _ctx.Config.LearnedScores);
        Row("职业积分", () => ImGui.Text(score > 0 ? score.ToString() : "未知（交付后自动学习）"));
        Row("职业", () => ImGui.Text(string.Join(" / ", m.Jobs.Select(CosmicJobs.Name))));
        Row("完成状态", () => ImGui.Text(_ctx.Engine.CompletionOf(m.Id) switch { CompletionState.Gold => "已金", CompletionState.Completed => "已完成", _ => "未完成" }));
        Row("门槛", () => ImGui.Text($"铜 {m.BronzeScore} / 银 {m.SilverScore} / 金 {m.GoldScore}"));
        if (m.TimeLimitSeconds > 0)
            Row("时限", () => ImGui.Text(TimeSpan.FromSeconds(m.TimeLimitSeconds).ToString(@"mm\:ss")));
        if (m.MarkerRadius > 0)
            Row(m.IsCritical ? "红警区域" : "采集区域", () =>
            {
                if (ImGui.SmallButton("在地图上标出"))
                    _ctx.Engine.Game.ShowMissionCircle(m, m.IsCritical);
                ImGui.SameLine();
                ImGui.Text($"X {m.MarkerX:0} / Z {m.MarkerZ:0}  半径 {m.MarkerRadius:0}");
            });
        if (m.TemporaryActionId != 0)
            Row("任务技能", () =>
            {
                var a = _ctx.Data.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(m.TemporaryActionId);
                ImGui.Text(a?.Name.ExtractText() ?? m.TemporaryActionId.ToString());
                CosmicUiContext.Tooltip($"可用次数 {m.TemporaryActionCharges}");
            });
        if (m.Supplies.Count > 0)
            Row("补给", () => ImGui.Text(string.Join("、", m.Supplies.Select(s => $"{_ctx.ItemName(s.ItemId)}×{s.Amount}"))));
        if (m.GatherMinimums.Count > 0 && !m.HasCrafterJob)
            Row("最低交付", () => ImGui.Text(string.Join("、", m.GatherMinimums.Select(s => $"{_ctx.ItemName(s.ItemId)}×{s.Amount}"))));
        if (m.FishVariety > 0 || m.FishQuantity > 0)
            Row("钓鱼要求", () => ImGui.Text(m.FishVariety > 0 ? $"{m.FishVariety} 种" : $"{m.FishQuantity} 条"));
        if (m.Predecessors.Length + m.Successors.Length > 0)
            Row("序列", () => ImGui.TextWrapped(string.Join(" → ", m.Chain.Select(id => id == m.Id ? $"【{id}】" : id.ToString()))));
        if (ManualTables.UnlockPrerequisites.TryGetValue(m.Id, out var req))
            Row("需先完成", () => ImGui.Text(string.Join("、", req.Select(id => $"{id}（{_ctx.Engine.CompletionOf(id)}）"))));
        if (moon != null && _ctx.Catalog.OnTerritory(m.TerritoryId).Any(x => x.Id == m.Id && ManualTables.IsLevelingCandidate(x, m.FirstJob, m.DerivedLevel)))
            Row("练级任务", () => ImGui.Text($"Lv.{m.DerivedLevel} 档"));
        Row("任务属性", () => ImGui.TextWrapped(TraitText(m.Traits)));
        ImGui.EndTable();
    }

    public static string TraitText(MissionTraits t)
    {
        var names = new List<string>();
        void Add(MissionTraits f, string n)
        {
            if ((t & f) != 0)
                names.Add(n);
        }

        Add(MissionTraits.Craft, "制作");
        Add(MissionTraits.Gather, "采集");
        Add(MissionTraits.Fish, "钓鱼");
        Add(MissionTraits.DualClass, "双职");
        Add(MissionTraits.LimitedNodes, "限定节点");
        Add(MissionTraits.Collectable, "收藏品");
        Add(MissionTraits.Reduction, "精选");
        Add(MissionTraits.ExpertRecipe, "专家配方");
        Add(MissionTraits.TimeScored, "计时计分");
        Add(MissionTraits.ChainScored, "连锁计分");
        Add(MissionTraits.BoonScored, "Boon 计分");
        Add(MissionTraits.MaxSizeScored, "最大鱼计分");
        Add(MissionTraits.VarietyScored, "鱼种要求");
        Add(MissionTraits.QuantityScored, "采 X 个计分");
        Add(MissionTraits.LimitedBait, "限定鱼饵");
        Add(MissionTraits.GreaterReachBoonChain, "扩展研究-连锁+Boon");
        Add(MissionTraits.GreaterReachBoon, "扩展研究-Boon");
        Add(MissionTraits.GreaterReachChain, "扩展研究-连锁");
        Add(MissionTraits.GreaterReachQuantity, "扩展研究-采 X 个");
        Add(MissionTraits.Critical, "红警");
        Add(MissionTraits.TimeBound, "时段要求");
        Add(MissionTraits.WeatherBound, "天气要求");
        Add(MissionTraits.Sequential, "序列前置要求");
        Add(MissionTraits.Master, "大师");
        return names.Count == 0 ? "无" : string.Join("、", names);
    }

    private void DrawStats(MissionInfo m)
    {
        var s = _ctx.Config.MissionOrDefault(m.Id).Stats;
        var reset = ImGui.GetIO().KeyShift && ImGui.GetIO().KeyCtrl;
        ImGui.BeginDisabled(!reset);
        if (ImGui.Button("重置统计（Shift+Ctrl）"))
        {
            MissionStatistics.Reset(s);
            _ctx.Save();
        }

        ImGui.EndDisabled();
        static string Fmt(double? sec) => sec is { } v ? TimeSpan.FromSeconds(v).ToString(@"mm\:ss\.ff") : "--:--.--";
        ImGui.Text($"最佳用时 {Fmt(MissionStatistics.BestSeconds(s))}   平均用时 {Fmt(MissionStatistics.AverageSeconds(s))}");
        ImGui.Text($"完成 {s.Completed} / 尝试 {s.Attempts}");
        var classScore = _ctx.Engine.Scores.ClassScore(m.Id, _ctx.Config.LearnedScores);
        if (ImGui.BeginTable("##perminute", 5, ImGuiTableFlags.Borders))
        {
            ImGui.TableSetupColumn("档位");
            ImGui.TableSetupColumn("积分/分");
            ImGui.TableSetupColumn("宇宙信用点/分");
            ImGui.TableSetupColumn("星球信用点/分");
            ImGui.TableSetupColumn("代币/分");
            ImGui.TableHeadersRow();
            foreach (var t in MissionStatistics.TiersFor(m))
            {
                var avg = t is TurnInTier.Critical or TurnInTier.Master ? MissionStatistics.AverageSeconds(s) : MissionStatistics.AverageSeconds(s, t);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextColored(CosmicUiContext.TierColor(t), CosmicUiContext.TierName(t));
                ImGui.TableNextColumn();
                ImGui.Text($"{MissionStatistics.PerMinute(classScore, t, avg):0.0}");
                ImGui.TableNextColumn();
                ImGui.Text($"{MissionStatistics.PerMinute(m.CosmoCredits, t, avg):0.0}");
                ImGui.TableNextColumn();
                ImGui.Text($"{MissionStatistics.PerMinute(m.PlanetCredits, t, avg):0.0}");
                ImGui.TableNextColumn();
                ImGui.Text($"{MissionStatistics.PerMinute(m.TokenCount, t, avg):0.00}");
            }

            ImGui.EndTable();
        }

        if (m.Predecessors.Length > 0)
        {
            var seq = MissionStatistics.SequenceGoldPerMinute(m, id => _ctx.Config.Missions.TryGetValue(id, out var x) ? x.Stats : null,
                id => _ctx.Engine.Scores.ClassScore(id, _ctx.Config.LearnedScores));
            ImGui.Text($"序列金（整条链）积分/分：{seq:0.0}");
        }

        ImGui.TextDisabled("每分钟估算假设：每次都抽到该任务、每次都达到该档位，基于平均用时。");
        if (!ImGui.BeginTabBar("##records"))
            return;
        foreach (var tier in new TurnInTier?[] { null }.Concat(s.Records.Select(r => (TurnInTier?)r.Tier).Distinct()))
        {
            if (!ImGui.BeginTabItem(tier == null ? "全部" : CosmicUiContext.TierName(tier.Value)))
                continue;
            if (ImGui.BeginTable("##rec", 2, ImGuiTableFlags.Borders | ImGuiTableFlags.ScrollY, new Vector2(0, 200)))
            {
                ImGui.TableSetupColumn("用时");
                ImGui.TableSetupColumn("档位");
                ImGui.TableHeadersRow();
                foreach (var r in s.Records.Where(r => tier == null || r.Tier == tier).Reverse())
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.Text(Fmt(r.Seconds));
                    ImGui.TableNextColumn();
                    ImGui.TextColored(CosmicUiContext.TierColor(r.Tier), CosmicUiContext.TierName(r.Tier));
                }

                ImGui.EndTable();
            }

            ImGui.EndTabItem();
        }

        ImGui.EndTabBar();
    }
}

/// <summary>Welcome window with a one-click import of ruri's recommended gathering profiles.</summary>
public sealed class CosmicInfoWindow : Window
{
    private readonly CosmicUiContext _ctx;

    public CosmicInfoWindow(CosmicUiContext ctx)
        : base("琉璃宇宙探索 信息##RuriCosmicInfo", ImGuiWindowFlags.AlwaysAutoResize)
        => _ctx = ctx;

    private IDisposable? _style;

    public override void PreDraw() => _style = _ctx.BeginWindowStyle();

    public override void PostDraw() => CosmicUiContext.EndWindowStyle(ref _style);

    public override void Draw()
    {
        ImGui.TextWrapped("在宇宙探索星球上自动接任务、制作/采集/钓鱼、交付，并处理修理、研究、购物、抽奖和无人机。寻路需要 Navex 或 vnavmesh。");
        ImGui.TextColored(CosmicUiContext.Yellow, "游戏内操作需要先在“杂项设置 → 安全”里开启 Live。");
        ImGui.Separator();
        ImGui.TextWrapped("一键导入推荐采集配置：会删除除 0 号以外的采集配置档，并把引用它们的任务改回 0 号。");
        var ok = ImGui.GetIO().KeyShift;
        ImGui.BeginDisabled(!ok);
        if (ImGui.Button("导入推荐采集配置（按住 Shift 确认）"))
        {
            var cfg = _ctx.Config;
            cfg.Gathering.Profiles.RemoveAll(p => p.Id != 0);
            foreach (var s in cfg.Missions.Values)
                s.GatherProfileId = 0;
            cfg.Gathering.Profiles.AddRange(RecommendedProfiles.Build());
            foreach (var m in _ctx.Catalog.All.Where(m => m.HasLandGatherJob))
                cfg.MissionOrDefault(m.Id).GatherProfileId = RecommendedProfiles.For(m);
            _ctx.SaveNow();
        }

        ImGui.EndDisabled();
    }
}

/// <summary>Ruri's own recommended gathering profiles (one per scoring type).</summary>
public static class RecommendedProfiles
{
    public const int Boon = 1;
    public const int Chain = 2;
    public const int Quantity = 3;
    public const int Dual = 4;

    public static IEnumerable<GatherProfile> Build()
    {
        GatherProfile Make(int id, string name, params CosmicGatherSkill[] enabled)
        {
            var p = new GatherProfile { Id = id, Name = name };
            foreach (var s in enabled)
                p.Skill(s).Enabled = true;
            p.Skill(CosmicGatherSkill.WiseToTheWorld).Enabled = true;
            return p;
        }

        yield return Make(Boon, "Boon 计分", CosmicGatherSkill.GiftII, CosmicGatherSkill.GiftI, CosmicGatherSkill.AgelessWords);
        yield return Make(Chain, "连锁计分", CosmicGatherSkill.AgelessWords);
        yield return Make(Quantity, "数量计分", CosmicGatherSkill.YieldII, CosmicGatherSkill.YieldI, CosmicGatherSkill.BountifulII, CosmicGatherSkill.AgelessWords);
        yield return Make(Dual, "双职", CosmicGatherSkill.GiftII, CosmicGatherSkill.GiftI, CosmicGatherSkill.YieldII);
    }

    public static int For(MissionInfo m)
    {
        if (m.IsDualClass) return Dual;
        if (m.Has(MissionTraits.BoonScored) || m.Has(MissionTraits.GreaterReachBoon) || m.Has(MissionTraits.GreaterReachBoonChain)) return Boon;
        if (m.Has(MissionTraits.ChainScored) || m.Has(MissionTraits.GreaterReachChain)) return Chain;
        if (m.Has(MissionTraits.QuantityScored) || m.Has(MissionTraits.GreaterReachQuantity) || m.Has(MissionTraits.LimitedNodes)) return Quantity;
        return 0;
    }
}
