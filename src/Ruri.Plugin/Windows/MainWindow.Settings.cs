using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Integrations;
using Ruri.Core.Leveling;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 设置: one section per module (通用 / 制作 / 采集 / 钓鱼 / 练级 / 宇宙探索 / 界面) behind
// a side list. Every control writes the same configuration key it always did.
public sealed partial class MainWindow
{
    private const float SettingsLabelWidth = 112f;

    private static readonly OperationMode[] OperationModes = Enum.GetValues<OperationMode>();
    private static readonly CraftingLocation[] CraftingLocations = Enum.GetValues<CraftingLocation>();
    private static readonly MarketPurchaseScope[] MarketPurchaseScopes = Enum.GetValues<MarketPurchaseScope>();
    private static readonly GatherCompletionDestination[] GatherDestinations = Enum.GetValues<GatherCompletionDestination>();
    private static readonly string[] CollectableTierLabels = ["最高可保证档位", "最低可交纳档位"];

    private static readonly FontAwesomeIcon[] SettingsSectionIcons =
    [
        FontAwesomeIcon.SlidersH,
        FontAwesomeIcon.Hammer,
        FontAwesomeIcon.Leaf,
        FontAwesomeIcon.Fish,
        FontAwesomeIcon.ArrowUp,
        FontAwesomeIcon.Rocket,
        FontAwesomeIcon.Palette,
    ];

    private readonly LuminShell.SideItem[] _settingsNavItems = new LuminShell.SideItem[SettingsSections.All.Length];
    private SettingsSection _settingsSection;

    /// <summary>Opens 设置 on one section (mode banners and links jump here).</summary>
    private void ShowSettingsSection(SettingsSection section)
    {
        _selectedNavTab = NavSettings;
        _settingsSection = section;
    }

    private void DrawSettingsPage()
    {
        var navWidth = LuminTheme.S(124);
        if (ImGui.BeginChild("##settingsNav", new Vector2(navWidth, 0), false))
        {
            for (var i = 0; i < SettingsSections.All.Length; i++)
            {
                var section = SettingsSections.All[i];
                _settingsNavItems[i] = new LuminShell.SideItem(
                    SettingsSections.Label(section),
                    SettingsSectionIcons[i],
                    SectionTone(section),
                    SettingsSections.Description(section));
            }

            if (LuminShell.SideList("settingsNav", _settingsNavItems, (int)_settingsSection) is { } picked)
                _settingsSection = SettingsSections.All[picked];
        }

        ImGui.EndChild();
        ImGui.SameLine(0, LuminTheme.S(12));
        if (ImGui.BeginChild("##settingsBody", Vector2.Zero, false))
        {
            LuminWidgets.SectionHeading(SettingsSections.Label(_settingsSection), SettingsSectionIcons[(int)_settingsSection]);
            LuminWidgets.Caption(SettingsSections.Description(_settingsSection));
            var dependencies = SectionDependencies(_settingsSection);
            if (dependencies.Length > 0)
            {
                LuminLayout.Gap(LuminTheme.SpaceXs);
                DrawDependencyStrip("settings-deps", dependencies);
            }

            LuminLayout.Gap(LuminTheme.SpaceS);
            switch (_settingsSection)
            {
                case SettingsSection.Crafting:
                    DrawCraftingSettings(DrawSettingsLock());
                    break;
                case SettingsSection.Gathering:
                    DrawGatheringSettings(DrawSettingsLock());
                    break;
                case SettingsSection.Fishing:
                    DrawFishingSettings(DrawSettingsLock());
                    break;
                case SettingsSection.Leveling:
                    DrawLevelingSection(DrawSettingsLock());
                    break;
                case SettingsSection.Cosmic:
                    DrawCosmicSettings(DrawSettingsLock());
                    break;
                case SettingsSection.Interface:
                    DrawInterfaceSettings();
                    break;
                default:
                    DrawGeneralSettings(DrawSettingsLock());
                    break;
            }
        }

        ImGui.EndChild();
    }

    private static Dependency[] SectionDependencies(SettingsSection section) => section switch
    {
        SettingsSection.General => GeneralDependencies,
        SettingsSection.Crafting => CraftingDependencies,
        SettingsSection.Gathering => GatheringDependencies,
        SettingsSection.Fishing => FishingDependencies,
        SettingsSection.Leveling => LevelingDependencies,
        _ => [],
    };

    /// <summary>
    /// Dot on the section that holds the active run mode's options: accent when ready, warning when
    /// a plugin that mode needs is missing.
    /// </summary>
    private LuminTone? SectionTone(SettingsSection section)
    {
        if (section == SettingsSection.General || section != SettingsSections.ForMode(_configuration.OperationMode))
            return null;

        foreach (var dependency in SectionDependencies(section))
        {
            var entry = Integration(dependency);
            if (entry.Required && !entry.Status.IsAvailable)
                return LuminTone.Warn;
        }

        return LuminTone.Accent;
    }

