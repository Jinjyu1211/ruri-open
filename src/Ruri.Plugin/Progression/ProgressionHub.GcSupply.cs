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
/// 军队筹备 (grand company supply / provisioning, daily) and 专家筹备 (expert delivery).
/// Pending manual validation in game.
/// </summary>
internal sealed partial class ProgressionHub
{
    /// <summary>Menu rows of the personnel officer that open the supply list.</summary>
    private static readonly string[] SupplyMenuKeywords = ["筹备", "筹集", "补给", "军需"];

    /// <summary>Confirmations about a cap (also used by 老主顾).</summary>
    private static readonly string[] SealCapWarnings = [.. GcDelivery.SealCapWarnings];

    public sealed record GcSupplyRequest(
        IReadOnlyCollection<uint> Jobs,
        bool CraftHq,
        bool Expert,
        ExpertDeliveryRules ExpertRules,
        IReadOnlyCollection<uint> DoneToday,
        bool RetryFisher = false);

    /// <summary>Fisher missions that could not be fished today.</summary>
    private readonly GcFisherMemory _failedFish = new();

    /// <summary>A piece of the expert list; container and slot say which one it is.</summary>
    public sealed record GcExpertLine(ExpertCandidate Item, string? Skip, int Container, int Slot);

    public sealed record GcSupplySnapshot(
        GcState State,
        IReadOnlyList<GcSupplyRow> Supply,
        IReadOnlyList<GcSupplyRow> Provisioning,
        IReadOnlyList<GcExpertLine> Expert,
        DateTimeOffset ReadAt);

    /// <summary>Last read of the supply window (UI).</summary>
    public GcSupplySnapshot? LastGcSupply { get; private set; }

    /// <summary>Jobs handed in by the last run (the plugin stores them for the day).</summary>
    public event Action<uint>? GcSupplyDelivered;

