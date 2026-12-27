using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Dailies;
using Ruri.Core.Progression;
using Ruri.ProgressionRuns;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 票据 page: 军队筹备 (supply / provisioning / expert delivery) and 理符 cards.
public sealed partial class MainWindow
{
    private void DrawDailiesCards(bool running, ProgressionHub? hub)
    {
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawGcSupplyCard(running, hub);
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawLeveCard(running, hub);
    }

    /// <summary>Checkbox row of jobs bound to a configuration list.</summary>
    private void DailyJobChecks(string id, string label, string help, List<uint> jobs, IEnumerable<uint> choices)
    {
        LuminLayout.FormRow(label, SettingsLabelWidth, help);
        var first = true;
        foreach (var jobId in choices)
        {
            var on = jobs.Contains(jobId);
            if (!first)
                LuminWidgets.SameLineIfFits(LuminTheme.S(72));
            first = false;
            if (ImGui.Checkbox($"{JobNames.Name(jobId)}##{id}{jobId}", ref on))
            {
                if (on && !jobs.Contains(jobId))
                    jobs.Add(jobId);
                else if (!on)
                    jobs.Remove(jobId);
                _host.SaveConfiguration();
            }
        }
    }

    private void DrawGcSupplyCard(bool running, ProgressionHub? hub)
    {
        using var card = LuminLayout.Card("gc-supply");
        LuminLayout.CardTitle("军队筹备", FontAwesomeIcon.Flag, "每天 11 个职业各一单换军票；可选专家筹备交多余装备");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("打开人事负责人的窗口读今天的单子 → 做齐（制作品按设置做 HQ）→ 回去逐个交纳。每天 05:00（日本时间）刷新。");
        using (LuminScope.Disabled(running))
        {
            DailyJobChecks("gcjob", "职业", "只做勾选职业的筹备/筹集。", _configuration.GcSupplyJobs, JobNames.All);
            SwitchSetting("制作品做 HQ", "HQ 交纳军票和经验翻倍。",
                () => _configuration.GcSupplyCraftHq, v => _configuration.GcSupplyCraftHq = v);
            SwitchSetting("顺便专家筹备", "交完每日筹备后，把背包/兵装库里多余的装备交掉换军票（不超过军衔上限）。默认关。",
                () => _configuration.GcExpertDelivery, v => _configuration.GcExpertDelivery = v);
            if (_configuration.GcExpertDelivery)
            {
                SwitchSetting("专家筹备：交 HQ", "默认不交 HQ 装备。",
                    () => _configuration.GcExpertAllowHq, v => _configuration.GcExpertAllowHq = v);
                SwitchSetting("专家筹备：交镶了魔晶石的", "默认不交。",
                    () => _configuration.GcExpertAllowMateria, v => _configuration.GcExpertAllowMateria = v);
                SwitchSetting("专家筹备：也交蓝装", "默认只交绿装；套装里和身上穿着的永远不交。",
                    () => _configuration.GcExpertMaxRarity >= 3, v => _configuration.GcExpertMaxRarity = v ? 3 : 2);
            }
        }

        var done = DailiesSettings.DoneToday(_configuration);
        if (hub?.LastGcSupply is { } snap)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.StatTiles("gc-stats",
            [
                new LuminStat("军票", $"{snap.State.Seals}/{snap.State.SealCap}", snap.State.Seals >= snap.State.SealCap ? LuminTone.Warn : LuminTone.Neutral),
                new LuminStat("筹备", $"{snap.Supply.Count(r => r.Requested > 0)} 单",
                    Tooltip: string.Join("\n", snap.Supply.Select(RowLine))),
                new LuminStat("筹集", $"{snap.Provisioning.Count(r => r.Requested > 0)} 单",
                    Tooltip: string.Join("\n", snap.Provisioning.Select(RowLine))),
                new LuminStat("专家可交", $"{snap.Expert.Count(static l => l.Skip is null)}/{snap.Expert.Count}",
                    Tooltip: string.Join("\n", snap.Expert.Take(40).Select(static l => $"{l.Item.ItemName} {l.Item.Seals}{(l.Skip is null ? string.Empty : $"（不交：{l.Skip}）")}"))),
            ]);
            LuminWidgets.Caption($"读取于 {snap.ReadAt.ToLocalTime():HH:mm}" + (done.Length > 0 ? $"；今天已交：{string.Join("、", done.Select(JobNames.Name))}" : string.Empty));
        }
        else if (done.Length > 0)
        {
            LuminWidgets.Caption($"今天已交：{string.Join("、", done.Select(JobNames.Name))}");
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        if (LuminButtons.Button("gc-read", "读取今天的单子", FontAwesomeIcon.Search, LuminButtonKind.Secondary, enabled: !running && hub is not null))
            TryStartProgression("读取军队筹备", (h, ct) => h.ReadGcSupplyAsync(DailiesSettings.ExpertRules(_configuration), ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("gc-start", "开始筹备", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && hub is not null))
            TryStartProgression("军队筹备", (h, ct) => h.RunGcSupplyAsync(DailiesSettings.GcSupply(_configuration), ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        DrawProgressionRunBar("gc", "读取军队筹备", "军队筹备");

        static string RowLine(GcSupplyRow r)
            => $"{r.ItemName} {r.Possessed}/{r.Requested} · {r.Seals} 军票{(r.Bonus ? " ★" : string.Empty)}";
    }

    private void DrawLeveCard(bool running, ProgressionHub? hub)
    {
        using var card = LuminLayout.Card("leves");
        LuminLayout.CardTitle("理符", FontAwesomeIcon.Scroll, "生产/捕鱼/采集理符：看今天的列表 → 做 → 接 → 交");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("先去发行人那里看今天有哪些理符，只从里面按限额挑经验（或金币）最高的，一起做好，再顺路接、顺路交。"
                             + "采矿/园艺理符要在下面打开。限额每天 09:00 / 21:00（日本时间）各 +3。");
        using (LuminScope.Disabled(running))
        {
            DailyJobChecks("levejob", "职业", "只做勾选职业的理符。", _configuration.LeveJobs,
                _configuration.LeveField ? JobNames.All : JobNames.Crafters.Append(18u));
            var width = LuminLayout.FormRow("目标", SettingsLabelWidth, "经验：每个限额拿最多经验（满级职业不做）；金币：扣掉材料估价后最赚的。");
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            var goal = _configuration.LeveGoal;
            if (ImGui.Combo("##leveGoal", ref goal, "练级（经验）\0赚金币\0"))
            {
                _configuration.LeveGoal = Math.Clamp(goal, 0, 1);
                _host.SaveConfiguration();
            }

            SliderSetting("保留限额", "留着不用的理符限额。", "##leveReserve",
                () => _configuration.LeveReserveAllowances, v => _configuration.LeveReserveAllowances = v, 0, 100, "%d 个");
            SliderSetting("轮数", "每轮最多接 16 个；做完一轮再看列表接下一轮。", "##leveRounds",
                () => _configuration.LeveRounds, v => _configuration.LeveRounds = v, 1, 10, "%d 轮");
            SwitchSetting("交 HQ", "制作理符交 HQ 经验和金币翻倍。",
                () => _configuration.LeveHq, v => _configuration.LeveHq = v);
            SliderSetting("每个最多花", "一个理符缺的材料最多花多少金币（按最便宜的挂单估）。0：只做不花材料钱的——钓鱼（鱼饵最多 1500 金币，不换票）、采矿/园艺，和材料包里都有的制作。", "##leveMaxSpend",
                () => _configuration.LeveMaxSpend, v => _configuration.LeveMaxSpend = v, 0, 50000, "%d 金币");
            SwitchSetting("采矿/园艺理符", "到开始点从任务日志开始，在理符采集点采集，最后回发行人那里领报酬。默认关。",
                () => _configuration.LeveField, v => _configuration.LeveField = v);
            SwitchSetting("大规模理符", "大规模理符一个要 10 个限额，默认不做。",
                () => _configuration.LeveLarge, v => _configuration.LeveLarge = v);
            SwitchSetting("停止时放弃没做完的", "停止时把这次接了没做完的理符放弃掉（限额不会退）。只放弃 ruri 接的；默认留在日志里，下次接着做。",
                () => _configuration.LeveAbandonOnStop, v => _configuration.LeveAbandonOnStop = v);
        }

        if (hub is { LastLeveAllowances: >= 0 })
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            var plan = hub.LastLevePlan;
            LuminFeedback.StatTiles("leve-stats",
            [
                new LuminStat("限额", $"{hub.LastLeveAllowances}/{LevePlanner.AllowanceCap}"),
                new LuminStat("这轮", $"{plan.Count} 个", plan.Count > 0 ? LuminTone.Info : LuminTone.Neutral,
                    string.Join("\n", plan.Select(p => $"{JobNames.Name(p.Leve.JobId)} Lv{p.Leve.Level} {p.Leve.Name}（{p.Leve.Issuer?.Name} → {p.Leve.Client?.Name}）"))),
                new LuminStat("预计经验", $"{plan.Sum(static p => p.Exp):N0}"),
                new LuminStat("预计金币", $"{plan.Sum(static p => p.Pay):N0}"),
                new LuminStat("材料约", $"{plan.Sum(static p => p.Spend?.Gil ?? 0):N0}{(plan.All(static p => p.Spend is not { Known: false }) ? string.Empty : "+")}",
                    Tooltip: "按最便宜的挂单估的材料钱；带 + 的是还有查不到价的。鱼饵算在内，传送费另算。"),
            ]);
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        if (LuminButtons.Button("leve-plan", "看看这轮做什么", FontAwesomeIcon.Search, LuminButtonKind.Secondary, enabled: !running && hub is not null))
            TryStartProgression("理符计划", (h, ct) => h.PreviewLevesAsync(DailiesSettings.Leves(_configuration), ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("leve-start", "开始理符", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && hub is not null))
            TryStartProgression("理符", (h, ct) => h.RunLevesAsync(DailiesSettings.Leves(_configuration), DailiesSettings.LeveRounds(_configuration), ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        DrawProgressionRunBar("leve", "理符计划", "理符");
    }
}
