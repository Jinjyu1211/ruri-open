using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Dailies;
using Ruri.Core.Firmament;
using Ruri.Core.Integrations;
using Ruri.Core.Progression;
using Ruri.Core.Quests;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 天穹街 (Ishgard Restoration) and 云冠群岛 (the Diadem): crafter turn-ins at 波特金 (leveling or
/// scrips), the kupo lottery, 弗洛帕桑 inspection of Diadem materials, 艾妮's scrip exchange, and a
/// mode that ties them together. Pending Manual Validation.
/// </summary>
internal sealed partial class ProgressionHub
{
    /// <summary>In front of 波特金 / 莉兹贝丝 (world position from the research, pot0to's route).</summary>
    private static readonly Vector3 PotkinSpot = new(52.75f, -16f, 168.93f);

    private IReadOnlyList<FirmamentSupplyEntry>? _firmamentEntries;
    private IReadOnlyList<FirmamentInspection>? _firmamentInspections;
    private IReadOnlyList<(uint ShopId, uint ItemId, string Name, int Cost)>? _firmamentShop;

    public sealed record FirmamentRequest(
        IReadOnlyList<uint> Jobs,
        int TargetLevel,
        int CountPerJob,
        bool Special,
        bool Lottery,
        bool InspectAfterGathering,
        bool DryRun = false);

    public IReadOnlyList<FirmamentSupplyEntry> FirmamentEntries
        => _firmamentEntries ??= FirmamentCatalogBuilder.SupplyEntries(_data.Excel);

    public IReadOnlyList<FirmamentInspection> FirmamentInspections
        => _firmamentInspections ??= FirmamentCatalogBuilder.Inspections(_data.Excel);

    public IReadOnlyList<(uint ShopId, uint ItemId, string Name, int Cost)> FirmamentShop
        => _firmamentShop ??= FirmamentCatalogBuilder.ScripShop(_data.Excel);

    private QuestNpcLocation FirmamentNpc(uint npcId, string name)
    {
        // These NPCs have no Level row: walk to 波特金's spot, then find the NPC on the spot.
        var spot = npcId == FirmamentPlanner.FlotpassantNpc ? new Vector3(-18.58f, -16f, 139.02f) : PotkinSpot;
        return new QuestNpcLocation(npcId, name, FirmamentPlanner.FirmamentTerritory, spot);
    }

    public async Task<int> ReadSkybuilderScripsAsync(CancellationToken cancellationToken)
        => (await _game.ReadCurrenciesAsync([(FirmamentPlanner.ScripItemId, "天穹街振兴票", CurrencyKind.Scrip, FirmamentPlanner.ScripCap, false)], cancellationToken)
            .ConfigureAwait(false)).FirstOrDefault()?.Count ?? 0;

    /// <summary>Gets to 天穹街 (Lifestream "firmament"); no-op when already there.</summary>
    private async Task GoToFirmamentAsync(CancellationToken cancellationToken)
    {
        if (await _game.DistanceToAsync(FirmamentPlanner.FirmamentTerritory, PotkinSpot, cancellationToken).ConfigureAwait(false) is not null)
            return;
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        if (await _game.DistanceToAsync(FirmamentPlanner.DiademTerritory, default, cancellationToken).ConfigureAwait(false) is not null)
            throw new ProgressionException("现在还在云冠群岛里，先退出副本再继续。");
        if (_navigator() is not LifestreamIpcNavigator lifestream)
            throw new ProgressionException("去天穹街需要 Lifestream。");
        Report("前往天穹街");
        if (await lifestream.EnterCityAsync(FirmamentPlanner.FirmamentTerritory, PotkinSpot, mayTeleport: true, cancellationToken).ConfigureAwait(false) != true
            && !await lifestream.RunLifestreamCommandAsync("firmament", TimeSpan.FromSeconds(90), cancellationToken).ConfigureAwait(false)
            && await _game.DistanceToAsync(FirmamentPlanner.FirmamentTerritory, PotkinSpot, cancellationToken).ConfigureAwait(false) is null)
            throw new ProgressionException("没能到天穹街（Lifestream firmament 失败）。");
        await _game.WaitIdleAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
    }

    private async Task TalkAtFirmamentAsync(QuestNpcLocation npc, CancellationToken cancellationToken)
    {
        await GoToFirmamentAsync(cancellationToken).ConfigureAwait(false);
        await TalkToAsync(npc, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Talks to the NPC and clicks through menus (first entry) until <paramref name="addon"/> opens.</summary>
    private async Task OpenFirmamentWindowAsync(QuestNpcLocation npc, IReadOnlyList<string> addons, IReadOnlyList<string> menuWords, CancellationToken cancellationToken,
        string? confirm = null)
    {
        foreach (var name in addons)
        {
            if (await _game.IsAddonReadyAsync(name, cancellationToken).ConfigureAwait(false))
                return;
        }

        await TalkAtFirmamentAsync(npc, cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            foreach (var name in addons)
            {
                if (await _game.IsAddonReadyAsync(name, cancellationToken).ConfigureAwait(false))
                    return;
            }

            if (confirm is not null && await _game.ConfirmYesnoAsync([confirm], cancellationToken).ConfigureAwait(false))
                continue;
            var menu = await Journal.ReadMenuAsync(cancellationToken).ConfigureAwait(false);
            if (menu.Entries.Count > 0)
            {
                var index = menu.Entries.ToList().FindIndex(e => menuWords.Any(w => e.Contains(w, StringComparison.Ordinal)));
                await Journal.PickMenuEntryAsync(menu.Addon, index < 0 ? 0 : index, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false);
        }

        throw new ProgressionException($"{npc.Name} 的窗口没有打开。");
    }

    // ---------------------------------------------------------------- 交纳

    /// <summary>Experience from <paramref name="level"/> to <paramref name="target"/> (ParamGrow; ignores the current bar).</summary>
    private long ExpToLevel(int level, int target)
    {
        var grow = _data.GetExcelSheet<Lumina.Excel.Sheets.ParamGrow>();
        long total = 0;
        for (var l = Math.Max(1, level); l < target; l++)
            total += grow.GetRowOrDefault((uint)l)?.ExpToNext ?? 0;
        return total;
    }

    /// <summary>Makes and hands in 天穹街 turn-ins for each job until its target (level / count) or the scrip cap.</summary>
    public async Task<string> RunFirmamentSupplyAsync(FirmamentRequest request, CancellationToken cancellationToken)
    {
        if ((await _game.ReadCompletedQuestsAsync([FirmamentPlanner.UnlockQuest], cancellationToken).ConfigureAwait(false)).Count == 0)
            return "还没做「仰望天穹之街」（任务 69208），天穹街没有开放。";
        var lines = new List<string>();
        var queue = request.Jobs.Distinct().Where(JobNames.IsCrafter).ToList();
        while (queue.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // As many jobs as the bag holds are crafted in one order and handed in on one visit.
            var (group, made) = await MakeFirmamentTogetherAsync(queue, request, cancellationToken).ConfigureAwait(false);
            foreach (var job in group)
            {
                cancellationToken.ThrowIfCancellationRequested();
                queue.Remove(job);
                try
                {
                    lines.Add($"{JobNames.Name(job)}：{await SupplyJobAsync(job, request, made, cancellationToken).ConfigureAwait(false)}");
                }
                catch (ProgressionException ex)
                {
                    // The copies of the other jobs are made already: their hand-in still happens.
                    lines.Add($"{JobNames.Name(job)}：{ex.Message}");
                    Report(ex.Message);
                }
            }
        }

        var summary = "天穹街交纳：" + string.Join("；", lines) + $"；振兴票 {await ReadSkybuilderScripsAsync(cancellationToken).ConfigureAwait(false)}";
        Report(summary);
        return summary;
    }

    /// <summary>Copies 波特金 takes (collectability at or above the lowest tier).</summary>
    private async Task<int> ReadySuppliesAsync(FirmamentSupplyEntry entry, CancellationToken cancellationToken)
    {
        var total = await CollectableCountAsync(entry.ItemId, cancellationToken).ConfigureAwait(false);
        var low = await _game.ReadLowCollectablesAsync(entry.ItemId, FirmamentHandIn.LowestThreshold(entry), cancellationToken).ConfigureAwait(false);
        return Math.Max(0, total - low.Sum(static stack => stack.Quantity));
    }

    /// <summary>
    /// First round of several jobs in one order: one purchase round and one trip instead of one per job.
    /// Returns the jobs to hand in next (the first of the queue alone when there is nothing to combine)
    /// and the copies made per item.
    /// </summary>
    private async Task<(IReadOnlyList<uint> Jobs, Dictionary<uint, int> Made)> MakeFirmamentTogetherAsync(
        IReadOnlyList<uint> queue, FirmamentRequest request, CancellationToken cancellationToken)
    {
        var made = new Dictionary<uint, int>();
        if (queue.Count < 2 || request.DryRun)
            return ([queue[0]], made);
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var levels = await _game.ReadJobLevelsAsync(queue, cancellationToken).ConfigureAwait(false);
        var inBag = await PlainStacksAsync(cancellationToken).ConfigureAwait(false);
        var free = await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false);
        var scrips = await ReadSkybuilderScripsAsync(cancellationToken).ConfigureAwait(false);
        var countRun = request.CountPerJob > 0;
        var needs = new List<(uint Job, FirmamentSupplyEntry Entry, int Ready, CraftNeed Craft)>();
        foreach (var job in queue)
        {
            var level = levels.GetValueOrDefault(job);
            var entry = level < 20 ? null : FirmamentPlanner.EntryFor(FirmamentEntries, job, level, request.Special);
            if (entry is null || entry.RecipeId == 0 || !HasCollectableTiers(entry.RecipeId))
                continue;
            var ready = await ReadySuppliesAsync(entry, cancellationToken).ConfigureAwait(false);
            var materials = NewMaterials(entry.ItemId, entry.RecipeId, catalogs, inBag).Count;
            var exp = request.TargetLevel > level ? ExpToLevel(level, Math.Min(request.TargetLevel, entry.LevelMax + 1)) : 0;
            if (FirmamentPlanner.Plan(entry, request.CountPerJob, exp, scrips, free, materials, countRun ? ready : 0) is not { Quantity: > 0 } plan)
                continue;
            scrips += plan.Quantity * entry.Top.Scrips;
            var craft = FirmamentHandIn.ToCraft(plan.Quantity, ready, 0, countRun);
            if (craft > 0)
                needs.Add((job, entry, ready, new CraftNeed(entry.ItemId, entry.RecipeId, job, craft, false, true)));
        }

        var counts = needs.Count < 2
            ? null
            : await CraftTogetherAsync(needs.Select(static n => n.Craft).ToArray(), catalogs, "天穹街", cancellationToken, maxOrders: 1).ConfigureAwait(false);
        if (counts is null)
            return ([queue[0]], made);
        var jobs = new List<uint>();
        foreach (var (job, entry, ready, craft) in needs)
        {
            // Only copies 波特金 takes count as made.
            if (!counts.ContainsKey(craft))
                continue;
            jobs.Add(job);
            made[entry.ItemId] = FirmamentHandIn.MineAfterCraft(0, ready, await ReadySuppliesAsync(entry, cancellationToken).ConfigureAwait(false));
        }

        return (jobs.Count > 0 ? jobs : [queue[0]], made);
    }

    /// <param name="made">Copies this run made and has not handed in yet, per item.</param>
    private async Task<string> SupplyJobAsync(uint job, FirmamentRequest request, Dictionary<uint, int> made, CancellationToken cancellationToken)
    {
        var handed = 0;
        var countRun = request.CountPerJob > 0;
        var catalogs = await _catalogTask.ConfigureAwait(false);
        for (var round = 0; round < 30; round++)
        {
            var level = (await _game.ReadJobLevelsAsync([job], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(job);
            if (level < 20)
                return handed > 0 ? $"交了 {handed} 个" : $"等级 {level}，20 级才能交纳";
            var entry = FirmamentPlanner.EntryFor(FirmamentEntries, job, level, request.Special);
            var remainingCount = request.CountPerJob > 0 ? Math.Max(0, request.CountPerJob - handed) : 0;
            var exp = request.TargetLevel > level ? ExpToLevel(level, request.TargetLevel) : 0;
            if (request.CountPerJob <= 0 && exp <= 0)
                return handed > 0 ? $"交了 {handed} 个，已到 {level} 级" : $"已经 {level} 级";
            if (request.CountPerJob > 0 && remainingCount == 0)
                return $"交了 {handed} 个";
            var scrips = await ReadSkybuilderScripsAsync(cancellationToken).ConfigureAwait(false);
            var free = await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false);
            var ready = entry is null ? 0 : await ReadySuppliesAsync(entry, cancellationToken).ConfigureAwait(false);
            var mine = entry is null ? 0 : Math.Min(ready, made.GetValueOrDefault(entry.ItemId));
            var held = countRun ? ready : mine;
            var materials = entry is null ? 0
                : await NewMaterialCountAsync(entry.ItemId, entry.RecipeId, catalogs, cancellationToken).ConfigureAwait(false);
            // Level runs work one level band at a time (the entry changes at 40/60/70/80).
            var plan = FirmamentPlanner.Plan(entry, remainingCount, exp, scrips, free, materials, held);
            if (plan is null || plan.Entry.RecipeId == 0)
                return $"{level} 级没有能交的交纳品";
            if (request.CountPerJob <= 0 && entry!.LevelMax < request.TargetLevel)
            {
                // Only as many as this band needs: re-plan when the band changes.
                var bandExp = ExpToLevel(level, Math.Min(request.TargetLevel, entry.LevelMax + 1));
                plan = FirmamentPlanner.Plan(entry, 0, bandExp, scrips, free, materials, held) ?? plan;
            }

            if (plan.Quantity <= 0)
                return handed > 0 ? $"交了 {handed} 个，{plan.Reason}" : plan.Reason;
            var toCraft = FirmamentHandIn.ToCraft(plan.Quantity, ready, mine, countRun);
            if (toCraft > 0 && !HasCollectableTiers(plan.Entry.RecipeId))
            {
                if (held <= 0 || request.DryRun)
                    return $"读不到 {plan.Entry.Name} 的收藏价值档位，没有买材料也没有做" + (handed > 0 ? $"（交了 {handed} 个）" : string.Empty);
                toCraft = 0;
            }

            if (request.DryRun)
                return $"{level} 级：{plan.Entry.Name} ×{plan.Quantity}（≥{plan.Entry.TopThreshold}，每个 {plan.Entry.Top.Scrips} 票 / {plan.Entry.Top.Exp} 经验）";

            Report($"{JobNames.Name(job)}：{plan.Entry.Name} {plan.Reason}");
            await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
            var itemId = plan.Entry.ItemId;
            string? craftProblem = null;
            if (toCraft > 0)
            {
                try
                {
                    try
                    {
                        await CraftAsync(itemId, plan.Entry.RecipeId, job, toCraft, hq: false, collectable: true, cancellationToken).ConfigureAwait(false);
                    }
                    catch (ProgressionException ex) when (ex.Message.Contains("没有可用的", StringComparison.Ordinal))
                    {
                        // Nobody sells the inspected materials just now: gathered in the Diadem and inspected instead.
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!await GatherApprovedAsync(plan.Entry.RecipeId, toCraft, cancellationToken).ConfigureAwait(false))
                            throw;
                        await CraftAsync(itemId, plan.Entry.RecipeId, job, toCraft, hq: false, collectable: true, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (ProgressionException ex)
                {
                    // Hand in what was made so far; the next job still gets its turn.
                    cancellationToken.ThrowIfCancellationRequested();
                    craftProblem = ex.Message;
                    Report(ex.Message);
                }

                var after = await ReadySuppliesAsync(plan.Entry, cancellationToken).ConfigureAwait(false);
                mine = FirmamentHandIn.MineAfterCraft(mine, ready, after);
                ready = after;
            }

            made[itemId] = mine;
            var limit = FirmamentHandIn.Limit(plan.Quantity, ready, mine, countRun);
            var count = limit > 0 ? await HandInFirmamentAsync(job, plan.Entry, limit, request.Lottery, cancellationToken).ConfigureAwait(false) : 0;
            handed += count;
            made[itemId] = Math.Max(0, mine - count);
            // A full bag is better after the hand-in; any other problem stays.
            if (craftProblem is not null && (count == 0 || !craftProblem.Contains("背包已满", StringComparison.Ordinal)))
                return handed > 0 ? $"交了 {handed} 个，{craftProblem}" : craftProblem;
            if (count == 0)
                return handed > 0 ? $"交了 {handed} 个，之后没能再交" : "没能交纳（窗口或收藏价值不对）";
        }

        return $"交了 {handed} 个";
    }

    /// <summary>Hands in at most <paramref name="maximum"/> copies of the entry at 波特金; draws the kupo lottery when vouchers are full.</summary>
    private async Task<int> HandInFirmamentAsync(uint job, FirmamentSupplyEntry entry, int maximum, bool lottery, CancellationToken cancellationToken)
    {
        var potkin = FirmamentNpc(FirmamentPlanner.PotkinNpc, "波特金");
        var count = 0;
        var candidates = FirmamentEntries.Where(e => e.JobId == job).Select(static e => e.ItemId).ToArray();
        for (var guard = 0; guard < 120 && count < maximum; guard++)
        {
            var before = await ReadySuppliesAsync(entry, cancellationToken).ConfigureAwait(false);
            if (before <= 0)
                break;
            await OpenFirmamentWindowAsync(potkin, [FirmamentDriver.SupplyAddon], ["交纳", "筹备", "重建"], cancellationToken).ConfigureAwait(false);
            // A window that just opened fills its list a moment later.
            var row = -1;
            for (var wait = 0; row < 0 && wait < 8; wait++)
            {
                await Task.Delay(wait == 0 && guard == 0 ? 500 : 250, cancellationToken).ConfigureAwait(false);
                row = await _game.Firmament.SupplyRowAsync(entry.ItemId, candidates, cancellationToken).ConfigureAwait(false);
            }

            if (row < 0)
            {
                _log.Warning($"[Firmament] {entry.Name} not found in HWDSupply: {await _game.Firmament.DumpAsync(FirmamentDriver.SupplyAddon, cancellationToken).ConfigureAwait(false)}");
                Report($"交纳窗口里找不到 {entry.Name}");
                break;
            }

            await _game.Firmament.SupplyHandInAsync(row, cancellationToken).ConfigureAwait(false);
            var handed = false;
            for (var wait = 0; wait < 24; wait++)
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                // The row opens the 上交 window (2026-11-23): fill it once and hand over.
                if (!handed && await _game.IsAddonReadyAsync(NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false))
                {
                    handed = true;
                    if (!await Trade.FillAndHandOverAsync(cancellationToken).ConfigureAwait(false))
                    {
                        await _game.CloseAddonAsync(NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    continue;
                }

                if (await ReadySuppliesAsync(entry, cancellationToken).ConfigureAwait(false) < before)
                    break;
                if (await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false) is { } prompt)
                {
                    // The window asks before the scrips would pass the cap: stop there.
                    Report($"波特金提示：{prompt.Trim()}；停止交纳");
                    await _game.CloseAddonAsync("SelectYesno", cancellationToken).ConfigureAwait(false);
                    await _game.Firmament.CloseSupplyAsync(cancellationToken).ConfigureAwait(false);
                    return count;
                }
            }

            var after = await ReadySuppliesAsync(entry, cancellationToken).ConfigureAwait(false);
            if (after >= before)
            {
                _log.Warning($"[Firmament] Hand-in of {entry.Name} (row {row}) not confirmed.");
                break;
            }

            count += before - after;
            Report($"交纳 {entry.Name}（{count}）");
            if (lottery && await _game.Firmament.ReadVouchersAsync(cancellationToken).ConfigureAwait(false) is { } vouchers && vouchers.Current >= vouchers.Max && vouchers.Max > 0)
            {
                await _game.Firmament.CloseSupplyAsync(cancellationToken).ConfigureAwait(false);
                await DrawLotteryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await _game.Firmament.CloseSupplyAsync(cancellationToken).ConfigureAwait(false);
        await CloseQuestMenuAsync(cancellationToken).ConfigureAwait(false);
        return count;
    }

    /// <summary>Spends the kupo vouchers at 莉兹贝丝 (needs free bag slots for the prizes).</summary>
    public async Task<string> DrawLotteryAsync(CancellationToken cancellationToken)
    {
        if (await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false) < 3)
            return "背包不够放库啵抽奖的奖品，跳过抽奖";
        var lizbeth = FirmamentNpc(FirmamentPlanner.LizbethNpc, "莉兹贝丝");
        var draws = 0;
        var before = await _game.ReadOwnedAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var i = 0; i < 10; i++)
            {
                try
                {
                    await OpenFirmamentWindowAsync(lizbeth, [FirmamentDriver.LotteryAddon], ["抽奖", "库啵"], cancellationToken, "库啵好运票").ConfigureAwait(false);
                }
                catch (ProgressionException) when (draws > 0)
                {
                    // No voucher left.
                    break;
                }

                if (!await _game.Firmament.DrawLotteryAsync(cancellationToken).ConfigureAwait(false))
                    break;
                draws++;
                await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
                await _game.ConfirmYesnoAsync([string.Empty], cancellationToken).ConfigureAwait(false);
                await FinishTalkAsync(cancellationToken).ConfigureAwait(false);
                await _game.WaitFreeAsync(TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // Prizes belong to the player: never cleaned up as something the run brought in.
            await ExcludeGainedAsync(before).ConfigureAwait(false);
        }

        Report($"库啵抽奖 {draws} 次");
        return $"库啵抽奖 {draws} 次";
    }

    /// <summary>Keeps everything owned more of than in <paramref name="before"/> out of the run's gains (also after a stop).</summary>
    private async Task ExcludeGainedAsync(IReadOnlyList<BagStack> before)
    {
        try
        {
            var gained = FirmamentHandIn.Gained(before, await _game.ReadOwnedAsync(CancellationToken.None).ConfigureAwait(false));
            foreach (var itemId in gained)
                ExcludeFromGains(itemId);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Firmament] Lottery prizes could not be read.");
        }
    }

    // ---------------------------------------------------------------- 检验

    /// <summary>
    /// Inspects every Diadem raw material in the bag at 弗洛帕桑: 自动选择 fills five slots of a job tab,
    /// 开始检验 hands them over; every round is confirmed by the bag.
    /// </summary>
    /// <param name="dumpOnly">Only open the window and log what it holds.</param>
    public async Task<string> RunFirmamentInspectionAsync(bool dumpOnly, CancellationToken cancellationToken)
    {
        await RequireFirmamentAsync(cancellationToken).ConfigureAwait(false);
        var todo = await InspectionsToDoAsync(cancellationToken).ConfigureAwait(false);
        if (todo.Count == 0 && !dumpOnly)
            return "背包里没有够检验一次的云冠材料。";
        if (!dumpOnly && await ReadSkybuilderScripsAsync(cancellationToken).ConfigureAwait(false) >= FirmamentPlanner.ScripCap)
            return $"振兴票已满（{FirmamentPlanner.ScripCap}），先兑换再检验";
        var flotpassant = FirmamentNpc(FirmamentPlanner.FlotpassantNpc, "弗洛帕桑");
        var stopped = string.Empty;
        var startCount = await RawMaterialCountAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await OpenFirmamentWindowAsync(flotpassant, FirmamentDriver.InspectionAddons, ["检验", "资源"], cancellationToken).ConfigureAwait(false);
            if (dumpOnly)
            {
                await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                var addon = await _game.Firmament.InspectionAddonAsync(cancellationToken).ConfigureAwait(false) ?? FirmamentDriver.InspectionAddons[0];
                var dump = await _game.Firmament.DumpAsync(addon, cancellationToken).ConfigureAwait(false);
                _log.Information($"[Firmament] {addon}: {dump}");
                var window = await _game.Firmament.ReadInspectionAsync(cancellationToken).ConfigureAwait(false);
                return $"检验窗口 {addon}：{(window is null ? "读不到" : $"页 {window.Tab}，已选 {window.Selected}，自动选择{(window.CanAutoSelect ? "可用" : "不可用")}，开始检验{(window.CanStart ? "可用" : "不可用")}")}；内容已写进日志";
            }

            stopped = await InspectAllAsync(cancellationToken).ConfigureAwait(false) ?? string.Empty;
        }
        finally
        {
            // An open window would block the next teleport.
            foreach (var name in FirmamentDriver.InspectionAddons)
                await _game.Firmament.CallbackAsync(name, true, -1).ConfigureAwait(false);
            await Task.Delay(500, CancellationToken.None).ConfigureAwait(false);
            foreach (var name in FirmamentDriver.InspectionAddons)
                await _game.CloseAddonAsync(name, CancellationToken.None).ConfigureAwait(false);
            await CloseQuestMenuAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var used = startCount - await RawMaterialCountAsync(cancellationToken).ConfigureAwait(false);
        var left = await InspectionsToDoAsync(cancellationToken).ConfigureAwait(false);
        var text = $"检验用掉 {used} 个云冠材料，振兴票 {await ReadSkybuilderScripsAsync(cancellationToken).ConfigureAwait(false)}"
                   + (stopped.Length > 0 ? $"；{stopped}" : string.Empty)
                   + (left.Count > 0 ? $"；还能检验 {string.Join("、", left.Take(5).Select(static t => $"{t.Inspection.RawName}×{t.Times} 次"))}" : string.Empty);
        Report(text);
        return text;
    }

    /// <summary>Presses through the open inspection window; null when nothing is left, otherwise why it stopped.</summary>
    private async Task<string?> InspectAllAsync(CancellationToken cancellationToken)
    {
        var tabsDone = new HashSet<int>();
        for (var round = 0; round < 200; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var window = await WaitInspectionAsync(static _ => true, TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false);
            if (window is null)
                return "检验窗口读不到或已经关上";
            var (action, tab) = FirmamentInspectionPlan.Next(window, tabsDone);
            switch (action)
            {
                case FirmamentInspectionAction.Done:
                    return null;
                case FirmamentInspectionAction.NextTab:
                    // Nothing to do on this tab: without noting it, empty tabs are visited in turns without end.
                    tabsDone.Add(window.Tab);
                    await _game.Firmament.InspectionTabAsync(tab, cancellationToken).ConfigureAwait(false);
                    if (await WaitInspectionAsync(w => w.Tab == tab, TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false) is null)
                        tabsDone.Add(tab);
                    else
                        // The buttons follow the new tab a moment later.
                        await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                    break;
                case FirmamentInspectionAction.AutoSelect:
                    await _game.Firmament.InspectionAutoSelectAsync(cancellationToken).ConfigureAwait(false);
                    if (await WaitInspectionAsync(static w => w.Selected > 0 && w.CanStart, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false) is null)
                    {
                        _log.Warning($"[Firmament] 自动选择 of tab {window.Tab} put nothing into the slots.");
                        tabsDone.Add(window.Tab);
                    }

                    break;
                case FirmamentInspectionAction.Start:
                    if (await StartInspectionAsync(window.Tab, cancellationToken).ConfigureAwait(false) is { } problem)
                        return problem;
                    break;
            }
        }

        return "检验次数过多，停止";
    }

    private async Task<string?> StartInspectionAsync(int tab, CancellationToken cancellationToken)
    {
        var before = await RawMaterialCountAsync(cancellationToken).ConfigureAwait(false);
        await _game.Firmament.InspectionStartAsync(cancellationToken).ConfigureAwait(false);
        for (var wait = 0; wait < 32; wait++)
        {
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            if (await RawMaterialCountAsync(cancellationToken).ConfigureAwait(false) < before)
            {
                await WaitInspectionAsync(static w => w.Selected == 0, TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false);
                return null;
            }

            if (await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false) is { } prompt)
            {
                // The only question of this window: the scrips would pass their cap.
                await _game.CloseAddonAsync("SelectYesno", cancellationToken).ConfigureAwait(false);
                return $"弗洛帕桑提示：{prompt.Trim()}；停止检验";
            }
        }

        _log.Warning($"[Firmament] 开始检验 (tab {tab}) took nothing from the bag.");
        return "开始检验没有生效，停止";
    }

    private async Task<FirmamentInspectionWindow?> WaitInspectionAsync(
        Func<FirmamentInspectionWindow, bool> accept, TimeSpan limit, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + limit;
        while (true)
        {
            if (await _game.Firmament.ReadInspectionAsync(cancellationToken).ConfigureAwait(false) is { } window && accept(window))
                return window;
            if (DateTime.UtcNow >= deadline)
                return null;
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IReadOnlyList<(FirmamentInspection Inspection, int Times)>> InspectionsToDoAsync(CancellationToken cancellationToken)
    {
        var counts = (await _game.ReadBagAsync(cancellationToken).ConfigureAwait(false))
            .GroupBy(static s => s.ItemId).ToDictionary(static g => g.Key, static g => g.Sum(static s => s.Quantity));
        return FirmamentPlanner.Inspections(FirmamentInspections, id => counts.GetValueOrDefault(id));
    }

    /// <summary>All raw materials in the bag that 弗洛帕桑 takes.</summary>
    private async Task<int> RawMaterialCountAsync(CancellationToken cancellationToken)
    {
        var raw = FirmamentInspections.Select(static i => i.RawItemId).ToHashSet();
        return (await _game.ReadBagAsync(cancellationToken).ConfigureAwait(false)).Where(s => raw.Contains(s.ItemId)).Sum(static s => s.Quantity);
    }

    private async Task RequireFirmamentAsync(CancellationToken cancellationToken)
    {
        await RequireUnlockedFirmamentAsync(cancellationToken).ConfigureAwait(false);
        if (await _game.DistanceToAsync(FirmamentPlanner.DiademTerritory, default, cancellationToken).ConfigureAwait(false) is not null)
            throw new ProgressionException("现在还在云冠群岛里，先退出副本再继续。");
    }

    // ---------------------------------------------------------------- 兑换 / 云冠

    /// <summary>Buys an item from 艾妮 with skybuilders' scrips (his shop windows).</summary>
    public async Task<string> ExchangeSkybuilderAsync(uint itemId, int quantity, CancellationToken cancellationToken)
    {
        var offer = FirmamentShop.FirstOrDefault(o => o.ItemId == itemId);
        if (offer.ItemId == 0)
            throw new ProgressionException($"艾妮不卖 物品 {itemId}。");
        var scrips = await ReadSkybuilderScripsAsync(cancellationToken).ConfigureAwait(false);
        var affordable = Math.Min(quantity, scrips / Math.Max(1, offer.Cost));
        if (affordable <= 0)
            return $"振兴票不够（{scrips}，{offer.Name} 每个 {offer.Cost}）";
        await GoToFirmamentAsync(cancellationToken).ConfigureAwait(false);
        await GoToQuestNpcAsync(FirmamentNpc(FirmamentPlanner.EnieNpc, "艾妮"), cancellationToken).ConfigureAwait(false);
        // What the player exchanges is theirs, also when the purchase is confirmed late.
        ExcludeFromGains(itemId);
        var before = await BagCountAsync(itemId, cancellationToken).ConfigureAwait(false);
        var shop = _game.Shop(_data);
        try
        {
            if (await OpenExchangeAsync(FirmamentNpc(FirmamentPlanner.EnieNpc, "艾妮"), shop, itemId, cancellationToken).ConfigureAwait(false) is not { } open)
                return $"艾妮的商店窗口里没有找到 {offer.Name}";
            if (open.Costs.Any(cost => cost.PerCopy != offer.Cost || cost.Owned < cost.PerCopy))
                return $"{offer.Name} 的价格和游戏数据对不上，没有换";
            var count = Math.Min(affordable, await shop.RoomForAsync(itemId, cancellationToken).ConfigureAwait(false));
            if (count <= 0)
                return "背包放不下";
            if (!await shop.OrderAsync(open.Addon, open.Row, count, cancellationToken).ConfigureAwait(false))
                return "商店窗口没有接受";
            for (var i = 0; i < 40; i++)
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                if (await BagCountAsync(itemId, cancellationToken).ConfigureAwait(false) - before >= count)
                    return $"在艾妮处换了 {offer.Name} ×{count}，花了 {count * offer.Cost} 振兴票";
                if (i == 4)
                {
                    foreach (var name in (string[])["ShopExchangeItemDialog", "ShopExchangeCurrencyDialog", "SelectYesno"])
                    {
                        if (await _game.IsAddonReadyAsync(name, cancellationToken).ConfigureAwait(false))
                            _log.Information($"[Firmament] {name}: {await _game.Firmament.DumpAsync(name, cancellationToken).ConfigureAwait(false)}");
                    }
                }

                if (i % 8 == 5 && !await shop.ConfirmAsync(cancellationToken).ConfigureAwait(false))
                    await _game.ConfirmYesnoAsync(["天穹街振兴票"], cancellationToken).ConfigureAwait(false);
            }

            return $"{offer.Name} 的兑换没有确认，请看一下背包";
        }
        finally
        {
            if (await shop.OpenWindowAsync(CancellationToken.None).ConfigureAwait(false) is { } left)
                await shop.CloseAsync(left, CancellationToken.None).ConfigureAwait(false);
            await Task.Delay(600, CancellationToken.None).ConfigureAwait(false);
            await CloseQuestMenuAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Opens the NPC's shops one after the other until one sells the item.</summary>
    private async Task<(string Addon, Ruri.Quests.Dialogue.QuestExchangeRow Row, IReadOnlyList<Ruri.Quests.Dialogue.QuestExchangeCost> Costs)?> OpenExchangeAsync(
        QuestNpcLocation npc, SpecialShopDriver shop, uint itemId, CancellationToken cancellationToken)
    {
        if (await _game.NpcPositionAsync(npc.Name, cancellationToken).ConfigureAwait(false) is { } spot)
            npc = npc with { Position = spot };
        var choice = 0;
        var entries = 1;
        while (choice < entries)
        {
            await TalkAtFirmamentAsync(npc, cancellationToken).ConfigureAwait(false);
            var picked = false;
            for (var i = 0; i < 30; i++)
            {
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                if (await shop.OpenWindowAsync(cancellationToken).ConfigureAwait(false) is { } addon)
                {
                    await Task.Delay(600, cancellationToken).ConfigureAwait(false);
                    if (await shop.FindAsync(addon, itemId, cancellationToken).ConfigureAwait(false) is { } found)
                        return (addon, found.Row, found.Costs);
                    _log.Information($"[Firmament] {addon}: {await shop.DescribeAsync(addon, itemId, cancellationToken).ConfigureAwait(false)}");
                    await shop.CloseAsync(addon, cancellationToken).ConfigureAwait(false);
                    break;
                }

                var menu = await Journal.ReadMenuAsync(cancellationToken).ConfigureAwait(false);
                if (menu.Entries.Count > 0)
                {
                    if (picked)
                        continue;
                    if (choice == 0)
                        _log.Information($"[Firmament] {npc.Name}: {string.Join(" / ", menu.Entries)}");
                    entries = menu.Entries.Count;
                    picked = await Journal.PickMenuEntryAsync(menu.Addon, choice, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false);
            }

            await Task.Delay(800, cancellationToken).ConfigureAwait(false);
            await CloseQuestMenuAsync(cancellationToken).ConfigureAwait(false);
            await _game.WaitFreeAsync(TimeSpan.FromSeconds(6), cancellationToken).ConfigureAwait(false);
            choice++;
        }

        return null;
    }

    /// <summary>
    /// 云冠群岛 for a gatherer: gathers <paramref name="count"/> Diadem materials, any of
    /// <paramref name="materials"/> (the gathering engine enters the Diadem, follows the node chains,
    /// fires the aethercannon and leaves again). Null when done, otherwise why it stopped.
    /// </summary>
    private async Task<string?> GatherDiademAsync(
        uint job, IReadOnlyList<FirmamentInspection> materials, int count, bool stay, CancellationToken cancellationToken)
    {
        var gathering = _gathering() ?? throw new ProgressionException("采集引擎不可用。");
        await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
        Report($"云冠群岛：{JobNames.Name(job)}采集 {string.Join("、", materials.Take(3).Select(static m => m.RawName))}{(materials.Count > 3 ? $" 等 {materials.Count} 种" : string.Empty)}，共 {count} 个");
        var result = await gathering.ExecuteGatherAsync(new GatherExecutionRequest(materials[0].RawItemId, count)
        {
            AlternativeItemIds = materials.Skip(1).Select(static m => m.RawItemId).ToArray(),
            StayInDuty = stay,
            ReturnWhenDone = false,
        }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return result.Disposition == ExternalRunDisposition.Completed ? null : result.Detail ?? "采集没有完成";
    }

    /// <summary>Diadem raw materials a gatherer of <paramref name="level"/> gathers for scrips (one tier, see <see cref="FirmamentPlanner.TopTier"/>).</summary>
    public IReadOnlyList<FirmamentInspection> DiademMaterialsFor(uint job, int level)
    {
        _diademMaterials ??= ReadDiademMaterials();
        return FirmamentPlanner.TopTier(_diademMaterials.Where(m => m.Job == job).Select(static m => m.Material), level);
    }

    private IReadOnlyList<(uint Job, DiademMaterial Material)>? _diademMaterials;

    /// <summary>The current phase's materials by the Diadem points of the client (type 8 = umbral weather).</summary>
    private List<(uint Job, DiademMaterial Material)> ReadDiademMaterials()
    {
        var gathering = _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringItem>();
        var bases = _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringPointBase>();
        var current = FirmamentInspections.Where(static i => i.ApprovedName.StartsWith("第四期", StringComparison.Ordinal))
            .ToDictionary(static i => i.RawItemId);
        var found = new Dictionary<(uint Job, uint Item), (int Level, bool WeatherOnly)>();
        foreach (var group in _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringPoint>()
                     .Where(static p => p.TerritoryType.RowId == FirmamentPlanner.DiademTerritory)
                     .GroupBy(static p => p.GatheringPointBase.RowId))
        {
            if (bases.GetRowOrDefault(group.Key) is not { } pointBase || pointBase.GatheringType.RowId > 3)
                continue;
            var job = pointBase.GatheringType.RowId <= 1 ? 16u : 17u;
            var weather = group.All(static p => p.Type == 8);
            foreach (var reference in pointBase.Item)
            {
                if (gathering.GetRowOrDefault(reference.RowId) is not { } row || !current.ContainsKey(row.Item.RowId))
                    continue;
                var level = (int)(row.GatheringItemLevel.ValueNullable?.GatheringItemLevel ?? 0);
                var key = (job, row.Item.RowId);
                found[key] = (level, weather && (!found.TryGetValue(key, out var known) || known.WeatherOnly));
            }
        }

        return found.OrderBy(static f => f.Key.Item)
            .Select(f => (f.Key.Job, new DiademMaterial(current[f.Key.Item], f.Value.Level, f.Value.WeatherOnly))).ToList();
    }

    /// <summary>Gathers and inspects what the recipe lacks of inspected Diadem materials; false when it lacks none or it did not work.</summary>
    private async Task<bool> GatherApprovedAsync(uint recipeId, int crafts, CancellationToken cancellationToken)
    {
        if (_data.GetExcelSheet<Lumina.Excel.Sheets.Recipe>().GetRowOrDefault(recipeId) is not { } recipe)
            return false;
        _diademMaterials ??= ReadDiademMaterials();
        var levels = await _game.ReadJobLevelsAsync([16, 17], cancellationToken).ConfigureAwait(false);
        var todo = new List<(uint Job, FirmamentInspection Material, int Count)>();
        for (var i = 0; i < recipe.Ingredient.Count; i++)
        {
            var item = recipe.Ingredient[i].RowId;
            if (item == 0 || FirmamentInspections.FirstOrDefault(entry => entry.ApprovedItemId == item) is not { } inspection)
                continue;
            var missing = recipe.AmountIngredient[i] * crafts - await BagCountAsync(item, cancellationToken).ConfigureAwait(false);
            var count = FirmamentPlanner.RawNeeded(inspection, missing) - await BagCountAsync(inspection.RawItemId, cancellationToken).ConfigureAwait(false);
            if (count <= 0)
                continue;
            var source = _diademMaterials.FirstOrDefault(m => m.Material.Inspection.RawItemId == inspection.RawItemId && !m.Material.WeatherOnly);
            if (source.Material is null || levels.GetValueOrDefault(source.Job) < source.Material.Level)
                return false;
            todo.Add((source.Job, inspection, count));
        }

        if (todo.Count == 0)
            return false;
        await RequireUnlockedFirmamentAsync(cancellationToken).ConfigureAwait(false);
        todo = todo.OrderBy(static t => t.Job).ToList();
        Report($"买不到检验素材，去云冠群岛采：{string.Join("、", todo.Select(static t => $"{t.Material.RawName} ×{t.Count}"))}");
        for (var i = 0; i < todo.Count; i++)
        {
            if (await GatherDiademAsync(todo[i].Job, [todo[i].Material], todo[i].Count, stay: i < todo.Count - 1, cancellationToken).ConfigureAwait(false) is { } problem)
                throw new ProgressionException($"云冠采集停下：{problem}");
        }

        Report(await RunFirmamentInspectionAsync(false, cancellationToken).ConfigureAwait(false));
        return true;
    }

    /// <summary>Gatherers: one stay in the Diadem for all of them, then one inspection.</summary>
    private async Task<IReadOnlyList<string>> RunDiademAsync(FirmamentRequest request, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        var todo = new List<(uint Job, IReadOnlyList<FirmamentInspection> Materials)>();
        foreach (var job in request.Jobs.Distinct().Where(static j => j is 16 or 17))
        {
            var level = (await _game.ReadJobLevelsAsync([job], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(job);
            var materials = DiademMaterialsFor(job, level);
            if (materials.Count == 0)
                lines.Add($"{JobNames.Name(job)}：{level} 级没有能采的云冠材料");
            else
                todo.Add((job, materials));
        }

        if (todo.Count == 0)
            return lines;
        // One inspection takes five of a kind.
        var count = request.CountPerJob > 0 ? request.CountPerJob : 100;
        if (request.DryRun)
        {
            lines.AddRange(todo.Select(t => $"{JobNames.Name(t.Job)}：采 {string.Join("、", t.Materials.Select(static m => m.RawName))} 共 {count} 个"
                                           + (request.InspectAfterGathering ? "，然后去弗洛帕桑检验" : string.Empty)));
            return lines;
        }

        await RequireUnlockedFirmamentAsync(cancellationToken).ConfigureAwait(false);
        if (await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false) < 5)
        {
            lines.Add("背包不到 5 个空格，没有进云冠群岛");
            return lines;
        }

        // Whoever is in the Diadem already goes first; the last one leaves it.
        var current = await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false);
        todo = todo.OrderByDescending(t => t.Job == current).ToList();
        for (var i = 0; i < todo.Count; i++)
        {
            var problem = await GatherDiademAsync(todo[i].Job, todo[i].Materials, count, stay: i < todo.Count - 1, cancellationToken).ConfigureAwait(false);
            lines.Add($"{JobNames.Name(todo[i].Job)}：{(problem is null ? $"采了 {count} 个云冠材料" : $"云冠采集停下：{problem}")}");
            if (problem is not null)
                break;
        }

        // What was gathered before a problem is inspected as well.
        if (request.InspectAfterGathering)
            lines.Add(await RunFirmamentInspectionAsync(false, cancellationToken).ConfigureAwait(false));
        return lines;
    }

    private async Task RequireUnlockedFirmamentAsync(CancellationToken cancellationToken)
    {
        if ((await _game.ReadCompletedQuestsAsync([FirmamentPlanner.UnlockQuest], cancellationToken).ConfigureAwait(false)).Count == 0)
            throw new ProgressionException("还没做「仰望天穹之街」（任务 69208），天穹街没有开放。");
    }

    /// <summary>Only the gatherers' part (test and command entry).</summary>
    public async Task<string> RunDiademModeAsync(FirmamentRequest request, CancellationToken cancellationToken)
    {
        if (!request.Jobs.Any(static j => j is 16 or 17))
            throw new ProgressionException("云冠群岛只支持采矿工和园艺工。");
        var text = string.Join("；", await RunDiademAsync(request, cancellationToken).ConfigureAwait(false));
        Report(text);
        return text;
    }

    /// <summary>The 天穹街 mode: crafters hand in, gatherers go to the Diadem; then optionally spend scrips.</summary>
    public async Task<string> RunFirmamentModeAsync(FirmamentRequest request, IReadOnlyList<(uint ItemId, int Quantity)> exchanges, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        if (request.Jobs.Any(JobNames.IsCrafter))
            lines.Add(await RunFirmamentSupplyAsync(request, cancellationToken).ConfigureAwait(false));
        lines.AddRange(await RunDiademAsync(request, cancellationToken).ConfigureAwait(false));
        foreach (var (item, quantity) in exchanges.Where(static e => e.Quantity > 0))
        {
            if (request.DryRun)
                break;
            lines.Add(await ExchangeSkybuilderAsync(item, quantity, cancellationToken).ConfigureAwait(false));
        }

        var summary = "天穹街：" + string.Join("；", lines);
        Report(summary);
        return summary;
    }
}
