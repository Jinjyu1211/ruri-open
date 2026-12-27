using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Progression;
using Ruri.Core.Relic;
using Ruri.ProgressionRuns;

namespace Ruri;

// /ruri p verbs for the relic tool lines (古武: 莫雯卓越 / 天钢 / 辉煌).
public sealed partial class RuriPlugin
{
    internal ProgressionHub.RelicToolRequest RelicToolRequest(RelicLine line, uint[] jobs, bool toTheEnd, bool dryRun = false, bool buyTool = false)
        => new(line, jobs, toTheEnd, _configuration.RelicToolBuyMaterials, dryRun, BuyTool: buyTool);

    /// <summary>
    /// /ruri p gw &lt;0 莫雯卓越|1 天钢|2 辉煌&gt; [job|all] [verb] [n]
    /// (none) overview · plan | plan end: what a run would do and cost · run | end [buytool]: one stage / to the end ·
    /// unlock: only the prerequisite quests · single steps: window, wear, off, buy n, make n, hand, accept, finish, tool.
    /// </summary>
    private partial bool TryRunRelicCommand(
        string verb,
        string[] parts,
        ProgressionHub hub,
        Action<string, Func<CancellationToken, Task<string>>> run,
        Action<string, Func<CancellationToken, Task<string>>> runFree)
    {
        if (verb != "gw")
            return false;
        var line = parts.Length > 1 && int.TryParse(parts[1], out var l) && Enum.IsDefined(typeof(RelicLine), l)
            ? (RelicLine)l
            : (RelicLine)_configuration.RelicToolLine;
        var job = parts.Length > 2 && uint.TryParse(parts[2], out var j) ? j : 0;
        var jobs = job != 0 ? [job] : line == RelicLine.Resplendent ? JobNames.Crafters.ToArray() : JobNames.All.ToArray();
        var name = RelicToolPlanner.LineName(line);
        var count = parts.Length > 4 && int.TryParse(parts[4], out var n) ? n : 1;
        var action = parts.Length > 3 ? parts[3].ToLowerInvariant() : string.Empty;
        var end = parts.Skip(3).Contains("end");
        var buyTool = parts.Skip(3).Contains("buytool");
        ProgressionHub.RelicStep? step = action switch
        {
            "window" => ProgressionHub.RelicStep.Window,
            "wear" => ProgressionHub.RelicStep.Wear,
            "off" => ProgressionHub.RelicStep.TakeOff,
            "buy" => ProgressionHub.RelicStep.Buy,
            "make" => ProgressionHub.RelicStep.Make,
            "hand" => ProgressionHub.RelicStep.HandIn,
            "accept" => ProgressionHub.RelicStep.Accept,
            "finish" => ProgressionHub.RelicStep.Finish,
            "tool" => ProgressionHub.RelicStep.Tool,
            _ => null,
        };
        switch (action)
        {
            case "plan" or "dry":
                runFree(name + "预览", ct => hub.PreviewRelicToolsAsync(RelicToolRequest(line, jobs, end, dryRun: true, buyTool), ct));
                return true;
            case "unlock":
                run(name, ct => hub.UnlockRelicAsync(line, ct));
                return true;
            case "run" or "end":
                // Every job at once spends a lot: only for a named job or an explicit "all".
                if (job == 0 && !(parts.Length > 2 && parts[2] == "all"))
                {
                    _log.Warning("[Progression] 古武：要写职业编号，或者写 all。");
                    return true;
                }

                // The first tool is bought for one named job only.
                run(name, ct => hub.RunRelicToolsAsync(RelicToolRequest(line, jobs, end, buyTool: buyTool && job != 0), ct));
                return true;
            case "":
                runFree(name + "进度", async ct =>
                {
                    var views = await hub.ReadRelicToolsAsync(line, ct).ConfigureAwait(false);
                    return string.Join("；", views.Where(v => jobs.Contains(v.JobId)).Select(v =>
                        $"{JobNames.Name(v.JobId)} {v.Stage}→{v.Next} [{string.Join("，", v.Needs)}]{(v.ScripCost > 0 ? $" 约{v.ScripCost}紫票" : "")}{(v.Blocker is { } b ? $"（{b}）" : "")}"));
                });
                return true;
        }

        if (step is not { } chosen || job == 0)
        {
            _log.Warning($"[Progression] 古武：没有命令 {action}，或者没写职业编号。");
            return true;
        }

        run(name, ct => hub.RunRelicStepAsync(line, job, chosen, count, ct));
        return true;
    }
}