    /// <summary>Lock banner shared by every execution section; returns whether controls are locked.</summary>
    private bool DrawSettingsLock()
    {
        var locked = _host.IsOperationRunning || _emergencyStop.IsTriggered;
        if (_emergencyStop.IsTriggered)
            LuminFeedback.Banner("settings-locked", LuminTone.Bad, "紧急停止已触发，设置已锁定；请先在顶部确认并复位。");
        else if (_host.IsOperationRunning)
            LuminFeedback.Banner("settings-locked", LuminTone.Warn, IsPlanCheckRunning ? "计划检查中，设置已锁定。" : "任务运行中，设置已锁定。");
        if (locked)
            LuminLayout.Gap(LuminTheme.SpaceXs);
        return locked;
    }

    // ---- Run mode (shared by 工作台 and 设置 → 通用) ---------------------------------------

    private const float ModeComboDesignWidth = 150f;

    private float ModeSelectorWidth()
        => ImGui.CalcTextSize("运行模式").X + ImGui.GetStyle().ItemSpacing.X + LuminTheme.S(ModeComboDesignWidth);

    /// <summary>"运行模式 [combo]"; locked while anything runs, same gating as the settings combo.</summary>
    private void DrawModeSelector(string id)
    {
        using var scope = LuminScope.Id("mode-" + id);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(LuminTheme.TextSecondary, "运行模式");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(LuminTheme.S(ModeComboDesignWidth));
        DrawModeCombo("##operationMode", _host.IsOperationRunning || _emergencyStop.IsTriggered);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(UiText.OperationModeDescription(_configuration.OperationMode));
    }

    private void DrawModeCombo(string id, bool locked)
    {
        using (LuminScope.Disabled(locked))
        {
            var mode = _configuration.OperationMode;
            if (EnumCombo(
                    id,
                    ref mode,
                    OperationModes,
                    UiText.OperationMode,
                    m => m != OperationMode.Leveling || _host.LevelingAvailable,
                    _ => "任务引擎没有加载，Questionable 也没有启用。"))
            {
                SetOperationMode(mode);
            }
        }
    }

    private void SetOperationMode(OperationMode mode)
    {
        if (_configuration.OperationMode == mode)
            return;
        _configuration.OperationMode = mode;
        _host.SaveConfiguration();
        _statusMessage = $"已切换运行模式：{UiText.OperationMode(mode)}。";
        LuminShell.ToastShow(_statusMessage, LuminShell.ToastKind.Info);
    }

