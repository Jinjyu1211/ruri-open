using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Fete;
using Ruri.Core.Inventory;
using Ruri.Core.Models;
using Ruri.ProgressionRuns;

namespace Ruri;

// /ruri p verbs for retainers (整理 / 取材料 / 上架 / 改价), 精选, 分解 and 天穹同庆. Without "go" a verb only shows its plan.
public sealed partial class RuriPlugin
{
    private Task<IReadOnlySet<uint>> OrderMaterialsAsync(CancellationToken cancellationToken)
        => _framework.Run<IReadOnlySet<uint>>(() => _mainWindow.WorkspaceOrderMaterials(), cancellationToken);

    private bool OnRetainerCommand(
        ProgressionHub hub, string verb, string[] parts,
        Action<string, Func<CancellationToken, Task<string>>> run,
        Action<string, Func<CancellationToken, Task<string>>> runFree)
    {
        uint Arg(int index, uint fallback) => parts.Length > index && uint.TryParse(parts[index], out var value) ? value : fallback;
        string? Named(string key) => parts.Skip(1).Select(static p => p.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0] == key)?[1];
        uint NamedId(string key) => uint.TryParse(Named(key), out var value) ? value : 0;
        var go = parts.Contains("go");
        var limit = parts.Contains("one") ? 1 : int.MaxValue;
        static string WithNotes(string message, IReadOnlyList<string> notes)
            => notes.Count == 0 ? message : message + "\n" + string.Join("\n", notes.Distinct());

