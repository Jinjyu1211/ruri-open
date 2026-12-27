using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 工作台 → 计划: workflow stepper, batch order list, material strategy and the latest check.
public sealed partial class MainWindow
{
    private void DrawPlan()
    {
        var running = _host.IsOperationRunning;
        var emergency = _emergencyStop.IsTriggered;
        var planCheck = running && IsPlanCheckRunning;

        using (LuminLayout.Card("plan-workflow", fill: LuminTheme.Panel))
        {
            LuminFeedback.Stepper(
                "plan-steps",
                PlanWorkflowPolicy.Steps(_orders.Count, _lastResult?.Success, planCheck, running && !planCheck, HasPurchaseConfirmation));
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        var planLocked = running || emergency;
        if (planLocked)
        {
            var text = emergency
                ? "紧急停止已触发，计划编辑已锁定。"
                : planCheck
                    ? "计划检查中，计划编辑已锁定；可在顶部取消检查。"
                    : "任务执行中，计划编辑已锁定；可在顶部停止任务。";
            if (LuminFeedback.Banner("plan-locked", emergency ? LuminTone.Bad : LuminTone.Warn, text, running ? "查看运行状态" : null, actionIcon: FontAwesomeIcon.ChartBar))
                ShowWorkspaceTab(WorkspaceMonitor);
            LuminLayout.Gap(LuminTheme.SpaceXs);
        }

        DrawOrderListCard(planLocked);

        if (_orders.Count > 0)
        {
            LuminLayout.Gap(LuminTheme.SpaceS);
            using (LuminScope.Disabled(planLocked))
                DrawMarketStrategy();
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawPlanResult();
    }

    private void DrawPlanResult()
    {
        using var card = LuminLayout.Card("plan-result");
        var result = _lastResult;
        LuminLayout.CardTitle("检查结果", FontAwesomeIcon.ClipboardList, result is null ? null : $"{result.Plan.Steps.Count} 个步骤");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        // The next step of the workflow is offered right here (same gating and handlers as
        // the header buttons), so the check → execute loop needs no trip to the header.
        var actions = EvaluateWorkspaceActions(_host.IsOperationRunning, _emergencyStop.IsTriggered, HasPurchaseConfirmation);
        var orderMode = _configuration.OperationMode is OperationMode.Orders or OperationMode.PerpetualOrders;
        if (result == null)
        {
            if (_host.IsOperationRunning && IsPlanCheckRunning)
            {
                LuminFeedback.Loading("正在生成并验证计划…");
            }
            else if (_orders.Count > 0 && actions.CanPlan)
            {
                if (LuminFeedback.Banner(
                        "plan-check-cta",
                        LuminTone.Info,
                        "检查材料与执行步骤（不会购买或制作）；修改订单后需要重新检查。快捷键 Ctrl+Enter。",
                        "检查计划",
                        FontAwesomeIcon.ClipboardList,
                        LuminButtonKind.Primary,
                        FontAwesomeIcon.ClipboardList))
                {
                    StartDryRun();
                }
            }
            else
            {
                LuminWidgets.Caption(_orders.Count == 0
                    ? "添加订单后即可检查计划，查看材料与执行步骤。"
                    : actions.PlanGuard);
            }

            return;
        }

        if (result.Success)
        {
            var canStart = orderMode && actions.CanExecute;
            if (LuminFeedback.Banner(
                    "plan-ok",
                    LuminTone.Good,
                    canStart
                        ? "计划验证通过，可以开始执行（Ctrl+Shift+Enter）；需要采购时会先列出清单让你确认。"
                        : "计划验证通过。" + (string.IsNullOrWhiteSpace(actions.Guard) ? string.Empty : actions.Guard),
                    canStart ? UiText.OperationModeAction(_configuration.OperationMode) : null,
                    actionKind: LuminButtonKind.Primary,
                    actionIcon: FontAwesomeIcon.Play))
            {
                StartExternalExecution();
            }
        }
        else if (LuminFeedback.Banner(
                     "plan-blocked",
                     LuminTone.Bad,
                     FormatItemNames(result.ErrorMessage) ?? "计划存在阻塞，请查看下方原因，处理后重新检查。",
                     actions.CanPlan ? "重新检查" : null,
                     actionIcon: FontAwesomeIcon.Redo))
        {
            StartDryRun();
        }

        if (result.Plan.Steps.Count > 0)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            var compact = LuminTheme.ToDesign(ImGui.GetContentRegionAvail().X) < 700;
            var columns = compact ? PlanColumnsCompact : PlanColumnsWide;
            var height = MathF.Min(
                LuminTheme.S(340),
                ImGui.GetTextLineHeight() + LuminTheme.S(20) + (ImGui.GetTextLineHeight() + LuminTheme.S(14)) * result.Plan.Steps.Count);
            if (LuminTable.Begin(compact ? "##planTableCompact" : "##planTable", columns, MathF.Max(LuminTheme.S(90), height)))
            {
                for (var index = 0; index < result.Plan.Steps.Count; index++)
                {
                    var step = result.Plan.Steps[index];
                    var text = PlanRowTextFor(index, step);
                    var itemName = text.ItemName;
                    LuminTable.PlainRow();
                    ImGui.TableNextColumn();
                    LuminTable.NumberCell(text.Index, LuminTheme.TextMuted);
                    ImGui.TableNextColumn();
                    if (compact)
                    {
                        ImGui.TextColored(LuminTheme.TextSecondary, UiText.PlanStep(step.Type));
                        ImGui.SameLine(0, LuminTheme.S(6));
                        LuminWidgets.TextWrapped(LuminTheme.TextPrimary, itemName);
                    }
                    else
                    {
                        ImGui.TextColored(LuminTheme.TextSecondary, UiText.PlanStep(step.Type));
                        ImGui.TableNextColumn();
                        LuminWidgets.TextWrapped(LuminTheme.TextPrimary, itemName);
                    }

                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(text.Tooltip);
                    ImGui.TableNextColumn();
                    LuminTable.NumberCell(compact ? text.CompactQuantity : text.Quantity);
                    if (!compact)
                    {
                        ImGui.TableNextColumn();
                        LuminTable.NumberCell(text.Output, LuminTheme.TextSecondary);
                    }

                    ImGui.TableNextColumn();
                    DrawStepStatusChip(step);
                    if (step.FailureReason is { } reason)
                        LuminWidgets.TextWrapped(LuminPalette.ToneText(LuminTone.Bad), FormatItemNames(reason) ?? reason);
                }

                LuminTable.End();
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (!ImGui.CollapsingHeader($"详细检查与执行记录（{result.Timeline.Count}）"))
            return;
        if (ImGui.BeginChild("##timeline", new Vector2(0, LuminTheme.S(180)), true))
        {
            foreach (var entry in result.Timeline)
            {
                LuminIcons.Inline(entry.Success ? FontAwesomeIcon.CheckCircle : FontAwesomeIcon.TimesCircle, entry.Success ? LuminTheme.StatusGood : LuminTheme.StatusBad);
                ImGui.SameLine(0, LuminTheme.S(6));
                ImGui.TextColored(LuminTheme.TextPrimary, UiText.TimelinePhase(entry.Phase));
                LuminWidgets.TextWrapped(LuminTheme.TextSecondary, FormatItemNames(entry.Detail) ?? string.Empty);
                ImGui.Spacing();
            }
        }

        ImGui.EndChild();
    }

    private static readonly LuminColumn[] PlanColumnsCompact =
    [
        LuminColumn.Fixed("#", 30, true),
        LuminColumn.Fill("步骤 / 物品", 1.5f),
        LuminColumn.Fixed("数量", 70, true),
        LuminColumn.Fill("状态", 1.2f),
    ];

    private static readonly LuminColumn[] PlanColumnsWide =
    [
        LuminColumn.Fixed("#", 32, true),
        LuminColumn.Fixed("步骤", 96),
        LuminColumn.Fill("物品", 1.4f),
        LuminColumn.Fixed("操作数", 64, true),
        LuminColumn.Fixed("产出", 64, true),
        LuminColumn.Fill("状态 / 原因", 1.6f),
    ];

    private sealed record PlanRowText(
        PlanStep Step,
        bool CatalogReady,
        string Index,
        string ItemName,
        string Tooltip,
        string CompactQuantity,
        string Quantity,
        string Output);

    // Plan rows are redrawn every frame; their text only depends on the (immutable-identity)
    // step, its index and whether item names are available yet.
    private readonly List<PlanRowText?> _planRowTexts = new();

    private PlanRowText PlanRowTextFor(int index, PlanStep step)
    {
        var catalogReady = _itemCatalog.IsInitialized;
        while (_planRowTexts.Count <= index)
            _planRowTexts.Add(null);
        if (_planRowTexts[index] is { } cached
            && ReferenceEquals(cached.Step, step)
            && cached.CatalogReady == catalogReady)
        {
            return cached;
        }

        var text = new PlanRowText(
            step,
            catalogReady,
            (index + 1).ToString(),
            _itemCatalog.Find(step.ItemId)?.Name ?? $"物品 #{step.ItemId}",
            $"物品 ID {step.ItemId}",
            $"{step.Quantity}/{step.OutputQuantity}",
            step.Quantity.ToString("N0"),
            step.OutputQuantity.ToString("N0"));
        _planRowTexts[index] = text;
        return text;
    }

    private static void DrawStepStatusChip(PlanStep step)
    {
        var tone = step.Status switch
        {
            StepStatus.Completed => LuminTone.Good,
            StepStatus.Failed => LuminTone.Bad,
            StepStatus.InProgress => LuminTone.Info,
            StepStatus.Unsupported => LuminTone.Bad,
            StepStatus.Deferred or StepStatus.Skipped => LuminTone.Warn,
            _ => LuminTone.Neutral,
        };
        LuminFeedback.Chip(UiText.PlanStepStatus(step.Status), tone);
    }
}
