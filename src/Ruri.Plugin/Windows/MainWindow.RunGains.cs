using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Inventory;
using Ruri.ProgressionRuns;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 整理 page: 清理新物品 card.
public sealed partial class MainWindow
{
    private static readonly (GainDisposition Action, string Label, LuminTone Tone)[] GainActions =
    [
        (GainDisposition.TurnIn, "上交", LuminTone.Info),
        (GainDisposition.List, "上架", LuminTone.Info),
        (GainDisposition.Discard, "丢弃", LuminTone.Warn),
        (GainDisposition.Keep, "保留", LuminTone.Neutral),
    ];

    private void DrawRunGainsCard(bool running, ProgressionHub? hub)
    {
        LuminLayout.Gap(LuminTheme.SpaceS);
        using var card = LuminLayout.Card("inv-gains");
        LuminLayout.CardTitle("清理新物品（测试）", FontAwesomeIcon.Broom, "只动 24 小时内任务新得到的，原来就有的不动");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("收藏品上交，卖得掉的让雇员上架，没人买的普通物品丢弃（不可撤销）。套装、工作台订单要用的和各处设了保留的不动，拿不准的也不动。");
        using (LuminScope.Disabled(running))
        {
            SwitchSetting("背包快满时自动清理", "任务开始前背包少于 5 格空位就先清理一次。",
                () => _configuration.CleanRunGains, v => _configuration.CleanRunGains = v);
        }

        var preview = hub?.LastGainPreview ?? [];
        if (preview.Count > 0)
            DrawGainPreview(preview);

        LuminLayout.Gap(LuminTheme.SpaceS);
        var ready = preview.Any(static row => row.Action != GainDisposition.Keep);
        if (LuminButtons.Button("gains-preview", "预览", FontAwesomeIcon.Search, LuminButtonKind.Secondary, enabled: !running && hub is not null))
        {
            TryStartProgression("清理新物品预览", async (h, ct) =>
            {
                var text = await h.CleanGainsAsync(false, ct).ConfigureAwait(false);
                var kept = h.LastGainPreview.Count(static row => row.Action == GainDisposition.Keep);
                return h.LastGainPreview.Count == 0 ? text : $"会处理 {h.LastGainPreview.Count - kept} 种，保留 {kept} 种。";
            });
        }

        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("gains-start", "开始清理", FontAwesomeIcon.Play, LuminButtonKind.Warning, enabled: !running && hub is not null && ready,
                disabledReason: running ? "已有任务在运行。" : preview.Count > 0 ? "没有要处理的。" : "先预览。"))
            TryStartProgression("清理新物品", (h, ct) => h.CleanGainsAsync(true, ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        DrawProgressionRunBar("gains", "清理新物品预览", "清理新物品");
    }

    private static void DrawGainPreview(IReadOnlyList<GainPreviewRow> preview)
    {
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminFeedback.StatTiles("gains-stats", GainActions
            .Select(action => (action.Label, action.Tone, Count: preview.Count(row => row.Action == action.Action)))
            .Select(static x => new LuminStat(x.Label, $"{x.Count} 种", x.Count > 0 ? x.Tone : LuminTone.Neutral))
            .ToArray());
        if (!LuminTable.Begin(
                "gains-table",
                [LuminColumn.Fill("物品", 2f), LuminColumn.Fixed("数量", 64, true), LuminColumn.Fixed("处理", 70), LuminColumn.Fill("原因", 2f)],
                ReportTableHeight(preview.Count)))
            return;
        foreach (var (action, label, tone) in GainActions)
        {
            foreach (var row in preview)
            {
                if (row.Action != action)
                    continue;
                LuminTable.PlainRow();
                ImGui.TableNextColumn();
                LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, row.Name);
                ImGui.TableNextColumn();
                LuminTable.NumberCell($"{row.Quantity:N0}", LuminTheme.TextSecondary);
                ImGui.TableNextColumn();
                ImGui.TextColored(tone == LuminTone.Neutral ? LuminTheme.TextMuted : LuminPalette.ToneText(tone), label);
                ImGui.TableNextColumn();
                LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, row.Reason);
            }
        }

        LuminTable.End();
    }
}