    /// <summary>Opens the supply list, reads all three tabs and closes it again.</summary>
    public async Task<string> ReadGcSupplyAsync(ExpertDeliveryRules rules, CancellationToken cancellationToken)
    {
        var state = await Dailies.ReadGcStateAsync(cancellationToken).ConfigureAwait(false);
        if (state.GrandCompany == 0)
            return "还没有加入军队。";
        // Rows are matched to jobs through the recipes.
        await _catalogTask.ConfigureAwait(false);
        await OpenSupplyListAsync(state, cancellationToken).ConfigureAwait(false);
        try
        {
            var supply = await ReadTabAsync(GcSupplyTab.Supply, cancellationToken).ConfigureAwait(false);
            var provisioning = await ReadTabAsync(GcSupplyTab.Provisioning, cancellationToken).ConfigureAwait(false);
            var expert = state.Rank >= GcSupply.ExpertDeliveryMinRank
                ? await ReadExpertAsync(rules, cancellationToken).ConfigureAwait(false)
                : [];
            LastGcSupply = new GcSupplySnapshot(state, supply, provisioning, expert, DateTimeOffset.UtcNow);
            LogRows("筹备", supply);
            LogRows("筹集", provisioning);
            return $"军票 {state.Seals}/{state.SealCap}；筹备 {supply.Count} 单，筹集 {provisioning.Count} 单，"
                   + $"专家筹备可交 {expert.Count(static line => line.Skip is null)}/{expert.Count} 件。";
        }
        finally
        {
            await CloseSupplyListAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<string> RunGcSupplyAsync(GcSupplyRequest request, CancellationToken cancellationToken)
    {
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var state = await Dailies.ReadGcStateAsync(cancellationToken).ConfigureAwait(false);
        if (state.GrandCompany == 0)
            return "还没有加入军队，不能做军队筹备。";
        // The list itself says what was handed in today (GcSupplyRow.Delivered); the own record is not used.
        var enabled = request.Jobs.ToHashSet();
        var startSeals = state.Seals;

        // 1. Read today's missions.
        await OpenSupplyListAsync(state, cancellationToken).ConfigureAwait(false);
        var supply = await ReadTabAsync(GcSupplyTab.Supply, cancellationToken).ConfigureAwait(false);
        var provisioning = await ReadTabAsync(GcSupplyTab.Provisioning, cancellationToken).ConfigureAwait(false);
        LogRows("筹备", supply);
        LogRows("筹集", provisioning);
        var needs = GcSupply.Needs(GcSupplyTab.Supply, supply, enabled, request.CraftHq)
            .Concat(GcSupply.Needs(GcSupplyTab.Provisioning, provisioning, enabled, request.CraftHq))
            .ToList();
        var levels = await _game.ReadJobLevelsAsync([.. needs.Select(static n => n.JobId).Distinct()], cancellationToken).ConfigureAwait(false);
        var fitting = GcSupply.FitSeals(needs, state.Seals, state.SealCap, levels.Where(static l => l.Value >= GcSupply.MaxJobLevel).Select(static l => l.Key).ToHashSet());
        if (fitting.Count < needs.Count)
        {
            Report($"军票 {state.Seals}/{state.SealCap} 快满，只做 {fitting.Count} 单，不做 {needs.Count - fitting.Count} 单（{string.Join("、", needs.Except(fitting).Select(n => JobNames.Name(n.JobId)))}）");
            needs = [.. fitting];
        }

        if (needs.Count == 0)
        {
            await CloseSupplyListAsync(cancellationToken).ConfigureAwait(false);
            return $"军票 {state.Seals}/{state.SealCap}，没有能交的单。";
        }

        // 2. Make what is missing (HQ counted separately when HQ is wanted).
        var failed = new List<string>();
        var failedNeeds = new HashSet<GcSupplyNeed>();
        var hqBefore = new Dictionary<GcSupplyNeed, int>();
        // What ruri itself made or bought in the last day is not the player's old stock (a run that
        // was cut off leaves its finished items in the bag for the next one).
        var ownRecent = ProducedSince?.Invoke(DateTimeOffset.UtcNow.AddHours(-24)) ?? new Dictionary<uint, int>();
        // Read before anything is made: what the run makes must not look like the player's own HQ.
        var missing = new Dictionary<GcSupplyNeed, int>();
        foreach (var need in needs)
        {
            missing[need] = need.Missing;
            if (!need.PreferHq)
                continue;
            var hq = await _game.ReadItemCountAsync(need.Row.ItemId, true, cancellationToken).ConfigureAwait(false);
            hqBefore[need] = Math.Max(0, hq - ownRecent.GetValueOrDefault(need.Row.ItemId));
            missing[need] = Math.Max(0, need.Row.Requested - hq);
        }

        // The day's crafts in one order (one purchase round); what it leaves open is made one by one.
        async Task MakeTogetherAsync(IReadOnlyList<GcSupplyNeed> crafted)
        {
            var wanted = crafted.Where(n => missing[n] > 0)
                .Select(n => (Need: n, Craft: CraftNeedFor(n.Row.ItemId, n.JobId, missing[n], n.PreferHq, catalogs)))
                .Where(static w => w.Craft is not null)
                .ToArray();
            var made = await CraftTogetherAsync(wanted.Select(static w => w.Craft!).ToArray(), catalogs, "军队筹备", cancellationToken)
                .ConfigureAwait(false);
            foreach (var (need, craft) in wanted)
                missing[need] = Math.Max(0, missing[need] - made.GetValueOrDefault(craft!));
        }

        async Task MakeAsync(GcSupplyNeed need)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fishes = need.JobId == GcFisherMemory.Fisher && missing[need] > 0;
            if (fishes && !GcFisherMemory.IsExplicit(request.RetryFisher, enabled) && _failedFish.FailedToday(need.Row.ItemId, DateTimeOffset.UtcNow))
            {
                failedNeeds.Add(need);
                failed.Add($"{JobNames.Name(need.JobId)} {need.Row.ItemName}（今天没钓成过，跳过；要再试就只勾捕鱼人）");
                Report($"军队筹备：{need.Row.ItemName} 今天没钓成过，跳过（要再试就只勾捕鱼人）");
                return;
            }

            if (missing[need] > 0 && !await ObtainForJobAsync(need.Row.ItemId, missing[need], need.JobId, need.PreferHq, catalogs, "军队筹备", cancellationToken)
                    .ConfigureAwait(false))
            {
                // A run the player stopped says nothing about the fish.
                cancellationToken.ThrowIfCancellationRequested();
                if (fishes)
                    _failedFish.Remember(need.Row.ItemId, _obtainProblem, DateTimeOffset.UtcNow);
                // What the player already had of it stays with the player.
                failedNeeds.Add(need);
                failed.Add($"{JobNames.Name(need.JobId)} {need.Row.ItemName}（没做够，不交）");
            }
        }

        // 3. Hand in every mission whose item is now in the bag (not the ones that failed). Crafted
        // ones first, before the gathering trips: that frees the bag and survives an interruption.
        var delivered = 0;
        try
        {
            foreach (var tab in new[] { GcSupplyTab.Supply, GcSupplyTab.Provisioning })
            {
                var tabNeeds = needs.Where(n => (n.JobId >= 16) == (tab == GcSupplyTab.Provisioning)).ToArray();
                if (tabNeeds.Length == 0)
                    continue;
                // With everything already in the bag the open list is used right away.
                if (tabNeeds.Any(n => missing[n] > 0))
                {
                    await CloseSupplyListAsync(cancellationToken).ConfigureAwait(false);
                    if (tab == GcSupplyTab.Supply)
                        await MakeTogetherAsync(tabNeeds).ConfigureAwait(false);
                }

                foreach (var need in tabNeeds)
                    await MakeAsync(need).ConfigureAwait(false);
                state = await Dailies.ReadGcStateAsync(cancellationToken).ConfigureAwait(false);
                await OpenSupplyListAsync(state, cancellationToken).ConfigureAwait(false);
                foreach (var need in needs.Where(n => (n.JobId >= 16) == (tab == GcSupplyTab.Provisioning) && !failedNeeds.Contains(n)))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var rows = await ReadTabAsync(tab, cancellationToken).ConfigureAwait(false);
                    var row = rows.FirstOrDefault(r => r.Index == need.Row.Index && r.ItemId == need.Row.ItemId)
                              ?? rows.FirstOrDefault(r => r.ItemId == need.Row.ItemId);
                    // Right after a delivery the list can still be refreshing (2026-11-23: two finished
                    // items were skipped): look again before giving the row up.
                    for (var again = 0; again < 4 && (row is null || (!row.Delivered && row.Possessed < row.Requested)); again++)
                    {
                        await Task.Delay(700, cancellationToken).ConfigureAwait(false);
                        rows = await ReadTabAsync(tab, cancellationToken).ConfigureAwait(false);
                        row = rows.FirstOrDefault(r => r.ItemId == need.Row.ItemId);
                    }

                    if (row is null || row.Delivered || row.Possessed < row.Requested)
                    {
                        _log.Information($"[GcSupply] {need.Row.ItemName}: {(row is null ? "no row" : $"{row.Possessed}/{row.Requested}")}, not handed in.");
                        continue;
                    }

                    Report($"军队筹备：交 {JobNames.Name(need.JobId)} 的 {row.ItemName} ×{row.Requested}");
                    var refuse = GcDelivery.RefuseWords(GcDelivery.HqMadeByRun(need.PreferHq, hqBefore.GetValueOrDefault(need)), materiaExpected: false);
                    if (await DeliverSupplyRowAsync(row.ItemName, ct => StartSupplyRowAsync(tab, row.ItemId, ct), refuse, cancellationToken, checkName: true).ConfigureAwait(false))
                    {
                        delivered++;
                        GcSupplyDelivered?.Invoke(need.JobId);
                    }
                    else
                    {
                        failed.Add($"{JobNames.Name(need.JobId)} {row.ItemName}（没交上）");
                    }
                }
            }

            // 4. Expert delivery (optional, default off).
            var expert = 0;
            state = await Dailies.ReadGcStateAsync(cancellationToken).ConfigureAwait(false);
            if (request.Expert && state.Rank >= GcSupply.ExpertDeliveryMinRank)
            {
                await OpenSupplyListAsync(state, cancellationToken).ConfigureAwait(false);
                expert = await RunExpertDeliveryAsync(request.ExpertRules, cancellationToken).ConfigureAwait(false);
            }
            else if (request.Expert)
                Report($"专家筹备要协牙尉（军衔 {GcSupply.ExpertDeliveryMinRank}），现在军衔 {state.Rank}，跳过");

            state = await Dailies.ReadGcStateAsync(cancellationToken).ConfigureAwait(false);
            var summary = $"军队筹备：交了 {delivered} 单" + (expert > 0 ? $"，专家筹备 {expert} 件" : string.Empty)
                          + $"，军票 {startSeals} → {state.Seals}/{state.SealCap}。"
                          + (failed.Count > 0 ? $"\n没完成：{string.Join("、", failed)}" : string.Empty);
            Report(summary.Split('\n')[0]);
            return summary;
        }
        finally
        {
            await CloseSupplyListAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Expert delivery inside an open supply list; returns how many pieces went in.</summary>
    private async Task<int> RunExpertDeliveryAsync(ExpertDeliveryRules rules, CancellationToken cancellationToken)
    {
        var done = 0;
        for (var round = 0; round < 120; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = await Dailies.ReadGcStateAsync(cancellationToken).ConfigureAwait(false);
            var lines = await ReadExpertAsync(rules, cancellationToken).ConfigureAwait(false);
            var plan = GcSupply.PlanExpert(lines.Where(static l => l.Skip is null).Select(static l => l.Item), state.Seals, state.SealCap, state.BonusPercent, rules);
            if (plan.Count == 0)
            {
                if (done == 0)
                    Report($"专家筹备：没有能交的装备（军票 {state.Seals}/{state.SealCap}）");
                break;
            }

            // A piece is its container slot, never its place in the list.
            var next = plan[0];
            var line = lines.First(l => ReferenceEquals(l.Item, next));
            var detail = await Dailies.ReadItemDetailAsync(line.Container, line.Slot, cancellationToken).ConfigureAwait(false);
            if (GcDelivery.SendProblem(next.ItemId, detail?.ItemId ?? 0, detail?.Hq ?? true, detail?.MateriaCount ?? 0, rules.AllowHq, rules.AllowMateria) is { } changed)
            {
                Report($"专家筹备：{next.ItemName} {changed}，停止");
                break;
            }

            Report($"专家筹备：交 {next.ItemName}（{next.Seals} 军票，现在 {state.Seals}/{state.SealCap}）");
            var refuse = GcDelivery.RefuseWords(rules.AllowHq && detail!.Hq, rules.AllowMateria && detail!.MateriaCount > 0);
            if (!await DeliverSupplyRowAsync(next.ItemName,
                    ct => Dailies.StartExpertDeliveryAsync(line.Container, line.Slot, next.ItemId, rules.AllowHq, rules.AllowMateria, ct),
                    refuse, cancellationToken).ConfigureAwait(false))
                break;
            done++;
            var left = await Dailies.ReadItemDetailAsync(line.Container, line.Slot, cancellationToken).ConfigureAwait(false);
            if (left is not null && GcDelivery.SameItem(left.ItemId, next.ItemId))
            {
                // The seals went up but the piece is still there: another one was taken.
                _log.Warning($"[GcSupply] Expert delivery of {next.ItemName} (container {line.Container} slot {line.Slot}) took another piece.");
                Report($"专家筹备：交完后 {next.ItemName} 还在原来的格子里，停止，请看一下背包");
                break;
            }
        }

        return done;
    }

    /// <summary>
    /// Hands in one row of the open list: the reward window (or the 上交 window) is confirmed and
    /// the seals must go up. False on any unexpected state (fails closed); the windows of the
    /// hand-in are then closed, so nothing of it is confirmed later by mistake.
    /// </summary>
    /// <param name="start">Sends the row; returns why it could not, or null.</param>
    private async Task<bool> DeliverSupplyRowAsync(string itemName, Func<CancellationToken, Task<string?>> start, string[] refuseWhen,
        CancellationToken cancellationToken, bool checkName = false)
    {
        foreach (var addon in DeliveryWindows)
        {
            if (!await _game.IsAddonReadyAsync(addon, cancellationToken).ConfigureAwait(false))
                continue;
            Report($"{itemName}：还有别的交纳或确认窗口开着，没有交");
            return false;
        }

        if (await start(cancellationToken).ConfigureAwait(false) is { } problem)
        {
            Report($"{itemName}：{problem}，没有交");
            return false;
        }

        if (await ConfirmDeliveryAsync(itemName, refuseWhen, checkName, cancellationToken).ConfigureAwait(false))
            return true;
        foreach (var addon in DeliveryWindows)
        {
            if (await _game.IsAddonReadyAsync(addon, cancellationToken).ConfigureAwait(false))
                await _game.CloseAddonAsync(addon, cancellationToken).ConfigureAwait(false);
        }

        await Task.Delay(600, cancellationToken).ConfigureAwait(false);
        return false;
    }

    private static readonly string[] DeliveryWindows = ["SelectYesno", NpcTradeDriver.RequestAddon, DailiesDriver.SupplyRewardAddon];

    private async Task<string?> StartSupplyRowAsync(GcSupplyTab tab, uint itemId, CancellationToken cancellationToken)
    {
        var row = GcSupply.WindowRow(await ReadTabAsync(tab, cancellationToken).ConfigureAwait(false), itemId);
        if (row < 0)
            return "这单今天已经交过";
        return await Dailies.StartSupplyDeliveryAsync(row, cancellationToken).ConfigureAwait(false) ? null : "军队筹备窗口没有打开";
    }

    private async Task<bool> ConfirmDeliveryAsync(string itemName, string[] refuseWhen, bool checkName, CancellationToken cancellationToken)
    {
        var before = (await Dailies.ReadGcStateAsync(cancellationToken).ConfigureAwait(false)).Seals;
        var handed = false;
        var rewardSeen = 0;
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
            var prompt = await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false);
            if (await AnswerYesnoAsync(cancellationToken, refuseWhen).ConfigureAwait(false) is false)
            {
                Report($"{itemName}：确认框没有点「是」（{prompt?.Trim()}），没有交");
                return false;
            }
            // The reward window ignores its delivery callback in its first moments: wait a second, and
            // send it again while the window is still there (it closes when the delivery is taken).
            if (await _game.IsAddonReadyAsync(DailiesDriver.SupplyRewardAddon, cancellationToken).ConfigureAwait(false))
            {
                rewardSeen++;
                if (checkName && !handed && rewardSeen >= 4
                    && !await Dailies.RewardShowsItemAsync(itemName, cancellationToken).ConfigureAwait(false))
                {
                    Report($"{itemName}：打开的不是这一单，没有交");
                    return false;
                }

                if (rewardSeen >= 4 && (rewardSeen - 4) % 5 == 0
                    && await Dailies.ConfirmSupplyRewardAsync(cancellationToken).ConfigureAwait(false))
                    handed = true;
                continue;
            }

            if (!handed && await _game.IsAddonReadyAsync(NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false))
            {
                if (!await Trade.FillAndHandOverAsync(cancellationToken).ConfigureAwait(false))
                    return false;
                handed = true;
                continue;
            }

            var seals = (await Dailies.ReadGcStateAsync(cancellationToken).ConfigureAwait(false)).Seals;
            if (seals > before)
            {
                // Let the list refresh before the next row is read.
                await Task.Delay(800, cancellationToken).ConfigureAwait(false);
                return true;
            }
        }

        _log.Warning($"[GcSupply] Hand-in of {itemName} did not raise the seals (handed={handed}).");
        return false;
    }

