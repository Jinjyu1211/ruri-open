using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Dailies;
using Ruri.ProgressionRuns;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 票据 page: 老主顾 card.
public sealed partial class MainWindow
{
    private void DrawCustomDeliveryCard(bool running, ProgressionHub? hub)
    {
        LuminLayout.Gap(LuminTheme.SpaceS);
        using var card = LuminLayout.Card("custom-delivery");
        LuminLayout.CardTitle("老主顾", FontAwesomeIcon.UserFriends, "每周 12 次，每位最多 6 次，交制作的收藏品换工票");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("好感高的先去。缺的材料按工作台的采购规则买，做完当场交；工票会超上限就停。");

        if (hub?.LastCustomDeliveries is { } view)
        {
            var unlocked = view.Rows.Where(static row => row.Unlocked).ToArray();
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.StatTiles("cd-stats",
            [
                new LuminStat("本周剩余", $"{view.Remaining}/{CustomDeliveries.WeeklyTotal}", view.Remaining > 0 ? LuminTone.Info : LuminTone.Good),
                new LuminStat("这次会交", $"{view.Rows.Sum(static row => row.Planned)} 次"),
                new LuminStat("已解锁", $"{unlocked.Length}/{view.Rows.Count}",
                    Tooltip: unlocked.Length == view.Rows.Count ? null : "没解锁：" + string.Join("、", view.Rows.Where(static row => !row.Unlocked).Select(static row => row.Npc.Name))),
            ]);
            if (unlocked.Length > 0
                && LuminTable.Begin("cd-table", [LuminColumn.Fill("老主顾", 2f), LuminColumn.Fill("地点", 2f), LuminColumn.Fixed("好感", 60), LuminColumn.Fixed("已交", 60), LuminColumn.Fixed("这次", 70)]))
            {
                foreach (var row in unlocked)
                {
                    LuminTable.PlainRow();
                    ImGui.TableNextColumn();
                    LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, row.Npc.Name);
                    ImGui.TableNextColumn();
                    LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, row.Npc.Zone);
                    ImGui.TableNextColumn();
                    ImGui.TextColored(LuminTheme.TextSecondary, row.Rank > 0 ? $"{row.Rank} 级" : "—");
                    ImGui.TableNextColumn();
                    ImGui.TextColored(LuminTheme.TextSecondary, $"{row.Used}/{CustomDeliveries.PerClient}");
                    ImGui.TableNextColumn();
                    if (row.Planned > 0)
                        ImGui.TextColored(LuminPalette.ToneText(LuminTone.Info), $"交 {row.Planned}");
                    else
                        ImGui.TextColored(LuminTheme.TextMuted, "—");
                }

                LuminTable.End();
            }

            LuminWidgets.Caption($"读取于 {view.ReadAt.ToLocalTime():HH:mm}");
        }

        LuminLayout.Gap(LuminTheme.SpaceS);
        if (LuminButtons.Button("cd-preview", "看看会交给谁", FontAwesomeIcon.Search, LuminButtonKind.Secondary, enabled: !running && hub is not null))
            TryStartProgression("读取老主顾", (h, ct) => h.PreviewCustomDeliveriesAsync(ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("cd-start", "开始老主顾", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && hub is not null))
            TryStartProgression("老主顾", (h, ct) => h.RunCustomDeliveriesAsync(ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        DrawProgressionRunBar("cd", "读取老主顾", "老主顾");
    }
}
