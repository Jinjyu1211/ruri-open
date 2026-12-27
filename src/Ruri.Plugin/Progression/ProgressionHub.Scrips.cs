using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Integrations;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>Collectable route (make → hand in → exchange) and plain scrip / tomestone exchange.</summary>
internal sealed partial class ProgressionHub
{
    /// <summary>Aetherytes next to the pinned appraisers (Aetheryte sheet rows).</summary>
    private static readonly Dictionary<uint, (uint AetheryteId, string Name)> AppraiserAetherytes = new()
    {
        [820] = (134, "游末邦"),
        [1186] = (217, "九号解决方案"),
        [478] = (75, "田园郡"),
        [156] = (24, "丧灵钟"),
    };

    public sealed record CollectableRouteRequest(uint JobId, uint ScripItemId, int TargetScrips, uint AppraiserTerritory, uint ExchangeItemId);

    public async Task<string> RunCollectableRouteAsync(CollectableRouteRequest request, CancellationToken cancellationToken)
    {
        var catalogs = await _catalogTask.ConfigureAwait(false);
        if (catalogs.Collectables.Entries.Count == 0)
            throw new ProgressionException(CatalogError ?? "没有读到收藏品数据。");
        if (catalogs.CollectablesQuestId != 0
            && !(await _game.ReadCompletedQuestsAsync([catalogs.CollectablesQuestId], cancellationToken).ConfigureAwait(false)).Any())
            throw new ProgressionException("还没有解锁收藏品：先完成任务「一流工匠的新工作」（伊修加德/莫杜纳）。");

        await SwitchJobAsync(request.JobId, cancellationToken).ConfigureAwait(false);
        var levels = await _game.ReadJobLevelsAsync([request.JobId], cancellationToken).ConfigureAwait(false);
        var level = levels.GetValueOrDefault(request.JobId);
        var handedIn = 0;
        string? note = null;
        // Rounds: make or gather what the bag holds (collectables do not stack), hand it in, until
        // the goal is there. A failed round still hands in what is already done.
        var excluded = new HashSet<uint>();
        var tallies = new Dictionary<uint, FishTally>();
        for (var round = 0; round < MaxCollectableRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
            var held = await HeldCollectablesAsync(catalogs, request, cancellationToken).ConfigureAwait(false);
            var (plan, reason) = CollectableRoutePlanner.Plan(
                catalogs.Collectables, request.JobId, level, request.ScripItemId,
                Balance(request.ScripItemId) + held.Scrips, request.TargetScrips);
            if (plan is null)
            {
                if (round == 0)
                    Report(reason);
                if (held.Count == 0)
                    break;
            }
            else
            {
                Report(plan.Summary);
                try
                {
                    if (plan.Entry.IsCrafted)
                        await CraftCollectablesAsync(catalogs, plan, request.JobId, held.Count, cancellationToken).ConfigureAwait(false);
                    else if (plan.Entry.IsFish)
                        note = await FishCollectablesAsync(catalogs, request, level, tallies, excluded, cancellationToken).ConfigureAwait(false);
                    else
                        note = await GatherCollectablesAsync(catalogs, plan, request, level, excluded, cancellationToken).ConfigureAwait(false);
                }
                catch (ProgressionException ex) when (plan.Entry.IsCrafted && !cancellationToken.IsCancellationRequested && !IsUnsafeFailure(ex.Message))
                {
                    note = ex.Message;
                    _log.Warning($"[Collectables] {ex.Message}");
                    if ((await HeldCollectablesAsync(catalogs, request, cancellationToken).ConfigureAwait(false)).Count == 0)
                    {
                        if (handedIn == 0)
                            throw;
                        break;
                    }

                    Report($"{ex.Message}；先交已经做好的");
                }
            }

            var handed = await HandInCollectablesAsync(catalogs, request.JobId, request.AppraiserTerritory, cancellationToken).ConfigureAwait(false);
            handedIn += handed;
            if (plan is null || handed == 0 || note is not null)
                break;
        }

        await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
        var summary = $"交了 {handedIn} 个收藏品，{ScripIds.Name(request.ScripItemId)}现在 {Balance(request.ScripItemId)}。{note}";
        if (request.ExchangeItemId != 0 && catalogs.Exchanges.Find(request.ExchangeItemId, request.ScripItemId) is { } offer)
        {
            var check = ExchangePlanner.Check(offer, 0, Balance(request.ScripItemId));
            if (check.Ok)
            {
                summary += " " + await ExchangeAsync(offer, check.Quantity, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                summary += " " + check.Message;
            }
        }

        Report(summary);
        return summary;
    }

    private const int MaxCollectableRounds = 20;

    /// <summary>Bag slots a gathering round leaves free.</summary>
    private const int GatherBagReserve = 2;

    /// <summary>The player is doing something else, or what happened is unknown: no follow-up trip to the appraiser.</summary>
    private static bool IsUnsafeFailure(string message)
        => message.Contains("结果不确定", StringComparison.Ordinal)
           || message.Contains("安全检查未通过", StringComparison.Ordinal) && !message.Contains("背包已满", StringComparison.Ordinal);

    /// <summary>What the held collectables of the route's job pay in its scrip, and how many of them can be handed in.</summary>
    private async Task<(int Scrips, int Count)> HeldCollectablesAsync(
        ProgressionCatalogs catalogs, CollectableRouteRequest request, CancellationToken cancellationToken)
    {
        var bag = await _game.ReadBagAsync(cancellationToken).ConfigureAwait(false);
        var counts = bag.Where(static stack => stack.Collectable).GroupBy(static stack => stack.ItemId)
            .ToDictionary(static group => group.Key, static group => group.Sum(static stack => stack.Quantity));
        int scrips = 0, count = 0;
        foreach (var entry in catalogs.Collectables.Entries)
        {
            if (entry.ClassJobId != request.JobId || !counts.TryGetValue(entry.ItemId, out var total))
                continue;
            // A tier the item does not have (0) counts nothing.
            async Task<int> AtLeast(int collectability) => collectability <= 0 ? 0
                : total - (await _game.ReadLowCollectablesAsync(entry.ItemId, collectability, cancellationToken).ConfigureAwait(false))
                    .Sum(static stack => stack.Quantity);
            var low = entry.LowCollectability <= 0 ? total : await AtLeast(entry.LowCollectability).ConfigureAwait(false);
            count += low;
            if (entry.RewardItemId != request.ScripItemId || low == 0)
                continue;
            scrips += CollectableRoutePlanner.HeldValue(entry, low,
                await AtLeast(entry.MidCollectability).ConfigureAwait(false), await AtLeast(entry.HighCollectability).ConfigureAwait(false));
        }

        return (scrips, count);
    }

    private async Task CraftCollectablesAsync(
        ProgressionCatalogs catalogs, CollectableRoutePlan plan, uint jobId, int heldCount, CancellationToken cancellationToken)
    {
        var entry = plan.Entry;
        var recipe = catalogs.CraftingLog.FirstOrDefault(recipe => recipe.ItemId == entry.ItemId && recipe.ClassJobId == jobId);
        var free = await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false);
        var batch = CollectableRoutePlanner.CraftBatch(plan.Quantity, free, recipe?.Ingredients.Count(static id => id > 19) ?? 4);
        if (batch <= 0)
        {
            if (heldCount > 0)
                return;
            throw new ProgressionException($"背包只剩 {free} 格，放不下收藏品，先清一下背包。");
        }

        // Right after a hand-in the game still refuses repair and job switches for a moment.
        await _game.WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        Report(batch < plan.Quantity
            ? $"制作收藏品 {entry.Name} ×{batch}（背包剩 {free} 格，分批做，共 {plan.Quantity} 个）"
            : $"制作收藏品 {entry.Name} ×{batch}");
        await CraftAsync(entry.ItemId, 0, jobId, batch, hq: false, collectable: true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gathers until the held collectables reach the goal or the bag is full, going round the timed
    /// nodes as they open (<see cref="CollectableRotation"/>). Returns why it stopped short, or null.
    /// </summary>
    private async Task<string?> GatherCollectablesAsync(
        ProgressionCatalogs catalogs, CollectableRoutePlan plan, CollectableRouteRequest request, int level, HashSet<uint> excluded,
        CancellationToken cancellationToken)
    {
        var gathering = _gathering() ?? throw new ProgressionException("采集引擎不可用。");
        if (gathering is not IGatheringAvailability availability)
        {
            await GatherAsync(plan.Entry.ItemId, plan.Quantity, collectable: true, plan.TargetCollectability, cancellationToken).ConfigureAwait(false);
            return null;
        }

        // Legendary nodes stay invisible until their tome is read; buying one only to earn scrips makes
        // no sense, so those items are left out (2026-11-23: five minutes around a node that never came).
        foreach (var entry in CollectableRoutePlanner.Candidates(catalogs.Collectables, request.JobId, level, request.ScripItemId))
        {
            if (FolkloreFor(entry.ItemId) is { } tome && !await _game.IsFolkloreUnlockedAsync(tome.TomeId, cancellationToken).ConfigureAwait(false))
            {
                excluded.Add(entry.ItemId);
                _log.Information($"[Collectables] {entry.Name} left out: {tome.Name} not read.");
            }
        }

        var empty = new Dictionary<uint, int>();
        var lowFloor = new HashSet<uint>();
        for (var visit = 0; visit < 300;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var free = await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false);
            var held = await HeldCollectablesAsync(catalogs, request, cancellationToken).ConfigureAwait(false);
            var current = Balance(request.ScripItemId) + held.Scrips;
            if (free <= GatherBagReserve)
                return held.Count > 0 ? null : $"背包只剩 {free} 格，放不下收藏品，先清一下背包。";

            var candidates = CollectableRoutePlanner.Candidates(catalogs.Collectables, request.JobId, level, request.ScripItemId)
                .Where(entry => !excluded.Contains(entry.ItemId)).ToArray();
            var previews = await Task.WhenAll(candidates.Select(entry => availability.PreviewGatherAsync(entry.ItemId, cancellationToken)))
                .ConfigureAwait(false);
            var spots = new List<CollectableSpot>(candidates.Length);
            for (var i = 0; i < candidates.Length; i++)
            {
                if (previews[i] is { Uninterruptible: false } info)
                    spots.Add(new CollectableSpot(candidates[i], info.Wait, info.WindowEnd, info.InCurrentZone));
            }

            var now = DateTimeOffset.UtcNow;
            if (CollectableRotation.Next(spots, now) is not { } move)
            {
                if (spots.Count == 0)
                    return "没有现在能采的收藏品点了。";
                // Only a window that is just closing is left: look again once it closed.
                Report("等待下一个收藏品采集点");
                await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                continue;
            }

            var entry = move.Spot.Entry;
            // Planned at the top tier, so it never asks for more than the goal (or the cap) has room for.
            var (want, _) = CollectableRoutePlanner.Plan(catalogs.Collectables, request.JobId, level, request.ScripItemId, current,
                request.TargetScrips, maxItems: free - GatherBagReserve, chosen: entry);
            if (want is null)
                return null;
            _log.Information("[Collectables] Spots: " + string.Join("、", spots.Select(spot =>
                    $"{spot.Entry.Name}({spot.Entry.HighReward}票,{(spot.IsTimed ? spot.Wait > TimeSpan.Zero ? $"等{spot.Wait.TotalMinutes:0}分" : "开着" : "常驻")})"))
                + $" → {entry.Name} ×{want.Quantity}");
            Report(move.Spot.Wait > TimeSpan.Zero
                ? $"等 {entry.Name} 的采集点（{Math.Ceiling(move.Spot.Wait.TotalMinutes):0} 分钟后出现），票据 {current}/{request.TargetScrips}"
                : $"采集收藏品 {entry.Name}（每个最多 {entry.HighReward} 票），票据 {current}/{request.TargetScrips}");

            // The engine gets only the last minutes of a wait: until then another look costs nothing.
            if (move.Spot.Wait > CollectableRotation.FillMargin)
            {
                var rest = move.Spot.Wait - CollectableRotation.FillMargin;
                await Task.Delay(rest < TimeSpan.FromSeconds(30) ? rest : TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
                continue;
            }

            visit++;
            var before = await CollectableCountAsync(entry.ItemId, cancellationToken).ConfigureAwait(false);
            var result = await gathering.ExecuteGatherAsync(new GatherExecutionRequest(entry.ItemId, want.Quantity)
            {
                Collectable = true,
                // Top tier only; when a whole visit gave nothing that way (stats, GP), a lower tier
                // with the node's last hit pays more than losing the hit.
                MinimumCollectability = lowFloor.Contains(entry.ItemId) ? entry.LowCollectability : want.TargetCollectability,
                ReturnWhenDone = false,
                // Back here once the node is spent and its next window is far: others open before.
                MayDefer = true,
                Schedule = new GatherSchedule
                {
                    YieldAt = move.YieldAt,
                    WaitingForItemId = move.WaitingFor?.Entry.ItemId ?? 0,
                    WaitingForOpensAt = move.WaitingFor is { } waitingFor ? now + waitingFor.Wait : null,
                    DeferThreshold = move.Spot.Wait + TimeSpan.FromMinutes(1.5),
                },
            }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var gained = await CollectableCountAsync(entry.ItemId, cancellationToken).ConfigureAwait(false) - before;
            _log.Information($"[Collectables] {entry.Name}: +{gained}, {result.Disposition}{(result.Deferred ? " (deferred)" : "")} {result.Detail}");
            if (result.Disposition != ExternalRunDisposition.Completed && !result.Deferred)
            {
                // Refused before it started (level, tome...): the other spots may still work.
                // Anything else leaves the engine in an unknown state: stop here.
                if (result.Disposition != ExternalRunDisposition.Rejected)
                    throw new ProgressionException($"采集 {entry.Name} 失败：{result.Detail}");
                excluded.Add(entry.ItemId);
                if (candidates.Length <= 1)
                    return $"采集 {entry.Name} 失败：{result.Detail}";
            }
            else if (gained > 0)
            {
                empty.Remove(entry.ItemId);
            }
            else if (lowFloor.Add(entry.ItemId))
            {
                _log.Information($"[Collectables] {entry.Name}: nothing at {want.TargetCollectability}, lower tiers are taken from now on.");
            }
            else if ((empty[entry.ItemId] = empty.GetValueOrDefault(entry.ItemId) + 1) >= 2)
            {
                // Several visits without a single item: not for this character.
                Report($"{entry.Name} 去了几次都没采到，这次不再去");
                excluded.Add(entry.ItemId);
            }
        }

        return null;
    }

    /// <summary>
    /// Goes to the appraiser and hands in every collectable of the job's tab that is in the bag.
    /// Stops when the window refuses (scrip cap warning, nothing left) and verifies each hand-in
    /// by the bag count.
    /// </summary>
    public async Task<int> HandInCollectablesAsync(ProgressionCatalogs catalogs, uint jobId, uint territory, CancellationToken cancellationToken, bool dryRun = false)
    {
        var entries = catalogs.Collectables.Entries.Where(entry => entry.ClassJobId == jobId).ToArray();
        var bag = await _game.ReadBagAsync(cancellationToken).ConfigureAwait(false);
        var inBag = entries.Where(entry => bag.Any(stack => stack.ItemId == entry.ItemId && stack.Collectable)).ToArray();
        // Copies below the lowest tier can never be handed in: no trip and no refused hand-in for them.
        var lowCopies = new Dictionary<uint, int>();
        foreach (var entry in inBag.Where(static entry => entry.LowCollectability > 0))
        {
            lowCopies[entry.ItemId] = (await _game.ReadLowCollectablesAsync(entry.ItemId, entry.LowCollectability, cancellationToken)
                .ConfigureAwait(false)).Sum(static stack => stack.Quantity);
        }

        var held = inBag.Where(entry => bag.Where(stack => stack.ItemId == entry.ItemId && stack.Collectable).Sum(static stack => stack.Quantity)
            > lowCopies.GetValueOrDefault(entry.ItemId)).ToArray();
        if (held.Length == 0)
        {
            Report("背包里没有这个职业能交的收藏品。");
            return 0;
        }

        var appraiser = catalogs.Appraisers.FirstOrDefault(npc => npc.TerritoryId == territory) ?? catalogs.Appraisers.FirstOrDefault()
            ?? throw new ProgressionException("没有找到收藏品交易员的位置。");
        await TravelToAsync(appraiser, cancellationToken).ConfigureAwait(false);

        Report($"与{appraiser.Name}交谈");
        if (!await _game.InteractByNameAsync(appraiser.Name, cancellationToken).ConfigureAwait(false)
            || !await _game.WaitAddonAsync(ProgressionGame.CollectablesShopAddon, TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false))
            throw new ProgressionException($"没能打开{appraiser.Name}的收藏品交易窗口。");

        var tab = (int)(jobId - 8);
        var count = 0;
        try
        {
            var tabbed = await _game.CollectablesSelectTabAsync(tab, cancellationToken).ConfigureAwait(false);
            _log.Information($"[Collectables] Window open; select tab {tab}: {tabbed}.");
            await Task.Delay(800, cancellationToken).ConfigureAwait(false);
            var capped = new HashSet<uint>();
            foreach (var entry in held)
            {
                for (var guard = 0; guard < 200; guard++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var before = await CollectableCountAsync(entry.ItemId, cancellationToken).ConfigureAwait(false);
                    if (before <= lowCopies.GetValueOrDefault(entry.ItemId) || capped.Contains(entry.RewardItemId))
                        break;
                    var index = catalogs.Collectables.TurnInRowIndex(entry.ItemId);
                    if (index < 0)
                    {
                        _log.Warning($"[Collectables] {entry.Name} is not in tab {tab}.");
                        break;
                    }

                    _log.Information($"[Collectables] Tab {tab}: selecting row {index} for {entry.Name}.");
                    var selected = await _game.CollectablesSelectItemAsync(index, cancellationToken).ConfigureAwait(false);
                    await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                    if (dryRun)
                    {
                        _log.Information($"[Collectables] Dry run: row {index} selected ({selected}); window left open.");
                        return 0;
                    }

                    var submitted = await _game.CollectablesSubmitAsync(cancellationToken).ConfigureAwait(false);
                    _log.Information($"[Collectables] select={selected} submit={submitted}.");
                    // The hand-in round-trips to the server: poll the bag for up to 3 s.
                    for (var wait = 0; wait < 15; wait++)
                    {
                        await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                        if (await CollectableCountAsync(entry.ItemId, cancellationToken).ConfigureAwait(false) < before)
                            break;
                        if (await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false) is not null)
                            break;
                    }

                    // The window asks before a hand-in would pass the scrip cap: no more for that scrip.
                    if (await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false) is { } prompt)
                    {
                        Report($"交易员提示：{prompt.Trim()}；这种票据停止上交（不会超出上限）。");
                        await _game.CloseAddonAsync("SelectYesno", cancellationToken).ConfigureAwait(false);
                        if (held.All(other => other.RewardItemId == entry.RewardItemId))
                            return count;
                        capped.Add(entry.RewardItemId);
                        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    var after = await CollectableCountAsync(entry.ItemId, cancellationToken).ConfigureAwait(false);
                    if (after >= before)
                    {
                        _log.Warning($"[Collectables] Hand-in of {entry.Name} was not confirmed by the bag count.");
                        break;
                    }

                    count += before - after;
                    Report($"已上交 {entry.Name}（共 {count} 个）");
                }
            }
        }
        finally
        {
            if (!dryRun)
                await _game.CloseAddonAsync(ProgressionGame.CollectablesShopAddon, CancellationToken.None).ConfigureAwait(false);
        }

        return count;
    }

    private async Task<int> CollectableCountAsync(uint itemId, CancellationToken cancellationToken)
    {
        var bag = await _game.ReadBagAsync(cancellationToken).ConfigureAwait(false);
        return bag.Where(stack => stack.ItemId == itemId && stack.Collectable).Sum(static stack => stack.Quantity);
    }

    private async Task TravelToAsync(ShopNpc npc, CancellationToken cancellationToken)
    {
        // Already standing at the NPC (for example the window is still open): no trip, and no
        // teleport attempt, which the game refuses while a shop window is up.
        if (await _game.DistanceToAsync(npc.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false) is <= 6f)
            return;
        await _game.CloseAddonAsync(ProgressionGame.CollectablesShopAddon, cancellationToken).ConfigureAwait(false);

        var navigator = _navigator() ?? throw new ProgressionException("寻路插件不可用，请安装并启用 Navex 或 vnavmesh。");
        Report($"前往{npc.TerritoryName} {npc.Name}");
        bool arrived;
        if (AppraiserAetherytes.TryGetValue(npc.TerritoryId, out var aetheryte))
        {
            arrived = await navigator.TravelViaAetheryte(aetheryte.AetheryteId, aetheryte.Name, npc.TerritoryId, npc.Position,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else if (await navigator.TravelInCity(npc.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false) is { } inCity)
        {
            arrived = inCity;
        }
        else
        {
            // TravelTo only walks in the current zone: the same coordinates in another map are a
            // different place (2026-11-23: walked off in 夏劳尼荒野 toward an NPC in 乌尔达哈).
            if (await _game.DistanceToAsync(npc.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false) is null
                && (EnterTerritory is not { } enter || !await enter(npc.TerritoryId, cancellationToken).ConfigureAwait(false)))
                throw new ProgressionException($"没能到{npc.TerritoryName}（{npc.Name}）。");
            await _game.WaitIdleAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
            if (await _game.DistanceToAsync(npc.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false) is null)
                throw new ProgressionException($"没能到{npc.TerritoryName}（{npc.Name}）。");
            arrived = await navigator.TravelTo(npc.Position, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (!arrived)
            throw new ProgressionException($"没能走到{npc.TerritoryName}的{npc.Name}。");
    }

    /// <summary>
    /// Exchanges through Omni's NPC shop module, pinned to an NPC that sells the entry for this
    /// currency (the same item is often also sold for gil elsewhere, and Omni would pick that
    /// one). Checked against the balance before, verified by the item count after.
    /// </summary>
    public async Task<string> ExchangeAsync(ExchangeOffer offer, int quantity, CancellationToken cancellationToken, uint vendorOverride = 0)
    {
        ExcludeFromGains(offer.ItemId);
        await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
        var check = ExchangePlanner.Check(offer, quantity, Balance(offer.CostItemId));
        if (!check.Ok)
            throw new ProgressionException(check.Message);
        if (offer.Routes.Count > 0)
            return await ExchangeInWindowAsync(offer, check.Quantity, cancellationToken).ConfigureAwait(false);

        var bridge = _npcShop ?? throw new ProgressionException("Omni Toolbox 的 NPC 商店接口不可用。");
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var vendor = vendorOverride != 0 ? vendorOverride : offer.NpcIds.Select(id => catalogs.NpcsById.GetValueOrDefault(id))
            .FirstOrDefault(static npc => npc is { TerritoryId: > 0 })?.NpcId ?? offer.NpcIds.FirstOrDefault();
        Report(check.Message + (vendor != 0 ? $"（商人 {vendor}）" : string.Empty));

        // Omni finds its own way; in a city ruri's is faster. Whatever is left of it stays Omni's.
        if (catalogs.NpcsById.GetValueOrDefault(vendor) is { TerritoryId: > 0 } seller && seller.Position != default && _navigator() is { } navigator
            && await _game.DistanceToAsync(seller.TerritoryId, seller.Position, cancellationToken).ConfigureAwait(false) is not <= 6f)
        {
            await navigator.TravelInCity(seller.TerritoryId, seller.Position, cancellationToken).ConfigureAwait(false);
        }

        var receives = check.Quantity * Math.Max(1, offer.ReceiveCount);
        var before = await _game.ReadItemCountAsync(offer.ItemId, false, cancellationToken).ConfigureAwait(false);
        var request = await bridge.RequestPurchaseAsync(offer.ItemId, (uint)receives, vendor, cancellationToken).ConfigureAwait(false);
        if (!request.Accepted)
            throw new ProgressionException($"Omni Toolbox 没有受理兑换：{OmniIpcText.Explain(request.Error)}");

        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(4);
        OmniOperationSnapshot? last = null;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            var after = await _game.ReadItemCountAsync(offer.ItemId, false, cancellationToken).ConfigureAwait(false);
            if (after - before >= receives)
                break;
            if (request.OperationId is { } id)
            {
                last = await bridge.GetOperationAsync(id, cancellationToken).ConfigureAwait(false);
                if (last is { State: OmniOperationState.Failed or OmniOperationState.Cancelled })
                    throw new ProgressionException($"兑换失败：{OmniIpcText.Explain(last.Error)}");
                if (last is { State: OmniOperationState.Succeeded or OmniOperationState.Unconfirmed })
                {
                    // Give the bag a moment to show the item before judging.
                    await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
                    after = await _game.ReadItemCountAsync(offer.ItemId, false, cancellationToken).ConfigureAwait(false);
                    if (after - before >= receives)
                        break;
                    throw new ProgressionException($"Omni 结束了兑换（{last.State}，{OmniIpcText.Explain(last.Error)}），但背包里没多出 {offer.ItemName}。");
                }
            }
        }

        await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
        return $"已兑换 {offer.ItemName} ×{receives}，{offer.CostName}剩 {Balance(offer.CostItemId)}。";
    }

    /// <summary>
    /// Scrip exchanges are InclusionShop windows, which Omni's NPC shop module only opens.
    /// Ruri drives the window itself: an NPC of one of the entry's windows that stands nearby (or
    /// the first one with a known position, travelled to), category, sub-category, the row read
    /// from the window by item id, amount, confirm; verified by the item count.
    /// </summary>
    private async Task<string> ExchangeInWindowAsync(ExchangeOffer offer, int quantity, CancellationToken cancellationToken)
    {
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var allNpcs = offer.Routes.SelectMany(static route => route.NpcIds).Distinct().ToArray();
        var npcId = await _game.FindNearbyNpcAsync(allNpcs, 40f, cancellationToken).ConfigureAwait(false);
        ExchangeRoute? route = npcId != 0 ? offer.Routes.First(r => r.NpcIds.Contains(npcId)) : null;
        if (route is null)
        {
            (route, var npc) = offer.Routes
                .Select(r => (Route: r, Npc: r.NpcIds.Select(id => catalogs.NpcsById.GetValueOrDefault(id))
                    .Where(static n => n is { TerritoryId: > 0 })
                    // An exchange next to a known aetheryte first: no city districts to cross.
                    .OrderByDescending(static n => AppraiserAetherytes.ContainsKey(n!.TerritoryId)).FirstOrDefault()))
                .Where(static pair => pair.Npc is not null)
                .OrderByDescending(static pair => AppraiserAetherytes.ContainsKey(pair.Npc!.TerritoryId))
                .FirstOrDefault();
            if (route is null || npc is null)
                throw new ProgressionException($"找不到能兑换 {offer.ItemName} 的工票交易员位置。");
            await TravelToAsync(npc, cancellationToken).ConfigureAwait(false);
            npcId = npc.NpcId;
        }
        else if (await _game.NpcPositionAsync(npcId, cancellationToken).ConfigureAwait(false) is { } at)
        {
            // Close enough to see, maybe not to talk: walk the last stretch.
            if (await _game.FindNearbyNpcAsync([npcId], 6f, cancellationToken).ConfigureAwait(false) == 0
                && _navigator() is { } navigator)
                await navigator.TravelTo(at, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var before = await _game.ReadItemCountAsync(offer.ItemId, false, cancellationToken).ConfigureAwait(false);
        if (!await _game.IsAddonReadyAsync(ProgressionGame.InclusionShopAddon, cancellationToken).ConfigureAwait(false))
        {
            Report($"与工票交易员交谈（{offer.CostName}兑换 {offer.ItemName}）");
            if (!await _game.InteractByNpcIdAsync(npcId, cancellationToken).ConfigureAwait(false))
                throw new ProgressionException("没能和工票交易员交谈（离得太远或被挡住）。");
            for (var i = 0; i < 25 && !await _game.IsAddonReadyAsync(ProgressionGame.InclusionShopAddon, cancellationToken).ConfigureAwait(false); i++)
            {
                await _game.PickFirstMenuEntryAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            }

            if (!await _game.IsAddonReadyAsync(ProgressionGame.InclusionShopAddon, cancellationToken).ConfigureAwait(false))
                throw new ProgressionException("工票交易窗口没有打开。");
        }

        try
        {
            await _game.InclusionSelectPageAsync(route.Page, cancellationToken).ConfigureAwait(false);
            await Task.Delay(600, cancellationToken).ConfigureAwait(false);
            // The sub-category list starts with a "please choose" row: sheet position + 1.
            await _game.InclusionSelectSubPageAsync(route.SubPage + 1, cancellationToken).ConfigureAwait(false);
            await Task.Delay(800, cancellationToken).ConfigureAwait(false);

            var remaining = quantity * Math.Max(1, offer.ReceiveCount);
            while (remaining > 0)
            {
                var row = await _game.InclusionFindRowAsync(offer.ItemId, cancellationToken).ConfigureAwait(false)
                    ?? throw new ProgressionException($"兑换窗口第 {route.Page + 1} 类第 {route.SubPage + 1} 页里没有 {offer.ItemName}（可能还没解锁）。");
                var batch = Math.Min(remaining, 99);
                var mark = await _game.ReadItemCountAsync(offer.ItemId, false, cancellationToken).ConfigureAwait(false);
                await _game.InclusionSelectItemAsync(row.IndexValue, batch, cancellationToken).ConfigureAwait(false);
                if (!await _game.WaitAddonAsync(ProgressionGame.ExchangeDialogAddon, TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false))
                    throw new ProgressionException("兑换确认框没有出现（点数不够或已到持有上限）。");
                // Like the supply reward window, the dialog ignores an answer in its first moments.
                await Task.Delay(700, cancellationToken).ConfigureAwait(false);
                await _game.ConfirmExchangeDialogAsync(cancellationToken).ConfigureAwait(false);
                var got = false;
                for (var i = 0; i < 20 && !got; i++)
                {
                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                    got = await _game.ReadItemCountAsync(offer.ItemId, false, cancellationToken).ConfigureAwait(false) > mark;
                    // Some goods ask once more; only a question naming this very item is answered.
                    if (!got && await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false) is { } question)
                    {
                        _log.Information($"[Exchange] Question: {question}");
                        if (question.Contains(offer.ItemName, StringComparison.Ordinal))
                            await _game.ConfirmYesnoAsync([offer.ItemName], cancellationToken).ConfigureAwait(false);
                    }
                }

                if (!got)
                {
                    _log.Warning($"[Exchange] {offer.ItemName} did not arrive. Windows: {await _game.DescribeAddonsAsync(cancellationToken).ConfigureAwait(false)}");
                }

                if (!got)
                    throw new ProgressionException($"确认了兑换，但背包里没多出 {offer.ItemName}。");
                remaining -= batch;
            }
        }
        finally
        {
            await _game.CloseAddonAsync(ProgressionGame.InclusionShopAddon, CancellationToken.None).ConfigureAwait(false);
        }

        var after = await _game.ReadItemCountAsync(offer.ItemId, false, cancellationToken).ConfigureAwait(false);
        await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
        return $"已兑换 {offer.ItemName} ×{after - before}，{offer.CostName}剩 {Balance(offer.CostItemId)}。";
    }
}
