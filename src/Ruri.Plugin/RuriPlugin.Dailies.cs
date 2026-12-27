using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Dailies;
using Ruri.Core.Progression;
using Ruri.ProgressionRuns;

namespace Ruri;

// 军队筹备 / 专家筹备 / 理符: settings → requests, the aethernet hop into city districts without an
// aetheryte, and the /ruri p test verbs (gc, gcread, leve, leveplan, menu).
public sealed partial class RuriPlugin
{
    private void WireDailies(ProgressionHub hub)
    {
        hub.EnterTerritory = EnterTerritoryViaAethernetAsync;
        hub.NearestWalkable = (point, horizontal, vertical, ct) => _vnavmeshNavigator.NearestPointAsync(point, horizontal, vertical, ct);
        hub.GcSupplyDelivered += MarkGcSupplyDone;
        hub.ReadLeveLedger = () => _configuration.LeveAccepted.ToArray();
        hub.SaveLeveLedger = SaveLeveLedger;
        hub.CollectableTiers = recipeId => _recipeProvider.GetRecipe(recipeId)?.CollectableQualityTiers ?? [];
        hub.PlanMaterialQualities = async (json, ct) =>
        {
            var imported = new Ruri.Planning.OrderImporter(_configuration.DefaultAmountMode).ImportFromJson(json);
            if (!imported.Success)
                return new Dictionary<uint, IReadOnlyDictionary<uint, bool>>();
            var planned = await Task.Run(() => _hqMaterialFallbackPlanner.PrepareAsync(imported.Orders, ct), ct).ConfigureAwait(false);
            return planned.GroupBy(static o => o.ItemId)
                .ToDictionary(static g => g.Key, static g => (IReadOnlyDictionary<uint, bool>)g.First().MaterialQualityOverrides);
        };
        hub.MarketPrices = async (ids, ct) =>
        {
            var (name, world) = await ReadCurrentMarketIdentityAsync(ct).ConfigureAwait(false);
            var dataCenter = Ruri.Core.Market.MarketQuoteScope.ResolveSameDataCenter(name ?? string.Empty, world ?? string.Empty);
            if (string.IsNullOrWhiteSpace(dataCenter))
                return new Dictionary<uint, int>();
            var quotes = await _marketPriceService.GetQuotesAsync(dataCenter, ids, false, ct).ConfigureAwait(false);
            // Per unit when a few are bought: listings go whole, so an item listed only by the stack of 99 costs that
            // (2026-11-29: 野生加提卡香蕉 ×99 for 57,172 gil to make one leve; the round of 13 earned 3,595).
            var result = new Dictionary<uint, int>();
            foreach (var (id, quote) in quotes)
            {
                if (quote.EffectiveUnitPrice(LeveTypicalNeed, DateTimeOffset.UtcNow) is { } price)
                    result[id] = price;
            }

            return result;
        };
    }

    /// <summary>How many of a material a leve usually lacks: the effective unit price is taken at this count.</summary>
    private const int LeveTypicalNeed = 3;

    private void SaveLeveLedger(IReadOnlyList<string> lines)
    {
        _configuration.LeveAccepted = [.. lines];
        _ = _framework.RunOnFrameworkThread(() =>
        {
            try
            {
                SaveConfiguration();
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[Dailies] Could not save the leve record.");
            }
        });
    }

    private void MarkGcSupplyDone(uint job)
        => _framework.RunOnFrameworkThread(() =>
        {
            var day = GcSupply.GameDay(DateTimeOffset.UtcNow);
            if (_configuration.GcSupplyDoneDay != day)
            {
                _configuration.GcSupplyDoneDay = day;
                _configuration.GcSupplyDoneJobs = [];
            }

            if (!_configuration.GcSupplyDoneJobs.Contains(job))
                _configuration.GcSupplyDoneJobs.Add(job);
            try
            {
                SaveConfiguration();
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[Dailies] Could not save the supply record.");
            }
        });