    private async Task<IReadOnlyList<GcSupplyRow>> ReadTabAsync(GcSupplyTab tab, CancellationToken cancellationToken)
    {
        var (shown, rows) = await Dailies.ReadSupplyRowsAsync(cancellationToken).ConfigureAwait(false);
        if (shown == tab)
            return RowsOfTab(tab, rows);
        if (!await Dailies.SelectSupplyTabAsync(tab, cancellationToken).ConfigureAwait(false))
            throw new ProgressionException("军队筹备窗口没有打开。");
        for (var attempt = 0; attempt < 15; attempt++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            (shown, rows) = await Dailies.ReadSupplyRowsAsync(cancellationToken).ConfigureAwait(false);
            if (shown == tab)
                return RowsOfTab(tab, rows);
        }

        throw new ProgressionException($"军队筹备窗口切不到第 {(int)tab + 1} 页。");
    }

    /// <summary>The rows of one tab out of the agent's combined array, with names from the item sheet.</summary>
    private IReadOnlyList<GcSupplyRow> RowsOfTab(GcSupplyTab tab, IReadOnlyList<GcSupplyRow> all)
    {
        var named = all.Select(r => r with { ItemName = r.ItemId == 0 ? r.ItemName : ItemName(r.ItemId) }).ToArray();
        var (supply, provisioning, expert) = GcSupply.Split(named, GcItemJob);
        return tab switch
        {
            GcSupplyTab.Supply => supply,
            GcSupplyTab.Provisioning => provisioning,
            _ => expert,
        };
    }