    /// <summary>Banner + one-click switch shown in a module section whose run mode is not the active one.</summary>
    private void DrawModeSwitchBanner(string id, OperationMode mode, bool locked, bool canSwitch, string inactiveText, string? unavailableReason = null)
    {
        if (_configuration.OperationMode == mode)
        {
            LuminFeedback.Banner(id, LuminTone.Good, $"当前运行模式就是“{UiText.OperationMode(mode)}”，顶部的执行按钮会启动它。");
        }
        else if (!canSwitch)
        {
            LuminFeedback.Banner(id, LuminTone.Warn, unavailableReason ?? inactiveText);
        }
        else if (LuminFeedback.Banner(id, LuminTone.Info, inactiveText, locked ? null : $"切换到“{UiText.OperationMode(mode)}”", actionIcon: FontAwesomeIcon.ExchangeAlt))
        {
            SetOperationMode(mode);
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
    }

    // ---- 通用 ---------------------------------------------------------------------------

    private void DrawGeneralSettings(bool running)
    {
        using (LuminLayout.Card("settings-mode"))
        {
            LuminLayout.CardTitle("运行模式", FontAwesomeIcon.Route, "决定顶部执行按钮启动什么；工作台右上角也能切换");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            var width = LuminLayout.FormRow("模式", SettingsLabelWidth);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            DrawModeCombo("##operationModeSettings", running);
            LuminLayout.FormHint(UiText.OperationModeDescription(_configuration.OperationMode), SettingsLabelWidth);

            var modeSection = SettingsSections.ForMode(_configuration.OperationMode);
            if (modeSection != SettingsSection.General)
            {
                LuminLayout.FormRow(string.Empty, SettingsLabelWidth);
                var label = $"打开{SettingsSections.Label(modeSection)}设置";
                if (LuminButtons.Button("mode-section", label, FontAwesomeIcon.ArrowRight, LuminButtonKind.Ghost, height: LuminTheme.SmallButtonHeight))
                    _settingsSection = modeSection;
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("settings-travel"))
        {
            LuminLayout.CardTitle("跨服", FontAwesomeIcon.Globe, "同一大区内换服务器（跨服购买、返回原服）");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            using (LuminScope.Disabled(running))
            {
                var useDr = _configuration.UseDailyRoutinesWorldTravel;
                if (LuminWidgets.Switch(
                        "用 DailyRoutines 快速跨服",
                        "装了 DailyRoutines 时用它的快速跨服（不用走到以太之光）；没装或它拒绝时自动改用游戏原生跨服。",
                        ref useDr))
                {
                    _configuration.UseDailyRoutinesWorldTravel = useDr;
                    _host.SaveConfiguration();
                }
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("settings-prepare"))
        {
            LuminLayout.CardTitle("订单前准备", FontAwesomeIcon.Wrench, "每个订单开始前执行一次");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            using (LuminScope.Disabled(running))
            {
                var autoEquip = _configuration.AutoEquipOptimalEnabled;
                if (LuminWidgets.Switch("自动最优装备", "订单开始前选择当前职业完整、装等最高的已保存装备套装。", ref autoEquip))
                {
                    _configuration.AutoEquipOptimalEnabled = autoEquip;
                    _host.SaveConfiguration();
                }

                var autoRepair = _configuration.AutoRepairEnabled;
                if (LuminWidgets.Switch(
                        "自动修理",
                        "订单开始前检查最低耐久，低于阈值时使用暗物质；原生修理窗口已打开时可使用 NPC 修理。",
                        ref autoRepair))
                {
                    _configuration.AutoRepairEnabled = autoRepair;
                    _host.SaveConfiguration();
                }
            }

            var width = LuminLayout.FormRow("修理阈值", SettingsLabelWidth, "最低耐久低于该百分比时修理。");
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            using (LuminScope.Disabled(running || !_configuration.AutoRepairEnabled))
            {
                var repairThreshold = _configuration.AutoRepairThreshold;
                if (ImGui.SliderInt("##repairThreshold", ref repairThreshold, 1, 99, "%d%%"))
                    _configuration.AutoRepairThreshold = Math.Clamp(repairThreshold, 1, 99);
                // Save once when the drag ends instead of writing the file every frame.
                if (ImGui.IsItemDeactivatedAfterEdit())
                    _host.SaveConfiguration();
            }

            using (LuminScope.Disabled(running))
            {
                var autoMateria = _configuration.AutoExtractMateriaEnabled;
                if (LuminWidgets.Switch("自动精制魔晶石", "订单开始前，以及制作中装备精炼度满 100% 时，把身上和兵装库里所有满精炼度的装备都精制成魔晶石（游戏的精制窗口不列背包里的装备）。背包没有空位时跳过，不会中断订单。", ref autoMateria))
                {
                    _configuration.AutoExtractMateriaEnabled = autoMateria;
                    _host.SaveConfiguration();
                }
            }

            LuminWidgets.Caption("手动命令：/ruri repair、equip、materia（精制全部满精炼度装备；加 ItemId 只精制这一件）；兑换和分解仅对已打开窗口/明确物品执行。");
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("settings-acquire"))
        {
            LuminLayout.CardTitle("市场购买", FontAwesomeIcon.ShoppingCart, "由 Omni Toolbox 执行，每次购买前都会核对清单");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            var width = LuminLayout.FormRow("购买范围", SettingsLabelWidth);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            using (LuminScope.Disabled(running))
            {
                var scope = _configuration.MarketPurchaseScope;
                if (EnumCombo("##marketScope", ref scope, MarketPurchaseScopes, UiText.MarketPurchaseScope))
                {
                    _configuration.MarketPurchaseScope = scope;
                    _host.SaveConfiguration();
                    _statusMessage = $"市场购买范围：{UiText.MarketPurchaseScope(scope)}。";
                }
            }

            LuminLayout.FormHint("当前服务器模式只接受当前服务器挂单；同大区模式保留最低成本服务器选择。", SettingsLabelWidth);
        }
    }

    // ---- 制作 ---------------------------------------------------------------------------

    private void DrawCraftingSettings(bool running)
    {
        using (LuminLayout.Card("settings-craft"))
        {
            LuminLayout.CardTitle("制作", FontAwesomeIcon.Hammer);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            using (LuminScope.Disabled(running))
            {
                var liveEnabled = _configuration.LiveCraftingEnabled;
                if (LuminWidgets.Switch(
                        "启用本地制作",
                        "由本地求解器逐动作执行；每个动作只发送一次并等待真实状态推进。",
                        ref liveEnabled))
                {
                    _configuration.LiveCraftingEnabled = liveEnabled;
                    _actionExecutor.SetLiveExecutionEnabled(liveEnabled);
                    _host.SaveConfiguration();
                }

                var useConsumables = _configuration.UseConsumables;
                if (LuminWidgets.Switch(
                        "自动使用生产食物/药酒",
                        "按下方选择使用；自动＝背包里增益最高的。",
                        ref useConsumables))
                {
                    _configuration.UseConsumables = useConsumables;
                    _host.SaveConfiguration();
                }
            }

            DrawConsumableChoices(running);

            var width = LuminLayout.FormRow("制作地点", SettingsLabelWidth);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            using (LuminScope.Disabled(running))
            {
                var location = _configuration.CraftingLocation;
                if (EnumCombo("##craftingLocation", ref location, CraftingLocations, UiText.CraftingLocation))
                {
                    _configuration.CraftingLocation = location;
                    _host.SaveConfiguration();
                    _statusMessage = $"制作地点：{UiText.CraftingLocation(location)}。";
                }
            }

            LuminLayout.FormHint("私人住宅模式会在材料准备完成后，通过 Lifestream home 只返回一次。", SettingsLabelWidth);

            using (LuminScope.Disabled(running))
            {
                SwitchSetting("主城和长批次回家做", "在主城里、或一步要做很多次时，先回房子再做（天穹街、天穹同庆在原地做）。回不了家就在原地做。",
                    () => _configuration.CraftAwayFromCities, v => _configuration.CraftAwayFromCities = v);
                width = LuminLayout.FormRow("长批次（次）", SettingsLabelWidth);
                ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(120)));
                var longBatch = _configuration.CraftHomeLongBatch;
                if (ImGui.InputInt("##craftHomeLongBatch", ref longBatch, 0, 0))
                {
                    _configuration.CraftHomeLongBatch = Math.Clamp(longBatch, 0, 999);
                    _host.SaveConfiguration();
                }
            }

            width = LuminLayout.FormRow("收藏品目标", SettingsLabelWidth);
            using (LuminScope.Disabled(running))
            {
                var tierChoice = LuminWidgets.ChoicePills(
                    "##collectableTier",
                    CollectableTierLabels,
                    _configuration.CollectableTier == CollectableTierPreference.Lowest ? 1 : 0,
                    width: MathF.Min(width, LuminTheme.S(300)));
                if (tierChoice is { } tier)
                {
                    _configuration.CollectableTier = tier == 1
                        ? CollectableTierPreference.Lowest
                        : CollectableTierPreference.Highest;
                    _host.SaveConfiguration();
                    _statusMessage = $"收藏品目标：{CollectableTierLabels[tier]}。";
                }
            }

            LuminLayout.FormHint(
                _configuration.CollectableTier == CollectableTierPreference.Lowest
                    ? "只要求达到最低交纳档位：路线更短、制作更快，奖励最少。"
                    : "开工前从最高档往下尝试，选能保证达到的最高交纳档位；都保证不了时不开工。",
                SettingsLabelWidth);
            LuminLayout.FormHint(
                $"跨职业估算：已记住当前角色 {_host.KnownCrafterJobCount}/8 个制作职业的属性（切换到该职业一次即可记录），"
                + "用于计划检查和判断材料是否需要 HQ。",
                SettingsLabelWidth);

            if (!running && !_actionExecutor.IsLiveExecutionAvailable)
            {
                LuminLayout.Gap(LuminTheme.SpaceXs);
                LuminFeedback.Banner(
                    "live-unavailable",
                    LuminTone.Warn,
                    "本地逐动作执行当前不可用："
                    + (string.IsNullOrWhiteSpace(_actionExecutor.ActionMappingFingerprint)
                        ? "动作映射未初始化（等待游戏数据加载）。"
                        : "“启用本地制作”处于关闭状态。"));
            }
        }
    }

    // ---- 采集 ---------------------------------------------------------------------------

    private void DrawGatheringSettings(bool running)
    {
        using (LuminLayout.Card("settings-gather"))
        {
            LuminLayout.CardTitle("采集完成后", FontAwesomeIcon.Leaf);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            var width = LuminLayout.FormRow("返回", SettingsLabelWidth);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            using (LuminScope.Disabled(running))
            {
                var destination = _configuration.GatherCompletionDestination;
                if (EnumCombo("##gatherReturn", ref destination, GatherDestinations, UiText.GatherCompletionDestination))
                {
                    _configuration.GatherCompletionDestination = destination;
                    _host.SaveConfiguration();
                    _statusMessage = $"采集完成后返回：{UiText.GatherCompletionDestination(destination)}。";
                }
            }

            LuminLayout.FormHint("由 Lifestream 执行；仅在背包确认采集成功后触发，返回失败不会重复采集。", SettingsLabelWidth);
        }

        DrawGatheringEngineSettings(running);
    }

    // ---- 钓鱼 ---------------------------------------------------------------------------

    private void DrawFishingSettings(bool running)
    {
        using var card = LuminLayout.Card("settings-fishing");
        LuminLayout.CardTitle("钓鱼技能", FontAwesomeIcon.Fish, "下一个钓鱼订单生效；悬停查看每个技能何时使用");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        var changed = false;
        using (LuminScope.Disabled(running))
        {
            if (BeginSwitchGrid("##fishingSkills"))
            {
                changed |= GridSwitch("耐心", "需要时开启耐心，配合精准 / 强力提钩。", () => _configuration.FishingUsePatience, v => _configuration.FishingUsePatience = v);
                changed |= GridSwitch("沙利亚克的恩宠", "GP 不足时用沙利亚克的恩宠回复。", () => _configuration.FishingUseThaliaksFavor, v => _configuration.FishingUseThaliaksFavor = v);
                changed |= GridSwitch("强心剂", "GP 不足时使用背包里的强心剂。", () => _configuration.FishingUseCordial, v => _configuration.FishingUseCordial = v);
                changed |= GridSwitch("撒饵", "目标鱼需要时撒饵缩短咬钩时间。", () => _configuration.FishingUseChum, v => _configuration.FishingUseChum = v);
                changed |= GridSwitch("大鱼猎手", "目标鱼可用时提高大鱼概率。", () => _configuration.FishingUsePrizeCatch, v => _configuration.FishingUsePrizeCatch = v);
                changed |= GridSwitch("专一垂钓", "钓到目标后锁定同一种鱼。", () => _configuration.FishingUseIdenticalCast, v => _configuration.FishingUseIdenticalCast = v);
                changed |= GridSwitch("拍击水面", "钓到同咬钩的其他鱼时拍击水面。", () => _configuration.FishingUseSurfaceSlap, v => _configuration.FishingUseSurfaceSlap = v);
                changed |= GridSwitch("双重提钩", "只用于无以小钓大、非收藏品的鱼。", () => _configuration.FishingUseDoubleHook, v => _configuration.FishingUseDoubleHook = v);
                changed |= GridSwitch("三重提钩", "只用于无以小钓大、非收藏品的鱼。", () => _configuration.FishingUseTripleHook, v => _configuration.FishingUseTripleHook = v);
                changed |= GridSwitch("按咬钩时间过滤", "按你自己钓到的记录学习咬钩时间（每条鱼 8 次后生效），不是目标鱼就不提钩。", () => _configuration.FishingUseBiteTimers, v => _configuration.FishingUseBiteTimers = v);
                changed |= GridSwitch("刺鱼用嘉惠", "刺鱼时使用嘉惠提高收获。", () => _configuration.FishingUseNaturesBounty, v => _configuration.FishingUseNaturesBounty = v);
                ImGui.EndTable();
            }
        }

        if (changed)
        {
            _host.SaveConfiguration();
            _statusMessage = "钓鱼技能设置已保存，下一个钓鱼订单生效。";
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("只提目标鱼的咬钩，自动以小钓大，收藏品自动开关；刺鱼自动找鱼影。在海钓船上下订单会原地钓。");
    }

    /// <summary>Two-column table of switches (one column when the card is narrow).</summary>
    private static bool BeginSwitchGrid(string id)
    {
        var columns = ImGui.GetContentRegionAvail().X < LuminTheme.S(440) ? 1 : 2;
        if (!ImGui.BeginTable(id, columns, ImGuiTableFlags.SizingStretchSame))
            return false;
        _switchGridColumn = 0;
        _switchGridColumns = columns;
        return true;
    }

    private static int _switchGridColumn;
    private static int _switchGridColumns = 2;

    private static bool GridSwitch(string label, string description, Func<bool> get, Action<bool> set)
    {
        if (_switchGridColumn++ % _switchGridColumns == 0)
            ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.Indent(LuminTheme.S(4));
        var value = get();
        var pressed = LuminWidgets.Switch(label, description, ref value);
        ImGui.Unindent(LuminTheme.S(4));
        if (!pressed)
            return false;
        set(value);
        return true;
    }

    private static bool GridSwitch(string label, string description, bool value, out bool edited)
    {
        var current = value;
        var pressed = GridSwitch(label, description, () => current, v => current = v);
        edited = current;
        return pressed;
    }

    // ---- 界面 ---------------------------------------------------------------------------

    private void DrawInterfaceSettings()
    {
        using (LuminLayout.Card("settings-theme"))
        {
            LuminLayout.CardTitle("界面主题", FontAwesomeIcon.Palette, "立即生效，所有 Ruri 窗口一起切换");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            DrawThemeTiles();
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.Caption("也可以点击主窗口标题栏的月亮 / 太阳按钮，或输入 /ruri theme 快速切换。宇宙探索窗口也跟随这里的主题。选择随插件配置保存。");
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("settings-windows"))
        {
            LuminLayout.CardTitle("悬浮窗口", FontAwesomeIcon.WindowRestore);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            var showProgress = _configuration.ShowCraftProgressPanel;
            if (LuminWidgets.Switch("制作进度面板", "制作时显示实时进度窗口（进度/品质/耐久/CP 与动作节奏）。", ref showProgress))
            {
                _configuration.ShowCraftProgressPanel = showProgress;
                _host.SaveConfiguration();
            }

            LuminWidgets.Caption("制作开始时自动出现、结束后自动隐藏；工作台的“运行状态”页始终显示同一份进度。");

            LuminLayout.Gap(LuminTheme.SpaceS);
            var showOverlay = _configuration.ShowTaskOverlay;
            if (LuminWidgets.Switch("任务进度小窗", "运行任务时显示插件当前在做什么，以及钓鱼/采集/制作还差多少、本次要用的材料。", ref showOverlay))
            {
                _configuration.ShowTaskOverlay = showOverlay;
                _host.SaveConfiguration();
            }

            var lockOverlay = _configuration.LockTaskOverlay;
            if (LuminWidgets.Switch("锁定小窗位置", "锁定后小窗不能拖动，也不会抢占鼠标焦点。", ref lockOverlay))
            {
                _configuration.LockTaskOverlay = lockOverlay;
                _host.SaveConfiguration();
            }
        }
    }

    /// <summary>
    /// One clickable preview tile per scheme (a miniature window painted with that scheme's
    /// own tokens), so the choice is visible before it is made. The tiles are native
    /// buttons, so keyboard navigation works as well.
    /// </summary>
    private void DrawThemeTiles()
    {
        var current = ThemePolicy.Normalize(_configuration.UiTheme);
        var gap = LuminTheme.S(10);
        var available = ImGui.GetContentRegionAvail().X;
        var tileWidth = MathF.Min(LuminTheme.S(240), (available - gap) * 0.5f);
        var stacked = tileWidth < LuminTheme.S(150);
        if (stacked)
            tileWidth = MathF.Min(available, LuminTheme.S(240));
        var tileHeight = LuminTheme.S(104) + ImGui.GetTextLineHeight();
        for (var i = 0; i < LuminSchemes.All.Length; i++)
        {
            var scheme = LuminSchemes.All[i];
            if (i > 0 && !stacked)
                ImGui.SameLine(0, gap);
            using var id = LuminScope.Id("theme-" + i);
            var pos = ImGui.GetCursorScreenPos();
            var clicked = ImGui.InvisibleButton("##themeTile", new Vector2(tileWidth, tileHeight));
            var hovered = ImGui.IsItemHovered();
            var focused = ImGui.IsItemFocused();
            if (hovered)
                ImGui.SetTooltip(ThemePolicy.Descriptions[ThemePolicy.Index(scheme.Mode)] ?? scheme.DisplayName);
            DrawThemeTile(ImGui.GetWindowDrawList(), pos, new Vector2(tileWidth, tileHeight), scheme, scheme.Mode == current, hovered || focused);
            if (clicked)
                SetTheme(scheme.Mode);
        }
    }

    private static void DrawThemeTile(ImDrawListPtr draw, Vector2 pos, Vector2 size, LuminScheme scheme, bool selected, bool hovered)
    {
        var max = pos + size;
        var rounding = LuminTheme.S(LuminTheme.RadiusMd + 2);
        // The ring uses the *active* scheme (it sits on the active card); the miniature
        // inside is painted entirely with the tile's own scheme.
        var ring = selected ? LuminTheme.Accent : hovered ? LuminTheme.BorderStrong : LuminTheme.Border;
        LuminDraw.RectFilled(draw, pos, max, LuminTheme.Col(scheme.Background), rounding);
        LuminDraw.Rect(draw, pos, max, LuminTheme.Col(ring), rounding, selected ? LuminTheme.S(2) : 1f);

        var pad = LuminTheme.S(10);
        var line = ImGui.GetTextLineHeight();
        var inner = pos + new Vector2(pad, pad);
        var bottom = max.Y - pad - line - LuminTheme.S(8);
        var small = LuminTheme.S(4);
        LuminDraw.RectFilled(draw, inner, new Vector2(inner.X + LuminTheme.S(18), bottom), LuminTheme.Col(scheme.Panel), small);
        var contentLeft = inner.X + LuminTheme.S(24);
        var contentRight = max.X - pad;
        LuminDraw.RectFilled(draw, new Vector2(contentLeft, inner.Y), new Vector2(contentRight, inner.Y + LuminTheme.S(12)), LuminTheme.Col(scheme.Panel), small);
        var cardMin = new Vector2(contentLeft, inner.Y + LuminTheme.S(18));
        var cardMax = new Vector2(contentRight, bottom);
        LuminDraw.RectFilled(draw, cardMin, cardMax, LuminTheme.Col(scheme.Card), small);
        LuminDraw.Rect(draw, cardMin, cardMax, LuminTheme.Col(scheme.Border), small, 1f);
        var lineLeft = cardMin.X + LuminTheme.S(8);
        var lineWidth = cardMax.X - lineLeft - LuminTheme.S(8);
        LuminDraw.RectFilled(draw, new Vector2(lineLeft, cardMin.Y + LuminTheme.S(8)), new Vector2(lineLeft + lineWidth * 0.62f, cardMin.Y + LuminTheme.S(12)), LuminTheme.Col(scheme.TextPrimary), LuminTheme.S(2));
        LuminDraw.RectFilled(draw, new Vector2(lineLeft, cardMin.Y + LuminTheme.S(17)), new Vector2(lineLeft + lineWidth * 0.86f, cardMin.Y + LuminTheme.S(20)), LuminTheme.Col(scheme.TextMuted), LuminTheme.S(2));
        var buttonMin = new Vector2(lineLeft, cardMax.Y - LuminTheme.S(16));
        LuminDraw.RectFilled(draw, buttonMin, buttonMin + LuminTheme.S(40, 10), LuminTheme.Col(scheme.Accent), LuminTheme.S(3));
        LuminDraw.RectFilled(draw, buttonMin + LuminTheme.S(46, 0), buttonMin + LuminTheme.S(76, 10), LuminTheme.Col(scheme.Emergency), LuminTheme.S(3));
        LuminDraw.CircleFilled(draw, new Vector2(cardMax.X - LuminTheme.S(12), cardMin.Y + LuminTheme.S(10)), LuminTheme.S(3), LuminTheme.Col(scheme.Good), 12);

        // Radio dot + name under the miniature, in the tile's own colours.
        var labelY = max.Y - pad - line;
        var dot = new Vector2(pos.X + pad + LuminTheme.S(5), labelY + line * 0.5f);
        LuminDraw.Circle(draw, dot, LuminTheme.S(5), LuminTheme.Col(scheme.Accent), LuminTheme.S(1.5f), 20);
        if (selected)
            LuminDraw.CircleFilled(draw, dot, LuminTheme.S(2.5f), LuminTheme.Col(scheme.Accent), 16);
        var label = selected ? $"{scheme.DisplayName}（当前）" : scheme.DisplayName;
        draw.AddText(new Vector2(dot.X + LuminTheme.S(11), labelY), LuminTheme.Col(scheme.TextPrimary), label);
    }

    // ---- 练级 ---------------------------------------------------------------------------

    private void DrawLevelingSection(bool running)
    {
        var available = _host.LevelingAvailable;
        DrawModeSwitchBanner(
            "leveling-mode",
            OperationMode.Leveling,
            running,
            available,
            "这些设置只在“任务练级”模式下使用；切换后顶部的执行按钮会启动练级。",
            "任务引擎没有加载，Questionable 也没有启用，不能切换到任务练级模式。");

        using var card = LuminLayout.Card("settings-leveling");
        LuminLayout.CardTitle("任务练级", FontAwesomeIcon.ArrowUp, "ruri 自己做任务（没有路径的交给 Questionable），PromeRotation 负责战斗");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        DrawLevelingSettings(running);
    }

    private void DrawLevelingSettings(bool running)
    {
        var available = _host.LevelingAvailable;
        using (LuminScope.Disabled(running || !available))
        {
            var width = LuminLayout.FormRow("练级任务编号", SettingsLabelWidth, "从这个任务开始，一直做后面接着的任务；留空时用下方的优先级。");
            var questId = _configuration.LevelingQuestId;
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            if (ImGui.InputText("##levelingQuest", ref questId, 128))
                _configuration.LevelingQuestId = questId;
            if (ImGui.IsItemDeactivatedAfterEdit())
                _host.SaveConfiguration();

            LuminLayout.FormRow("任务优先级", SettingsLabelWidth, "Questionable 导出的优先级数据；填了就按它做。");
            var priority = _configuration.LevelingQuestPriority;
            if (ImGui.InputTextMultiline("##levelingPriority", ref priority, 16 * 1024, new Vector2(-1, LuminTheme.S(80))))
                _configuration.LevelingQuestPriority = priority;
            if (ImGui.IsItemDeactivatedAfterEdit())
                _host.SaveConfiguration();
        }

        using (LuminScope.Disabled(running))
        {
            var width = LuminLayout.FormRow("练级职业", SettingsLabelWidth, "开始前用该职业已保存的完整套装切换职业。");
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            var jobId = _configuration.LevelingJobId;
            if (ImGui.BeginCombo("##levelingJob", LevelingJobs.Name(jobId)))
            {
                if (ImGui.Selectable(LevelingJobs.Name(0), jobId == 0) && jobId != 0)
                {
                    _configuration.LevelingJobId = 0;
                    _host.SaveConfiguration();
                }
                foreach (var (id, name) in LevelingJobs.All)
                {
                    if (ImGui.Selectable(name, id == jobId) && id != jobId)
                    {
                        _configuration.LevelingJobId = id;
                        _host.SaveConfiguration();
                    }
                }
                ImGui.EndCombo();
            }

            width = LuminLayout.FormRow("目标等级", SettingsLabelWidth, "练级职业达到该等级后停止；0 表示不限。");
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            var target = _configuration.LevelingTargetLevel;
            if (ImGui.SliderInt("##levelingTarget", ref target, 0, 100, target == 0 ? "不限" : "%d 级"))
                _configuration.LevelingTargetLevel = Math.Clamp(target, 0, 100);
            if (ImGui.IsItemDeactivatedAfterEdit())
                _host.SaveConfiguration();

            var acrJob = jobId != 0 ? jobId : _host.CurrentClassJobId;
            width = LuminLayout.FormRow(
                "PR 战斗循环",
                SettingsLabelWidth,
                $"{LevelingJobs.Name(acrJob)}使用的 PromeRotation ACR 名称；留空则沿用 PR 当前选择。");
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            _configuration.LevelingAcrByJob ??= [];
            var acr = _configuration.LevelingAcrByJob.TryGetValue(acrJob, out var saved) ? saved : string.Empty;
            using (LuminScope.Disabled(acrJob == 0))
            {
                if (ImGui.InputText("##levelingAcr", ref acr, 128))
                {
                    if (string.IsNullOrWhiteSpace(acr))
                        _configuration.LevelingAcrByJob.Remove(acrJob);
                    else
                        _configuration.LevelingAcrByJob[acrJob] = acr.Trim();
                }
                if (ImGui.IsItemDeactivatedAfterEdit())
                    _host.SaveConfiguration();
            }

            LuminLayout.FormHint(
                acrJob == 0
                    ? "先选择练级职业（或登录角色）才能为该职业设置战斗循环；每个职业单独保存。"
                    : $"为{LevelingJobs.Name(acrJob)}单独保存；换个练级职业可以再设一个。",
                SettingsLabelWidth);

            width = LuminLayout.FormRow("卡住判定", SettingsLabelWidth, "这么久没有移动也没有换任务就重新开始；0 表示关闭。");
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            var stuck = _configuration.LevelingStuckMinutes;
            if (ImGui.SliderInt("##levelingStuck", ref stuck, 0, 30, stuck == 0 ? "关闭" : "%d 分钟"))
                _configuration.LevelingStuckMinutes = Math.Clamp(stuck, 0, 30);
            if (ImGui.IsItemDeactivatedAfterEdit())
                _host.SaveConfiguration();

            width = LuminLayout.FormRow("最多恢复", SettingsLabelWidth, "一次练级中因死亡或卡住而复活/重启的次数上限。");
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            var recoveries = _configuration.LevelingMaxRecoveries;
            if (ImGui.SliderInt("##levelingRecoveries", ref recoveries, 0, 10, "%d 次"))
                _configuration.LevelingMaxRecoveries = Math.Clamp(recoveries, 0, 10);
            if (ImGui.IsItemDeactivatedAfterEdit())
                _host.SaveConfiguration();
        }
    }

    // ---- 宇宙探索 -------------------------------------------------------------------------

    private void DrawCosmicSettings(bool running)
    {
        using (LuminLayout.Card("settings-cosmic-module"))
        {
            LuminLayout.CardTitle("宇宙探索", FontAwesomeIcon.Rocket);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminWidgets.Caption("任务、职业、采集/钓鱼/制作策略和 Live 开关在宇宙探索窗口里设置。");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            if (LuminButtons.Button("cosmic-open-settings", "打开宇宙探索窗口", FontAwesomeIcon.ExternalLinkAlt, LuminButtonKind.Primary))
                _host.OpenCosmicWindow();
            ImGui.SameLine(0, LuminTheme.S(8));
            if (LuminButtons.Button("cosmic-open-safety", "Live 安全开关", FontAwesomeIcon.ShieldAlt, LuminButtonKind.Secondary, tooltip: "打开宇宙探索窗口的杂项设置页"))
                _host.OpenCosmicPage("misc");
            ImGui.SameLine(0, LuminTheme.S(8));
            if (LuminButtons.Button("cosmic-open-page", "查看状态", FontAwesomeIcon.ArrowRight, LuminButtonKind.Ghost))
                _selectedNavTab = NavCosmic;
        }

    }

    /// <summary>Combo over a fixed set of enum values with optional per-value availability.</summary>
    private static bool EnumCombo<T>(
        string id,
        ref T value,
        IReadOnlyList<T> values,
        Func<T, string> label,
        Func<T, bool>? isEnabled = null,
        Func<T, string?>? disabledReason = null)
        where T : struct, Enum
    {
        var changed = false;
        if (!ImGui.BeginCombo(id, label(value)))
            return false;

        foreach (var candidate in values)
        {
            var enabled = isEnabled?.Invoke(candidate) ?? true;
            var selected = EqualityComparer<T>.Default.Equals(candidate, value);
            using (LuminScope.Disabled(!enabled))
            {
                if (ImGui.Selectable(label(candidate), selected) && enabled && !selected)
                {
                    value = candidate;
                    changed = true;
                }
            }

            if (!enabled && disabledReason?.Invoke(candidate) is { } reason && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(reason);
            if (selected)
                ImGui.SetItemDefaultFocus();
        }

        ImGui.EndCombo();
        return changed;
    }
}
