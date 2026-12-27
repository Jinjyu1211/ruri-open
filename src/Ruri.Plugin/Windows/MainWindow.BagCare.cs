using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Inventory;
using Ruri.ProgressionRuns;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 整理 page: 精选 and 分解 cards.
public sealed partial class MainWindow
{
    private string _bagCareInput = string.Empty;

    private void DrawBagCareCards(bool running, ProgressionHub? hub)
    {
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawReductionCard(running, hub);
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawDesynthCard(running, hub);
    }

    /// <summary>Item list editor (add by id or name, remove by click).</summary>
    private void ItemListEditor(string id, string label, List<uint> list)
    {
        LuminWidgets.Caption($"{label}：" + (list.Count == 0 ? "（空）" : string.Empty));
        for (var i = 0; i < list.Count; i++)
        {
            if (i > 0)
                LuminWidgets.SameLineIfFits(LuminTheme.S(140));
            var name = _itemCatalog.Find(list[i])?.Name ?? list[i].ToString();
            if (LuminButtons.Button($"{id}-del{i}", name, FontAwesomeIcon.Times, LuminButtonKind.Ghost, height: LuminTheme.SmallButtonHeight,
                    tooltip: "点一下移除。"))
            {
                list.RemoveAt(i);
                _host.SaveConfiguration();
                break;
            }
        }

        ImGui.SetNextItemWidth(LuminTheme.S(200));
        ImGui.InputText($"##{id}-input", ref _bagCareInput, 64);
        ImGui.SameLine(0, LuminTheme.S(6));
        if (LuminButtons.Button($"{id}-add", "加入", FontAwesomeIcon.Plus, height: LuminTheme.SmallButtonHeight, tooltip: "输入物品 ID 或名称。"))
        {
            var entry = _itemCatalog.Search(_bagCareInput.Trim(), 1).FirstOrDefault();
            if (entry is not null && !list.Contains(entry.ItemId))
            {
                list.Add(entry.ItemId);
                _host.SaveConfiguration();
                _bagCareInput = string.Empty;
            }
        }
    }

