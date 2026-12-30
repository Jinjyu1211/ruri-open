using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Leveling;
using Ruri.Core.Progression;
using Ruri.Cosmic.Config;
using Ruri.ProgressionRuns;

namespace Ruri;

// 练级 (crafter / gatherer leveling, gathering log) and 票据 (scrips, tomestones, collectables).
public sealed partial class RuriPlugin
{
    private ProgressionHub? _progression;

    private bool DebugCommandsEnabled =>
#if DEBUG
        true;
#else
        _configuration.DebugCommands;
#endif

    internal ProgressionHub? Progression => _progression;

    private void CreateProgressionHub(
        IFramework framework,
        IGameGui gameGui,
        IObjectTable objectTable,
        ICondition condition,
        IDataManager dataManager,
        IPluginLog log,
        ILevelingGameService levelingGameService)
    {
        try
        {
            _progression = new ProgressionHub(
                new ProgressionGame(framework, gameGui, objectTable, condition, log),
                dataManager,
                log,
                PrepareAndExecuteOrderCycleAsync,
                () => _gatherBuddyService,
                () => _omniToolboxService,
                () => _lifestreamNavigator,
                _questionableService,
                levelingGameService,
                new CosmicLevelingControl(framework, () => _cosmicHost),
                _vendorCatalog,
                _crafterGearCatalog,
                new OmniToolboxIpcNpcBridge(_pluginInterface, log));
            if (_fishingService is { } fishing && _progression is { } hub)
            {
                fishing.EnsureFolklore = hub.EnsureFolkloreAsync;
                hub.Fishing = fishing;
            }

            if (_progression is { } questHub)
            {
                _questEngine.Game = questHub.Game;
                _questEngine.Work = questHub.QuestWork;
                _questEngine.Prome = _promeRotationService;
                _questEngine.ItemName = questHub.ItemName;
                questHub.QuestPaths = _questEngine.Paths;
                _questEngine.RestoreGear = async ct =>
                {
                    var restored = await _equipmentAdvisor.EquipOptimalAsync(ct).ConfigureAwait(false);
                    LogAutomationResult("QuestGear", restored);
                };
                questHub.QuestHost = _questEngine;
                questHub.QuestEngine = (quest, report, ct) => _questEngine.RunAsync(quest, report, ct);
                questHub.AcceptQuestWithEngine = (quest, report, ct) => _questEngine.RunAsync(quest, report, ct, acceptOnly: true);
                questHub.RestoreJobGear = _questEngine.RestoreGear;
                _questEngine.Options = ct => questHub.QuestOptionsAsync(_configuration, ct);
                _questEngine.CombatModule = () => QuestRuns.QuestBoard.ModuleOf(_configuration.QuestCombatPlugin);
                _questBoard = new QuestRuns.QuestBoard(_questEngine, questHub, _configuration);
                _islandBoard = CreateIslandBoard(questHub, gameGui, condition);
            }

            if (_progression is { } progression)
            {
                progression.EnsureHomeWorld = ct => EnsureHomeWorldAsync("宇宙探索", ct);
                progression.RetainerInventory = _retainerInventoryService;
                progression.RetainerReprice = _retainerRepriceService;
            }

            if (_gatherBuddyService is BuiltInGatheringAdapter gatherer)
            {
                gatherer.EnsureHomeWorld = ct => EnsureHomeWorldAsync("限时采集点", ct);
                if (_progression is { } loreHub)
                    gatherer.EnsureFolklore = loreHub.EnsureFolkloreAsync;
            }
            if (_progression is { } dailies)
                WireDailies(dailies);
            if (_progression is { } lore)
            {
                lore.AutoBuyFolklore = () => _configuration.AutoBuyFolklore;
                lore.AutoBuyRecipeBooks = () => _configuration.AutoBuyRecipeBooks;
            }
            if (_progression is { } gains)
            {
                gains.GainLedgerDirectory = _pluginInterface.GetPluginConfigDirectory();
                gains.GainLedgerOwner = ct => _framework.Run(
                    () => _objectTable.LocalPlayer is { } player && player.HomeWorld.IsValid ? $"{player.Name}@{player.HomeWorld.Value.Name}" : null, ct);
                gains.ProducedSince = since => _productionHistoryStore.Query()
                    .Where(e => e.OccurredAtUtc >= since && e.EventType is (Ruri.Core.Models.ProductionHistoryEventType.Purchase
                        or Ruri.Core.Models.ProductionHistoryEventType.Craft or Ruri.Core.Models.ProductionHistoryEventType.Gather))
                    .GroupBy(static e => e.ItemId).ToDictionary(static g => g.Key, static g => g.Sum(static e => e.Quantity));
                gains.GainCleanupEnabled = () => _configuration.CleanRunGains;
                gains.ListOnRetainer = async (lines, ct) =>
                {
                    // The cleanup lists what it can; one copy the market refuses must not stop the rest.
                    var (listable, skipped) = await _retainerListingService.TrimToBagAsync(lines, ct).ConfigureAwait(false);
                    var note = skipped.Count > 0 ? $"（没上架：{string.Join("；", skipped)}）" : string.Empty;
                    if (listable.Count == 0)
                        return new Ruri.Core.Models.RetainerListingResult(false, Ruri.Core.Models.RetainerListingState.Failed, "没有能上架的" + note, []);
                    var result = await _retainerListingService.ListAsync(listable, ct).ConfigureAwait(false);
                    return result with { Message = result.Message + note };
                };
                gains.GainKeepItems = async ct =>
                {
                    var workbench = await _framework.Run(() => _mainWindow.WorkspaceOrderMaterials(), ct).ConfigureAwait(false);
                    return _configuration.CraftingLogKeepItems.Concat(_configuration.GatheringLogKeepItems)
                        .Concat(_configuration.ReductionKeepItems).Concat(_configuration.DesynthKeepItems)
                        .Concat(workbench).ToHashSet();
                };
                gains.GainMarkets = async (ids, ct) =>
                {
                    // The whole data center: anyone on it can visit and buy.
                    var dataCenter = await _framework.Run(() => _objectTable.LocalPlayer is { } player && player.HomeWorld.IsValid
                        && player.HomeWorld.Value.DataCenter.IsValid ? player.HomeWorld.Value.DataCenter.Value.Name.ToString() : null, ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(dataCenter))
                        throw new InvalidOperationException("读不到所属大区。");
                    return await ReadGainMarketsAsync(dataCenter, ids, ct).ConfigureAwait(false);
                };
                gains.GearsetMainHand = (setId, ct) => _framework.Run(() => ReadGearsetMainHand(setId), ct);
            }
        }
        catch (Exception ex)
        {
            log.Error(ex, "[Progression] Hub creation failed; 练级/票据 pages are disabled.");
            _progression = null;
        }
    }