    private Dictionary<uint, uint>? _gcItemJobs;

    /// <summary>Which DoH/DoL job makes / gathers an item: recipe class job, gathering point type, or fish (0 = unknown).</summary>
    private uint GcItemJob(uint itemId)
    {
        if (_gcItemJobs is null)
        {
            var jobs = new Dictionary<uint, uint>();
            foreach (var entry in Catalogs.CraftingLog)
                jobs.TryAdd(entry.ItemId, entry.ClassJobId);
            var gatheringItems = _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringItem>()
                .Where(static row => row.Item.RowId != 0)
                .ToDictionary(static row => row.RowId, static row => row.Item.RowId);
            foreach (var pointBase in _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringPointBase>())
            {
                // GatheringType 0/1 = mining / quarrying (采矿工), 2/3 = logging / harvesting (园艺工).
                var job = pointBase.GatheringType.RowId switch { 0 or 1 => 16u, 2 or 3 => 17u, _ => 0u };
                if (job == 0)
                    continue;
                foreach (var reference in pointBase.Item)
                {
                    if (gatheringItems.TryGetValue(reference.RowId, out var item))
                        jobs.TryAdd(item, job);
                }
            }

            foreach (var fish in _data.GetExcelSheet<Lumina.Excel.Sheets.FishParameter>())
            {
                if (fish.Item.RowId != 0)
                    jobs.TryAdd(fish.Item.RowId, 18);
            }

            // Spearfished fish (e.g. 梭鲈 43845) are not in FishParameter.
            foreach (var fish in _data.GetExcelSheet<Lumina.Excel.Sheets.SpearfishingItem>())
            {
                if (fish.Item.RowId != 0)
                    jobs.TryAdd(fish.Item.RowId, 18);
            }

            // Recipes come from the catalog build; keep the table only once that is done.
            if (!CatalogsReady)
                return jobs.GetValueOrDefault(itemId);
            _gcItemJobs = jobs;
        }

        return _gcItemJobs.GetValueOrDefault(itemId);
    }

