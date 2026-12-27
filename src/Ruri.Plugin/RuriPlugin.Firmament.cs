using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Progression;
using Ruri.ProgressionRuns;

namespace Ruri;

// /ruri p fm … : 天穹街 / 云冠群岛.
public sealed partial class RuriPlugin
{
    internal ProgressionHub.FirmamentRequest FirmamentRequest(uint[]? jobs = null, bool dryRun = false)
        => new((jobs ?? _configuration.FirmamentJobs.ToArray()).Distinct().ToArray(), _configuration.FirmamentTargetLevel, _configuration.FirmamentCountPerJob,
            _configuration.FirmamentSpecial, _configuration.FirmamentLottery, _configuration.FirmamentInspect, dryRun);

    /// <summary>
    /// /ruri p fm [dry|run] [job] [count]   mode (preview / run)
    /// /ruri p fm supply [job]      crafter turn-ins only
    /// /ruri p fm lottery           kupo lottery
    /// /ruri p fm diadem [job] [count] [dry] [noinsp]   Diadem gathering, then the inspection
    /// /ruri p fm insp [dump]       inspection (dump = open and log the window)
    /// /ruri p fm insptry a b …     one inspection callback with these values (finding the protocol)
    /// /ruri p fm buy itemId qty    艾妮's exchange
    /// /ruri p fm supplydump        log the open HWDSupply window
    /// </summary>
    private bool TryRunFirmamentCommand(string verb, string[] parts, ProgressionHub hub,
        Action<string, Func<CancellationToken, Task<string>>> run, Action<string, Func<CancellationToken, Task<string>>> runFree)
    {
        if (verb != "fm")
            return false;
        uint Arg(int index, uint fallback) => parts.Length > index && uint.TryParse(parts[index], out var value) ? value : fallback;
        var sub = parts.Length > 1 ? parts[1].ToLowerInvariant() : "status";
        uint[]? Jobs(int index) => parts.Length > index && uint.TryParse(parts[index], out var j) ? [j] : null;
        switch (sub)
        {
            case "dry":
            case "run":
                // A preview is not a task run: the bag is not cleaned for it and nothing is recorded.
                run(sub == "dry" ? "天穹街预览" : "天穹街", ct => hub.RunFirmamentModeAsync(
                    FirmamentRequest(Jobs(2), sub == "dry") with { CountPerJob = Math.Clamp((int)Arg(3, (uint)_configuration.FirmamentCountPerJob), 1, 999) }, [], ct));
                break;
            case "supply":
                run("天穹街交纳", ct => hub.RunFirmamentSupplyAsync(FirmamentRequest(Jobs(2)), ct));
                break;
            case "lottery":
                run("库啵抽奖", ct => hub.DrawLotteryAsync(ct));
                break;
            case "diadem":
                run(parts.Contains("dry") ? "天穹街预览" : "天穹街", ct => hub.RunDiademModeAsync(
                    FirmamentRequest(Jobs(2) ?? [16], parts.Contains("dry")) with
                    {
                        CountPerJob = Math.Clamp((int)Arg(3, 10), 1, 999),
                        InspectAfterGathering = !parts.Contains("noinsp"),
                    }, ct));
                break;
            case "insp":
                run("资源检验", ct => hub.RunFirmamentInspectionAsync(parts.Contains("dump"), ct));
                break;
            case "insptry":
                runFree("检验回调", async ct =>
                {
                    var addon = await hub.Game.Firmament.InspectionAddonAsync(ct).ConfigureAwait(false);
                    if (addon is null)
                        return "检验窗口没开";
                    var values = parts.Skip(2).Select(int.Parse).ToArray();
                    await hub.Game.Firmament.CallbackAsync(addon, false, values).ConfigureAwait(false);
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    return $"{addon} 回调 [{string.Join(",", values)}]；之后：{await hub.Game.Firmament.DumpAsync(addon, ct).ConfigureAwait(false)}";
                });
                break;
            case "shop":
                runFree("振兴票商店", ct => Task.FromResult(string.Join("、", hub.FirmamentShop.OrderBy(static o => o.Cost).Take(20).Select(static o => $"{o.ItemId} {o.Name} {o.Cost}"))));
                break;
            case "buy":
                run("振兴票兑换", ct => hub.ExchangeSkybuilderAsync(Arg(2, 0), (int)Arg(3, 1), ct));
                break;
            case "supplydump":
                runFree("交纳窗口", ct => hub.Game.Firmament.DumpAsync(Ruri.Adapters.Dalamud.FirmamentDriver.SupplyAddon, ct));
                break;
            default:
                runFree("天穹街状态", async ct =>
                {
                    var scrips = await hub.ReadSkybuilderScripsAsync(ct).ConfigureAwait(false);
                    var levels = await hub.Game.ReadJobLevelsAsync(JobNames.Crafters, ct).ConfigureAwait(false);
                    return $"振兴票 {scrips}；" + string.Join("，", JobNames.Crafters.Select(j =>
                        $"{JobNames.Name(j)} {levels.GetValueOrDefault(j)} 级→{Ruri.Core.Firmament.FirmamentPlanner.EntryFor(hub.FirmamentEntries, j, levels.GetValueOrDefault(j), _configuration.FirmamentSpecial)?.Name ?? "无"}"));
                });
                break;
        }

        return true;
    }
}
