using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Modes;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// Persistent chrome: the status header (state, latest message, check/execute and the
// always-reachable stop / emergency-stop controls) and the rail footer.
public sealed partial class MainWindow
{
    private float RailFooterHeight => ImGui.GetTextLineHeight() + LuminTheme.S(11);

    private bool IsPlanCheckRunning => _host.ActiveOperationKind == PluginOperationKind.PlanCheck;

    private string ActiveOperationDisplayName => IsPlanCheckRunning
        ? "计划检查"
        : UiText.OperationName(_host.ActiveOperationName);

    /// <summary>
    /// Same decision the header always used, now through the pure policy. Mode-specific
    /// probes (observer, IPC status) are only read for the mode that needs them.
    /// </summary>
    private WorkspaceActionState EvaluateWorkspaceActions(bool running, bool emergency, bool confirming, bool? planCheckRunning = null)
    {
        var mode = _configuration.OperationMode;
        return WorkspaceActionPolicy.Evaluate(new WorkspaceActionInput(
            running,
            planCheckRunning ?? IsPlanCheckRunning,
            emergency,
            confirming,
            mode,
            _host.IsRecipeDataReady,
            _host.IsItemCatalogReady,
            _orders.Count,
            _lastResult?.Success,
            mode == OperationMode.Assist && _host.CraftStateObserver.GetCurrentState().HasUsableStep,
            mode == OperationMode.Assist && _actionExecutor.IsLiveExecutionAvailable,
            mode == OperationMode.Leveling && _host.LevelingAvailable));
    }

    /// <summary>Everything the header says, composed in one place (see <see cref="ComposeHeaderStatus"/>).</summary>
    private readonly record struct HeaderStatus(
        string Label,
        LuminTone Tone,
        bool Pulse,
        string Message,
        LuminTone MessageTone,
        string Hint,
        LuminTone HintTone,
        FontAwesomeIcon HintIcon,
        string? Banner,
        LuminTone BannerTone);

    /// <summary>
    /// Single composition point for the header's chip, status line, next-step hint and an
    /// optional banner above it. Extend here (e.g. stopping/stalled states, the current
    /// phase, an abandoned-operation notice) without touching the header layout.
    /// </summary>
    private HeaderStatus ComposeHeaderStatus(
        bool running,
        bool emergency,
        bool confirming,
        bool planCheckRunning,
        PluginOperationStatus? operationStatus,
        in WorkspaceActionState actions)
    {
        var planCheck = running && planCheckRunning;
        var status = WorkspaceActionPolicy.Status(emergency, confirming, running, planCheck, _lastResult?.Success);
        var message = emergency
            ? _emergencyStop.TriggerReason ?? "等待确认并复位"
            : confirming
                ? "请核对采购物品、数量与单价上限，确认后才会启动订单。"
                : running
                    ? RunningHeaderMessage(planCheckRunning ? "计划检查" : UiText.OperationName(_host.ActiveOperationName), _statusMessage)
                    : _statusMessage;
        var hintTone = emergency ? LuminTone.Bad
            : confirming ? LuminTone.Warn
            : running ? LuminTone.Info
            : LuminTone.Neutral;
        var hintIcon = emergency ? FontAwesomeIcon.ExclamationTriangle
            : running ? FontAwesomeIcon.HourglassHalf
            : FontAwesomeIcon.InfoCircle;
        // Watchdog overlay: stopping chip, current phase / stop progress in the hint line,
        // and a banner for a suspected stall or a force-released (abandoned) operation.
        var watch = OperationWatchPolicy.Describe(running, operationStatus, _host.LastAbandonedOperation);
        if (watch.ChipLabel is { } chipLabel && !emergency)
            status = new WorkspaceStatus(chipLabel, watch.ChipTone, watch.ChipPulse);
        var hint = actions.Guard;
        if (watch.Hint is { } watchHint && !emergency)
        {
            hint = watchHint;
            hintTone = watch.HintTone;
        }

        return new HeaderStatus(
            status.Label,
            status.Tone,
            status.Pulse,
            FormatItemNames(message) ?? string.Empty,
            emergency ? LuminTone.Bad : LuminTone.Neutral,
            hint,
            hintTone,
            hintIcon,
            watch.Banner,
            watch.BannerTone);
    }