    private async Task<IReadOnlyList<GcExpertLine>> ReadExpertAsync(ExpertDeliveryRules rules, CancellationToken cancellationToken)
    {
        var rows = await ReadTabAsync(GcSupplyTab.ExpertDelivery, cancellationToken).ConfigureAwait(false);
        var gearsets = await _game.ReadGearsetItemIdsAsync(cancellationToken).ConfigureAwait(false);
        var items = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        var lines = new List<GcExpertLine>();
        foreach (var row in rows)
        {
            var detail = await Dailies.ReadItemDetailAsync(row.InventoryType, row.Slot, cancellationToken).ConfigureAwait(false);
            // An item the sheet does not know counts as the rarest (never handed in).
            var rarity = items.GetRowOrDefault(row.ItemId)?.Rarity ?? byte.MaxValue;
            var candidate = new ExpertCandidate(row.Index, row.ItemId, row.ItemName, row.Seals, detail?.Hq ?? true, detail?.MateriaCount ?? 0,
                rarity, gearsets.Contains(row.ItemId), row.InventoryType == 1000);
            // Unknown slot contents → treat as protected (fails closed).
            var skip = detail is null ? "读不到格子"
                : !GcDelivery.SameItem(detail.ItemId, row.ItemId) ? "格子对不上"
                : GcSupply.SkipReason(candidate, rules);
            lines.Add(new GcExpertLine(candidate, skip, row.InventoryType, row.Slot));
        }

        return lines;
    }