        switch (verb)
        {
            case "rorg":
                // /ruri p rorg [go]: what 雇员整理 would do / do it
                if (go)
                    run("雇员整理", async ct => await hub.RunRetainerOrganizeAsync(_configuration.RetainerOrganize, await OrderMaterialsAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false));
                else
                    runFree("雇员整理预览", async ct =>
                    {
                        var preview = await hub.PreviewRetainerOrganizeAsync(_configuration.RetainerOrganize, await OrderMaterialsAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                        return WithNotes($"会移动 {preview.Moves.Count} 项。", [.. preview.Moves, .. preview.Skipped.Select(static s => "不动：" + s), .. preview.Uncached.Select(static n => "从没打开过：" + n)]);
                    });
                return true;
            case "rdump":
                // /ruri p rdump [雇员名]: open one retainer, log menu / windows / slots, leave. Moves nothing.
                run("查看雇员窗口", async ct =>
                {
                    var result = await hub.DumpRetainerAsync(parts.Length > 1 ? parts[1] : string.Empty, ct).ConfigureAwait(false);
                    return WithNotes(result.Message, result.Notes);
                });
                return true;
            case "rput":
                // /ruri p rput <物品ID> [雇员名]: put the smallest stack of that item into one retainer
                run("存入一组", async ct =>
                {
                    var result = await hub.EntrustOneAsync(_configuration.RetainerOrganize, await OrderMaterialsAsync(ct).ConfigureAwait(false),
                        Arg(1, 0), parts.Length > 2 ? parts[2] : string.Empty, ct).ConfigureAwait(false);
                    return WithNotes(result.Message, result.Notes);
                });
                return true;
            case "rwd":
                // rwd <itemId> <quantity> [hq]: top the bag up to <quantity> from the retainers.
                run("从雇员取材料", async ct =>
                {
                    var result = await hub.WithdrawFromRetainersAsync(
                        [new RetainerMaterialNeed(Arg(1, 0), parts.Contains("hq"), (int)Arg(2, 1))],
                        _configuration.RetainerWithdrawVisitUncached, ct).ConfigureAwait(false);
                    return WithNotes(result.Message, result.Notes);
                });
                return true;
            case "rlist":
            {
                // /ruri p rlist <物品ID> <数量> [hq] [go]: list exactly this from the bag (named, so also items owned before)
                var line = new RetainerListingLine(Arg(1, 0), hub.ItemName(Arg(1, 0)), (int)Arg(2, 1), parts.Contains("hq"));
                if (go)
                    run("上架", async ct => (await _retainerListingService.ListAsync([line], ct).ConfigureAwait(false)).Message);
                else
                    runFree("上架预览", async ct => await DescribeListingAsync(line, ct).ConfigureAwait(false));
                return true;
            }
            case "rprice":
                // /ruri p rprice [go] [item=ID] [who=雇员名] [max=N]: opens the retainers; without go no price changes
                run(go ? "改价" : "改价预览", async ct =>
                {
                    if (_retainerRepriceService is not { } service)
                        return "改价没有加载。";
                    var result = await service.RunAsync(go, NamedId("item"), Named("who") ?? string.Empty,
                        int.TryParse(Named("max"), out var max) && max > 0 ? max : 999, new RepriceRules(), ct).ConfigureAwait(false);
                    return WithNotes(result.Message, result.Decisions.Select(static d =>
                        $"{d.Listing.RetainerName} {d.Listing.Name}{(d.Listing.Hq ? "HQ" : string.Empty)}×{d.Listing.Quantity} {d.Listing.Price:N0}"
                        + (d.Action == RepriceAction.Set ? $" → {d.NewPrice:N0}" : " 不变") + $"（{d.Reason}）").ToArray());
                });
                return true;
            case "reduce":
            {
                // /ruri p reduce [go] [one] [item=ID]: item= names a collectable that was owned before
                var named = NamedId("item");
                uint[] selected = named == 0 ? _configuration.ReductionSelectedItems.ToArray() : [named];
                if (go)
                    run("精选", ct => hub.RunReductionAsync(_configuration.ReductionKeepItems.ToArray(), selected, ct, limit));
                else
                    runFree("精选预览", ct => hub.PreviewReductionAsync(_configuration.ReductionKeepItems.ToArray(), selected, ct));
                return true;
            }
            case "desynth":
            {
                // /ruri p desynth [go] [one] [item=ID]: item= means only that item
                var named = NamedId("item");
                var rules = named == 0 ? DesynthRules() : DesynthRules() with { Whitelist = [named], MaxItemLevel = 0 };
                if (go)
                    run("分解", ct => hub.RunDesynthAsync(rules, ct, limit));
                else
                    runFree("分解预览", async ct =>
                    {
                        var text = await hub.PreviewDesynthAsync(rules, ct).ConfigureAwait(false);
                        return WithNotes(text, hub.LastDesynthPreview.Select(static p => $"{p.Item.Name}{(p.Item.Hq ? "HQ" : string.Empty)} iL{p.Item.ItemLevel} {p.Item.Container}/{p.Item.Slot}{(p.Skip is null ? string.Empty : $"（跳过：{p.Skip}）")}").ToArray());
                    });
                return true;
            }
            case "bagwin":
                runFree("精选/分解窗口", hub.DescribeBagCareAsync);
                return true;
            case "fete":
                // /ruri p fete [jobId] [minutes]: play the fêtes on that job for that long.
                run("天穹同庆", ct => hub.RunFeteAsync(new ProgressionHub.FeteRequest(Arg(1, _configuration.FeteJobId), (int)Arg(2, (uint)_configuration.FeteMinutes), 1), ct));
                return true;
            case "fetewatch":
                // /ruri p fetewatch [minutes]: only log what changes (FATEs, objects, event items, statuses, windows)
                run("庆典记录", ct => hub.WatchFeteAsync((int)Arg(1, 30), ct));
                return true;
            case "fetes":
                runFree("庆典状态", async ct => string.Join("；", (await hub.Game.Fete.ReadFetesAsync(ct).ConfigureAwait(false))
                    .Select(f => $"{f.FateId} {FetePlanner.Name(FetePlanner.GameForFate(f.FateId))} {f.State} 进度{f.Progress} 交付{f.HandInCount} @{f.Location} r{f.Radius}")) is { Length: > 0 } t ? t : "没有庆典 FATE");
                return true;
            case "mascots":
                runFree("吉祥物表情", hub.Game.Fete.ReadMascotEmotesAsync);
                return true;
            default:
                return false;
        }
    }

    private Task<string> DescribeListingAsync(RetainerListingLine line, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            var view = _retainerListingService.ReadListingInventory();
            var stacks = view.PlayerItems.Where(s => s.ItemId == line.ItemId && s.Hq == line.Hq).ToArray();
            var sellable = stacks.Where(static s => s.Marketable).Sum(static s => s.Quantity);
            var status = _retainerListingService.ProbeReadiness();
            return $"上架 {line.Name}{(line.Hq ? "HQ" : string.Empty)}×{line.Quantity}：背包有 {stacks.Sum(static s => s.Quantity)}，能卖 {sellable}；"
                   + $"雇员空栏位 {(view.RetainersKnown ? string.Join("、", view.Retainers.Select(static r => $"{r.Name} {r.FreeMarketSlots}")) : "还没读到")}；"
                   + $"DailyRoutines {(status.DailyRoutinesReady ? "就绪" : status.DailyRoutinesDetail)}（预览，没有上架）";
        }, cancellationToken);
}
