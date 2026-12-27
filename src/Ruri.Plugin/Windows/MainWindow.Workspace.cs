using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 工作台: 订单 (add items) → 计划 (adjust, check) → 运行状态 (monitor).
public sealed partial class MainWindow
{
    private const int WorkspaceOrders = 0;
    private const int WorkspacePlan = 1;
    private const int WorkspaceMonitor = 2;

    private static readonly string?[] WorkspaceTabTooltips =
    [
        "搜索物品，设置数量、品质与来源后加入批量订单。",
        "调整批量订单、检查材料与步骤，查看成本估算。",
        "当前任务、实时制作进度与安全状态。",
    ];

    private readonly string[] _workspaceTabLabels = new string[3];
    private int _workspaceTab;
    private int _workspaceTabLabelCount = -1;

    private void ShowWorkspaceTab(int tab)
    {
        _selectedNavTab = NavWorkspace;
        _workspaceTab = Math.Clamp(tab, WorkspaceOrders, WorkspaceMonitor);
    }

    private void DrawWorkspace()
    {
        if (_workspaceTabLabelCount != _orders.Count)
        {
            // Rebuilt only when the count changes (no per-frame string allocation).
            _workspaceTabLabelCount = _orders.Count;
            _workspaceTabLabels[0] = "订单";
            _workspaceTabLabels[1] = _orders.Count > 0 ? $"计划（{_orders.Count}）" : "计划";
            _workspaceTabLabels[2] = "运行状态";
        }

        // Tabs on the left, the run mode on the right: the mode decides what the header's
        // execute button starts, so it is switchable here instead of only in 设置 → 通用.
        var available = ImGui.GetContentRegionAvail().X;
        var modeWidth = ModeSelectorWidth();
        var rowStart = ImGui.GetCursorPos();
        var width = MathF.Min(available - modeWidth - LuminTheme.S(12), LuminTheme.S(420));
        var stackMode = width < LuminTheme.S(240);
        if (stackMode)
            width = MathF.Min(available, LuminTheme.S(420));
        var chosen = LuminWidgets.ChoicePills("##workspaceTabs", _workspaceTabLabels, _workspaceTab, tooltips: WorkspaceTabTooltips, width: width);
        if (chosen is { } tab)
            _workspaceTab = tab;
        if (!stackMode)
            ImGui.SetCursorPos(new Vector2(rowStart.X + available - modeWidth, rowStart.Y + (LuminTheme.SlotHeight(32f) - ImGui.GetFrameHeight()) * 0.5f));
        else
            LuminLayout.Gap(LuminTheme.SpaceXs);
        DrawModeSelector("workspace");
        if (!stackMode)
            ImGui.SetCursorPos(new Vector2(rowStart.X, rowStart.Y + LuminTheme.SlotHeight(32f) + ImGui.GetStyle().ItemSpacing.Y));
        LuminLayout.Gap(LuminTheme.SpaceS);

        var notice = ModeNoticePolicy.Describe(
            _configuration.OperationMode,
            _configuration.OperationMode == Core.Modes.OperationMode.Leveling && _host.LevelingAvailable,
            _configuration.LevelingTargetLevel,
            _configuration.LevelingJobId == 0 ? null : Core.Leveling.LevelingJobs.Name(_configuration.LevelingJobId));
        if (notice is { } modeNotice)
        {
            if (LuminFeedback.Banner("mode-notice", modeNotice.Tone, modeNotice.Text, "模式设置", actionIcon: FontAwesomeIcon.Cog))
                ShowSettingsSection(modeNotice.Section);
            LuminLayout.Gap(LuminTheme.SpaceS);
        }

        switch (_workspaceTab)
        {
            case WorkspacePlan:
                DrawPlan();
                break;
            case WorkspaceMonitor:
                DrawMonitor();
                break;
            default:
                DrawOrderEditor();
                break;
        }
    }
}
