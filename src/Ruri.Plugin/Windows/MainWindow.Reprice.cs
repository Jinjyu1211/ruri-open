using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Inventory;
using Ruri.ProgressionRuns;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 整理 page: 雇员改价 card.
public sealed partial class MainWindow
{
    private string _repriceItemInput = string.Empty;
    private IReadOnlyList<string> _repriceRetainers = [];

    private void DrawRepriceCard(bool running, ProgressionHub? hub)
    {
        LuminLayout.Gap(LuminTheme.SpaceS);
        using var card = LuminLayout.Card("inv-reprice");
        LuminLayout.CardTitle("雇员改价", FontAwesomeIcon.Tags, "改成比别人的最低价低 1 金币");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("逐个打开雇员查原服的价；同品质的才比，自己的雇员不算对手，已经最低的不动。不低于商店收购价，一次最多降一半，查不到价就不改。"
                             + "先预览，只改预览里要改的，改之前再查一次价。");
        using (LuminScope.Disabled(running))
        {
            var width = LuminLayout.FormRow("雇员", SettingsLabelWidth);
            ImGui.SetNextItemWidth(MathF.Min(width, LuminTheme.S(260)));
            DrawRepriceRetainerCombo(hub);
            DrawRepriceItemRow();
            SliderSetting("最多改", "一次最多改这么多个出售栏位。", "##repriceMax",
                () => _configuration.RepriceMaxChanges, v => _configuration.RepriceMaxChanges = v, 1, RepriceRunPolicy.MaxChangesLimit, "%d 个");
        }

        if (hub?.LastReprice is { } report)
            DrawRepriceReport(report);

        LuminLayout.Gap(LuminTheme.SpaceS);
        var filter = new RepriceFilter(_configuration.RepriceItemId, _configuration.RepriceRetainer);
        var max = _configuration.RepriceMaxChanges;
        var available = hub?.RepriceAvailable == true;
        var blocked = RepriceRunPolicy.BlockReason(hub?.LastReprice, filter, DateTimeOffset.UtcNow);
        if (LuminButtons.Button("reprice-preview", "预览", FontAwesomeIcon.Search, LuminButtonKind.Secondary, enabled: !running && available,
                tooltip: "去传唤铃打开雇员查价，不改。", disabledReason: available ? "已有任务在运行。" : "改价没有加载。"))
            TryStartProgression("改价预览", (h, ct) => h.RepriceAsync(false, filter, max, ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("reprice-start", "开始改价", FontAwesomeIcon.Play, LuminButtonKind.Warning, enabled: !running && available && blocked is null,
                disabledReason: !available ? "改价没有加载。" : running ? "已有任务在运行。" : blocked))
            TryStartProgression("改价", (h, ct) => h.RepriceAsync(true, filter, max, ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        DrawProgressionRunBar("reprice", "改价预览", "改价");
    }

    private void DrawRepriceRetainerCombo(ProgressionHub? hub)
    {
        var chosen = _configuration.RepriceRetainer;
        if (!ImGui.BeginCombo("##repriceRetainer", chosen.Length == 0 ? "全部" : chosen))
            return;
        if (ImGui.IsWindowAppearing())
        {
            _repriceRetainers = _host.RetainerListingService.ReadListingInventory().Retainers.Select(static r => r.Name)
                .Concat(hub?.LastReprice?.Decisions.Select(static d => d.Listing.RetainerName) ?? [])
                .Append(chosen)
                .Where(static name => name.Length > 0).Distinct().ToArray();
        }

        if (ImGui.Selectable("全部", chosen.Length == 0))
            SetRepriceRetainer(string.Empty);
        foreach (var name in _repriceRetainers)
        {
            if (ImGui.Selectable(name, name == chosen))
                SetRepriceRetainer(name);
        }

        if (_repriceRetainers.Count == 0)
            ImGui.TextColored(LuminTheme.TextMuted, "打开一次传唤铃后才知道有哪些雇员");
        ImGui.EndCombo();
    }

    private void SetRepriceRetainer(string name)
    {
        if (_configuration.RepriceRetainer == name)
            return;
        _configuration.RepriceRetainer = name;
        _host.SaveConfiguration();
    }

    private void DrawRepriceItemRow()
    {
        LuminLayout.FormRow("物品", SettingsLabelWidth);
        if (_configuration.RepriceItemId is var id && id != 0)
        {
            if (LuminButtons.Button("reprice-item", _itemCatalog.Find(id)?.Name ?? $"物品 {id}", FontAwesomeIcon.Times, LuminButtonKind.Ghost,
                    height: LuminTheme.SmallButtonHeight, tooltip: "点一下改回全部。"))
            {
                _configuration.RepriceItemId = 0;
                _host.SaveConfiguration();
            }

            return;
        }

        ImGui.SetNextItemWidth(LuminTheme.S(200));
        ImGui.InputTextWithHint("##repriceItem", "全部", ref _repriceItemInput, 64);
        ImGui.SameLine(0, LuminTheme.S(6));
        var text = _repriceItemInput.Trim();
        if (LuminButtons.Button("reprice-item-set", "只改这个", FontAwesomeIcon.Check, height: LuminTheme.SmallButtonHeight, enabled: text.Length > 0,
                tooltip: "输入物品 ID 或名称。")
            && _itemCatalog.Search(text, 1).FirstOrDefault() is { } entry)
        {
            _configuration.RepriceItemId = entry.ItemId;
            _repriceItemInput = string.Empty;
            _host.SaveConfiguration();
        }
    }

    private static void DrawRepriceReport(RepriceReport report)
    {
        var changes = report.Decisions.Where(static d => d.Action == RepriceAction.Set).ToArray();
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminFeedback.StatTiles("reprice-stats",
        [
            report.Go
                ? new LuminStat("改了", $"{report.Changed} 个", report.Changed > 0 ? LuminTone.Good : LuminTone.Neutral)
                : new LuminStat("会改", $"{changes.Length} 个", changes.Length > 0 ? LuminTone.Info : LuminTone.Neutral),
            new LuminStat("不变", $"{report.Decisions.Count - changes.Length} 个",
                Tooltip: string.Join("\n", report.Decisions.Where(static d => d.Action == RepriceAction.Keep).Take(40)
                    .Select(static d => $"{d.Listing.RetainerName} {d.Listing.Name}{(d.Listing.Hq ? "HQ" : string.Empty)}：{d.Reason}"))),
        ]);
        if (changes.Length > 0
            && LuminTable.Begin(
                "reprice-table",
                [LuminColumn.Fixed("雇员", 110), LuminColumn.Fill("物品", 3f), LuminColumn.Fixed("现价", 84, true), LuminColumn.Fixed("新价", 84, true), LuminColumn.Fill("原因", 2f)],
                ReportTableHeight(changes.Length)))
        {
            foreach (var d in changes)
            {
                LuminTable.PlainRow();
                ImGui.TableNextColumn();
                LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, d.Listing.RetainerName);
                ImGui.TableNextColumn();
                LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, $"{d.Listing.Name}{(d.Listing.Hq ? " HQ" : string.Empty)} ×{d.Listing.Quantity}");
                ImGui.TableNextColumn();
                LuminTable.NumberCell($"{d.Listing.Price:N0}", LuminTheme.TextMuted);
                ImGui.TableNextColumn();
                LuminTable.NumberCell($"{d.NewPrice:N0}", LuminPalette.ToneText(d.NewPrice < d.Listing.Price ? LuminTone.Warn : LuminTone.Good));
                ImGui.TableNextColumn();
                LuminWidgets.TextEllipsis(LuminTheme.TextSecondary, d.Reason);
            }

            LuminTable.End();
        }

        LuminWidgets.Caption($"{(report.Go ? "改价" : "预览")}于 {report.At.ToLocalTime():HH:mm}");
    }

    /// <summary>Short lists show every row; long ones scroll.</summary>
    private static float ReportTableHeight(int rows)
        => MathF.Min(LuminTheme.S(260), (rows + 1) * (ImGui.GetTextLineHeight() + LuminTheme.S(12)) + LuminTheme.S(8));
}
