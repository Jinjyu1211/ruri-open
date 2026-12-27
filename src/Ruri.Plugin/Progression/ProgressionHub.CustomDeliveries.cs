using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Dailies;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 老主顾 (custom deliveries): spend the week's 12 deliveries on the best-paying clients, making the
/// collectables through the crafting pipeline.
/// </summary>
internal sealed partial class ProgressionHub
{
    private NpcTradeDriver Trade => _game.Trade;

    /// <summary>Set when the client's rank went up and it asks for something else now.</summary>
    private bool _deliveryRequestChanged;

    public sealed record CustomDeliveryStatus(int Remaining, IReadOnlyList<int> Used, IReadOnlyList<int> Ranks);

    public async Task<CustomDeliveryStatus> ReadCustomDeliveriesAsync(CancellationToken cancellationToken)
    {
        var (remaining, used, ranks) = await Trade.ReadCustomDeliveryStateAsync(cancellationToken).ConfigureAwait(false);
        return new CustomDeliveryStatus(remaining, used, ranks);
    }

    /// <summary>The week as last read; null before the first read.</summary>
    public CustomDeliveryView? LastCustomDeliveries { get; private set; }

    /// <summary>Reads the week and what a run would do (memory only).</summary>
    public async Task<string> PreviewCustomDeliveriesAsync(CancellationToken cancellationToken)
    {
        var (status, visits) = await PlanCustomDeliveriesAsync(cancellationToken).ConfigureAwait(false);
        return status.Remaining <= 0 ? "老主顾本周的 12 次已经交完了。"
            : visits.Count == 0 ? "没有能交的老主顾（先做各自的解锁任务）。"
            : $"本周还剩 {status.Remaining} 次，会去 {string.Join("、", visits.Select(static v => $"{v.Npc.Name}×{v.Deliveries}"))}。";
    }

    private async Task<(CustomDeliveryStatus Status, IReadOnlyList<CustomDeliveryVisit> Visits)> PlanCustomDeliveriesAsync(CancellationToken cancellationToken)
    {
        var status = await ReadCustomDeliveriesAsync(cancellationToken).ConfigureAwait(false);
        // A client counts only once its unlock quest is done (the rank bytes read 1 for every client
        // even on a character that never unlocked them, 2026-11-23).
        var done = await _game.ReadCompletedQuestsAsync(CustomDeliveries.Clients.Select(static c => c.UnlockQuestId), cancellationToken)
            .ConfigureAwait(false);
        var unlocked = CustomDeliveries.Clients.Where(c => done.Contains(c.UnlockQuestId)).Select(static c => c.Row).ToHashSet();
        _log.Information($"[CustomDelivery] Unlocked clients: {string.Join(",", unlocked.OrderBy(static r => r))}");
        var visits = CustomDeliveries.Plan(status.Remaining, status.Used, unlocked, status.Ranks);
        foreach (var visit in visits)
        {
            if (await _game.DistanceToAsync(visit.Npc.TerritoryId, visit.Npc.Position, cancellationToken).ConfigureAwait(false) is null)
                continue;
            visits = CustomDeliveries.ByTravel(visits, visit.Npc.TerritoryId);
            break;
        }

        LastCustomDeliveries = CustomDeliveries.View(status.Remaining, status.Used, unlocked, status.Ranks, visits, DateTimeOffset.Now);
        return (status, visits);
    }

    public async Task<string> RunCustomDeliveriesAsync(CancellationToken cancellationToken)
    {
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var (status, visits) = await PlanCustomDeliveriesAsync(cancellationToken).ConfigureAwait(false);
        if (status.Remaining <= 0)
            return "老主顾本周的 12 次已经交完了。";
        if (visits.Count == 0)
            return "没有解锁的老主顾（先做各自的解锁任务）。";
        Report($"老主顾：本周还剩 {status.Remaining} 次，去 {string.Join("、", visits.Select(v => $"{v.Npc.Name}×{v.Deliveries}"))}");

        // Low collectables the player already had are never thrown away.
        var before = await ReadDiscardBaselineAsync(cancellationToken).ConfigureAwait(false);
        var notes = new List<string>();
        _deliveryCapRefused = false;
        foreach (var visit in visits)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await DeliverToClientAsync(visit, catalogs, before, notes, cancellationToken).ConfigureAwait(false);
            }
            catch (ProgressionException ex)
            {
                notes.Add($"{visit.Npc.Name}：{ex.Message}");
                _log.Warning($"[CustomDelivery] {visit.Npc.Name}: {ex.Message}");
                Report($"老主顾：{visit.Npc.Name} 没做完（{ex.Message}）");
                await CloseDeliveryWindowAsync(cancellationToken).ConfigureAwait(false);
            }

