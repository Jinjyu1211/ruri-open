using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Inventory;
using Ruri.ProgressionRuns;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 整理: retainer organize (merge / entrust / withdraw / sort), repricing, aetherial reduction, desynthesis, new items.
public sealed partial class MainWindow
{
    private string _retainerRuleInput = string.Empty;
    private int _retainerRuleKeep;
    private string _retainerWithdrawInput = string.Empty;
    private int _retainerWithdrawQuantity = 99;
    private string _retainerMessage = string.Empty;

    /// <summary>Items the workspace orders use (protected from entrust / reduction / desynthesis).</summary>
    internal IReadOnlySet<uint> WorkspaceOrderMaterials()
        => OrderMaterialCollector.Collect(_orders.Select(static order => order.ItemId), _recipeProvider);

    private void DrawInventoryPage()
    {
        var running = _host.IsOperationRunning;
        var hub = _host.Progression;
        DrawRetainerOrganizeCard(running, hub);
        DrawRepriceCard(running, hub);
        DrawBagCareCards(running, hub);
        DrawRunGainsCard(running, hub);
    }

    private void DrawRetainerOrganizeCard(bool running, ProgressionHub? hub)
    {
        var settings = _configuration.RetainerOrganize;
        using (LuminLayout.Card("inv-retainer"))
        {
            LuminLayout.CardTitle("雇员整理", FontAwesomeIcon.Users, "合并同类 → 按规则存入 → 补足背包 → 排序");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.Caption("去最近的传唤铃，只打开用得到的雇员。套装装备、工作台订单要用的材料、收藏品、独特/不可交易物品永远不存；"
                                 + "只整组搬，不拆分。其他插件正在处理雇员时会等它结束。游戏内未验证：先用不值钱的物品试一次。");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            using (LuminScope.Disabled(running))
            {
                SwitchSetting("合并同类", "背包里雇员已经有的同种物品（会叠放的）存给那个雇员；上面那些不存的照样不存。",
                    () => settings.MergeDuplicates, v => settings.MergeDuplicates = v);
                SwitchSetting("按规则存入", "下面的规则：物品或分类，背包里至少留 N 个。",
                    () => settings.EntrustByRules, v => settings.EntrustByRules = v);
                SwitchSetting("完成后排序", "用游戏的 /itemsort 给雇员背包和自己背包排序。",
                    () => settings.SortAfterwards, v => settings.SortAfterwards = v);
                SwitchSetting("不存食物/药品/暗物质", "制作消耗品留在背包。",
                    () => settings.ProtectConsumables, v => settings.ProtectConsumables = v);
                SwitchSetting("不存魔晶石", "魔晶石留在背包。",
                    () => settings.ProtectMateria, v => settings.ProtectMateria = v);

                LuminLayout.Gap(LuminTheme.SpaceXs);
                LuminWidgets.Caption("存入规则（物品规则优先于分类规则）：");
                for (var i = 0; i < settings.EntrustRules.Count; i++)
                {
                    var rule = settings.EntrustRules[i];
                    var label = rule.ItemId != 0
                        ? _itemCatalog.Find(rule.ItemId)?.Name ?? $"物品 {rule.ItemId}"
                        : hub?.CategoryName(rule.UiCategoryId) ?? $"分类 {rule.UiCategoryId}";
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted($"{(rule.ItemId != 0 ? "物品" : "分类")}：{label}　背包留 {rule.KeepInBag} 个");
                    ImGui.SameLine(0, LuminTheme.S(8));
                    if (LuminButtons.Button($"inv-rule-del{i}", "删除", FontAwesomeIcon.Trash, LuminButtonKind.Ghost, height: LuminTheme.SmallButtonHeight))
                    {
                        settings.EntrustRules.RemoveAt(i);
                        _host.SaveConfiguration();
                        break;
                    }
                }

                ImGui.SetNextItemWidth(LuminTheme.S(200));
                ImGui.InputText("##invRuleInput", ref _retainerRuleInput, 64);
                ImGui.SameLine(0, LuminTheme.S(6));
                ImGui.SetNextItemWidth(LuminTheme.S(90));
                ImGui.InputInt("留##invRuleKeep", ref _retainerRuleKeep, 0, 0);
                _retainerRuleKeep = Math.Clamp(_retainerRuleKeep, 0, 9999);
                ImGui.SameLine(0, LuminTheme.S(6));
                if (LuminButtons.Button("inv-rule-add-item", "加物品规则", FontAwesomeIcon.Plus, height: LuminTheme.SmallButtonHeight,
                        tooltip: "输入物品 ID 或名称。"))
                {
                    var entry = _itemCatalog.Search(_retainerRuleInput.Trim(), 1).FirstOrDefault();
                    if (entry is null)
                    {
                        _retainerMessage = $"找不到物品：{_retainerRuleInput}";
                    }
                    else
                    {
                        settings.EntrustRules.RemoveAll(r => r.ItemId == entry.ItemId);
                        settings.EntrustRules.Add(new RetainerEntrustRule(entry.ItemId, 0, _retainerRuleKeep));
                        _host.SaveConfiguration();
                        _retainerRuleInput = string.Empty;
                    }
                }

                ImGui.SameLine(0, LuminTheme.S(6));
                if (LuminButtons.Button("inv-rule-add-cat", "加分类规则", FontAwesomeIcon.Tags, height: LuminTheme.SmallButtonHeight,
                        tooltip: "输入 ItemUICategory 编号（例如 59 = 水晶，47–54 = 各类素材；会显示游戏里的分类名）。"))
                {
                    if (uint.TryParse(_retainerRuleInput.Trim(), out var category) && category > 0)
                    {
                        settings.EntrustRules.RemoveAll(r => r.ItemId == 0 && r.UiCategoryId == category);
                        settings.EntrustRules.Add(new RetainerEntrustRule(0, category, _retainerRuleKeep));
                        _host.SaveConfiguration();
                        _retainerRuleInput = string.Empty;
                    }
                    else
                    {
                        _retainerMessage = "分类规则要输入分类编号（数字）。";
                    }
                }

                LuminLayout.Gap(LuminTheme.SpaceXs);
                LuminWidgets.Caption("背包补足（从任意雇员取出，整组取）：");
                for (var i = 0; i < settings.WithdrawTargets.Count; i++)
                {
                    var target = settings.WithdrawTargets[i];
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextUnformatted($"{_itemCatalog.Find(target.ItemId)?.Name ?? $"物品 {target.ItemId}"}{(target.HqOnly ? "（只要 HQ）" : string.Empty)}：补到 {target.Quantity} 个");
                    ImGui.SameLine(0, LuminTheme.S(8));
                    if (LuminButtons.Button($"inv-wd-del{i}", "删除", FontAwesomeIcon.Trash, LuminButtonKind.Ghost, height: LuminTheme.SmallButtonHeight))
                    {
                        settings.WithdrawTargets.RemoveAt(i);
                        _host.SaveConfiguration();
                        break;
                    }
                }

                ImGui.SetNextItemWidth(LuminTheme.S(200));
                ImGui.InputText("##invWdInput", ref _retainerWithdrawInput, 64);
                ImGui.SameLine(0, LuminTheme.S(6));
                ImGui.SetNextItemWidth(LuminTheme.S(90));
                ImGui.InputInt("个##invWdQty", ref _retainerWithdrawQuantity, 0, 0);
                _retainerWithdrawQuantity = Math.Clamp(_retainerWithdrawQuantity, 1, 9999);
                ImGui.SameLine(0, LuminTheme.S(6));
                if (LuminButtons.Button("inv-wd-add", "加补足", FontAwesomeIcon.Plus, height: LuminTheme.SmallButtonHeight))
                {
                    var entry = _itemCatalog.Search(_retainerWithdrawInput.Trim(), 1).FirstOrDefault();
                    if (entry is null)
                    {
                        _retainerMessage = $"找不到物品：{_retainerWithdrawInput}";
                    }
                    else
                    {
                        settings.WithdrawTargets.RemoveAll(t => t.ItemId == entry.ItemId);
                        settings.WithdrawTargets.Add(new RetainerWithdrawTarget(entry.ItemId, false, _retainerWithdrawQuantity));
                        _host.SaveConfiguration();
                        _retainerWithdrawInput = string.Empty;
                    }
                }

                LuminLayout.Gap(LuminTheme.SpaceXs);
                SwitchSetting("订单前从雇员取材料", "订单开始前，把背包里缺的原材料先从雇员取出（在背包之后、购买/采集之前）；雇员里不够的照常购买/采集。",
                    () => _configuration.RetainerWithdrawBeforeOrder, v => _configuration.RetainerWithdrawBeforeOrder = v);
                SwitchSetting("取材料时也打开没记录的雇员", "从没打开过的雇员不知道有什么，打开一次记下来。",
                    () => _configuration.RetainerWithdrawVisitUncached, v => _configuration.RetainerWithdrawVisitUncached = v);
            }

            LuminLayout.Gap(LuminTheme.SpaceS);
            var available = hub?.RetainersAvailable == true;
            if (LuminButtons.Button("inv-retainer-preview", "预览", FontAwesomeIcon.Eye, enabled: !running && available,
                    disabledReason: available ? "已有任务在运行。" : "雇员功能没有加载。"))
            {
                var copy = settings;
                var materials = WorkspaceOrderMaterials();
                TryStartProgression("雇员整理预览", async (h, ct) =>
                {
                    var preview = await h.PreviewRetainerOrganizeAsync(copy, materials, ct).ConfigureAwait(false);
                    return preview.Moves.Count == 0 ? "按现在的规则背包里没有要存的。" : $"会存入 {preview.Moves.Count} 种物品。";
                });
            }

            ImGui.SameLine(0, LuminTheme.S(8));
            if (LuminButtons.Button("inv-retainer-run", "开始整理", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && available,
                    disabledReason: available ? "已有任务在运行。" : "雇员功能没有加载。"))
            {
                var copy = settings;
                var materials = WorkspaceOrderMaterials();
                TryStartProgression("雇员整理", (h, ct) => h.RunRetainerOrganizeAsync(copy, materials, ct));
            }

            ImGui.SameLine(0, LuminTheme.S(8));
            DrawProgressionRunBar("inv-retainer", "雇员整理预览", "雇员整理");
            if (!string.IsNullOrEmpty(_retainerMessage))
                LuminWidgets.TextWrapped(LuminTheme.TextSecondary, _retainerMessage);

            if (hub?.LastRetainerPreview is { } preview)
            {
                LuminLayout.Gap(LuminTheme.SpaceXs);
                foreach (var line in preview.Moves.Take(30))
                    LuminWidgets.Caption(line);
                foreach (var line in preview.Skipped.Take(15))
                    LuminWidgets.TextWrapped(LuminTheme.TextMuted, "不存：" + line);
                if (preview.Holdings.Count > 0)
                    LuminWidgets.Caption("雇员记录：" + string.Join("；", preview.Holdings));
                if (preview.Uncached.Count > 0)
                    LuminWidgets.Caption("从没打开过：" + string.Join("、", preview.Uncached));
            }
        }
    }
}
