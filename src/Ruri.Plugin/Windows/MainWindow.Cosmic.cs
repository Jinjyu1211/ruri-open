using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 宇宙探索: entry page for the cosmic exploration module (src/Ruri.Cosmic). The module keeps its own
// window and settings; this page shows its state, its plugins and the ways in.
public sealed partial class MainWindow
{
    private void DrawCosmicPage()
    {
        var status = _host.CosmicStatus;
        var summary = CosmicPagePolicy.Describe(status);

        using (LuminLayout.Card("cosmic-summary"))
        {
            LuminLayout.CardTitle("宇宙探索", FontAwesomeIcon.Rocket);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Chip(summary.Chip, summary.Tone, alignToFrame: true);
            if (status is not null)
            {
                ImGui.SameLine(0, LuminTheme.S(6));
                LuminFeedback.Chip(
                    status.LiveEnabled ? "Live 已开启" : "Live 未开启",
                    status.LiveEnabled ? LuminTone.Good : LuminTone.Warn,
                    tooltip: status.LiveEnabled ? "会在游戏内实际操作。" : "只读状态、不发送任何操作。",
                    alignToFrame: true);
            }

            ImGui.SameLine(0, LuminTheme.S(10));
            ImGui.AlignTextToFramePadding();
            LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, summary.Headline);

            if (summary.Warning is { } warning)
            {
                LuminLayout.Gap(LuminTheme.SpaceXs);
                if (LuminFeedback.Banner("cosmic-warning", LuminTone.Warn, warning, status is { LiveEnabled: false } ? "打开安全设置" : null, actionIcon: FontAwesomeIcon.ShieldAlt))
                    _host.OpenCosmicPage("misc");
            }

            LuminLayout.Gap(LuminTheme.SpaceS);
            using (LuminScope.Disabled(status is null))
            {
                if (LuminButtons.Button("cosmic-open", "打开宇宙探索窗口", FontAwesomeIcon.ExternalLinkAlt, LuminButtonKind.Primary, tooltip: "也可以输入 /rcosmic"))
                    _host.OpenCosmicWindow();
                ImGui.SameLine(0, LuminTheme.S(8));
                if (LuminButtons.Button("cosmic-missions", "任务设置", FontAwesomeIcon.ListUl, LuminButtonKind.Secondary))
                    _host.OpenCosmicPage("missions");
                ImGui.SameLine(0, LuminTheme.S(8));
                if (LuminButtons.Button("cosmic-agenda", "议程", FontAwesomeIcon.CalendarAlt, LuminButtonKind.Secondary))
                    _host.OpenCosmicPage("agenda");
                ImGui.SameLine(0, LuminTheme.S(8));
                if (LuminButtons.Button(
                        "cosmic-stop",
                        "停止宇宙探索",
                        FontAwesomeIcon.Stop,
                        LuminButtonKind.Warning,
                        enabled: status?.Running == true,
                        tooltip: "让宇宙探索在当前步骤结束后退出",
                        disabledReason: "宇宙探索没有在运行。"))
                {
                    _host.StopCosmic();
                    _statusMessage = "已请求停止宇宙探索。";
                    LuminShell.ToastShow("已请求停止宇宙探索", LuminShell.ToastKind.Warning);
                }
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        using (LuminLayout.Card("cosmic-deps"))
        {
            LuminLayout.CardTitle("依赖插件", FontAwesomeIcon.Plug);
            LuminLayout.Gap(LuminTheme.SpaceXs);
            if (status is null || status.Dependencies.Count == 0)
            {
                LuminWidgets.Caption("宇宙探索模块未加载，无法读取依赖状态。");
            }
            else if (LuminTable.Begin(
                         "##cosmicDeps",
                         [LuminColumn.Fixed("插件", 150), LuminColumn.Fixed("需要", 64), LuminColumn.Fixed("状态", 128), LuminColumn.Fill("用于")]))
            {
                foreach (var dependency in status.Dependencies)
                {
                    LuminTable.PlainRow();
                    ImGui.TableNextColumn();
                    ImGui.TextColored(LuminTheme.TextPrimary, dependency.Name);
                    ImGui.TableNextColumn();
                    ImGui.TextColored(dependency.Required ? LuminTheme.TextPrimary : LuminTheme.TextMuted, dependency.Required ? "必需" : "可选");
                    ImGui.TableNextColumn();
                    LuminFeedback.Chip(
                        dependency.Status ?? (dependency.Available ? "可用" : "不可用"),
                        dependency.Available ? LuminTone.Good : dependency.Required ? LuminTone.Bad : LuminTone.Neutral);
                    ImGui.TableNextColumn();
                    LuminWidgets.TextWrapped(LuminTheme.TextSecondary, dependency.Purpose);
                }

                LuminTable.End();
            }
        }
    }
}