            // Every further hand-in would hit the same cap.
            if (_deliveryCapRefused)
            {
                notes.Add("票据会超过上限，没有再交");
                break;
            }
        }

        var (after, _) = await PlanCustomDeliveriesAsync(cancellationToken).ConfigureAwait(false);
        var summary = $"老主顾：这次交了 {Math.Max(0, status.Remaining - after.Remaining)} 次，本周还剩 {after.Remaining} 次。";
        if (notes.Count > 0)
            summary += "\n" + string.Join("\n", notes.Take(5));
        Report(summary.Split('\n')[0]);
        return summary;
    }

    private bool _deliveryCapRefused;

    /// <summary>Low copies of the request for the discard step; null (= discard nothing) when the bag cannot be read.</summary>
    private async Task<IReadOnlyList<BagStack>?> ReadLowCopiesAsync(CustomDeliveryRequest choice, CancellationToken cancellationToken)
    {
        try
        {
            return await _game.ReadLowCollectablesAsync(choice.ItemId, choice.LowCollectability, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning($"[CustomDelivery] Bag not readable, nothing discarded: {ex.Message}");
            return null;
        }
    }

    private async Task DeliverToClientAsync(
        CustomDeliveryVisit visit, ProgressionCatalogs catalogs, BagSnapshot? before, List<string> notes, CancellationToken cancellationToken)
    {
        var npc = visit.Npc;
        await OpenDeliveryWindowAsync(npc, cancellationToken).ConfigureAwait(false);
        var requests = await Trade.ReadCustomDeliveryRequestsAsync(ItemName, cancellationToken).ConfigureAwait(false);
        _log.Information($"[CustomDelivery] {npc.Name}: " + string.Join("；", requests.Select(r =>
            $"槽{r.Slot} {r.ItemName}({r.LowCollectability}/{r.MidCollectability}/{r.HighCollectability}) 奖励{r.HighReward}{(r.Bonus ? " 加成" : "")}")));

        // Crafted collectables come from the crafting pipeline; gathering/fishing requests are
        // left for later (the crafting slot is always offered).
        var recipeFor = catalogs.CraftingLog.Where(static e => e.Collectable).GroupBy(static e => e.ItemId)
            .ToDictionary(static g => g.Key, static g => g.First());
        var choice = CustomDeliveries.Choose(requests, r => r.Slot == 0 && recipeFor.ContainsKey(r.ItemId));
        if (choice is null)
        {
            await Trade.FireCallbackAsync(NpcTradeDriver.SatisfactionSupplyAddon, cancellationToken, -1).ConfigureAwait(false);
            Report($"老主顾：{npc.Name} 这周的制作类请求做不了，跳过");
            return;
        }

        // Rounds: make what the bag can hold, hand it in, repeat until the client's share is done
        // (collectables do not stack, and the bag is often nearly full).
        var recipe = recipeFor[choice.ItemId];
        if (!HasCollectableTiers(recipe.RecipeId))
        {
            await CloseDeliveryWindowAsync(cancellationToken).ConfigureAwait(false);
            throw new ProgressionException($"读不到 {choice.ItemName} 的收藏价值档位，没有买材料也没有做");
        }

        var done = 0;
        var shortRounds = 0;
        var rankCapUsed = false;
        _deliveryRequestChanged = false;
        var lowBefore = await ReadLowCopiesAsync(choice, cancellationToken).ConfigureAwait(false);
        async Task DiscardLowAsync()
        {
            // Copies below the lowest tier can never be handed in: the ones this run made go, so they hold no bag slots.
            if (before is null || lowBefore is null || IsExcludedFromGains(choice.ItemId)
                || await ReadLowCopiesAsync(choice, cancellationToken).ConfigureAwait(false) is not { } lowNow
                || LowCollectableDiscardPolicy.Select(lowNow, lowBefore, before) is not { Count: > 0 } useless)
                return;
            await CloseDeliveryWindowAsync(cancellationToken).ConfigureAwait(false);
            Report($"老主顾：丢弃这次做的 {useless.Count} 个收藏价值不到 {choice.LowCollectability} 的 {choice.ItemName}");
            await _game.DiscardAsync(useless, cancellationToken).ConfigureAwait(false);
        }

        for (var round = 0; round < 8 && done < visit.Deliveries; round++)
        {
            await DiscardLowAsync().ConfigureAwait(false);
            if (round > 0)
            {
                // A rank-up changes the request (2026-11-23: copies of the old one were then made in vain).
                _deliveryRequestChanged = false;
                await OpenDeliveryWindowAsync(npc, cancellationToken).ConfigureAwait(false);
                requests = await Trade.ReadCustomDeliveryRequestsAsync(ItemName, cancellationToken).ConfigureAwait(false);
                if (!CustomDeliveries.StillRequested(requests, choice))
                {
                    if (CustomDeliveries.Choose(requests, r => r.Slot == 0 && recipeFor.ContainsKey(r.ItemId)) is not { } next
                        || !HasCollectableTiers(recipeFor[next.ItemId].RecipeId))
                    {
                        notes.Add($"{npc.Name}：升级后的制作类请求做不了");
                        break;
                    }

                    Report($"老主顾：{npc.Name} 现在要 {next.ItemName}，剩下 {visit.Deliveries - done} 次改做它");
                    choice = next;
                    recipe = recipeFor[choice.ItemId];
                    shortRounds = 0;
                    rankCapUsed = false;
                    lowBefore = await ReadLowCopiesAsync(choice, cancellationToken).ConfigureAwait(false);
                }
            }

            var have = await _game.ReadItemCountAsync(choice.ItemId, false, cancellationToken, (short)choice.LowCollectability).ConfigureAwait(false);
            var wanted = visit.Deliveries - done;
            // Copies beyond the client's next rank would be for a request that is gone by then.
            if (!rankCapUsed && await DeliveriesUntilRankUpAsync(npc, choice, cancellationToken).ConfigureAwait(false) is var cap && cap < wanted)
            {
                Report($"老主顾：{npc.Name} 再交 {cap} 次就升级换请求，这轮先做 {cap} 个");
                wanted = cap;
                rankCapUsed = true;
            }

            var missing = wanted - have;
            var free = await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false);
            var room = CraftBatching.CollectableRoom(free,
                await NewMaterialCountAsync(choice.ItemId, recipe.RecipeId, catalogs, cancellationToken).ConfigureAwait(false));
            if (missing > room)
            {
                Report($"老主顾：背包只剩 {free} 格（材料也要占格），这轮先做 {room} 个");
                missing = room;
            }

            if (have <= 0 && missing <= 0)
            {
                Report("老主顾：背包没有空位做收藏品了，先清一下背包");
                break;
            }

            var craftFailed = false;
            if (missing > 0)
            {
                await CloseDeliveryWindowAsync(cancellationToken).ConfigureAwait(false);
                // The talk with the client keeps the player occupied for a moment; repair and
                // job switching are refused until it ends.
                await EndTalkAsync(cancellationToken).ConfigureAwait(false);
                await _game.WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                Report($"老主顾：给{npc.Name}做 {choice.ItemName} ×{missing}（收藏价值 ≥{choice.HighCollectability}）");
                try
                {
                    await SwitchJobAsync(recipe.ClassJobId, cancellationToken).ConfigureAwait(false);
                    await CraftAsync(choice.ItemId, recipe.RecipeId, recipe.ClassJobId, missing, hq: false, collectable: true, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (ProgressionException ex)
                {
                    // What is already finished is still handed in, then the next client's turn.
                    craftFailed = true;
                    notes.Add($"{npc.Name}：{ex.Message}");
                    _log.Warning($"[CustomDelivery] {npc.Name}: {ex.Message}");
                    Report($"老主顾：{choice.ItemName} 没做完，先交已经做好的");
                }
            }

            var batch = Math.Min(visit.Deliveries - done,
                await _game.ReadItemCountAsync(choice.ItemId, false, cancellationToken, (short)choice.LowCollectability).ConfigureAwait(false));
            var handedThisRound = 0;
            // Copies that came out below the threshold are remade once, not again and again.
            if (missing > 0 && batch < Math.Min(visit.Deliveries - done, Math.Max(0, have) + missing))
                shortRounds++;
            for (var i = 0; i < batch && !_deliveryCapRefused && !_deliveryRequestChanged; i++)
            {
                if (!await HandInOneAsync(npc, choice, cancellationToken).ConfigureAwait(false))
                    break;
                handedThisRound++;
                done++;
                Report($"老主顾：交给{npc.Name} {done}/{visit.Deliveries}（{choice.ItemName}）");
            }

            // The next round asks the client again.
            if (_deliveryRequestChanged && !craftFailed)
                continue;
            if (handedThisRound == 0 || craftFailed || _deliveryCapRefused)
                break;
            if (shortRounds > 1)
            {
                notes.Add($"{npc.Name}：{choice.ItemName} 补做一轮后收藏价值还是不够，没有再做");
                break;
            }
        }

        await CloseDeliveryWindowAsync(cancellationToken).ConfigureAwait(false);
        await DiscardLowAsync().ConfigureAwait(false);
    }

    /// <summary>Deliveries of this request left before the client's rank goes up.</summary>
    private async Task<int> DeliveriesUntilRankUpAsync(CustomDeliveryNpc npc, CustomDeliveryRequest choice, CancellationToken cancellationToken)
    {
        var (rank, satisfaction) = await Trade.ReadSatisfactionAsync(npc.Row, cancellationToken).ConfigureAwait(false);
        if (_data.GetExcelSheet<Lumina.Excel.Sheets.SatisfactionNpc>().GetRowOrDefault((uint)npc.Row) is not { } sheet
            || rank <= 0 || rank >= sheet.SatisfactionNpcParams.Count)
            return int.MaxValue;
        return CustomDeliveries.UntilRankUp(satisfaction, sheet.SatisfactionNpcParams[rank].SatisfactionRequired, choice.Satisfaction);
    }

    /// <summary>One hand-in: start the slot, fill the 上交 window, close the result. Retries the window once.</summary>
    private async Task<bool> HandInOneAsync(CustomDeliveryNpc npc, CustomDeliveryRequest choice, CancellationToken cancellationToken)
    {
        var before = (await ReadCustomDeliveriesAsync(cancellationToken).ConfigureAwait(false)).Remaining;
        var opened = false;
        for (var attempt = 0; attempt < 2 && !opened; attempt++)
        {
            if (attempt > 0)
            {
                // A rank-up line or the result window can sit in front: clear it and talk again.
                await CloseDeliveryWindowAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
            }

            if (!await _game.IsAddonReadyAsync(NpcTradeDriver.SatisfactionSupplyAddon, cancellationToken).ConfigureAwait(false))
                await OpenDeliveryWindowAsync(npc, cancellationToken).ConfigureAwait(false);
            if (!CustomDeliveries.StillRequested(await Trade.ReadCustomDeliveryRequestsAsync(ItemName, cancellationToken).ConfigureAwait(false), choice))
            {
                _deliveryRequestChanged = true;
                Report($"老主顾：{npc.Name} 现在不要 {choice.ItemName} 了");
                return false;
            }

            opened = await Trade.StartCustomDeliveryAsync(choice.Slot, cancellationToken).ConfigureAwait(false)
                     && await _game.WaitAddonAsync(NpcTradeDriver.RequestAddon, TimeSpan.FromSeconds(8), cancellationToken).ConfigureAwait(false);
        }

        if (!opened)
        {
            Report($"老主顾：{npc.Name} 的上交窗口没有打开");
            return false;
        }

        if (!await Trade.FillAndHandOverAsync(cancellationToken).ConfigureAwait(false))
        {
            Report($"老主顾：{choice.ItemName} 放不进上交窗口（背包里没有够收藏价值的？）");
            return false;
        }

        // Result window (and an occasional confirmation) after the hand-in.
        // Without a result window the client's window simply stays (2026-11-23: every hand-in then sat
        // out the full 12 s): done once the count went down and nothing else is open for a moment.
        var calm = 0;
        for (var t = 0; t < 30; t++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            // A scrip cap warning is refused: the collectable stays in the bag.
            var prompt = await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false);
            if (await AnswerYesnoAsync(cancellationToken, SealCapWarnings).ConfigureAwait(false) is false
                && prompt is not null && SealCapWarnings.Any(word => prompt.Contains(word, StringComparison.Ordinal)))
                _deliveryCapRefused = true;
            else if (_deliveryCapRefused && prompt is null)
                break;
            if (await Trade.CloseCustomDeliveryResultAsync(cancellationToken).ConfigureAwait(false))
                break;
            calm = prompt is null
                   && (await ReadCustomDeliveriesAsync(cancellationToken).ConfigureAwait(false)).Remaining < before
                   && await _game.IsAddonReadyAsync(NpcTradeDriver.SatisfactionSupplyAddon, cancellationToken).ConfigureAwait(false)
                   && !await _game.IsAddonReadyAsync(NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false)
                ? calm + 1
                : 0;
            if (calm >= 3)
                break;
        }

        var after = (await ReadCustomDeliveriesAsync(cancellationToken).ConfigureAwait(false)).Remaining;
        if (after >= before)
        {
            if (await _game.IsAddonReadyAsync(NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false))
                await _game.CloseAddonAsync(NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false);
            Report(_deliveryCapRefused ? "老主顾：票据会超过上限，停止上交" : $"老主顾：交给{npc.Name}后次数没有变化，停止");
            return false;
        }

        await Task.Delay(800, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Closes the delivery window the way its close button does (callback -1), so the talk ends.</summary>
    private async Task CloseDeliveryWindowAsync(CancellationToken cancellationToken)
    {
        if (await Trade.FireCallbackAsync(NpcTradeDriver.SatisfactionSupplyAddon, cancellationToken, -1).ConfigureAwait(false))
            await Task.Delay(800, cancellationToken).ConfigureAwait(false);
        if (await _game.IsAddonReadyAsync(NpcTradeDriver.SatisfactionSupplyAddon, cancellationToken).ConfigureAwait(false))
            await _game.CloseAddonAsync(NpcTradeDriver.SatisfactionSupplyAddon, cancellationToken).ConfigureAwait(false);
        // Back in the client's menu: pick 取消, then click through any goodbye line.
        for (var i = 0; i < 6; i++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            if (!await Trade.CancelSelectStringAsync(cancellationToken).ConfigureAwait(false)
                && !await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false))
                break;
        }
    }

    /// <summary>Goes to the client, talks and picks the first menu row until the delivery window is up.</summary>
    private async Task OpenDeliveryWindowAsync(CustomDeliveryNpc npc, CancellationToken cancellationToken)
    {
        if (await _game.IsAddonReadyAsync(NpcTradeDriver.SatisfactionSupplyAddon, cancellationToken).ConfigureAwait(false))
            return;
        // A recipe notebook left open (failed craft) blocks teleports.
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        if (await _game.DistanceToAsync(npc.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false) is not <= 5f)
        {
            var navigator = _navigator() ?? throw new ProgressionException("寻路插件不可用，请安装并启用 Navex 或 vnavmesh。");
            var aetheryte = _data.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>()
                .FirstOrDefault(row => row.IsAetheryte && row.Territory.RowId == npc.TerritoryId);
            Report($"前往{npc.Zone} {npc.Name}");
            var arrived = aetheryte.RowId != 0
                ? await navigator.TravelViaAetheryte(aetheryte.RowId, aetheryte.PlaceName.ValueNullable?.Name.ExtractText() ?? npc.Zone,
                    npc.TerritoryId, npc.Position, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await _game.DistanceToAsync(npc.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false) is not null
                    ? await navigator.TravelTo(npc.Position, cancellationToken: cancellationToken).ConfigureAwait(false)
                    : await GoIntoDistrictAsync(navigator, npc.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false);
            // Right after a teleport the navmesh may still be loading: retry the walk a few times.
            for (var retry = 0; !arrived && retry < 6; retry++)
            {
                await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
                if (await _game.DistanceToAsync(npc.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false) is null)
                    break;
                arrived = await navigator.TravelTo(npc.Position, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (!arrived)
                throw new ProgressionException($"没能走到{npc.Zone}的{npc.Name}。");
        }

        if (!await _game.InteractByNpcIdAsync(npc.NpcId, cancellationToken).ConfigureAwait(false))
            throw new ProgressionException($"没能和{npc.Name}交谈。");
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            if (await _game.IsAddonReadyAsync(NpcTradeDriver.SatisfactionSupplyAddon, cancellationToken).ConfigureAwait(false))
                return;
            if (!await _game.PickFirstMenuEntryAsync(cancellationToken).ConfigureAwait(false))
                await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false);
        }

        throw new ProgressionException($"{npc.Name} 的老主顾窗口没有打开。");
    }

    /// <summary>Debug: opens a client's delivery window.</summary>
    public async Task<string> TestOpenDeliveryAsync(int row, CancellationToken cancellationToken)
    {
        var npc = CustomDeliveries.Clients.First(c => c.Row == row);
        await OpenDeliveryWindowAsync(npc, cancellationToken).ConfigureAwait(false);
        var requests = await Trade.ReadCustomDeliveryRequestsAsync(ItemName, cancellationToken).ConfigureAwait(false);
        return string.Join("；", requests.Select(r => $"槽{r.Slot} {r.ItemName}"));
    }
}