    private void DrawReductionCard(bool running, ProgressionHub? hub)
    {
        using var card = LuminLayout.Card("inv-reduce");
        LuminLayout.CardTitle("精选", FontAwesomeIcon.Gem, "任务新得到的和点名的收藏品逐个精选");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("只精选最近任务新得到的收藏品；原来就有的要加进「也精选」才会动。一个一个精选，每个都核对格子真的变了才做下一个。");
        using (LuminScope.Disabled(running))
        {
            ItemListEditor("reduce-select", "也精选（原来就有的）", _configuration.ReductionSelectedItems);
            ItemListEditor("reduce-keep", "不精选", _configuration.ReductionKeepItems);
        }

        var preview = hub?.LastReductionPreview ?? [];
        if (preview.Count > 0)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.Caption(string.Join("、", preview.GroupBy(static p => (p.Item.Name, p.Skip))
                .Select(static g => $"{g.Key.Name}×{g.Count()}{(g.Key.Skip is null ? string.Empty : $"（{g.Key.Skip}）")}")));
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        if (LuminButtons.Button("reduce-preview", "看看能精选什么", FontAwesomeIcon.Search, LuminButtonKind.Secondary, enabled: !running && hub is not null))
            TryStartProgression("精选预览", (h, ct) => h.PreviewReductionAsync(_configuration.ReductionKeepItems.ToArray(), _configuration.ReductionSelectedItems.ToArray(), ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("reduce-start", "开始精选", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && hub is not null))
            TryStartProgression("精选", (h, ct) => h.RunReductionAsync(_configuration.ReductionKeepItems.ToArray(), _configuration.ReductionSelectedItems.ToArray(), ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        DrawProgressionRunBar("reduce", "精选预览", "精选");
    }

    private void DrawDesynthCard(bool running, ProgressionHub? hub)
    {
        using var card = LuminLayout.Card("inv-desynth");
        LuminLayout.CardTitle("分解", FontAwesomeIcon.Recycle, "按名单或品级分解装备（不可撤销，先预览）");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("只分解名单里的物品，或者打开「品级上限」后最近任务新得到的 NQ 装备。永远不分：身上穿的、套装里的、收藏品、独特/不可交易、能放进收藏柜的、"
                             + "有魔晶石或部队徽章的；游戏要求勾警告时直接跳过。");
        using (LuminScope.Disabled(running))
        {
            ItemListEditor("desynth-white", "分解名单", _configuration.DesynthWhitelist);
            SliderSetting("品级上限", "也分解品级不超过这个、最近任务新得到的 NQ 装备（0 = 只按名单）。", "##desynthIlvl",
                () => _configuration.DesynthMaxItemLevel, v => _configuration.DesynthMaxItemLevel = v, 0, 800, "%d");
            SliderSetting("等级差", "分解等级比物品品级低超过这么多就不分（产物少、成功率低）。", "##desynthGap",
                () => _configuration.DesynthMaxLevelGap, v => _configuration.DesynthMaxLevelGap = v, 0, 800, "%d");
            SliderSetting("最少空格", "背包空格少于这个数就停。", "##desynthSlots",
                () => _configuration.DesynthMinFreeSlots, v => _configuration.DesynthMinFreeSlots = v, 1, 60, "%d 格");
            SwitchSetting("也分解 HQ", "默认不分 HQ。", () => _configuration.DesynthAllowHq, v => _configuration.DesynthAllowHq = v);
        }

        var preview = hub?.LastDesynthPreview ?? [];
        if (preview.Count > 0)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.StatTiles("desynth-stats",
            [
                new LuminStat("会分解", preview.Count(static p => p.Skip is null).ToString(), LuminTone.Info,
                    string.Join("\n", preview.Where(static p => p.Skip is null).Take(40).Select(static p => $"{p.Item.Name} iL{p.Item.ItemLevel}"))),
                new LuminStat("跳过", preview.Count(static p => p.Skip is not null).ToString(), LuminTone.Neutral,
                    string.Join("\n", preview.Where(static p => p.Skip is not null).Take(40).Select(static p => $"{p.Item.Name}：{p.Skip}"))),
            ]);
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        if (LuminButtons.Button("desynth-preview", "预览", FontAwesomeIcon.Search, LuminButtonKind.Secondary, enabled: !running && hub is not null))
            TryStartProgression("分解预览", (h, ct) => h.PreviewDesynthAsync(BagCareSettings.Desynth(_configuration), ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("desynth-start", "开始分解", FontAwesomeIcon.Play, LuminButtonKind.Warning,
                enabled: !running && hub is not null && preview.Any(static p => p.Skip is null),
                tooltip: "先点「预览」确认列表。"))
            TryStartProgression("分解", (h, ct) => h.RunDesynthAsync(BagCareSettings.Desynth(_configuration), ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        DrawProgressionRunBar("desynth", "分解预览", "分解");
    }
}

// 票据 page: 天穹同庆 card.
public sealed partial class MainWindow
{
    private void DrawFeteCard(bool running, ProgressionHub? hub)
    {
        LuminLayout.Gap(LuminTheme.SpaceS);
        using var card = LuminLayout.Card("fete");
        LuminLayout.CardTitle("天穹同庆（测试）", FontAwesomeIcon.Gift, "天穹街庆典：组装玩偶、剃牦牛毛、收集玩偶、分发礼物");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("去天穹街等庆典 FATE 开场，按对象 ID 交互、搬运、交付；全程不换职业（结束时必须还是能工巧匠/大地使者才有奖励）。"
                             + "「一起享受庆典吧」（表情）这一版只记录吉祥物的动作，不参加。还没在游戏里验证，第一次请在旁边看着。");
        using (LuminScope.Disabled(running))
        {
            var width = LuminLayout.FormRow("职业", SettingsLabelWidth);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            if (JobCombo("##feteJob", _configuration.FeteJobId, LevelingJobChoices, out var job))
            {
                _configuration.FeteJobId = job;
                _host.SaveConfiguration();
            }

            SliderSetting("最多", "等开场加玩的总时间。", "##feteMinutes",
                () => _configuration.FeteMinutes, v => _configuration.FeteMinutes = v, 5, 240, "%d 分钟");
        }

        if (hub is { FeteStatus.Length: > 0 })
            LuminWidgets.Caption(hub.FeteStatus);
        LuminLayout.Gap(LuminTheme.SpaceS);
        if (LuminButtons.Button("fete-start", "去天穹街参加", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && hub is not null))
            TryStartProgression("天穹同庆", (h, ct) => h.RunFeteAsync(new ProgressionHub.FeteRequest(_configuration.FeteJobId, _configuration.FeteMinutes, 1), ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        DrawProgressionRunBar("fete", "天穹同庆");
    }
}