    /// <summary>Listings and the last sales of items on a data center (one request per 50 items).</summary>
    private static async Task<System.Collections.Generic.IReadOnlyDictionary<uint, Ruri.Core.Inventory.GainMarket>> ReadGainMarketsAsync(
        string dataCenter, System.Collections.Generic.IReadOnlyCollection<uint> itemIds, CancellationToken cancellationToken)
    {
        var result = new System.Collections.Generic.Dictionary<uint, Ruri.Core.Inventory.GainMarket>();
        using var http = new System.Net.Http.HttpClient
        {
            BaseAddress = Ruri.Infrastructure.Market.UniversalisMarketPriceService.OfficialBaseAddress,
            Timeout = TimeSpan.FromSeconds(15),
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Ruri/0.1");
        foreach (var chunk in itemIds.Distinct().Order().Chunk(50))
        {
            using var response = await http.GetAsync(
                $"api/v2/{Uri.EscapeDataString(dataCenter.Trim())}/{string.Join(',', chunk)}?listings=5&entries=100", cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var document = await System.Text.Json.JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            foreach (var (id, market) in Ruri.Core.Inventory.GainMarket.Parse(document.RootElement, DateTimeOffset.UtcNow))
                result[id] = market;
        }

        return result;
    }

    /// <summary>The item a gear set has saved as its main hand (0 = none / unreadable). Framework thread.</summary>
    private static unsafe uint ReadGearsetMainHand(int setId)
    {
        var module = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureGearsetModule.Instance();
        if (module == null || setId < 0 || !module->IsValidGearset(setId))
            return 0;
        var entry = module->GetGearset(setId);
        return entry == null ? 0 : GearPiece.FromGearset(entry->Items[0].ItemId).ItemId;
    }

    /// <summary>Back to the home world when visiting another one; null when there, otherwise why not.</summary>
    private async Task<string?> EnsureHomeWorldAsync(string what, CancellationToken cancellationToken)
    {
        var (current, home) = await _framework.Run(() => _objectTable.LocalPlayer is { } player && player.HomeWorld.IsValid && player.CurrentWorld.IsValid
            ? (player.CurrentWorld.Value.Name.ToString(), player.HomeWorld.Value.Name.ToString())
            : (string.Empty, string.Empty), cancellationToken).ConfigureAwait(false);
        if (home.Length == 0)
            return $"读不到所属服务器，{what}没有去。";
        if (string.Equals(current, home, StringComparison.Ordinal))
            return null;
        _log.Information($"[Travel] Home world needed ({what}): {current} → {home}.");
        return (await _lifestreamNavigator.ChangeWorldAsync(home, cancellationToken).ConfigureAwait(false)).Success
            ? null
            : $"{what}只能在原服做，没能从 {current} 回到 {home}。";
    }

    /// <summary>
    /// Teleports to the first aetheryte of <paramref name="territoryId"/> unless the player is
    /// already there, and waits for the arrival (used before NPC purchases, whose helper walks
    /// instead of teleporting from housing wards).
    /// </summary>
    /// <param name="mapX">Map position that is wanted there; 0 = none.</param>
    private async Task<bool> EnsureInTerritoryAsync(uint territoryId, string territoryName, float mapX, float mapY, CancellationToken cancellationToken)
    {
        if (territoryId == 0 && !string.IsNullOrEmpty(territoryName))
        {
            // Snapshot-sourced vendor rows carry the zone name only.
            territoryId = _profitDataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()
                .FirstOrDefault(row => row.PlaceName.ValueNullable?.Name.ExtractText() == territoryName && row.TerritoryIntendedUse.RowId is 0 or 1).RowId;
            if (territoryId == 0)
                return false;
        }

        if (await _framework.Run(() => _clientState.TerritoryType == territoryId, cancellationToken).ConfigureAwait(false))
            return true;
        System.Numerics.Vector3? wanted = null;
        // The height is not known; it is the same error for all ways.
        if (mapX > 0 && mapY > 0
            && _profitDataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(territoryId)?.Map.ValueNullable is { } map)
            wanted = new System.Numerics.Vector3(MapToWorld(mapX, map.SizeFactor, map.OffsetX), 0f, MapToWorld(mapY, map.SizeFactor, map.OffsetY));
        if (await _lifestreamNavigator.EnterCityAsync(territoryId, wanted, mayTeleport: true, cancellationToken).ConfigureAwait(false) == true)
            return true;
        var sheet = _profitDataManager.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>();
        var aetheryte = sheet.FirstOrDefault(row => row.IsAetheryte && row.Territory.RowId == territoryId);
        if (aetheryte.RowId == 0)
        {
            // City districts without their own aetheryte (Old Gridania, Ul'dah - Steps of Thal...):
            // the city's main aetheryte shares the district shards' aethernet group.
            var shard = sheet.FirstOrDefault(row => !row.IsAetheryte && row.Territory.RowId == territoryId && row.AethernetGroup != 0);
            if (shard.RowId != 0)
                aetheryte = sheet.FirstOrDefault(row => row.IsAetheryte && row.AethernetGroup == shard.AethernetGroup);
        }

        if (aetheryte.RowId == 0)
            return false;
        var target = aetheryte.Territory.RowId;
        _log.Information($"[Purchase] Teleporting to territory {territoryId} (aetheryte {aetheryte.RowId}) before the NPC purchase.");
        if (!await NativeTelepo.TeleportAsync(_framework, aetheryte.RowId, 0, cancellationToken).ConfigureAwait(false))
            return false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(40);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            if (await _framework.Run(() => _clientState.TerritoryType == target && _worldVisitReadySync(), cancellationToken).ConfigureAwait(false))
                return true;
        }

        return false;
    }

    private static float MapToWorld(float coordinate, ushort sizeFactor, short offset)
        => (coordinate - 1f) * sizeFactor / 100f / 41f * 2048f - 1024f - offset;

    /// <summary>
    /// Walks next to an NPC in the object table, or to its map position when the player is confirmed
    /// to be in its zone (by id, or by name for rows without one). False when neither, or when the
    /// walk failed.
    /// </summary>
    private async Task<bool> WalkToNpcAsync(uint npcId, uint territoryId, string territoryName, float mapX, float mapY, CancellationToken cancellationToken)
    {
        var state = await _framework.Run(() =>
        {
            var player = _objectTable.LocalPlayer;
            var npc = player is null ? null : _objectTable.FirstOrDefault(obj => obj.BaseId == npcId);
            return (Player: player?.Position, Npc: npc?.Position, Territory: _clientState.TerritoryType);
        }, cancellationToken).ConfigureAwait(false);
        if (state.Player is not { } here || _vnavmeshNavigator is not { } navigator)
            return false;
        var target = state.Npc;
        if (target is null)
        {
            // Not loaded yet: aim at the snapshot's map position, in the same zone only. Getting to a
            // district without an aetheryte ends in the city's main zone, whose map is another one.
            var current = _profitDataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(state.Territory);
            var currentName = current?.PlaceName.ValueNullable?.Name.ExtractText();
            if (!OmniToolboxPurchaseAdapter.IsVendorZone(territoryId, territoryName, state.Territory, currentName) || mapX <= 0 || mapY <= 0
                || current?.Map.ValueNullable is not { } map)
            {
                _log.Information($"[Purchase] Vendor {npcId} not loaded and no usable map position (territory {territoryId} {territoryName}, now {state.Territory} {currentName}, {mapX:0.0},{mapY:0.0}).");
                return false;
            }
            var guess = new System.Numerics.Vector3(
                MapToWorld(mapX, map.SizeFactor, map.OffsetX), here.Y, MapToWorld(mapY, map.SizeFactor, map.OffsetY));
            target = await navigator.NearestPointAsync(guess, 10f, 100f, cancellationToken).ConfigureAwait(false);
            _log.Information($"[Purchase] Vendor {npcId} map ({mapX:0.0},{mapY:0.0}) → guess {guess} → mesh {target?.ToString() ?? "none"}.");
            if (target is null)
                return false;
        }

        if (System.Numerics.Vector3.Distance(target.Value, here) <= 4f)
            return true;
        return await navigator.TravelTo(target.Value, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>/ruri p …</c>: drives the 练级 / 票据 features from chat (and remote testing); every result
    /// goes to the log and chat. Verbs: bal, cosmic, glog [16|17] [run], dohdol, handin, route, ex &lt;itemId&gt; &lt;qty&gt;.
    /// </summary>
    private void OnProgressionCommand(string payload)
    {
        if (_progression is not { } hub)
        {
            _log.Warning("[Progression] 练级/票据功能没有加载。");
            return;
        }

        var parts = payload.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = parts.Length > 0 ? parts[0].ToLowerInvariant() : "bal";
        uint Arg(int index, uint fallback) => parts.Length > index && uint.TryParse(parts[index], out var value) ? value : fallback;

        void Run(string name, Func<CancellationToken, Task<string>> work)
        {
            var started = TryStartOperation(name, async cancellationToken =>
            {
                try
                {
                    var result = await Task.Run(() => hub.TrackGainsAsync(name, work, cancellationToken), cancellationToken).ConfigureAwait(false);
                    _log.Information($"[Progression] {name} 完成：{result}");
                }
                catch (OperationCanceledException)
                {
                    _log.Information($"[Progression] {name} 已停止。");
                }
                catch (Exception ex)
                {
                    _log.Warning(ex, $"[Progression] {name} 失败：{ex.Message}");
                }
            });
            if (!started)
                _log.Warning($"[Progression] 无法启动 {name}：{ActiveOperationName ?? "插件正在关闭"}。");
        }

        // Read-only / debug verbs: run beside whatever operation is going (remote probing).
        void RunFree(string name, Func<CancellationToken, Task<string>> work)
            => _ = Task.Run(async () =>
            {
                try
                {
                    _log.Information($"[Progression] {name} 完成：{await work(CancellationToken.None).ConfigureAwait(false)}");
                }
                catch (Exception ex)
                {
                    _log.Warning($"[Progression] {name} 失败：{ex.Message}");
                }
            });

        if (DebugCommandPolicy.IsDebug(parts) && !DebugCommandsEnabled)
        {
            _log.Warning($"[Progression] {verb} 是调试命令，没有开启。");
            return;
        }

        switch (verb)
        {
            case "bal":
                Run("读取点数", async ct =>
                {
                    var balances = await hub.RefreshBalancesAsync(ct).ConfigureAwait(false);
                    return string.Join("，", balances.Select(b => b.WeeklyCap is > 0
                        ? $"{b.Name} {b.Count}（本周 {b.WeeklyCount}/{b.WeeklyCap}）"
                        : $"{b.Name} {b.Count}"));
                });
                break;
            case "cosmic":
                Run("宇宙探索检查", async ct =>
                    await new CosmicLevelingControl(_framework, () => _cosmicHost).CanStartAsync(ct).ConfigureAwait(false) ?? "可以开始宇宙探索练级。");
                break;
            case "glog":
            {
                var request = new ProgressionHub.GatheringLogRequest(
                    Arg(1, _configuration.GatheringLogJobId),
                    _configuration.GatheringLogIncludeTimed,
                    _configuration.GatheringLogIncludeFolklore,
                    _configuration.GatheringLogDiscard,
                    _configuration.GatheringLogMinFreeSlots,
                    _configuration.GatheringLogKeepItems.ToArray())
                {
                    // "/ruri p glog 16 run 3" limits a test run to three entries.
                    MaxItems = parts.Length > 3 && int.TryParse(parts[3], out var max) ? Math.Clamp(max, 1, 200) : 200,
                };
                if (parts.Contains("run"))
                {
                    Run("采集笔记补全", ct => hub.RunGatheringLogAsync(request, ct));
                }
                else
                {
                    Run("采集笔记检查", async ct =>
                    {
                        var preview = await hub.PreviewGatheringLogAsync(request, ct).ConfigureAwait(false);
                        var first = string.Join("、", preview.Plan.Todo.Take(8).Select(e => $"{e.Name}({e.Level})"));
                        return $"{JobNames.Name(request.JobId)} 已完成 {preview.Done}/{preview.Total}，可补 {preview.Plan.Count} 条：{first}；{Ruri.Core.Progression.GatheringLogPlanner.SkippedText(preview.Plan)}";
                    });
                }

                break;
            }
            case "clog":
            {
                var request = new ProgressionHub.CraftingLogRequest(
                    Arg(1, _configuration.CraftingLogJobId),
                    _configuration.CraftingLogIncludeExpert,
                    _configuration.CraftingLogIncludeMasterBooks,
                    _configuration.CraftingLogDiscard,
                    _configuration.CraftingLogMinFreeSlots,
                    _configuration.CraftingLogKeepItems.ToArray())
                {
                    MaxItems = parts.Length > 3 && int.TryParse(parts[3], out var max) ? Math.Clamp(max, 1, 200) : _configuration.CraftingLogMaxItems,
                };
                if (parts.Contains("run"))
                {
                    Run("制作笔记补全", ct => hub.RunCraftingLogAsync(request, ct));
                }
                else
                {
                    Run("制作笔记检查", async ct =>
                    {
                        var preview = await hub.PreviewCraftingLogAsync(request, ct).ConfigureAwait(false);
                        var first = string.Join("、", preview.Plan.Todo.Take(8).Select(e => $"{e.Name}({e.Level})"));
                        var skipped = string.Join("，", preview.Plan.Skipped.GroupBy(s => s.Reason).Select(g => $"{g.Key} {g.Count()}"));
                        return $"{JobNames.Name(request.JobId)} 已完成 {preview.Done}/{preview.Total}，这次可补 {preview.Plan.Count}：{first}；跳过：{skipped}";
                    });
                }

                break;
            }
            case "gpair":
                Run("顺带采集测试", ct => hub.TestNodeBonusAsync(Arg(1, 17), ct));
                break;
            case "relic":
                if (parts.Contains("run"))
                {
                    // "/ruri p relic run 8" puts that job first for this run.
                    var order = _configuration.CosmicRelicOrder.ToList();
                    if (parts.Length > 2 && uint.TryParse(parts[2], out var first))
                    {
                        order.Remove(first);
                        order.Insert(0, first);
                    }

                    Run("肝武", ct => hub.RunCosmicRelicAsync(new ProgressionHub.RelicRequest(
                        order.ToArray(), _configuration.CosmicRelicSelected.ToArray()), ct));
                }
                else
                {
                    RunFree("肝武状态", async ct =>
                    {
                        var snap = await hub.ReadRelicForCommandAsync(ct).ConfigureAwait(false);
                        if (snap is null)
                            return "宇宙探索模块没有加载";
                        var rows = snap.Jobs.Select(j => $"{Ruri.Cosmic.Data.CosmicJobs.Name(j.Job)} Lv{j.Level} 阶段{j.Research.Stage}/{j.Research.NextStage}"
                            + (j.Research.IsKnown ? " [" + string.Join(" ", j.Research.Types.Select(t => $"{Ruri.Cosmic.Logic.RelicPlanner.Roman(t.Type)}:{t.Current}/{t.Needed}/{t.Max}")) + "]" : " ?"));
                        return $"{snap.PlanetName ?? "不在星球"} 上限{snap.PlanetCap} 当前职业{snap.CurrentJob} 运行={snap.Running} {snap.Status}\n" + string.Join("\n", rows);
                    });
                }

                break;
            case "npcname":
                Run("NPC 查找", _ => Task.FromResult(string.Join("、", _profitDataManager.GetExcelSheet<Lumina.Excel.Sheets.ENpcResident>()
                    .Where(row => row.RowId >= Arg(1, 0) && row.Singular.ExtractText() is { Length: > 0 } n && n.EndsWith("威", StringComparison.Ordinal))
                    .Select(row => $"{row.Singular.ExtractText()}={row.RowId}").Take(80))));
                break;
            case "tp":
                Run("传送", async ct => $"tp: {await EnsureInTerritoryAsync(Arg(1, 0), string.Empty, 0f, 0f, ct).ConfigureAwait(false)}");
                break;
            case "cb":
                RunFree("回调", async ct => $"cb: {await hub.Game.FireCallbackAsync(parts[1], parts.Skip(2).Select(int.Parse).ToArray(), ct).ConfigureAwait(false)}");
                break;
            case "interact":
                RunFree("交谈", async ct => $"interact: {await hub.Game.InteractByNpcIdAsync(Arg(1, 0), ct).ConfigureAwait(false)}");
                break;
            case "menu0":
                RunFree("选第一项", async ct => $"menu0: {await hub.Game.PickFirstMenuEntryAsync(ct).ConfigureAwait(false)}");
                break;
            case "addons":
                RunFree("界面列表", ct => hub.Game.DescribeAddonsAsync(ct));
                break;
            case "near":
                RunFree("附近", ct => hub.Game.DescribeNearbyAsync(Arg(1, 80), ct));
                break;
            case "research":
                // Cosmic research mode for the current job with no 肝武 polling (crash isolation).
                Run("研究模式", async ct => $"research: {await new CosmicLevelingControl(_framework, () => _cosmicHost).StartResearchAsync(ct).ConfigureAwait(false)}");
                break;
            case "enter":
                // "/ruri p enter 1291" goes to that planet.
                Run("进入宇宙探索", ct => hub.EnterCosmicAsync(ct, Ruri.Cosmic.Data.MoonRegistry.ByTerritory(Arg(1, 0))));
                break;
            case "tool":
                Run("装备工具", async ct => $"tool: {await hub.WearJobToolAsync(Arg(1, 16), ct).ConfigureAwait(false)}");
                break;
            case "cd":
                if (parts.Contains("run"))
                {
                    Run("老主顾", ct => hub.RunCustomDeliveriesAsync(ct));
                }
                else
                {
                    RunFree("老主顾状态", async ct =>
                    {
                        var st = await hub.ReadCustomDeliveriesAsync(ct).ConfigureAwait(false);
                        return $"本周剩余 {st.Remaining}；已交 [{string.Join(",", st.Used)}]；等级 [{string.Join(",", st.Ranks)}]";
                    });
                }

                break;
            case "cdopen":
                Run("老主顾窗口", ct => hub.TestOpenDeliveryAsync((int)Arg(1, 1), ct));
                break;
            case "cdstart":
                RunFree("老主顾交纳", async ct => parts.Length > 2 && parts[2] == "b"
                    ? $"callback: {await hub.Game.Trade.FireCallbackAsync(Ruri.Adapters.Dalamud.NpcTradeDriver.SatisfactionSupplyAddon, ct, 1, (int)Arg(1, 0)).ConfigureAwait(false)}"
                    : $"event: {await hub.Game.Trade.StartCustomDeliveryAsync((int)Arg(1, 0), ct).ConfigureAwait(false)}");
                break;
            case "drtravel":
            case "omnitravel":
                // /ruri p omnitravel on|off: world visits through Omni Toolbox, or walk to the aetheryte and use its menu
                if (parts.Contains("on") || parts.Contains("off"))
                {
                    _configuration.UseOmniWorldTravel = parts.Contains("on");
                    SaveConfiguration();
                }

                _log.Information($"[WorldTravel] 用 Omni Toolbox 跨服：{(_configuration.UseOmniWorldTravel ? "开" : "关")}");
                break;
            case "newbag":
                // /ruri p newbag [go|on|off]: items gained by task runs (preview / clean / automatic cleaning)
                if (parts.Contains("on") || parts.Contains("off"))
                {
                    _configuration.CleanRunGains = parts.Contains("on");
                    SaveConfiguration();
                    _log.Information($"[RunGains] 背包快满时自动清理新物品：{(_configuration.CleanRunGains ? "开" : "关")}");
                }
                else if (parts.Contains("pages"))
                {
                    // /ruri p newbag pages 3 4: hand bag pages the player named to the cleanup
                    var pages = parts.Skip(1).Select(static t => int.TryParse(t, out var n) ? n - 1 : -1).Where(static n => n is >= 0 and <= 3).ToArray();
                    RunFree("指定清理", ct => hub.HandOverBagPagesAsync(pages, ct));
                }
                else if (parts.Length > 2 && parts[1] == "skip")
                {
                    // /ruri p newbag skip <name part>: take items back out of the cleanup
                    var part = string.Join(' ', parts.Skip(2));
                    _log.Information($"[RunGains] 不清理：{string.Join("、", hub.SkipGains(part))}");
                }
                else if (parts.Contains("go"))
                    Run("清理新物品", ct => hub.CleanGainsAsync(true, ct));
                else
                    RunFree("清理新物品预览", ct => hub.CleanGainsAsync(false, ct));
                break;
            case "island":
                // /ruri p island [full|load|panels|go|leave|dry|run|dump]: 无人岛
                RunIslandCommand(parts, RunFree);
                break;
            case "gcol":
                // /ruri p gcol <item> [count] [collectability]: gathers collectables, for a test of what is done with them
                Run("采集收藏品", async ct =>
                {
                    await hub.GatherCollectablesAsync(Arg(1, 0), (int)Arg(2, 1), (int)Arg(3, 1), ct).ConfigureAwait(false);
                    return "采到了";
                });
                break;
            case "books":
                // /ruri p books                 what is read / missing and the price
                // /ruri p books run <key|M|F|all> [noearn]   earn, buy and read
                if (parts.Length > 1 && parts[1] == "run")
                {
                    var which = parts.Length > 2 ? parts[2] : "all";
                    Run("传承录与秘籍", async ct =>
                    {
                        var all = await hub.ReadBooksAsync(ct).ConfigureAwait(false);
                        var keys = all.Where(b => !b.Read && (which == "all" || b.Key == which || (which is "M" or "F" && b.Key.StartsWith(which, StringComparison.Ordinal))))
                            .Select(static b => b.Key).ToArray();
                        return await hub.RunBooksAsync(new ProgressionHub.BookRunRequest(keys, !parts.Contains("noearn"), _configuration.BookEarnCrafterJob,
                            _configuration.BookEarnGathererJob, _configuration.CollectableAppraiserTerritory), ct).ConfigureAwait(false);
                    });
                    break;
                }

                RunFree("传承录与秘籍", async ct =>
                {
                    var all = await hub.ReadBooksAsync(ct).ConfigureAwait(false);
                    await hub.RefreshBalancesAsync(ct).ConfigureAwait(false);
                    var missing = all.Where(static b => !b.Read).ToArray();
                    var plan = Ruri.Core.Progression.BookShelf.Plan(missing, hub.Balance);
                    return $"共 {all.Count} 本，没读 {missing.Length} 本：" + string.Join("、", missing.Select(b => $"{b.Key} {b.Name}({JobNames.Name(b.JobId)}{(b.InBag ? "，在包里" : b.Buyable ? $"，{b.Cost}{b.CostName}" : "，没卖")})"))
                        + "；花费：" + string.Join("、", plan.Costs.Select(static c => $"{c.CostName} {c.Needed}（有 {c.Have}）"));
                });
                break;
            case "mk":
                // /ruri p mk <item> [count]: crafts NQ without food and medicine, for a test
                Run("试做", async ct =>
                {
                    await hub.MakePlainAsync(Arg(1, 0), (int)Arg(2, 1), ct).ConfigureAwait(false);
                    return "做好了";
                });
                break;
            case "leaveduty":
                // /ruri p leaveduty: out of the solo duty or field zone
                RunFree("离开副本", ct => _framework.Run(() =>
                {
                    if (!FFXIVClientStructs.FFXIV.Client.Game.Event.EventFramework.CanLeaveCurrentContent())
                    {
                        unsafe
                        {
                            var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentModule.Instance()->GetAgentByInternalId(FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentId.ContentsFinderMenu);
                            if (agent != null)
                                agent->Show();
                        }

                        return "现在不能离开，打开了任务菜单";
                    }
                    FFXIVClientStructs.FFXIV.Client.Game.Event.EventFramework.LeaveCurrentContent(true);
                    return "已请求离开";
                }, ct));
                break;
            case "timed":
                // /ruri p timed [job]: tradable timed gathering items and when they open (read only)
                RunFree("限时采集点", ct => hub.DescribeTimedItemsAsync(Arg(1, 16), ct));
                break;
            case "bag":
                RunFree("背包", async ct =>
                {
                    var bag = await hub.Game.ReadBagAsync(ct).ConfigureAwait(false);
                    return $"{bag.Count} 格：" + string.Join("；", bag.GroupBy(static b => (b.ItemId, b.Hq, b.Collectable))
                        .Select(g => $"{hub.ItemName(g.Key.ItemId)}{(g.Key.Hq ? "HQ" : "")}{(g.Key.Collectable ? "(收)" : "")}×{g.Sum(static b => b.Quantity)}/{g.Count()}格"));
                });
                break;
            case "clean":
            {
                // /ruri p clean [jobId|all] [maxLevel] [mat] [go]
                var jobs = parts.Length > 1 && uint.TryParse(parts[1], out var cj) ? new[] { cj } : Enumerable.Range(8, 8).Select(static j => (uint)j).ToArray();
                var maxLevel = parts.Length > 2 && int.TryParse(parts[2], out var ml) ? ml : 50;
                Run("清理补笔记残留", ct => hub.CleanCraftingLogLeftoversAsync(jobs, maxLevel, parts.Contains("mat"), !parts.Contains("go"),
                    _configuration.CraftingLogKeepItems.ToArray(), ct));
                break;
            }
            case "dohdol":
                Run("生产/采集练级", ct => hub.RunDohDolLevelingAsync(new DohDolLevelingSettings
                {
                    Jobs = _configuration.DohDolLevelingJobs.ToArray(),
                    TargetLevel = _configuration.DohDolTargetLevel,
                    CosmicFromLevel = _configuration.DohDolCosmicFromLevel,
                    UseCosmic = _configuration.DohDolUseCosmic,
                    EarlyRequiredQuests = _configuration.DohDolEarlyQuests,
                    ClassQuestsAtTarget = _configuration.DohDolQuestsAtTarget,
                    TradeQuests = _configuration.DohDolTradeQuests,
                    GearCheckEveryLevels = _configuration.DohDolGearCheckLevels,
                    CraftBatch = _configuration.DohDolCraftBatch,
                    GatherBatch = _configuration.DohDolGatherBatch,
                }, _configuration.DohDolBuyGear, ct));
                break;
            case "trade":
                // /ruri p trade [job]          what the job's 70–100 trade quests still need (read only)
                // /ruri p trade <job> run [n]  do the next n of them (default 1)
                // /ruri p trade <job> look     open the 中庸工艺馆 delivery window, read it, close it
                // /ruri p trade <job> deliver  one delivery there
                if (parts.Contains("look"))
                    Run("中庸工艺馆", ct => hub.LookAtCrystariumAsync(Arg(1, 8), ct));
                else if (parts.Contains("deliver"))
                    Run("交易职业任务", ct => hub.RunCrystariumDeliveryAsync(Arg(1, 8), ct));
                else if (parts.Contains("run"))
                    Run("交易职业任务", ct => hub.RunTradeQuestsAsync(Arg(1, 8), (int)Math.Clamp(Arg(3, 1), 1, 30), ct));
                else
                    RunFree("交易职业任务预览", ct => hub.DescribeTradeQuestsAsync(Arg(1, 8), ct));
                break;
            case "handin":
                Run("上交收藏品", async ct =>
                {
                    var count = await hub.HandInCollectablesAsync(await hub.CatalogsAsync().ConfigureAwait(false),
                        Arg(1, _configuration.CollectableJobId), _configuration.CollectableAppraiserTerritory, ct,
                        dryRun: parts.Contains("dry")).ConfigureAwait(false);
                    return $"上交 {count} 个。";
                });
                break;
            case "fishroute":
                // /ruri p fishroute [scripId]: which collectable fish the fisher's route would go for now
                RunFree("收藏鱼", ct => hub.DescribeFishRouteAsync(Arg(1, ScripIds.OrangeGatherer), ct));
                break;
            case "sduty":
                // /ruri p sduty [cfc | q<quest>]: what MasterPlayer says about a solo duty (read only)
                RunFree("单人副本", parts.Length > 1 && parts[1].StartsWith('q') && uint.TryParse(parts[1].AsSpan(1), out var soloQuest)
                    ? ct => _questEngine.DescribeSoloDutyAsync(0, soloQuest, ct)
                    : ct => _questEngine.DescribeSoloDutyAsync(Arg(1, 0), 0, ct));
                break;
            case "qfish":
                // /ruri p qfish <item, 0 = anything> <count> [bait] [collectability]: fish where the player stands
                Run("原地钓鱼", ct => hub.TestQuestFishingAsync(Arg(1, 0), (int)Arg(2, 1), Arg(3, 0), (int)Arg(4, 0), ct));
                break;
            case "route":
                Run("收藏品路线", ct => hub.RunCollectableRouteAsync(parts.Length > 3
                    // /ruri p route <job> <target> <scripId>: a one-off route without an exchange
                    ? new ProgressionHub.CollectableRouteRequest(Arg(1, 0), Arg(3, 0), (int)Arg(2, 0), _configuration.CollectableAppraiserTerritory, 0)
                    : new ProgressionHub.CollectableRouteRequest(
                    _configuration.CollectableJobId, _configuration.CollectableScripId, _configuration.CollectableTargetScrips,
                    _configuration.CollectableAppraiserTerritory, _configuration.CollectableExchangeItemId), ct));
                break;
            case "ex":
            {
                var itemId = Arg(1, 0);
                var quantity = (int)Arg(2, 1);
                Run("点数兑换", async ct =>
                {
                    var catalogs = await hub.CatalogsAsync().ConfigureAwait(false);
                    var offer = catalogs.Exchanges.Offers.FirstOrDefault(o => o.ItemId == itemId)
                        ?? throw new ProgressionException($"没有物品 {itemId} 的兑换。");
                    return await hub.ExchangeAsync(offer, quantity, ct, Arg(3, 0)).ConfigureAwait(false);
                });
                break;
            }
            case "world":
            {
                var world = parts.Length > 1 ? parts[1] : string.Empty;
                if (uint.TryParse(world, out var worldId))
                    world = _profitDataManager.GetExcelSheet<Lumina.Excel.Sheets.World>().GetRowOrDefault(worldId)?.Name.ExtractText() ?? world;
                Run("跨服测试", async ct =>
                {
                    var result = await _lifestreamNavigator.ChangeWorldAsync(world, ct).ConfigureAwait(false);
                    return $"{world}：{result}";
                });
                break;
            }
            case "ip":
            case "is":
            case "ii":
            case "ic":
            {
                var a1 = (int)Arg(1, 0);
                var a2 = (int)Arg(2, 1);
                Run("兑换窗口测试", async ct =>
                {
                    var ok = verb switch
                    {
                        "ip" => await hub.Game.InclusionSelectPageAsync(a1, ct).ConfigureAwait(false),
                        "is" => await hub.Game.InclusionSelectSubPageAsync(a1, ct).ConfigureAwait(false),
                        "ii" => await hub.Game.InclusionSelectItemAsync(a1, a2, ct).ConfigureAwait(false),
                        _ => await hub.Game.ConfirmExchangeDialogAsync(ct).ConfigureAwait(false),
                    };
                    return $"{verb} {a1} {a2}: {ok}";
                });
                break;
            }
            case "nodes":
                RunFree("界面节点", async ct => await hub.Game.DumpComponentNodesAsync(parts.Length > 1 ? parts[1] : "RecipeNote", ct).ConfigureAwait(false));
                break;
            case "click":
                RunFree("界面点击", async ct => $"click {Arg(2, 0)}: {await hub.Game.ClickComponentAsync(parts.Length > 1 ? parts[1] : "RecipeNote", Arg(2, 0), ct).ConfigureAwait(false)}");
                break;
            case "recipe":
                Run("打开配方", async ct => $"recipe: {await hub.Game.OpenRecipeAsync(Arg(1, 0), ct).ConfigureAwait(false)}");
                break;
            case "ing":
                Run("素材条目", async ct => await hub.Game.DumpIngredientEntriesAsync((int)Arg(1, 3), ct).ConfigureAwait(false));
                break;
            case "synth":
                Run("开始制作", async ct => $"synth: {await hub.Game.PressSynthesisAsync(ct).ConfigureAwait(false)}");
                break;
            case "lclick":
                Run("列表点击", async ct => await hub.Game.ListClickAsync(parts.Length > 1 ? parts[1] : "ContextIconMenu", Arg(2, 13), parts.Length > 3 && int.TryParse(parts[3], out var li) ? li : -1, ct).ConfigureAwait(false));
                break;
            case "vals":
                RunFree("界面数值", async ct => await hub.Game.DumpAtkValuesAsync(parts.Length > 1 ? parts[1] : "ContextIconMenu", ct).ConfigureAwait(false));
                break;
            case "kids":
                RunFree("界面子节点", async ct => await hub.Game.DumpChildrenAsync(parts.Length > 1 ? parts[1] : "RecipeNote", Arg(2, 0), ct).ConfigureAwait(false));
                break;
            case "kclick":
                RunFree("界面子点击", async ct => $"kclick: {await hub.Game.FireChildEventAsync(parts.Length > 1 ? parts[1] : "RecipeNote", Arg(2, 0), Arg(3, 0), ct).ConfigureAwait(false)}");
                break;
            case "icon":
                Run("图标选择", async ct => $"icon: {await hub.Game.PickContextIconAsync((int)Arg(1, 0), ct).ConfigureAwait(false)}");
                break;
            case "fill":
                Run("制作笔记填充", async ct => $"fill: {await hub.Game.PressRecipeFillAsync(parts.Contains("hq"), ct).ConfigureAwait(false)}");
                break;
            case "tobag":
            {
                var item = Arg(1, 0);
                Run("装备移到背包", async ct => $"{item}: moved {await hub.Game.MoveGearToBagAsync(item, (int)Arg(2, 1), ct).ConfigureAwait(false)}");
                break;
            }
            case "ifind":
            {
                var item = Arg(1, 0);
                Run("兑换窗口查找", async ct => $"{item}: {await hub.Game.InclusionFindRowAsync(item, ct).ConfigureAwait(false)}");
                break;
            }
            case "csel":
            case "ctab":
            case "csub":
            {
                var n = (int)Arg(1, 0);
                Run("收藏品窗口测试", async ct =>
                {
                    var ok = verb switch
                    {
                        "csel" => await hub.Game.CollectablesSelectItemAsync(n, ct).ConfigureAwait(false),
                        "ctab" => await hub.Game.CollectablesSelectTabAsync(n, ct).ConfigureAwait(false),
                        _ => await hub.Game.CollectablesSubmitAsync(ct).ConfigureAwait(false),
                    };
                    return $"{verb} {n}: {ok}";
                });
                break;
            }
            case "cosmictest":
                Run("宇宙探索阶段测试", ct => hub.TestCosmicStageAsync(Arg(1, 8), (int)Arg(2, 60), ct));
                break;
            case "levels":
                Run("读取等级", async ct =>
                {
                    var levels = await hub.Game.ReadJobLevelsAsync(JobNames.All, ct).ConfigureAwait(false);
                    var cosmic = await new CosmicLevelingControl(_framework, () => _cosmicHost).InCosmicTerritoryAsync(ct).ConfigureAwait(false);
                    return string.Join("，", levels.Select(pair => $"{JobNames.Name(pair.Key)} {pair.Value}")) + (cosmic ? "；在宇宙探索星球上" : "；不在宇宙探索星球上");
                });
                break;
            case "set":
                // /ruri p set jobs=8,16 target=50 cosmic=15 quests=off gear=off craft=10 gather=30
                foreach (var pair in parts.Skip(1).Select(static part => part.Split('=', 2)).Where(static kv => kv.Length == 2))
                {
                    var on = pair[1] is "on" or "1" or "true";
                    _ = int.TryParse(pair[1], out var number);
                    switch (pair[0])
                    {
                        case "jobs":
                            _configuration.DohDolLevelingJobs = pair[1].Split(',', StringSplitOptions.RemoveEmptyEntries)
                                .Select(static id => uint.TryParse(id, out var job) ? job : 0u).Where(static job => job is >= 8 and <= 17).ToList();
                            break;
                        case "target": _configuration.DohDolTargetLevel = Math.Clamp(number, 1, 100); break;
                        case "cosmic": _configuration.DohDolCosmicFromLevel = Math.Clamp(number, 10, 100); break;
                        case "usecosmic": _configuration.DohDolUseCosmic = on; break;
                        case "quests": _configuration.DohDolEarlyQuests = on; _configuration.DohDolQuestsAtTarget = on; break;
                        case "gear": _configuration.DohDolBuyGear = on; break;
                        case "craft": _configuration.DohDolCraftBatch = Math.Clamp(number, 1, 99); break;
                        case "gather": _configuration.DohDolGatherBatch = Math.Clamp(number, 1, 200); break;
                        case "logjob": _configuration.GatheringLogJobId = number is 16 or 17 ? (uint)number : 16; break;
                        case "slots": _configuration.GatheringLogMinFreeSlots = Math.Clamp(number, 1, 60); break;
                        case "rjob": _configuration.CollectableJobId = (uint)Math.Clamp(number, 8, 17); break;
                        case "rscrip": _configuration.CollectableScripId = (uint)number; break;
                        case "rtarget": _configuration.CollectableTargetScrips = Math.Clamp(number, 1, 4000); break;
                        case "rnpc": _configuration.CollectableAppraiserTerritory = (uint)number; break;
                        case "rex": _configuration.CollectableExchangeItemId = (uint)number; break;
                    }
                }

                SaveConfiguration();
                _log.Information($"[Progression] 设置：职业 {string.Join(",", _configuration.DohDolLevelingJobs)}，目标 {_configuration.DohDolTargetLevel}，"
                                 + $"宇宙探索 {(_configuration.DohDolUseCosmic ? $"{_configuration.DohDolCosmicFromLevel} 级起" : "关")}，"
                                 + $"职业任务 {(_configuration.DohDolEarlyQuests ? "开" : "关")}，买装备 {(_configuration.DohDolBuyGear ? "开" : "关")}，"
                                 + $"每批制作 {_configuration.DohDolCraftBatch}，每批采集 {_configuration.DohDolGatherBatch}；"
                                 + $"收藏品 职业 {_configuration.CollectableJobId} 工票 {_configuration.CollectableScripId} 目标 {_configuration.CollectableTargetScrips} "
                                 + $"交易员 {_configuration.CollectableAppraiserTerritory} 兑换 {_configuration.CollectableExchangeItemId}。");
                break;
            default:
                if (OnDailiesCommand(hub, verb, parts, Run, RunFree))
                    break;
                if (OnRetainerCommand(hub, verb, parts, Run, RunFree))
                    break;
                if (TryRunQuestCommand(verb, parts, hub, Run, RunFree))
                    break;
                _log.Warning("用法：/ruri p bal | cosmic | glog [16|17] [run] | dohdol | handin [职业] | route | ex <物品ID> <数量> | gc [run] [expert] | leve [read | run [个数]] [free | spend=金币] [field] [jobs=16,18]");
                break;
        }
    }

    /// <summary>Cosmic module control on the framework thread; leveling mode only while the run owns it.</summary>
    private sealed class CosmicLevelingControl(IFramework framework, Func<Ruri.Cosmic.Hosting.CosmicHost?> host)
        : ICosmicLevelingControl
    {
        public Task<string?> CanStartAsync(CancellationToken cancellationToken)
            => framework.Run(() =>
            {
                if (host() is not { } cosmic)
                    return "宇宙探索模块没有加载";
                return cosmic.Module.Engine.CanStart(RunMode.Leveling, out var reason) ? null : reason;
            }, cancellationToken);

        public Task<bool> StartLevelingAsync(CancellationToken cancellationToken)
            => framework.Run(() =>
            {
                if (host() is not { } cosmic)
                    return false;
                var engine = cosmic.Module.Engine;
                engine.RunOverrides = (engine.RunOverrides ?? new()) with { Mode = RunMode.Leveling };
                var started = engine.Start();
                if (!started)
                    engine.RunOverrides = engine.RunOverrides with { Mode = null };
                return started;
            }, cancellationToken);

        public Task<bool> HasMissionAsync(CancellationToken cancellationToken)
            => framework.Run(() => host() is { } cosmic && cosmic.Module.Game.CurrentMissionId != 0, cancellationToken);

        public Task<CosmicRelicSnapshot?> ReadRelicAsync(byte onlyJob, CancellationToken cancellationToken)
            => framework.Run<CosmicRelicSnapshot?>(() =>
            {
                if (host() is not { } cosmic)
                    return null;
                var game = cosmic.Module.Game;
                var engine = cosmic.Module.Engine;
                var planet = Ruri.Cosmic.Data.MoonRegistry.ByTerritory(game.TerritoryId);
                // The research module is rebuilt around a research report (hub talk, job swap,
                // loading): reading it then is left out (two client crashes right after reports,
                // 2026-11-23). Unread jobs come back as unknown.
                var readable = planet is not null && game.ScreenReady && !game.IsBusy
                               && engine.State is not Ruri.Cosmic.Runtime.CosmicState.Hub;
                var jobs = new System.Collections.Generic.List<Ruri.Cosmic.Logic.RelicJob>();
                for (byte job = 8; job <= 18; job++)
                {
                    var research = readable && (onlyJob == 0 || onlyJob == job) ? game.Research(job) : Ruri.Cosmic.Logic.ResearchInfo.Empty(job);
                    jobs.Add(new Ruri.Cosmic.Logic.RelicJob(job, game.JobLevel(job), research));
                }
                return new CosmicRelicSnapshot(game.TerritoryId, planet?.ChineseName, planet?.MaxResearchStage ?? 0, game.JobId, jobs,
                    engine.IsRunning, engine.StatusText, engine.IsRunning ? engine.CurrentMission?.Name : null, engine.LastStopReason);
            }, cancellationToken);

        public Task<bool> StartResearchAsync(CancellationToken cancellationToken)
            => framework.Run(() =>
            {
                if (host() is not { } cosmic)
                    return false;
                var engine = cosmic.Module.Engine;
                var combatJob = engine.Effective.ResearchCombatJob;
                if (combatJob == 0 || !HasGearset(combatJob))
                    combatJob = FirstCombatGearsetJob();
                if (combatJob == 0)
                {
                    RestoreSettings(engine);
                    return false;
                }

                // The game only takes the research report with the tool unequipped: hand it in
                // as a combat job (2026-11-23: with the tool on, the talk at 研明威 looped).
                engine.RunOverrides = new Ruri.Cosmic.Config.CosmicRunOverrides(
                    RunMode.Research,
                    AutoResearchTurnIn: true,
                    StylistAfterResearch: false,
                    SwitchJobForResearch: true,
                    ResearchCombatJob: combatJob);
                var started = engine.Start();
                if (!started)
                    RestoreSettings(engine);
                return started;
            }, cancellationToken);

        private static unsafe bool HasGearset(byte job)
        {
            var module = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureGearsetModule.Instance();
            if (module == null)
                return false;
            for (var id = 0; id < 100; id++)
            {
                if (module->IsValidGearset(id) && module->GetGearset(id)->ClassJob == job)
                    return true;
            }

            return false;
        }

        /// <summary>A combat job with a saved gear set (highest item level), or 0.</summary>
        private static unsafe byte FirstCombatGearsetJob()
        {
            var module = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureGearsetModule.Instance();
            if (module == null)
                return 0;
            byte best = 0;
            var bestLevel = -1;
            for (var id = 0; id < 100; id++)
            {
                if (!module->IsValidGearset(id))
                    continue;
                var entry = module->GetGearset(id);
                if (entry->ClassJob is 0 or (>= 8 and <= 18) || entry->ItemLevel <= bestLevel)
                    continue;
                best = entry->ClassJob;
                bestLevel = entry->ItemLevel;
            }

            return best;
        }

        private static void RestoreSettings(Ruri.Cosmic.Runtime.CosmicEngine engine) => engine.RunOverrides = null;

        public Task<bool> InCosmicTerritoryAsync(CancellationToken cancellationToken)
            => framework.Run(() => host() is { } cosmic && Ruri.Cosmic.Data.MoonRegistry.IsCosmicTerritory(cosmic.Module.Game.TerritoryId), cancellationToken);

        public Task<bool> IsRunningAsync(CancellationToken cancellationToken)
            => framework.Run(() => host()?.Module.Engine.IsRunning == true, cancellationToken);

        public async Task StopAsync(string reason, bool graceful, TimeSpan graceTimeout, CancellationToken cancellationToken)
        {
            if (graceful)
            {
                var asked = await framework.Run(() =>
                {
                    if (host()?.Module.Engine is not { IsRunning: true } engine)
                        return false;
                    engine.StopAfterCurrent = true;
                    return true;
                }, cancellationToken).ConfigureAwait(false);
                var deadline = DateTime.UtcNow + graceTimeout;
                while (asked && DateTime.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (!await framework.Run(() => host()?.Module.Engine.IsRunning == true, CancellationToken.None).ConfigureAwait(false))
                        break;
                }
            }

            await framework.Run(() =>
            {
                if (host() is not { } cosmic)
                    return;
                var engine = cosmic.Module.Engine;
                engine.StopAfterCurrent = false;
                if (engine.IsRunning)
                    engine.Stop(reason);
                RestoreSettings(engine);
            }, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
