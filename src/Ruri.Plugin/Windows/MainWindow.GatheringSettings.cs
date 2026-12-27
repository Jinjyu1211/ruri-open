using System;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Models;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 设置 → 采集: built-in gathering engine options (ruri-gathering.json), grouped into cards.
public sealed partial class MainWindow
{
    private const float GatherFieldWidth = 120f;

    private GatheringSettings? _gatheringSettingsDraft;

    private void DrawGatheringEngineSettings(bool running)
    {
        var settings = _gatheringSettingsDraft ??= _host.GatheringSettings;
        LuminLayout.Gap(LuminTheme.SpaceS);
        if (settings == null)
        {
            LuminFeedback.Banner("gather-unavailable", LuminTone.Warn, "采集引擎尚未加载，请查看 诊断 → 状态。");
            return;
        }

        var changed = false;
        using (LuminScope.Disabled(running))
        {
            using (LuminLayout.Card("gather-move"))
            {
                LuminLayout.CardTitle("移动与套装", FontAwesomeIcon.Horse);
                LuminLayout.Gap(LuminTheme.SpaceXs);
                var flight = settings.UseFlight;
                if (LuminWidgets.Switch("可飞行时飞行", "已解锁飞行的地图里飞向采集点；否则骑坐骑走过去。", ref flight))
                {
                    settings.UseFlight = flight;
                    changed = true;
                }

                LuminLayout.FormRow("坐骑 ID", SettingsLabelWidth, "0 表示随机坐骑。");
                if (NumberField("##gatherMount", settings.MountId, out var mount, GatherFieldWidth))
                {
                    settings.MountId = (uint)Math.Max(0, mount);
                    changed = true;
                }

                LuminLayout.FormRow("上坐骑距离", SettingsLabelWidth, "离目标比这个远（米）才上坐骑。");
                if (NumberField("##gatherMountDistance", (int)settings.MountDistance, out var distance, GatherFieldWidth))
                {
                    settings.MountDistance = Math.Clamp(distance, 5, 200);
                    changed = true;
                }

                LuminLayout.FormRow("采矿工套装", SettingsLabelWidth);
                if (TextField("##gatherMinerSet", settings.MinerGearset, out var miner))
                {
                    settings.MinerGearset = miner;
                    changed = true;
                }

                LuminLayout.FormRow("园艺工套装", SettingsLabelWidth);
                if (TextField("##gatherBotanistSet", settings.BotanistGearset, out var botanist))
                {
                    settings.BotanistGearset = botanist;
                    changed = true;
                }

                LuminLayout.FormHint("套装名留空时使用第一个对应职业的套装。", SettingsLabelWidth);
            }

            LuminLayout.Gap(LuminTheme.SpaceS);
            using (LuminLayout.Card("gather-skills"))
            {
                LuminLayout.CardTitle("采集技能", FontAwesomeIcon.Magic);
                LuminLayout.Gap(LuminTheme.SpaceXs);
                var rotation = settings.Rotation;
                if (BeginSwitchGrid("##gatherSkills"))
                {
                    if (GridSwitch("王之恩惠", "提高获得数量的技能。", rotation.UseYieldSkills, out var yieldSkills))
                    {
                        rotation = rotation with { UseYieldSkills = yieldSkills };
                        changed = true;
                    }

                    if (GridSwitch("丰收", "每次采集额外获得。", rotation.UseBountiful, out var bountiful))
                    {
                        rotation = rotation with { UseBountiful = bountiful };
                        changed = true;
                    }

                    if (GridSwitch("坚实之愿", "恢复采集次数。", rotation.UseSolidReason, out var solid))
                    {
                        rotation = rotation with { UseSolidReason = solid };
                        changed = true;
                    }

                    if (GridSwitch("水晶技能", "采集水晶 / 晶簇时使用对应技能。", rotation.UseCrystalSkills, out var crystal))
                    {
                        rotation = rotation with { UseCrystalSkills = crystal };
                        changed = true;
                    }

                    if (GridSwitch("幸运", "显示隐藏的采集物。", rotation.UseLuck, out var luck))
                    {
                        rotation = rotation with { UseLuck = luck };
                        changed = true;
                    }

                    if (GridSwitch("集中检查", "收藏品采集时使用集中检查。", rotation.UseScrutiny, out var scrutiny))
                    {
                        rotation = rotation with { UseScrutiny = scrutiny };
                        changed = true;
                    }

                    ImGui.EndTable();
                }

                LuminLayout.FormRow("保留 GP", SettingsLabelWidth, "技能不会把 GP 用到低于这个值。");
                if (NumberField("##gatherGpReserve", rotation.GpReserve, out var reserve, GatherFieldWidth))
                {
                    rotation = rotation with { GpReserve = Math.Clamp(reserve, 0, 1000) };
                    changed = true;
                }

                settings.Rotation = rotation;
            }

            LuminLayout.Gap(LuminTheme.SpaceS);
            using (LuminLayout.Card("gather-consumables"))
            {
                LuminLayout.CardTitle("食物与药品", FontAwesomeIcon.Utensils, "填 0 关闭；优先使用 HQ");
                LuminLayout.Gap(LuminTheme.SpaceXs);
                LuminLayout.FormRow("食物物品 ID", SettingsLabelWidth);
                if (NumberField("##gatherFood", (int)settings.FoodItemId, out var food, GatherFieldWidth))
                {
                    settings.FoodItemId = (uint)Math.Max(0, food);
                    changed = true;
                }

                LuminLayout.FormRow("药品物品 ID", SettingsLabelWidth);
                if (NumberField("##gatherMedicine", (int)settings.MedicineItemId, out var medicine, GatherFieldWidth))
                {
                    settings.MedicineItemId = (uint)Math.Max(0, medicine);
                    changed = true;
                }

                LuminLayout.FormRow("强心剂物品 ID", SettingsLabelWidth);
                if (NumberField("##gatherCordial", (int)settings.CordialItemId, out var cordial, GatherFieldWidth))
                {
                    settings.CordialItemId = (uint)Math.Max(0, cordial);
                    changed = true;
                }

                LuminLayout.FormRow("GP 低于时用强心剂", SettingsLabelWidth);
                if (NumberField("##gatherCordialGp", settings.CordialBelowGp, out var cordialGp, GatherFieldWidth))
                {
                    settings.CordialBelowGp = Math.Clamp(cordialGp, 0, 1500);
                    changed = true;
                }
            }

            LuminLayout.Gap(LuminTheme.SpaceS);
            using (LuminLayout.Card("gather-maintenance"))
            {
                LuminLayout.CardTitle("维护与背包", FontAwesomeIcon.Tools);
                LuminLayout.Gap(LuminTheme.SpaceXs);
                LuminLayout.FormRow("耐久低于 % 时自修", SettingsLabelWidth, "0 表示关闭。");
                if (NumberField("##gatherRepair", settings.RepairBelowPercent, out var repair, GatherFieldWidth))
                {
                    settings.RepairBelowPercent = Math.Clamp(repair, 0, 99);
                    changed = true;
                }

                var materia = settings.ExtractMateria;
                if (LuminWidgets.Switch("精炼度满时精制魔晶石", "采集途中装备精炼度达到 100% 时精制魔晶石。", ref materia))
                {
                    settings.ExtractMateria = materia;
                    changed = true;
                }

                var reduce = settings.ReduceCollectables;
                if (LuminWidgets.Switch("背包紧张时精选收藏品", "精选会消耗收藏品；背包里有当前订单的收藏品时不会精选。", ref reduce))
                {
                    settings.ReduceCollectables = reduce;
                    changed = true;
                }

                LuminLayout.FormRow("背包空格少于", SettingsLabelWidth, "空格少于这个数时开始精选。");
                using (LuminScope.Disabled(!settings.ReduceCollectables))
                {
                    if (NumberField("##gatherReduceSlots", settings.ReduceBelowFreeSlots, out var slots, GatherFieldWidth))
                    {
                        settings.ReduceBelowFreeSlots = Math.Clamp(slots, 1, 140);
                        changed = true;
                    }
                }
            }

            LuminLayout.Gap(LuminTheme.SpaceS);
            using (LuminLayout.Card("gather-other"))
            {
                LuminLayout.CardTitle("云冠群岛、限时点与雇员", FontAwesomeIcon.Cloud);
                LuminLayout.Gap(LuminTheme.SpaceXs);
                var diadem = settings.AllowDiadem;
                if (LuminWidgets.Switch("采集云冠群岛物品", "允许把云冠群岛的采集物排进订单路线。", ref diadem))
                {
                    settings.AllowDiadem = diadem;
                    changed = true;
                }

                using (LuminScope.Disabled(!settings.AllowDiadem))
                {
                    if (BeginSwitchGrid("##gatherDiadem"))
                    {
                        if (GridSwitch("以太炮", "在云冠群岛里顺路使用以太炮打怪。", settings.DiademAetherCannon, out var cannon))
                        {
                            settings.DiademAetherCannon = cannon;
                            changed = true;
                        }

                        if (GridSwitch("风脉跳跃", "在云冠群岛里使用风脉泉跳跃赶路。", settings.DiademWindmireJumps, out var windmire))
                        {
                            settings.DiademWindmireJumps = windmire;
                            changed = true;
                        }

                        ImGui.EndTable();
                    }
                }

                LuminLayout.FormRow("限时点提前（秒）", SettingsLabelWidth, "限时采集点出现前提前这么久出发。");
                if (NumberField("##gatherLead", settings.TimedNodeLeadSeconds, out var lead, GatherFieldWidth))
                {
                    settings.TimedNodeLeadSeconds = Math.Clamp(lead, 0, 600);
                    changed = true;
                }

                var retainers = settings.RetainerBreaks;
                if (LuminWidgets.Switch("雇员探险到点时交给 AutoRetainer", "需要 AutoRetainer 和 Lifestream；处理完会登录回当前角色继续采集。", ref retainers))
                {
                    settings.RetainerBreaks = retainers;
                    changed = true;
                }

                LuminLayout.FormRow("雇员提前（秒）", SettingsLabelWidth);
                using (LuminScope.Disabled(!settings.RetainerBreaks))
                {
                    if (NumberField("##gatherRetainerLead", settings.RetainerBreakLeadSeconds, out var retainerLead, GatherFieldWidth))
                    {
                        settings.RetainerBreakLeadSeconds = Math.Clamp(retainerLead, 0, 3600);
                        changed = true;
                    }
                }
            }
        }

        if (changed)
        {
            _host.SaveGatheringSettings(settings);
            _statusMessage = "采集引擎设置已保存。";
        }
    }

    private static bool NumberField(string label, int value, out int edited, float width)
    {
        ImGui.SetNextItemWidth(LuminTheme.S(width));
        ImGui.InputInt(label, ref value, 0, 0);
        edited = value;
        return ImGui.IsItemDeactivatedAfterEdit();
    }

    private static bool NumberField(string label, uint value, out int edited, float width)
        => NumberField(label, (int)Math.Min(value, int.MaxValue), out edited, width);

    private static bool TextField(string label, string value, out string edited)
    {
        ImGui.SetNextItemWidth(LuminTheme.S(180));
        ImGui.InputText(label, ref value, 64);
        if (!ImGui.IsItemDeactivatedAfterEdit())
        {
            edited = value;
            return false;
        }

        edited = value.Trim();
        return true;
    }
}
