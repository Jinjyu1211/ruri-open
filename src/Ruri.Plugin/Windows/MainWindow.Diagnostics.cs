using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Integrations;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 诊断: 状态 (system health + integrations), JSON tools and the offline solver preview.
public sealed partial class MainWindow
{
    private static readonly string[] DiagnosticsTabLabels = ["状态", "JSON", "求解器", "制作记录"];
    private int _diagnosticsTab;

    private void DrawDiagnosticsPage()
    {
        var chosen = LuminWidgets.ChoicePills(
            "##diagnosticsTabs",
            DiagnosticsTabLabels,
            _diagnosticsTab,
            width: MathF.Min(ImGui.GetContentRegionAvail().X, LuminTheme.S(440)));
        if (chosen is { } tab)
            _diagnosticsTab = tab;
        LuminLayout.Gap(LuminTheme.SpaceS);

        switch (_diagnosticsTab)
        {
            case 1:
                DrawRawJson();
                break;
            case 2:
                DrawSolverPreview();
                break;
            case 3:
                DrawCraftOutcomes();
                break;
            default:
                DrawDiagnosticStatusDashboard();
                break;
        }
    }

    private void DrawDiagnosticStatusDashboard()
    {
        var gameState = GetUiGameState();
        var safety = _securityGuard.CheckCanCraft(gameState, logFailure: false);
        var integrations = Integrations();
        var (availableIntegrations, integrationCount) = IntegrationOverviewPolicy.Count(integrations);
        var missingRequired = IntegrationOverviewPolicy.MissingRequired(integrations);

        var executorReady = _host.IsRecipeDataReady && _actionExecutor.IsLiveExecutionAvailable;
        LuminFeedback.StatTiles("diagnostic-summary",
        [
            new LuminStat(
                "游戏状态",
                gameState.IsLoggedIn ? gameState.CanCraft ? "已登录 · 可制作" : "已登录 · 当前阻塞" : "未登录",
                gameState.IsLoggedIn && gameState.CanCraft ? LuminTone.Good : LuminTone.Warn),
            new LuminStat(
                "本地执行器",
                executorReady ? "可逐动作执行" : "尚未就绪",
                executorReady ? LuminTone.Good : LuminTone.Warn,
                executorReady ? "配方数据已就绪，动作映射可用。" : "配方数据未就绪、动作映射未初始化或“启用本地制作”已关闭。"),
            new LuminStat(
                "外部插件",
                $"{availableIntegrations}/{integrationCount} 可用",
                missingRequired.Count == 0 ? LuminTone.Good : LuminTone.Warn,
                missingRequired.Count == 0 ? null : "对应功能需要但不可用：" + string.Join("、", missingRequired)),
            new LuminStat(
                "安全状态",
                _emergencyStop.IsTriggered ? "紧急停止已触发" : safety.CanProceed ? "检查通过" : "存在阻塞",
                _emergencyStop.IsTriggered ? LuminTone.Bad : safety.CanProceed ? LuminTone.Good : LuminTone.Warn,
                safety.CanProceed ? null : safety.BlockReason),
        ], 150f);

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("diagnostic-integrations"))
        {
            LuminLayout.CardTitle("外部插件", FontAwesomeIcon.Plug, "“可选”插件缺失时只影响对应的附加功能");
            var refreshWidth = LuminButtons.Width("刷新集成状态", FontAwesomeIcon.Sync);
            LuminLayout.SameLineRight(refreshWidth);
            var running = _host.IsOperationRunning;
            if (LuminButtons.Button(
                    "refresh-integrations",
                    "刷新集成状态",
                    FontAwesomeIcon.Sync,
                    LuminButtonKind.Secondary,
                    refreshWidth,
                    LuminTheme.SmallButtonHeight,
                    enabled: !running,
                    tooltip: "重新探测全部插件的状态。",
                    disabledReason: "有任务运行时不能刷新。"))
            {
                StartIntegrationProbe();
            }

            LuminLayout.Gap(LuminTheme.SpaceXs);
            var columns = new[]
            {
                LuminColumn.Fixed("插件", 150),
                LuminColumn.Fixed("状态", 76),
                LuminColumn.Fixed("版本", 80),
                LuminColumn.Fill("用于"),
                LuminColumn.Fill("详情"),
            };
            if (LuminTable.Begin("##integrationStatus", columns))
            {
                foreach (var entry in integrations)
                    DrawIntegrationRow(entry);
                LuminTable.End();
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("diagnostic-game"))
        {
            LuminLayout.CardTitle("游戏与安全", FontAwesomeIcon.ShieldAlt);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            DrawSafetyChecks(gameState);
            LuminLayout.Divider();
            DrawGameStateSummary(gameState);
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("diagnostic-observer"))
        {
            LuminLayout.CardTitle("制作观察器", FontAwesomeIcon.Stethoscope, "只读游戏观察，不发送动作");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            DrawCraftObserverDetails();
        }
    }

    private void DrawRawJson()
    {
        var locked = _host.IsOperationRunning || _emergencyStop.IsTriggered;
        using var card = LuminLayout.Card("raw-json");
        LuminLayout.CardTitle("高级 JSON 工具", FontAwesomeIcon.Code, "批量导入或导出订单");
        LuminWidgets.Caption("导入前会先校验格式，导入后替换“工作台 → 计划”中的订单（导入后可撤销）。");
        if (locked)
        {
            LuminFeedback.Banner(
                "json-locked",
                _emergencyStop.IsTriggered ? LuminTone.Bad : LuminTone.Warn,
                _emergencyStop.IsTriggered ? "紧急停止已触发，JSON 和订单列表已锁定。" : "当前任务运行期间已锁定 JSON 和订单列表。");
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        using (LuminScope.Disabled(locked))
        {
            var height = MathF.Max(LuminTheme.S(180), MathF.Min(LuminTheme.S(420), ImGui.GetContentRegionAvail().Y - LuminTheme.S(80)));
            ImGui.InputTextMultiline("##orderJson", ref _orderJson, 64 * 1024, new Vector2(-1, height));
            LuminLayout.Gap(LuminTheme.SpaceXs);
            if (LuminButtons.Button("json-import", "导入到计划", FontAwesomeIcon.FileImport, LuminButtonKind.Primary, tooltip: "校验后替换当前批量订单"))
                ImportJson();
            ImGui.SameLine(0, LuminTheme.S(8));
            if (LuminButtons.Button("json-export", "从当前计划生成", FontAwesomeIcon.FileExport, LuminButtonKind.Secondary))
            {
                RebuildJson();
                _statusMessage = "JSON 已重新生成。";
            }
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("json-copy", "复制", FontAwesomeIcon.Copy, LuminButtonKind.Ghost, tooltip: "复制 JSON 到剪贴板"))
        {
            ImGui.SetClipboardText(_orderJson);
            LuminShell.ToastShow("已复制 JSON", LuminShell.ToastKind.Success);
        }
    }
}