    private async Task OpenSupplyListAsync(GcState state, CancellationToken cancellationToken)
    {
        if (await _game.IsAddonReadyAsync(DailiesDriver.SupplyListAddon, cancellationToken).ConfigureAwait(false))
            return;
        var office = GcSupply.Office(state.GrandCompany) ?? throw new ProgressionException("不认识的军队。");
        await GoToNpcAsync(office.TerritoryId, office.Position, $"{office.Name}人事负责人", office.Zone, cancellationToken).ConfigureAwait(false);
        await TalkUntilAsync(office.PersonnelOfficerId, $"{office.Name}人事负责人", DailiesDriver.SupplyListAddon, SupplyMenuKeywords,
            firstRowFallback: false, cancellationToken).ConfigureAwait(false);
        await Task.Delay(500, cancellationToken).ConfigureAwait(false);
    }

    private async Task CloseSupplyListAsync(CancellationToken cancellationToken)
    {
        if (await Dailies.CloseSupplyListAsync(cancellationToken).ConfigureAwait(false))
            await Task.Delay(600, cancellationToken).ConfigureAwait(false);
        if (await _game.IsAddonReadyAsync(DailiesDriver.SupplyListAddon, cancellationToken).ConfigureAwait(false))
            await _game.CloseAddonAsync(DailiesDriver.SupplyListAddon, cancellationToken).ConfigureAwait(false);
        await EndTalkAsync(cancellationToken).ConfigureAwait(false);
    }

    private void LogRows(string label, IReadOnlyList<GcSupplyRow> rows)
        => _log.Information($"[GcSupply] {label}: " + string.Join("；", rows.Select(r =>
            $"#{r.Index} {r.ItemName}({r.ItemId}) {r.Possessed}/{r.Requested} 军票{r.Seals}{(r.Delivered ? "（已交）" : string.Empty)}{(r.TurnInAvailable ? " 可交" : string.Empty)}")));
}