    /// <summary>
    /// Into a city district with no aetheryte of its own (利姆萨上层甲板): by ruri's city travel, else by a teleport
    /// to the city's aetheryte and Lifestream's aethernet to the district's first shard.
    /// Pending manual validation.
    /// </summary>
    private async Task<bool> EnterTerritoryViaAethernetAsync(uint territoryId, CancellationToken cancellationToken)
    {
        if (await _framework.Run(() => _clientState.TerritoryType == territoryId, cancellationToken).ConfigureAwait(false))
            return true;
        var shard = _profitDataManager.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>()
            .Where(row => !row.IsAetheryte && row.Territory.RowId == territoryId && row.AethernetGroup != 0)
            .OrderBy(static row => row.RowId)
            .FirstOrDefault();
        var shardName = shard.RowId == 0 ? null : shard.AethernetName.ValueNullable?.Name.ExtractText();
        if (string.IsNullOrEmpty(shardName))
            return false;
        // Enters by the aethernet, or only teleports to the group's main aetheryte when that does not work.
        await EnsureInTerritoryAsync(territoryId, string.Empty, 0f, 0f, cancellationToken).ConfigureAwait(false);
        if (await _framework.Run(() => _clientState.TerritoryType == territoryId, cancellationToken).ConfigureAwait(false))
            return true;
        _log.Information($"[Dailies] Aethernet to '{shardName}' for territory {territoryId}.");
        if (!await _lifestreamNavigator.RunLifestreamCommandAsync(shardName, TimeSpan.FromSeconds(60), cancellationToken).ConfigureAwait(false))
            _log.Warning($"[Dailies] Lifestream did not report the aethernet trip to '{shardName}' as finished.");
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (await _framework.Run(() => _clientState.TerritoryType == territoryId && _worldVisitReadySync(), cancellationToken).ConfigureAwait(false))
                return true;
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// /ruri p gc [run] [expert] [fisher] · gcread · leve [read|run] · leveplan · menu · gcdeliver &lt;row&gt; · gctab &lt;tab&gt;.
    /// Returns false for verbs this file does not handle.
    /// </summary>
    private bool OnDailiesCommand(ProgressionHub hub, string verb, string[] parts,
        Action<string, Func<CancellationToken, Task<string>>> run,
        Action<string, Func<CancellationToken, Task<string>>> runFree)
    {
        switch (verb)
        {
            case "gc":
                if (parts.Contains("run"))
                    run("军队筹备", ct => hub.RunGcSupplyAsync(
                        DailiesSettings.GcSupply(_configuration, parts.Contains("expert") ? true : null) with { RetryFisher = parts.Contains("fisher") }, ct));
                else
                    run("读取军队筹备", ct => hub.ReadGcSupplyAsync(DailiesSettings.ExpertRules(_configuration), ct));
                return true;
            case "city":
                // /ruri p city <territory> <x> <y> <z>: the plan, then the trip
                run("城内移动", async ct =>
                {
                    var target = new System.Numerics.Vector3(ArgFloat(parts, 2), ArgFloat(parts, 3), ArgFloat(parts, 4));
                    var territory = (uint)ArgInt(parts, 1, 0);
                    var route = await _questEngine.City.PlanAsync(territory, target, ct).ConfigureAwait(false);
                    _log.Information(route is null ? "[City] No plan." : $"[City] Teleport {route.Teleport?.Name}, {route.From?.Name} → {route.To?.Name}, about {route.Seconds:0} s.");
                    var started = DateTime.UtcNow;
                    var arrived = await _lifestreamNavigator.TravelInCity(territory, target, ct).ConfigureAwait(false);
                    return arrived is null ? "不是城市，或者去不了" : $"{(arrived.Value ? "到了" : "没走到")}，用了 {(DateTime.UtcNow - started).TotalSeconds:0} 秒";
                });
                return true;
            case "gcdone":
                // /ruri p gcdone <job>: marks a job's supply mission as handed in today (done by hand)
                if (parts.Length > 1 && uint.TryParse(parts[1], out var doneJob))
                    MarkGcSupplyDone(doneJob);
                return true;
            case "gcstate":
                runFree("军队状态", async ct =>
                {
                    var s = await hub.Game.Dailies.ReadGcStateAsync(ct).ConfigureAwait(false);
                    return $"军队 {s.GrandCompany} 军衔 {s.Rank} 军票 {s.Seals}/{s.SealCap} 加成 {s.BonusPercent}%";
                });
                return true;
            case "gcrows":
                runFree("筹备窗口", async ct =>
                {
                    var (tab, rows) = await hub.Game.Dailies.ReadSupplyRowsAsync(ct).ConfigureAwait(false);
                    return $"页 {tab}：" + string.Join("；", rows.Select(r =>
                        $"#{r.Index} {r.ItemName}({r.ItemId}) {r.Possessed}/{r.Requested} 军票{r.Seals} 经验{r.Exp}{(r.Bonus ? "★" : "")}{(r.TurnInAvailable ? " 可交" : "")} 格{r.InventoryType}:{r.Slot}"));
                });
                return true;
            case "gctab":
                runFree("筹备换页", async ct => $"gctab: {await hub.Game.Dailies.SelectSupplyTabAsync((GcSupplyTab)Math.Clamp(ArgInt(parts, 1, 0), 0, 2), ct).ConfigureAwait(false)}");
                return true;
            case "gcdeliver":
                runFree("筹备交纳", async ct => $"gcdeliver: {await hub.Game.Dailies.StartSupplyDeliveryAsync(ArgInt(parts, 1, 0), ct).ConfigureAwait(false)}");
                return true;
            case "gcreward":
                runFree("筹备确认", async ct => $"gcreward: {await hub.Game.Dailies.ConfirmSupplyRewardAsync(ct).ConfigureAwait(false)}");
                return true;
            case "leve":
                {
                    // /ruri p leve [read | run [n]] [free | spend=<gil>] [field] [large] [jobs=16,18] [reserve=<n>]:
                    // what a round would do and cost; only run does it.
                    var request = LeveCommand.Apply(DailiesSettings.Leves(_configuration), parts);
                    if (parts.Contains("run"))
                    {
                        var rounds = LeveCommand.Limit(parts) > 0 ? 1 : DailiesSettings.LeveRounds(_configuration);
                        run("理符", ct => hub.RunLevesAsync(request, rounds, ct));
                    }
                    else if (parts.Contains("read"))
                    {
                        run("读取理符列表", ct => hub.ReadLeveOffersAsync(request, ct));
                    }
                    else
                    {
                        runFree("理符计划", ct => hub.PreviewLevesAsync(request, ct));
                    }

                    return true;
                }

            case "levedry":
                runFree("理符检查", ct => hub.DescribeFieldLeveAsync((uint)ArgInt(parts, 1, 0), ct));
                return true;
            case "levestart":
                run("理符开始", ct => hub.RunFieldStageAsync("start", (uint)ArgInt(parts, 1, 0), ct));
                return true;
            case "levegather":
                run("理符采集", ct => hub.RunFieldStageAsync("gather", (uint)ArgInt(parts, 1, 0), ct));
                return true;
            case "levereward":
                run("理符报酬", ct => hub.RunFieldStageAsync("reward", (uint)ArgInt(parts, 1, 0), ct));
                return true;
            case "leveabandon":
                // Only leves ruri accepted.
                run("放弃理符", async ct => await hub.AbandonLeveAsync((uint)ArgInt(parts, 1, 0), ct).ConfigureAwait(false) ?? "不在日志里了");
                return true;
            case "levenow":
                runFree("进行中的理符", hub.DescribeActiveLeveAsync);
                return true;
            case "levemark":
                runFree("理符标记", hub.DescribeLeveMarkersAsync);
                return true;
            case "levedetail":
                runFree("理符详情", async ct => (await hub.Game.Dailies.ReadLeveDetailAsync(ct).ConfigureAwait(false))?.ToString() ?? "JournalDetail 没开");
                return true;
            case "levestate":
                runFree("理符状态", async ct =>
                {
                    var (allowances, accepted) = await hub.Game.Dailies.ReadLeveStateAsync(ct).ConfigureAwait(false);
                    return $"限额 {allowances}；日志 {accepted.Count} 个：{string.Join(",", accepted.Select(a => $"{a.LeveId}/{a.Sequence}"))}";
                });
                return true;
            case "levelist":
                runFree("理符列表", async ct => string.Join(" | ", await hub.Game.Dailies.ReadGuildLeveListAsync(ct).ConfigureAwait(false)));
                return true;
            case "levejob":
                runFree("理符页签", async ct => $"levejob: {await hub.Game.Dailies.SelectGuildLeveJobAsync((uint)ArgInt(parts, 1, 8), ct).ConfigureAwait(false)}");
                return true;
            case "levejournal":
                // /ruri p levejournal <leveId>: opens the journal on a leve.
                runFree("理符日志", async ct => $"levejournal: {await hub.Game.Dailies.OpenLeveJournalAsync((uint)ArgInt(parts, 1, 0), ct).ConfigureAwait(false)}");
                return true;
            case "leveinit":
                // /ruri p leveinit <leveId>: presses 开始 when the open journal shows that leve.
                runFree("理符开始", async ct =>
                {
                    var id = (uint)ArgInt(parts, 1, 0);
                    var leve = (await hub.LevesAsync().ConfigureAwait(false)).FirstOrDefault(l => l.LeveId == id);
                    return $"leveinit: {leve is not null && await hub.Game.Dailies.PressLeveStartAsync(id, leve.Name, ct).ConfigureAwait(false)}";
                });
                return true;
            case "levenodes":
                runFree("理符采集点", async ct =>
                {
                    var leves = await hub.LevesAsync().ConfigureAwait(false);
                    var leve = leves.FirstOrDefault(l => l.LeveId == (uint)ArgInt(parts, 1, 0));
                    if (leve is null)
                        return "没有这个理符";
                    var nodes = await hub.Game.Dailies.FindLeveNodesAsync(leve.NodeIds, ct).ConfigureAwait(false);
                    return $"{leve.Name} {leve.Rule} 开始点 {leve.Start?.TerritoryId} {leve.Start?.Position}；看得到 {nodes.Count} 个："
                           + string.Join("、", nodes.Select(n => $"{n.NodeId}@{n.Position}"));
                });
                return true;
            case "gatherwin":
                runFree("采集窗口", async ct => await hub.Game.Dailies.ReadGatheringAsync(ct).ConfigureAwait(false) is { } w
                    ? $"物品 [{string.Join(",", w.Slots.Select(static slot => $"{slot.ItemId}@{slot.Chance}%"))}] 耐久 {w.Integrity}"
                    : "采集窗口没开");
                return true;
            case "menu":
                runFree("菜单", async ct => string.Join(" | ", await hub.Game.Dailies.ReadMenuAsync(ct).ConfigureAwait(false)));
                return true;
            case "aethernet":
                run("城内以太水晶", async ct => $"aethernet: {await EnterTerritoryViaAethernetAsync((uint)ArgInt(parts, 1, 128), ct).ConfigureAwait(false)}");
                return true;
            default:
                return false;
        }

        static float ArgFloat(string[] parts, int index)
            => parts.Length > index && float.TryParse(parts[index], System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0f;

        static int ArgInt(string[] parts, int index, int fallback)
            => parts.Length > index && int.TryParse(parts[index], out var value) ? value : fallback;
    }
}
