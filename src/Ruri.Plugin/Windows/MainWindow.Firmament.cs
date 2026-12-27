using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Progression;
using Ruri.ProgressionRuns;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// 天穹街 / 云冠群岛 card on the 肝武 page.
public sealed partial class MainWindow
{
    private int? _skybuilderScrips;
    private Task? _skybuilderRead;
    private int _firmamentShopIndex;
    private int _firmamentShopQuantity = 1;

    private void DrawFirmamentCard()
    {
        var running = _host.IsOperationRunning;
        var hub = _host.Progression;
        using var card = LuminLayout.Card("firmament");
        LuminLayout.CardTitle("天穹街 / 云冠群岛", FontAwesomeIcon.Cloud, "制作职业做重建交纳（练级或刷振兴票），采矿/园艺进云冠采集再检验");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (hub is null)
        {
            LuminWidgets.Caption("功能没有加载（看诊断页的日志）。");
            return;
        }

        if (_skybuilderScrips is null && _skybuilderRead is not { IsCompleted: false })
            _skybuilderRead = Task.Run(async () =>
            {
                try
                {
                    _skybuilderScrips = await hub.ReadSkybuilderScripsAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    _skybuilderScrips = -1;
                }
            });
        LuminWidgets.Caption(_skybuilderScrips is { } scrips and >= 0 ? $"天穹街振兴票 {scrips}/10000" : "正在读取振兴票…");

        var jobs = _configuration.FirmamentJobs;
        // Dalamud's config loader appends saved list entries to the default ones: drop the copies.
        if (jobs.Distinct().Count() != jobs.Count)
        {
            var unique = jobs.Distinct().ToList();
            jobs.Clear();
            jobs.AddRange(unique);
            _host.SaveConfiguration();
        }

        using (LuminScope.Disabled(running))
        {
            foreach (var job in JobNames.All.Where(static j => j != 18))
            {
                var on = jobs.Contains(job);
                if (ImGui.Checkbox($"{JobNames.Name(job)}##fm{job}", ref on))
                {
                    if (on && !jobs.Contains(job))
                        jobs.Add(job);
                    else if (!on)
                        jobs.RemoveAll(j => j == job);
                    _host.SaveConfiguration();
                }

                if (job is not (11 or 15))
                    ImGui.SameLine();
            }

            var target = _configuration.FirmamentTargetLevel;
            ImGui.SetNextItemWidth(LuminTheme.S(90));
            if (ImGui.InputInt("目标等级（0=按数量）##fm-level", ref target))
            {
                _configuration.FirmamentTargetLevel = Math.Clamp(target, 0, 100);
                _host.SaveConfiguration();
            }

            ImGui.SameLine();
            var count = _configuration.FirmamentCountPerJob;
            ImGui.SetNextItemWidth(LuminTheme.S(90));
            if (ImGui.InputInt("每职业数量##fm-count", ref count))
            {
                _configuration.FirmamentCountPerJob = Math.Clamp(count, 0, 999);
                _host.SaveConfiguration();
            }

            var special = _configuration.FirmamentSpecial;
            if (ImGui.Checkbox("80 级做特供（天空分）##fm-sp", ref special))
            {
                _configuration.FirmamentSpecial = special;
                _host.SaveConfiguration();
            }

            ImGui.SameLine();
            var lottery = _configuration.FirmamentLottery;
            if (ImGui.Checkbox("库啵券满了抽奖##fm-lot", ref lottery))
            {
                _configuration.FirmamentLottery = lottery;
                _host.SaveConfiguration();
            }

            ImGui.SameLine();
            var inspect = _configuration.FirmamentInspect;
            if (ImGui.Checkbox("采完去检验##fm-insp", ref inspect))
            {
                _configuration.FirmamentInspect = inspect;
                _host.SaveConfiguration();
            }
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (LuminButtons.Button("fm-run", "开始", FontAwesomeIcon.Play, LuminButtonKind.Primary, enabled: !running && jobs.Count > 0))
            StartFirmament(dryRun: false);
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("fm-dry", "预览", FontAwesomeIcon.Eye, LuminButtonKind.Secondary, enabled: !running && jobs.Count > 0))
            StartFirmament(dryRun: true);
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("fm-lottery", "库啵抽奖", FontAwesomeIcon.Gift, LuminButtonKind.Secondary, enabled: !running))
            TryStartProgression("库啵抽奖", (h, ct) => h.DrawLotteryAsync(ct));
        ImGui.SameLine(0, LuminTheme.S(8));
        if (LuminButtons.Button("fm-insp", "检验背包里的材料", FontAwesomeIcon.Search, LuminButtonKind.Secondary, enabled: !running))
            TryStartProgression("资源检验", (h, ct) => h.RunFirmamentInspectionAsync(false, ct));

        // 艾妮's exchange.
        var shop = hub.FirmamentShop;
        if (shop.Count == 0)
            return;
        LuminLayout.Gap(LuminTheme.SpaceXs);
        _firmamentShopIndex = Math.Clamp(_firmamentShopIndex, 0, shop.Count - 1);
        var labels = shop.Select(static s => $"{s.Name}（{s.Cost}）").ToArray();
        ImGui.SetNextItemWidth(LuminTheme.S(220));
        ImGui.Combo("##fm-shop", ref _firmamentShopIndex, labels, labels.Length);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(LuminTheme.S(80));
        ImGui.InputInt("##fm-qty", ref _firmamentShopQuantity);
        _firmamentShopQuantity = Math.Clamp(_firmamentShopQuantity, 1, 999);
        ImGui.SameLine();
        if (LuminButtons.Button("fm-buy", "兑换", FontAwesomeIcon.ExchangeAlt, LuminButtonKind.Secondary, enabled: !running))
        {
            var (_, itemId, _, _) = shop[_firmamentShopIndex];
            var quantity = _firmamentShopQuantity;
            TryStartProgression("振兴票兑换", async (h, ct) =>
            {
                try
                {
                    return await h.ExchangeSkybuilderAsync(itemId, quantity, ct).ConfigureAwait(false);
                }
                finally
                {
                    _skybuilderScrips = null;
                }
            });
        }
    }

    private void StartFirmament(bool dryRun)
    {
        var request = new ProgressionHub.FirmamentRequest(_configuration.FirmamentJobs.Distinct().ToArray(), _configuration.FirmamentTargetLevel,
            _configuration.FirmamentCountPerJob, _configuration.FirmamentSpecial, _configuration.FirmamentLottery,
            _configuration.FirmamentInspect, dryRun);
        TryStartProgression(dryRun ? "天穹街预览" : "天穹街", async (h, ct) =>
        {
            try
            {
                return await h.RunFirmamentModeAsync(request, [], ct).ConfigureAwait(false);
            }
            finally
            {
                _skybuilderScrips = null;
            }
        });
    }
}