    private string? _runningMessageName;
    private string? _runningMessageStatus;
    private string _runningMessage = string.Empty;

    private string RunningHeaderMessage(string operationName, string? statusMessage)
    {
        if (!string.Equals(operationName, _runningMessageName, StringComparison.Ordinal)
            || !string.Equals(statusMessage, _runningMessageStatus, StringComparison.Ordinal))
        {
            _runningMessageName = operationName;
            _runningMessageStatus = statusMessage;
            _runningMessage = $"{operationName} · {statusMessage}";
        }

        return _runningMessage;
    }

    private void DrawStatusHeader()
    {
        // One read of the operation state per frame, shared by every header decision below.
        var running = _host.IsOperationRunning;
        var emergency = _emergencyStop.IsTriggered;
        var confirming = HasPurchaseConfirmation;
        var planCheckRunning = IsPlanCheckRunning;
        var operationStatus = _host.ActiveOperationStatus;
        var planCheck = running && planCheckRunning;
        var actions = EvaluateWorkspaceActions(running, emergency, confirming, planCheckRunning);
        var header = ComposeHeaderStatus(running, emergency, confirming, planCheckRunning, operationStatus, actions);
        if (header.Banner is { } banner)
        {
            LuminFeedback.Banner("header-banner", header.BannerTone, banner);
            LuminLayout.Gap(LuminTheme.SpaceXs);
        }

        var checkLabel = planCheck ? "检查中…" : "检查计划";
        var executeLabel = UiText.OperationModeAction(_configuration.OperationMode);
        var stopping = running && operationStatus?.IsStopping == true;
        var stopLabel = stopping ? "停止中…" : planCheckRunning ? "取消检查" : "停止任务";
        var gap = LuminTheme.S(8);
        var checkWidth = LuminButtons.Width(checkLabel, FontAwesomeIcon.ClipboardList);
        var executeWidth = LuminButtons.Width(executeLabel, FontAwesomeIcon.Play);
        var stopWidth = running ? LuminButtons.Width(stopLabel, FontAwesomeIcon.Stop) : 0f;
        var ackWidth = emergency && !running ? LuminButtons.Width("确认并复位", FontAwesomeIcon.Undo) : 0f;
        var emergencyWidth = LuminButtons.Width("紧急停止", FontAwesomeIcon.StopCircle);
        var actionsWidth = checkWidth + executeWidth + emergencyWidth + gap * 2f
            + (stopWidth > 0 ? stopWidth + gap : 0f)
            + (ackWidth > 0 ? ackWidth + gap : 0f);

        using (LuminLayout.Card("statusHeader", fill: LuminTheme.Panel, padding: new Vector2(12, 9)))
        {
            var available = ImGui.GetContentRegionAvail().X;
            var chipWidth = LuminShell.StatusChipWidth(header.Label);
            var singleRow = HeaderLayoutPolicy.UseSingleRow(
                available, chipWidth, actionsWidth, gap, LuminTheme.S(HeaderLayoutPolicy.MinimumMessageWidth));
            var rowStartX = ImGui.GetCursorPosX();
            var rowTop = ImGui.GetCursorPosY();
            var buttonHeight = LuminTheme.ButtonHeight;
            var chipHeight = ImGui.GetTextLineHeight() + LuminTheme.S(10);
            var rowHeight = singleRow ? MathF.Max(buttonHeight, chipHeight) : chipHeight;

            ImGui.SetCursorPosY(rowTop + (rowHeight - chipHeight) * 0.5f);
            LuminShell.StatusChip(header.Label, LuminPalette.Tone(header.Tone), header.Pulse);
            ImGui.SameLine(0, gap + LuminTheme.S(2));
            ImGui.SetCursorPosY(rowTop + (rowHeight - ImGui.GetTextLineHeight()) * 0.5f);
            var messageWidth = singleRow
                ? available - chipWidth - actionsWidth - gap * 3f
                : available - chipWidth - gap * 2f;
            LuminWidgets.TextEllipsis(
                header.MessageTone == LuminTone.Neutral ? LuminTheme.TextSecondary : LuminPalette.ToneText(header.MessageTone),
                header.Message,
                MathF.Max(LuminTheme.S(40), messageWidth));

            if (singleRow)
            {
                // No SameLine: the buttons would share the chip's line, which starts lower than the
                // first button, and the ones after it would be drawn from there.
                // 2px slack: summed widths are rounded per button, and SameLineIfFits must never
                // push the emergency stop onto a second line because of a fraction of a pixel.
                ImGui.SetCursorPos(new Vector2(rowStartX + available - actionsWidth - 2f, rowTop + (rowHeight - buttonHeight) * 0.5f));
            }
            else
            {
                ImGui.SetCursorPosY(rowTop + rowHeight + LuminTheme.S(8));
                var room = ImGui.GetContentRegionAvail().X;
                if (room > actionsWidth)
                    ImGui.SetCursorPosX(rowStartX + room - actionsWidth);
            }

            DrawHeaderCommands(actions, running, stopping, emergency, checkLabel, checkWidth, executeLabel, executeWidth, stopLabel, stopWidth, ackWidth, emergencyWidth);
            if (singleRow)
                ImGui.SetCursorPosY(MathF.Max(ImGui.GetCursorPosY(), rowTop + rowHeight + ImGui.GetStyle().ItemSpacing.Y));

            if (!string.IsNullOrWhiteSpace(header.Hint))
            {
                var hintColor = header.HintTone == LuminTone.Neutral ? LuminTheme.TextMuted : LuminPalette.Tone(header.HintTone);
                ImGui.Dummy(new Vector2(0, LuminTheme.S(1)));
                LuminIcons.Inline(header.HintIcon, hintColor);
                ImGui.SameLine(0, LuminTheme.S(7));
                LuminWidgets.TextEllipsis(
                    header.HintTone == LuminTone.Neutral ? LuminTheme.TextMuted : LuminPalette.ToneText(header.HintTone),
                    header.Hint);
            }
        }

        // Shortcut gating is unchanged: press edge only, focused window, no text input or
        // popup, and the live running/latched state after this frame's button handling.
        var io = ImGui.GetIO();
        var shortcut = WorkspaceShortcutPolicy.Resolve(
            io.KeyCtrl,
            io.KeyShift,
            ImGui.IsKeyPressed(ImGuiKey.Enter, false),
            ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows),
            io.WantTextInput || ImGui.IsAnyItemActive(),
            ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel),
            actions.CanPlan && !_host.IsOperationRunning && !_emergencyStop.IsTriggered,
            actions.CanExecute && !_host.IsOperationRunning && !_emergencyStop.IsTriggered);
        if (shortcut == WorkspaceShortcut.CheckPlan)
            StartDryRun();
        else if (shortcut == WorkspaceShortcut.Execute)
            StartExternalExecution();

        ImGui.Dummy(new Vector2(0, LuminTheme.S(2)));
    }

    private void DrawHeaderCommands(
        WorkspaceActionState actions,
        bool running,
        bool stopping,
        bool emergency,
        string checkLabel,
        float checkWidth,
        string executeLabel,
        float executeWidth,
        string stopLabel,
        float stopWidth,
        float ackWidth,
        float emergencyWidth)
    {
        if (LuminButtons.Button(
                "header-check",
                checkLabel,
                FontAwesomeIcon.ClipboardList,
                LuminButtonKind.Secondary,
                checkWidth,
                enabled: actions.CanPlan,
                tooltip: "只检查材料和执行步骤，不购买、不制作（Ctrl+Enter）",
                disabledReason: actions.PlanGuard))
        {
            StartDryRun();
        }

        LuminWidgets.SameLineIfFits(executeWidth);
        if (LuminButtons.Button(
                "header-execute",
                executeLabel,
                FontAwesomeIcon.Play,
                LuminButtonKind.Primary,
                executeWidth,
                enabled: actions.CanExecute,
                tooltip: "启动当前模式；需要采购时先核对清单（Ctrl+Shift+Enter）",
                disabledReason: actions.Guard))
        {
            StartExternalExecution();
        }

        if (running)
        {
            LuminWidgets.SameLineIfFits(stopWidth);
            if (LuminButtons.Button(
                    "header-stop",
                    stopLabel,
                    FontAwesomeIcon.Stop,
                    LuminButtonKind.Secondary,
                    stopWidth,
                    enabled: !stopping,
                    tooltip: "请求结束当前任务，等待正在进行的操作安全退出",
                    disabledReason: "已请求停止，正在等待当前操作安全退出；需要立即停止时请用紧急停止。"))
            {
                _host.CancelActiveOperation();
                _statusMessage = "已请求停止，正在等待当前操作退出…";
                LuminShell.ToastShow("已请求停止", LuminShell.ToastKind.Warning);
            }
        }
        else if (emergency)
        {
            LuminWidgets.SameLineIfFits(ackWidth);
            if (LuminButtons.Button(
                    "header-ack",
                    "确认并复位",
                    FontAwesomeIcon.Undo,
                    LuminButtonKind.Warning,
                    ackWidth,
                    tooltip: "确认自动化已经停止后解除锁定，之后才能再次启动。"))
            {
                // Same guarded reset as "/ruri ack": refused while a force-released task is alive.
                if (_host.TryAcknowledgeEmergencyStop(out var blockedReason))
                {
                    _statusMessage = "紧急停止已复位。";
                    LuminShell.ToastShow("紧急停止已复位", LuminShell.ToastKind.Success);
                }
                else
                {
                    _statusMessage = blockedReason ?? "暂时不能复位紧急停止。";
                    LuminShell.ToastShow("暂时不能复位", LuminShell.ToastKind.Warning);
                }
            }
        }

        LuminWidgets.SameLineIfFits(emergencyWidth);
        if (LuminButtons.Button(
                "header-emergency",
                "紧急停止",
                FontAwesomeIcon.StopCircle,
                LuminButtonKind.Emergency,
                emergencyWidth,
                tooltip: "停止全部自动化并锁定运行，确认并复位后才能继续"))
        {
            _host.TriggerEmergencyStop("用户在主窗口点击了紧急停止");
            _statusMessage = "紧急停止已触发。";
            LuminShell.ToastShow("紧急停止已触发", LuminShell.ToastKind.Error);
        }
    }

    /// <summary>Bottom of the navigation rail: the plugin version (opens 更新内容; dot until that was opened for this version).</summary>
    private void DrawRailFooter()
    {
        var size = ImGui.GetContentRegionAvail();
        var pos = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();
        var inset = LuminTheme.S(5);
        var rowSize = new Vector2(size.X - inset * 2f, MathF.Floor(size.Y - inset));
        drawList.AddLine(
            new Vector2(pos.X + LuminTheme.S(10), pos.Y + 0.5f),
            new Vector2(pos.X + size.X - LuminTheme.S(10), pos.Y + 0.5f),
            LuminTheme.Col(LuminTheme.Border),
            1f);

        if (RailFooterRow("version", pos + new Vector2(inset, 1f), rowSize, VersionLabel, LuminTheme.TextMuted,
                ChangelogUnseen ? LuminTone.Accent : null, "更新内容"))
        {
            ShowChangelog();
        }
    }

    private static bool RailFooterRow(string id, Vector2 pos, Vector2 size, string text, Vector4 color, LuminTone? dot, string tooltip)
    {
        ImGui.SetCursorScreenPos(pos);
        var clicked = ImGui.InvisibleButton("##footer-" + id, size);
        var drawList = ImGui.GetWindowDrawList();
        if (ImGui.IsItemHovered())
        {
            LuminDraw.RectFilled(drawList, pos, pos + size, LuminTheme.Col(LuminTheme.Widget), LuminTheme.S(LuminTheme.RadiusSm));
            ImGui.SetTooltip(tooltip);
        }

        // Dot and text are centred together; the dot never pushes the text out of the rail.
        var dotSpace = dot is null ? 0f : LuminTheme.S(14);
        var width = ImGui.CalcTextSize(text).X;
        var x = MathF.Round(pos.X + MathF.Max(0f, (size.X - width - dotSpace) * 0.5f));
        var y = MathF.Round(pos.Y + (size.Y - ImGui.GetTextLineHeight()) * 0.5f);
        if (dot is { } tone)
            LuminFeedback.DotAt(drawList, new Vector2(x + LuminTheme.S(4), pos.Y + size.Y * 0.5f), tone);
        drawList.AddText(new Vector2(x + dotSpace, y), LuminTheme.Col(color), text);
        return clicked;
    }
}
