using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Crafting;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using Ruri.Ui.Views;

namespace Ruri.Windows;

// 工作台 → 运行状态: what is running, live craft progress, safety checks and game state.
public sealed partial class MainWindow
{
    private void DrawMonitor()
    {
        var running = _host.IsOperationRunning;
        var emergency = _emergencyStop.IsTriggered;
        var confirming = HasPurchaseConfirmation;
        var status = WorkspaceActionPolicy.Status(emergency, confirming, running, running && IsPlanCheckRunning, _lastResult?.Success);

        using (LuminLayout.Card("monitor-status"))
        {
            LuminShell.StatusChip(status.Label, LuminPalette.Tone(status.Tone), status.Pulse);
            ImGui.SameLine(0, LuminTheme.S(10));
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(LuminTheme.TextPrimary, running ? ActiveOperationDisplayName : emergency ? "自动化已锁定" : "当前没有运行中的任务");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            var detail = running
                ? _statusMessage
                : emergency
                    ? _emergencyStop.TriggerReason ?? "等待确认并复位"
                    : _statusMessage;
            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, FormatItemNames(detail) ?? detail);
            if (running)
            {
                LuminWidgets.Caption(IsPlanCheckRunning
                    ? "正在检查计划，订单编辑和设置已锁定。停止请使用顶部“取消检查”。"
                    : "当前任务正在运行，订单编辑和设置已锁定。停止请使用顶部“停止任务”或“紧急停止”。");
            }
            else if (emergency)
            {
                LuminWidgets.TextWrapped(LuminPalette.ToneText(LuminTone.Warn), "请确认任务已经停止后，再在顶部点击“确认并复位”。");
            }
            else if (!confirming && _configuration.OperationMode is OperationMode.Orders or OperationMode.PerpetualOrders)
            {
                // Idle: point at the next step instead of leaving an empty status card.
                if (_orders.Count > 0)
                {
                    if (LuminButtons.Link("monitor-goto-plan", $"计划中有 {_orders.Count} 项订单，去检查并执行", FontAwesomeIcon.ArrowRight))
                        ShowWorkspaceTab(WorkspacePlan);
                }
                else if (LuminButtons.Link("monitor-goto-orders", "还没有订单，去添加", FontAwesomeIcon.ArrowRight))
                {
                    ShowWorkspaceTab(WorkspaceOrders);
                }
            }

            var metrics = _host.OrderMetrics;
            if (metrics.StartedAt is not null)
            {
                LuminLayout.Gap(LuminTheme.SpaceXs);
                LuminFeedback.StatTiles("monitor-metrics",
                [
                    new LuminStat(metrics.IsRunning ? "已花费（进行中）" : "已花费", UiFormat.Gil(metrics.ActualGil), metrics.IsRunning ? LuminTone.Info : LuminTone.Neutral),
                    new LuminStat("已用时间", UiFormat.Duration(metrics.ActualDuration)),
                    new LuminStat("待确认采购", metrics.PendingPurchaseCount.ToString(), metrics.PendingPurchaseCount > 0 ? LuminTone.Warn : LuminTone.Neutral),
                ]);
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        var craft = _host.CraftStateObserver.GetCurrentState();
        if (craft.IsCrafting || craft.IsPreparingToCraft)
        {
            using (LuminLayout.Card("monitor-craft"))
            {
                LuminLayout.CardTitle("当前制作", FontAwesomeIcon.Hammer, ResolveRecipeName(craft.RecipeId));
                LuminLayout.Gap(LuminTheme.SpaceXs);
                CraftProgressView.Draw(craft, showHeader: false);
            }

            LuminLayout.Gap(LuminTheme.SpaceS);
        }

        // The last execution result is read from the plugin, so it stays visible even after
        // fulfilled orders were removed (which invalidates the plan check on purpose).
        if (!running && _host.LastOrderResult is { } last)
        {
            using (LuminLayout.Card("monitor-last-run"))
            {
                LuminLayout.CardTitle("上次执行", FontAwesomeIcon.History, $"{last.Plan.Steps.Count} 个步骤");
                LuminLayout.Gap(LuminTheme.SpaceXs);
                if (last.Success)
                    LuminFeedback.Banner("last-run-ok", LuminTone.Good, "上次执行已完成。");
                else
                    LuminFeedback.Banner("last-run-failed", LuminTone.Bad, FormatItemNames(last.ErrorMessage) ?? "上次执行未完成，请查看记录。");
                if (last.Timeline.Count > 0 && ImGui.CollapsingHeader($"执行记录（{last.Timeline.Count}）##lastRunTimeline"))
                {
                    if (ImGui.BeginChild("##lastRunTimeline", new Vector2(0, LuminTheme.S(160)), true))
                    {
                        foreach (var entry in last.Timeline)
                        {
                            LuminIcons.Inline(entry.Success ? FontAwesomeIcon.CheckCircle : FontAwesomeIcon.TimesCircle, entry.Success ? LuminTheme.StatusGood : LuminTheme.StatusBad);
                            ImGui.SameLine(0, LuminTheme.S(6));
                            ImGui.TextColored(LuminTheme.TextPrimary, UiText.TimelinePhase(entry.Phase));
                            LuminWidgets.TextWrapped(LuminTheme.TextSecondary, FormatItemNames(entry.Detail) ?? string.Empty);
                        }
                    }

                    ImGui.EndChild();
                }
            }

            LuminLayout.Gap(LuminTheme.SpaceS);
        }

        var state = GetUiGameState();
        using (LuminLayout.Card("monitor-safety"))
        {
            LuminLayout.CardTitle("安全与游戏状态", FontAwesomeIcon.ShieldAlt);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            DrawSafetyChecks(state);
            LuminLayout.Divider();
            DrawGameStateSummary(state);
        }
    }

    private uint _resolvedRecipeId;
    private string? _resolvedRecipeName;

    private string ResolveRecipeName(uint? recipeId)
    {
        if (recipeId is not { } id)
            return "未知配方";
        // Only a resolved name is cached; the fallback is retried until the data is loaded.
        if (_resolvedRecipeName != null && _resolvedRecipeId == id)
            return _resolvedRecipeName;
        var recipe = _recipeProvider.GetRecipe(id);
        if (recipe != null && _itemCatalog.Find(recipe.ItemResultId) is { } item)
        {
            _resolvedRecipeId = id;
            _resolvedRecipeName = item.Name;
            return item.Name;
        }
        return $"配方 #{id}";
    }

    private void DrawSafetyChecks(GameState state)
    {
        var check = _securityGuard.CheckCanCraft(state, logFailure: false);
        if (check.CanProceed)
            LuminFeedback.Chip("安全检查通过", LuminTone.Good, FontAwesomeIcon.CheckCircle);
        else
            LuminFeedback.Chip("存在执行阻塞", LuminTone.Bad, FontAwesomeIcon.TimesCircle, check.BlockReason);
        ImGui.SameLine(0, LuminTheme.S(6));
        if (_emergencyStop.IsTriggered)
            LuminFeedback.Chip("紧急停止已触发", LuminTone.Bad, FontAwesomeIcon.StopCircle, _emergencyStop.TriggerReason);
        else
            LuminFeedback.Chip("紧急停止未触发", LuminTone.Neutral);

        if (!check.CanProceed && !string.IsNullOrWhiteSpace(check.BlockReason))
            LuminWidgets.TextWrapped(LuminPalette.ToneText(LuminTone.Bad), $"阻塞：{check.BlockReason}");
        if (_emergencyStop.IsTriggered && !string.IsNullOrWhiteSpace(_emergencyStop.TriggerReason))
            LuminWidgets.TextWrapped(LuminPalette.ToneText(LuminTone.Bad), $"紧急停止：{_emergencyStop.TriggerReason}");
    }

    private void DrawGameStateSummary(GameState state)
    {
        DrawFlagChip(state.IsLoggedIn ? "已登录" : "未登录", state.IsLoggedIn ? LuminTone.Good : LuminTone.Bad);
        DrawFlagChip(state.CanCraft ? "可制作" : "当前阻塞", state.CanCraft ? LuminTone.Good : LuminTone.Warn, sameLine: true);
        if (state.IsInCrafting)
            DrawFlagChip("制作中", LuminTone.Info, sameLine: true);
        if (state.IsInCombat)
            DrawFlagChip("战斗中", LuminTone.Warn, sameLine: true);
        if (state.IsInDuty)
            DrawFlagChip("副本中", LuminTone.Warn, sameLine: true);
        if (state.IsBetweenAreas)
            DrawFlagChip("切换区域", LuminTone.Warn, sameLine: true);

        LuminLayout.KeyValue("区域", $"{state.TerritoryName ?? "未知"}（{state.TerritoryId}）");
        LuminLayout.KeyValue("职业", $"{UiText.CraftJob(state.CurrentClassJobId)}  Lv.{state.CurrentLevel}");
        LuminLayout.KeyValue("背包空位", state.FreeInventorySlots.ToString(), state.FreeInventorySlots > 0 ? null : LuminPalette.ToneText(LuminTone.Bad));
        LuminLayout.KeyValue("装备耐久", $"{state.GearDurabilityPercent}%", state.GearDurabilityPercent >= 10 ? null : LuminPalette.ToneText(LuminTone.Bad));
    }

    private static void DrawFlagChip(string text, LuminTone tone, bool sameLine = false)
    {
        if (sameLine)
        {
            ImGui.SameLine(0, LuminTheme.S(6));
            if (ImGui.GetContentRegionAvail().X < LuminFeedback.ChipWidth(text))
                ImGui.NewLine();
        }

        LuminFeedback.Chip(text, tone);
    }

    private void DrawCraftObserverDetails()
    {
        var observedCraft = _host.CraftStateObserver.GetCurrentState();
        if (observedCraft is { IsAvailable: true, Step: { } step, Bounds: { } bounds })
        {
            LuminLayout.KeyValue("会话", $"{observedCraft.SessionId} / 版本 {observedCraft.Revision}");
            LuminLayout.KeyValue("配方", $"{observedCraft.RecipeId}（职业 {observedCraft.ClassJobId}）");
            LuminLayout.KeyValue("步骤", $"{step.Index} · {UiText.CraftCondition(step.Condition)}");
            LuminLayout.KeyValue("进度 / 品质", $"{step.Progress}/{bounds.MaxProgress} · {step.Quality}/{bounds.MaxQuality}");
            LuminLayout.KeyValue("耐久 / CP", $"{step.Durability}/{bounds.MaxDurability} · {step.RemainingCP}/{bounds.MaxCP}");
            LuminLayout.KeyValue("标志",
                $"准备 {observedCraft.IsPreparingToCraft} · 动作中 {observedCraft.IsActionExecuting} · 完成 {observedCraft.IsComplete} · 失败 {observedCraft.IsFailed} · 可执行 {observedCraft.CanExecuteAction}");
        }
        else
        {
            LuminWidgets.TextWrapped(
                LuminTheme.TextSecondary,
                observedCraft.IsAvailable
                    ? $"空闲（revision {observedCraft.Revision}）"
                    : observedCraft.ErrorMessage ?? "不可用");
        }
    }
}
