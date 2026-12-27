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
/// 理符 (crafting and fishing levequests): read what the issuers offer, pick the best of it for the
/// allowances, make the items, then accept and hand in city by city. Mining / botany field leves
/// (experimental, off by default) are in ProgressionHub.FieldLeves.cs.
/// One crafting leve went through in game (2026-11); fishing and field leves are Pending Manual Validation.
/// </summary>
internal sealed partial class ProgressionHub
{
    private const uint GilItem = 1;
    private const int MaxReplacements = 6;

    /// <summary>Free bag slots wanted before a leve item is made or caught.</summary>
    private const int LeveFreeSlots = 2;
    private const int MaxRoundsForTarget = 4;

    private Task<IReadOnlyList<LeveInfo>>? _leveTask;

    /// <summary>Last plan shown on the page.</summary>
    public IReadOnlyList<LevePick> LastLevePlan { get; private set; } = [];

    public int LastLeveAllowances { get; private set; } = -1;

    public Task<IReadOnlyList<LeveInfo>> LevesAsync()
        => _leveTask ??= Task.Run(() =>
        {
            try
            {
                var leves = LeveCatalogBuilder.Build(_data.Excel);
                _log.Information($"[Leves] {leves.Count} leves ({leves.Count(static l => l.Issuer is not null)} with a known issuer).");
                return leves;
            }
            catch (Exception ex)
            {
                _log.Error(ex, "[Leves] Leve catalog build failed.");
                return (IReadOnlyList<LeveInfo>)[];
            }
        });

    /// <summary>Plans a round without doing anything (page preview / dry run): from all leves, the issuer's list is not read.</summary>
    public async Task<string> PreviewLevesAsync(LevePlanRequest request, CancellationToken cancellationToken)
    {
        var state = await ReadLeveRoundAsync(request, cancellationToken).ConfigureAwait(false);
        var picks = await PickLevesAsync(state, state.Candidates, request, cancellationToken).ConfigureAwait(false);
        return await DescribeLevePlanAsync(state, picks, request, cancellationToken).ConfigureAwait(false)
               + (picks.Count == 0 ? string.Empty : "\n（没看发行人今天的列表；开始后只做列表里真有的。）");
    }

    /// <summary>Visits the issuers and plans from what they offer; nothing is made, bought or accepted.</summary>
    public async Task<string> ReadLeveOffersAsync(LevePlanRequest request, CancellationToken cancellationToken)
    {
        var (state, picks, _, notes) = await PlanFromOffersAsync(request, [], cancellationToken).ConfigureAwait(false);
        return await DescribeLevePlanAsync(state, picks, request, cancellationToken).ConfigureAwait(false) + string.Concat(notes.Select(static n => $"\n{n}"));
    }

    private async Task<string> DescribeLevePlanAsync(
        LeveRoundState state, IReadOnlyList<LevePick> picks, LevePlanRequest request, CancellationToken cancellationToken)
    {
        LastLevePlan = picks;
        LastLeveAllowances = state.Allowances;
        var lines = new List<string>
        {
            picks.Count == 0
                ? $"理符：限额 {state.Allowances}，日志里 {state.Accepted.Count} 个，没有可做的理符"
                  + (request.MaxSpend is { } limit ? $"（每个最多花 {limit} 金币材料钱）。" : "。")
                : $"理符：限额 {state.Allowances}，日志里 {state.Accepted.Count} 个，这轮做 {picks.Count} 个（花 {picks.Sum(static p => p.Leve.AllowanceCost)} 限额）："
                  + $"收入约 {picks.Sum(static p => p.Pay):N0} 金币，材料{SpendText(picks.Select(static p => p.Spend))}（传送费另算）",
        };
        lines.AddRange(picks.Select(p => $"{JobNames.Name(p.Leve.JobId)} Lv{p.Leve.Level} {p.Leve.Name}："
                                         + (p.Leve.Kind == LeveKind.FieldGather ? $"野外采集（{FieldRuleName(p.Leve.Rule)}），" : $"{ItemName(p.Leve.ItemId)}×{p.Leve.TotalItems}，")
                                         + $"{p.Leve.Issuer!.Name}接 → {p.Leve.Client!.Name}交，"
                                         + $"{(p.ForGil ? string.Empty : $"经验 {p.Exp:0}，")}金币 {p.Pay:0}，{PickCost(state, p)}"));
        var leves = await LevesAsync().ConfigureAwait(false);
        lines.AddRange(state.Fish.Where(static f => f.Value.Problem is not null).Take(8)
            .Select(f => leves.FirstOrDefault(l => l.LeveId == f.Key) is { } leve
                ? $"不做：捕鱼人 Lv{leve.Level} {leve.Name}（{ItemName(leve.ItemId)}：{f.Value.Problem}）"
                : string.Empty).Where(static line => line.Length > 0));

        // Leves of the journal are done along with the new ones; their items are made as well.
        var waiting = await JournalLevesAsync(state, request, cancellationToken).ConfigureAwait(false);
        foreach (var (leve, spend, affordable) in await CostJournalLevesAsync(state, waiting, request, cancellationToken).ConfigureAwait(false))
            lines.Add($"日志里已有：{JobNames.Name(leve.JobId)} {leve.Name}" + (leve.Kind == LeveKind.FieldGather
                ? $"（{ProgressName(FieldLeves.ProgressOf(state.Accepted, leve.LeveId))}）"
                : $"（要 {ItemName(leve.ItemId)}×{leve.TotalItems}，材料{SpendText([spend])}，{(affordable ? "也会做好一起交" : "超过花费上限，先留着")}）"));
        return string.Join("\n", lines);
    }

    private string PickCost(LeveRoundState state, LevePick pick)
        => pick.Leve.Kind switch
        {
            LeveKind.Fish => $"自己钓，{(state.Fish.GetValueOrDefault(pick.Leve.LeveId)?.Bait ?? "鱼饵没查")}",
            LeveKind.FieldGather => "自己采，不花材料钱",
            _ when pick.Spend is not { } spend => "材料钱不知道",
            _ when pick.Spend is { Known: true, Missing.Count: 0 } => "材料包里都有，不花钱",
            _ => $"材料{SpendText([pick.Spend])}（缺 {string.Join("、", pick.Spend!.Missing.Take(6).Select(m => $"{ItemName(m.ItemId)}×{m.Count}"))}）",
        };

    /// <summary>"约 1,234 金币", and whether some price is not known.</summary>
    private static string SpendText(IEnumerable<LeveSpend?> spends)
    {
        var list = spends.ToList();
        var known = list.All(static s => s is { Known: true });
        return $"约 {list.Sum(static s => s?.Gil ?? 0):N0} 金币{(known ? string.Empty : "，还有查不到价的没算")}";
    }

    private static string FieldRuleName(FieldLeveRule rule) => rule switch
    {
        FieldLeveRule.Search => "走遍所有点",
        FieldLeveRule.Procurance => "采够物品",
        FieldLeveRule.SearchProcurance => "走遍所有点并采够物品",
        _ => "不支持",
    };

    private static string ProgressName(LeveProgress progress) => progress switch
    {
        LeveProgress.Open => "还没做完",
        LeveProgress.Failed => "失败了，重新挑战要再花限额，不做",
        LeveProgress.Completed => "做完了，只差领报酬",
        _ => "状态不明，不做",
    };

    /// <summary>Leves of the journal the run takes along (an earlier run stopped half way, or the player's own).</summary>
    private async Task<IReadOnlyList<LeveInfo>> JournalLevesAsync(LeveRoundState state, LevePlanRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var leves = await LevesAsync().ConfigureAwait(false);
        return state.Accepted.Select(a => leves.FirstOrDefault(l => l.LeveId == a.LeveId))
            .Where(l => l is not null && l.Client is not null && request.Jobs.Contains(l.JobId)
                        && (l.Kind == LeveKind.FieldGather ? request.IncludeField && LevePlanner.IsPlayableField(l) : l.ItemId != 0))
            .Select(static l => l!)
            .ToList();
    }

    /// <summary>What the crafting leves of the journal would cost, and whether that is within the limit (a leve left alone uses nothing up).</summary>
    private async Task<IReadOnlyList<(LeveInfo Leve, LeveSpend Spend, bool Affordable)>> CostJournalLevesAsync(
        LeveRoundState state, IReadOnlyList<LeveInfo> leves, LevePlanRequest request, CancellationToken cancellationToken)
    {
        var crafts = leves.Where(static l => l.Kind == LeveKind.Craft).ToList();
        var (_, prices) = await LeveItemCostsAsync(crafts, cancellationToken).ConfigureAwait(false);
        var recent = ProducedSince?.Invoke(DateTimeOffset.UtcNow.AddHours(-24)) ?? new Dictionary<uint, int>();
        var owned = new Dictionary<uint, int>(state.Bag);
        foreach (var itemId in crafts.Select(static l => l.ItemId).Distinct())
        {
            // As the run counts them: the player's own HQ is not handed in.
            var have = await _game.ReadItemCountAsync(itemId, request.Hq, cancellationToken).ConfigureAwait(false);
            owned[itemId] = request.Hq ? Math.Min(have, recent.GetValueOrDefault(itemId)) : have;
        }

        var spending = new LeveSpending(LeveRecipes(), prices, owned);
        var result = new List<(LeveInfo, LeveSpend, bool)>();
        foreach (var leve in leves)
        {
            var spend = spending.Estimate(leve);
            var affordable = request.MaxSpend is not { } limit || LevePlanner.Affordable(spend, limit, forGil: true);
            if (affordable)
                spending.Take(leve);
            result.Add((leve, spend, affordable));
        }

        return result;
    }

    public async Task<string> RunLevesAsync(LevePlanRequest request, int rounds, CancellationToken cancellationToken)
    {
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var leves = await LevesAsync().ConfigureAwait(false);
        var done = 0;
        var failed = new List<string>();
        var notes = new List<string>();
        // HQ the player had before this run stays with the player. What ruri itself made in the last
        // day is not the player's old stock (as in GC supply).
        var ownHq = new Dictionary<uint, int>();
        var ownRecent = ProducedSince?.Invoke(DateTimeOffset.UtcNow.AddHours(-24)) ?? new Dictionary<uint, int>();
        var gilBefore = await _game.ReadItemCountAsync(GilItem, false, cancellationToken).ConfigureAwait(false);
        await RefreshLeveLedgerAsync(cancellationToken).ConfigureAwait(false);
        if (request.IncludeField)
            await DropFailedLevesAsync(cancellationToken).ConfigureAwait(false);
        var acceptedNow = new HashSet<uint>();

        // Leves that did not work out: not tried again in this run.
        var given = new HashSet<uint>();
        try
        {
            return await RunRoundsAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            await LeaveLevesAsync(acceptedNow, request.AbandonOnStop).ConfigureAwait(false);
            throw;
        }

        async Task<string> RunRoundsAsync()
        {
            // A number was asked for: what does not work out is made up for by the next best leve.
            var target = request.MaxAccepted < LevePlanner.JournalSize ? request.MaxAccepted : int.MaxValue;
            var roundLimit = target == int.MaxValue ? Math.Max(1, rounds) : MaxRoundsForTarget;
            for (var round = 0; round < roundLimit && done < target; round++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var triedBefore = given.Count;
                var before = await ReadLeveRoundAsync(request, cancellationToken).ConfigureAwait(false);
                var journal = (await JournalLevesAsync(before, request, cancellationToken).ConfigureAwait(false))
                    .Where(l => !given.Contains(l.LeveId)
                                && (l.Kind != LeveKind.FieldGather
                                    || FieldLeves.ProgressOf(before.Accepted, l.LeveId) is LeveProgress.Open or LeveProgress.Completed))
                    .ToList();
                var roundRequest = target == int.MaxValue
                    ? request
                    : request with { MaxAccepted = Math.Min(LevePlanner.JournalSize, before.Accepted.Count + Math.Max(0, target - done - journal.Count)) };

                // 1. See what the issuers offer and plan only from that.
                var (state, picks, offers, roundNotes) = await PlanFromOffersAsync(roundRequest, given, cancellationToken).ConfigureAwait(false);
                LastLevePlan = picks;
                LastLeveAllowances = state.Allowances;
                notes.AddRange(roundNotes);

                // Leves already in the journal (an earlier run stopped half way) are done along with them.
                var costed = await CostJournalLevesAsync(state, journal, request, cancellationToken).ConfigureAwait(false);
                var carried = costed.Where(static c => c.Affordable).Select(static c => c.Leve).ToList();
                notes.AddRange(costed.Where(static c => !c.Affordable)
                    .Select(c => $"日志里的 {c.Leve.Name} 材料{SpendText([c.Spend])}，超过花费上限，先留着。"));
                given.UnionWith(costed.Where(static c => !c.Affordable).Select(static c => c.Leve.LeveId));
                if (picks.Count == 0 && carried.Count == 0)
                    break;
                Report($"理符第 {round + 1} 轮：新接 {picks.Count} 个，日志里待交 {carried.Count} 个，限额 {state.Allowances}");

                // 2. Make the items (before accepting, so nothing is accepted that cannot be filled).
                var ready = new List<LeveInfo>();
                await NoteOwnHqAsync(carried.Concat(picks.Select(static p => p.Leve))).ConfigureAwait(false);

                var available = await MakeLeveItemsTogetherAsync(carried.Concat(picks.Select(static p => p.Leve)), request.Hq, ownHq, catalogs, cancellationToken)
                    .ConfigureAwait(false);
                var all = picks.ToList();
                var queue = new Queue<LeveInfo>(carried.Concat(picks.Select(static p => p.Leve)));
                var replaced = 0;
                var cleanedForSpace = false;
                while (queue.TryDequeue(out var leve))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (leve.Kind == LeveKind.FieldGather)
                    {
                        ready.Add(leve);
                        continue;
                    }

                    var hq = request.Hq && leve.Kind == LeveKind.Craft;
                    var reserved = ready.Where(r => r.ItemId == leve.ItemId).Sum(static r => r.TotalItems);
                    var have = Math.Max(await _game.ReadItemCountAsync(leve.ItemId, hq, cancellationToken).ConfigureAwait(false)
                                        - (hq ? ownHq.GetValueOrDefault(leve.ItemId) : 0),
                        available.GetValueOrDefault(leve.ItemId)) - reserved;
                    var missing = leve.TotalItems - Math.Max(0, have);
                    _obtainProblem = null;
                    // A full bag fails every leve after it (2026-11-29: eight fish leves in a row "背包已满"): clean what
                    // earlier runs brought in once, and stop making when that does not help.
                    if (missing > 0 && await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false) < LeveFreeSlots)
                    {
                        if (!cleanedForSpace)
                        {
                            cleanedForSpace = true;
                            // Not "this run's own": the bycatch of the fish leves is that too. The round's leve items stay.
                            var needed = ready.Append(leve).Concat(queue).Select(static l => l.ItemId).ToHashSet();
                            Report(await CleanGainsAsync(go: true, cancellationToken, alsoKeep: needed).ConfigureAwait(false));
                        }

                        if (await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false) < LeveFreeSlots)
                        {
                            failed.Add($"背包满了，{leve.Name} 和之后的没有做");
                            break;
                        }
                    }

                    if (missing <= 0
                        || (leve.Kind == LeveKind.Fish
                            ? await FishForLeveAsync(leve, missing, request, catalogs, cancellationToken).ConfigureAwait(false)
                            : await ObtainForJobAsync(leve.ItemId, missing, leve.JobId, hq, catalogs, $"理符 {leve.Name}", cancellationToken).ConfigureAwait(false)))
                    {
                        ready.Add(leve);
                        continue;
                    }

                    failed.Add($"{leve.Name}（{ItemName(leve.ItemId)}没{(leve.Kind == LeveKind.Fish ? "钓到" : "做出来")}{(_obtainProblem is { } why ? $"：{why}" : string.Empty)}）");
                    given.Add(leve.LeveId);
                    if (replaced >= MaxReplacements || all.All(p => p.Leve.LeveId != leve.LeveId))
                        continue;

                    // The next best of what the issuers offer instead.
                    all.RemoveAll(p => p.Leve.LeveId == leve.LeveId);
                    var free = state with
                    {
                        Allowances = state.Allowances - all.Sum(static p => p.Leve.AllowanceCost),
                        AcceptedIds = [.. state.AcceptedIds, .. given, .. all.Select(static p => p.Leve.LeveId)],
                    };
                    var next = await PickLevesAsync(free, offers, roundRequest with { MaxAccepted = state.Accepted.Count + 1 }, cancellationToken).ConfigureAwait(false);
                    foreach (var pick in next.Take(1))
                    {
                        replaced++;
                        await NoteOwnHqAsync([pick.Leve]).ConfigureAwait(false);
                        all.Add(pick);
                        queue.Enqueue(pick.Leve);
                        Report($"理符：{leve.Name} 做不了，换成 {pick.Leve.Name}");
                    }
                }

                // 3. City by city: accept the new ones, then hand in to the receivers there.
                var toAccept = all.Select(static p => p.Leve).Where(ready.Contains).ToList();
                var inJournal = carried.Where(ready.Contains).ToList();
                var open = ready.Select(static l => l.LeveId).ToHashSet();
                var finishedBefore = done;
                var here = await CurrentTerritoryOfAsync(ready, cancellationToken).ConfigureAwait(false);
                foreach (var stop in LeveRoute.Plan(toAccept, inJournal, here))
                {
                    foreach (var group in stop.Accept)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        HashSet<uint> accepted;
                        try
                        {
                            accepted = await AcceptAtIssuerAsync(group, request, acceptedNow, cancellationToken).ConfigureAwait(false);
                        }
                        catch (ProgressionException ex)
                        {
                            Report($"理符：{ex.Message}");
                            accepted = (await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false)).Accepted.Select(static a => a.LeveId).ToHashSet();
                        }

                        foreach (var leve in group.Where(l => !accepted.Contains(l.LeveId)))
                        {
                            open.Remove(leve.LeveId);
                            given.Add(leve.LeveId);
                            failed.Add($"{leve.Name}（没接到{(leve.Kind == LeveKind.FieldGather ? string.Empty : "，东西留在包里")}）");
                        }
                    }

                    foreach (var leve in stop.HandIn.SelectMany(static g => g).Where(l => open.Contains(l.LeveId)))
                        await FinishAsync(leve).ConfigureAwait(false);
                }

                // Field leves start far from the cities: last, grouped by where they start; the rewards after all of them.
                var field = ready.Where(l => l.Kind == LeveKind.FieldGather && open.Contains(l.LeveId)).ToList();
                foreach (var (leve, problem) in await RunFieldLevesAsync(field, cancellationToken).ConfigureAwait(false))
                {
                    if (problem is null)
                    {
                        done++;
                        continue;
                    }

                    given.Add(leve.LeveId);
                    failed.Add($"{leve.Name}（{problem}）");
                }

                // Nothing got through: another round would only make more (unless a number was asked for
                // and this round found out that something does not work).
                if (done == finishedBefore && (target == int.MaxValue || given.Count == triedBefore))
                    break;
            }

            var (left, _) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
            var gil = await _game.ReadItemCountAsync(GilItem, false, cancellationToken).ConfigureAwait(false) - gilBefore;
            var summary = $"理符：交了 {done} 个，限额剩 {left}，金币 {gil:+#,0;-#,0;0}（报酬减去材料、传送等）。" + (failed.Count > 0 ? $"\n没完成：{string.Join("、", failed.Distinct())}" : string.Empty)
                          + string.Concat(notes.Distinct().Select(static n => $"\n{n}"));
            Report(summary.Split('\n')[0]);
            return summary;
        }

        async Task NoteOwnHqAsync(IEnumerable<LeveInfo> wanted)
        {
            foreach (var itemId in wanted.Where(static l => l.Kind != LeveKind.FieldGather && l.ItemId != 0).Select(static l => l.ItemId).Distinct()
                         .Where(id => !ownHq.ContainsKey(id)).ToList())
            {
                var hqNow = await _game.ReadItemCountAsync(itemId, true, cancellationToken).ConfigureAwait(false);
                ownHq[itemId] = Math.Max(0, hqNow - ownRecent.GetValueOrDefault(itemId));
            }
        }

        async Task FinishAsync(LeveInfo leve)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var finished = false;
            try
            {
                finished = await HandInLeveAsync(leve, request.Hq && leve.Kind == LeveKind.Craft, ownHq.GetValueOrDefault(leve.ItemId), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (ProgressionException ex)
            {
                Report($"理符：{ex.Message}");
            }

            if (finished)
            {
                done++;
                Report($"理符：交了 {leve.Name}（共 {done} 个）");
            }
            else
            {
                given.Add(leve.LeveId);
                failed.Add($"{leve.Name}（没交上）");
            }
        }
    }

    /// <summary>The territory of one of the leves' NPCs the player stands in (0 = none of them).</summary>
    private async Task<uint> CurrentTerritoryOfAsync(IEnumerable<LeveInfo> leves, CancellationToken cancellationToken)
    {
        foreach (var npc in leves.SelectMany(static l => new[] { l.Issuer, l.Client }).Where(static n => n is not null).DistinctBy(static n => n!.TerritoryId))
        {
            if (await _game.DistanceToAsync(npc!.TerritoryId, npc.Position, cancellationToken).ConfigureAwait(false) is not null)
                return npc.TerritoryId;
        }

        return 0;
    }

    /// <summary>Crafted items of all the round's leves in one order; returns what is then there per item.</summary>
    private async Task<Dictionary<uint, int>> MakeLeveItemsTogetherAsync(
        IEnumerable<LeveInfo> leves, bool preferHq, IReadOnlyDictionary<uint, int> ownHq, ProgressionCatalogs catalogs, CancellationToken cancellationToken)
    {
        var available = new Dictionary<uint, int>();
        var crafts = new List<CraftNeed>();
        foreach (var group in leves.Where(static l => l.Kind == LeveKind.Craft && l.ItemId != 0).DistinctBy(static l => l.LeveId).GroupBy(static l => l.ItemId))
        {
            var have = Math.Max(0, await _game.ReadItemCountAsync(group.Key, preferHq, cancellationToken).ConfigureAwait(false)
                                   - (preferHq ? ownHq.GetValueOrDefault(group.Key) : 0));
            available[group.Key] = have;
            var missing = group.Sum(static l => l.TotalItems) - have;
            if (missing > 0 && CraftNeedFor(group.Key, group.First().JobId, missing, preferHq, catalogs) is { } need)
                crafts.Add(need);
        }

        foreach (var (need, made) in await CraftTogetherAsync(crafts, catalogs, "理符", cancellationToken).ConfigureAwait(false))
            available[need.ItemId] += made;
        return available;
    }

    /// <summary>What a round is planned from: allowances, journal, levels, and the leves ruri can make the item of.</summary>
    /// <param name="Bag">What the bag holds (HQ and NQ together, leve items left out).</param>
    private sealed record LeveRoundState(
        int Allowances,
        IReadOnlyList<(uint LeveId, int Sequence)> Accepted,
        HashSet<uint> AcceptedIds,
        IReadOnlyDictionary<uint, int> Levels,
        IReadOnlyList<LeveInfo> Candidates,
        IReadOnlyDictionary<uint, int> Bag)
    {
        /// <summary>Fish leves looked at so far (place, window, bait).</summary>
        public Dictionary<uint, LeveFishCheck> Fish { get; } = [];
    }

    private async Task<LeveRoundState> ReadLeveRoundAsync(LevePlanRequest request, CancellationToken cancellationToken)
    {
        var leves = await LevesAsync().ConfigureAwait(false);
        var (allowances, accepted) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
        var levels = await _game.ReadJobLevelsAsync(request.Jobs, cancellationToken).ConfigureAwait(false);
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var craftable = catalogs.CraftingLog.Select(static e => e.ItemId).ToHashSet();
        // Only leves whose item ruri can make: crafted items need a recipe; fish go to the fisher.
        var candidates = leves.Where(l => l.Kind is LeveKind.Fish or LeveKind.FieldGather || craftable.Contains(l.ItemId)).ToList();
        // Finished leve items are left out: what of them may be handed in is only known in the run (the player's own HQ stays).
        var products = candidates.Where(static l => l.Kind == LeveKind.Craft).Select(static l => l.ItemId).ToHashSet();
        var bag = (await _game.ReadBagAsync(cancellationToken).ConfigureAwait(false))
            .Where(s => !s.Collectable && !products.Contains(s.ItemId))
            .GroupBy(static s => s.ItemId).ToDictionary(static g => g.Key, static g => g.Sum(static s => s.Quantity));
        // Crystals are not in the bag.
        for (var crystal = 2u; crystal <= 19u; crystal++)
            bag[crystal] = await _game.ReadItemCountAsync(crystal, false, cancellationToken).ConfigureAwait(false);
        return new LeveRoundState(allowances, accepted, accepted.Select(static a => a.LeveId).ToHashSet(), levels, candidates, bag);
    }

    private async Task<IReadOnlyList<LevePick>> PickLevesAsync(
        LeveRoundState state, IReadOnlyList<LeveInfo> candidates, LevePlanRequest request, CancellationToken cancellationToken)
    {
        await CheckFishLevesAsync(state, candidates, request, cancellationToken).ConfigureAwait(false);
        candidates = candidates.Where(l => l.Kind != LeveKind.Fish || state.Fish.GetValueOrDefault(l.LeveId)?.Problem is null).ToList();
        var bait = state.Fish.ToDictionary(static f => f.Key, static f => new LeveSpend(true, f.Value.Plan.Gil, []));
        var priced = LevePlanner.WorthPricing(candidates.Where(l => l.Kind == LeveKind.Craft && !state.AcceptedIds.Contains(l.LeveId)), state.Levels, request, LevesPriced);
        var (costs, prices) = await LeveItemCostsAsync(priced, cancellationToken).ConfigureAwait(false);
        var spending = new LeveSpending(LeveRecipes(), prices, state.Bag, bait);
        Func<LeveInfo, double?> itemCost = l => l.Kind == LeveKind.Fish ? BaitCost(l) : 0;
        if (costs is not null)
        {
            // Gil leves: only the priced ones (or those that cost nothing), less their item (a leve that pays less than it costs is skipped).
            var gilJobs = state.Levels.Where(p => request.Goal == LeveGoal.Gil || p.Value >= request.MaxLevel).Select(static p => p.Key).ToHashSet();
            itemCost = l => l.Kind == LeveKind.Fish ? BaitCost(l)
                : l.Kind != LeveKind.Craft || !gilJobs.Contains(l.JobId) ? 0
                : costs.TryGetValue(l.ItemId, out var cost) ? cost
                : spending.Estimate(l) is { Known: true, Missing.Count: 0 } ? 0
                : null;
        }

        return LevePlanner.Plan(candidates, state.Levels, state.Allowances, state.Accepted.Count, state.AcceptedIds, request, itemCost, spending);

        double BaitCost(LeveInfo leve) => bait.TryGetValue(leve.LeveId, out var spend) ? spend.Gil / Math.Max(1, leve.TotalItems) : 0;
    }

    private IReadOnlyDictionary<uint, LeveRecipe>? _leveRecipes;

    /// <summary>One recipe per craftable item, as far as its materials go.</summary>
    private IReadOnlyDictionary<uint, LeveRecipe> LeveRecipes()
    {
        if (_leveRecipes is { } known)
            return known;
        var result = new Dictionary<uint, LeveRecipe>();
        foreach (var recipe in _data.GetExcelSheet<Lumina.Excel.Sheets.Recipe>())
        {
            if (recipe.ItemResult.RowId == 0 || result.ContainsKey(recipe.ItemResult.RowId))
                continue;
            var materials = new List<(uint, int)>();
            for (var i = 0; i < recipe.Ingredient.Count; i++)
            {
                if (recipe.Ingredient[i].RowId != 0 && recipe.AmountIngredient[i] > 0)
                    materials.Add((recipe.Ingredient[i].RowId, recipe.AmountIngredient[i]));
            }

            result[recipe.ItemResult.RowId] = new LeveRecipe(Math.Max(1, (int)recipe.AmountResult), materials);
        }

        return _leveRecipes = result;
    }

    /// <summary>
    /// Visits the issuers worth it (best first), reads the pages of the jobs that can take something
    /// there, and plans only from what is offered. On a page that cannot be read only leves that cost no
    /// materials are tried unseen; an issuer that cannot be talked to is left out of the round.
    /// </summary>
    /// <param name="given">Leves that did not work out earlier in this run.</param>
    private async Task<(LeveRoundState State, IReadOnlyList<LevePick> Picks, IReadOnlyList<LeveInfo> Offers, IReadOnlyList<string> Notes)> PlanFromOffersAsync(
        LevePlanRequest request, IReadOnlyCollection<uint> given, CancellationToken cancellationToken)
    {
        var all = await LevesAsync().ConfigureAwait(false);
        var state = await ReadLeveRoundAsync(request, cancellationToken).ConfigureAwait(false);
        state.AcceptedIds.UnionWith(given);
        var playableIds = state.Candidates.Select(static l => l.LeveId).ToHashSet();
        var book = new LeveOfferBook();
        var notes = new List<string>();
        IReadOnlyList<LevePick> offered = [];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hopeful = await PickLevesAsync(state, Candidates(includeUnvisited: true), request, cancellationToken).ConfigureAwait(false);
            var full = LevePlanner.IsFull(offered, state.Allowances, state.Accepted.Count, request);
            if (book.NextIssuer(hopeful, offered, full, LevePlanner.MaxIssuersPerRound) is not { } issuer)
                break;
            await ReadIssuerOffersAsync(issuer, book, state, all, request, notes, cancellationToken).ConfigureAwait(false);
            offered = await PickLevesAsync(state, Candidates(includeUnvisited: false), request, cancellationToken).ConfigureAwait(false);
        }

        foreach (var group in book.UnreadablePages.GroupBy(static p => p.Issuer))
        {
            var note = $"读不到{LevePlanner.Issuers.FirstOrDefault(i => i.NpcId == group.Key)?.Name}的"
                       + $"{string.Join("、", group.Select(static p => JobNames.Name(p.Job)))}理符列表，这些只试不花材料钱的。";
            notes.Add(note);
            Report($"理符：{note}");
        }

        return (state, offered, Candidates(includeUnvisited: false), notes);

        List<LeveInfo> Candidates(bool includeUnvisited)
        {
            var unseen = book.UnreadablePages.ToHashSet();
            return book.Candidates(state.Candidates, includeUnvisited)
                .Where(l => playableIds.Contains(l.LeveId) && (l.Kind != LeveKind.Craft || !unseen.Contains((l.Issuer!.NpcId, l.JobId))))
                .ToList();
        }
    }

    private async Task ReadIssuerOffersAsync(LeveNpc issuer, LeveOfferBook book, LeveRoundState state, IReadOnlyList<LeveInfo> all,
        LevePlanRequest request, List<string> notes, CancellationToken cancellationToken)
    {
        var pages = state.Candidates.Where(l => l.Issuer?.NpcId == issuer.NpcId && LevePlanner.IsPlayable(l, state.Levels, state.AcceptedIds, request))
            .Select(static l => (Job: l.JobId, Large: l.AllowanceCost > 1)).Distinct().OrderBy(static p => p.Large).ThenBy(static p => p.Job).ToList();
        var counts = new List<string>();
        Report($"理符：看{issuer.Name}今天有哪些理符");
        foreach (var byMenu in pages.GroupBy(static page => (Crafting: JobNames.IsCrafter(page.Job), page.Large)))
        {
            var kind = $"{(byMenu.Key.Large ? "大规模" : string.Empty)}{(byMenu.Key.Crafting ? "制作" : "采集")}";
            try
            {
                await OpenLeveListAsync(issuer, byMenu.Key.Crafting, byMenu.Key.Large, cancellationToken).ConfigureAwait(false);
            }
            catch (ProgressionException ex)
            {
                // Accepting needs the same window, so nothing is made for these.
                _log.Warning($"[Leves] {issuer.Name} ({kind}): {ex.Message}");
                var note = $"{ex.Message}这轮不做{issuer.Name}的{kind}理符。";
                notes.Add(note);
                Report($"理符：{note}");
                await EndTalkAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                foreach (var (job, large) in byMenu)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var rows = await ShowLeveJobAsync(issuer, job, all, cancellationToken).ConfigureAwait(false);
                    if (rows is null || LeveOffers.Match(rows, job, issuer, all) is not { } leves)
                    {
                        // The 大规模 list is an extra: the ordinary page is still what it was.
                        if (!large)
                            book.SetUnreadable(issuer.NpcId, job);
                        continue;
                    }

                    _log.Information($"[Leves] {issuer.Name} offers {JobNames.Name(job)}: {string.Join(" | ", leves.Select(static l => $"{l.Name}({l.LeveId})"))}");
                    book.SetOffered(issuer.NpcId, job, leves);
                    counts.Add($"{JobNames.Name(job)}{(large ? "（大规模）" : string.Empty)} {leves.Count}");
                }
            }
            finally
            {
                await CloseLeveListAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        // Leves in the journal are not listed again, so a page can really be empty then.
        var journalJobs = all.Where(l => state.AcceptedIds.Contains(l.LeveId)).Select(static l => l.JobId).ToHashSet();
        book.EndVisit(issuer.NpcId, journalJobs.Contains);
        if (counts.Count > 0)
            Report($"理符：{issuer.Name}今天给 {string.Join("、", counts)}");
    }

    private async Task OpenLeveListAsync(LeveNpc issuer, bool crafting, bool large, CancellationToken cancellationToken)
    {
        await GoToNpcAsync(issuer.TerritoryId, issuer.Position, issuer.Name, ZoneName(issuer.TerritoryId), cancellationToken).ConfigureAwait(false);
        // Crafting leves sit under the crafting row, fishing and field leves under the gathering row.
        await TalkUntilAsync(issuer.NpcId, issuer.Name, DailiesDriver.GuildLeveAddon, entries => LeveMenus.IssuerRow(entries, crafting, large),
            firstRowFallback: false, cancellationToken).ConfigureAwait(false);
    }

    private async Task CloseLeveListAsync(CancellationToken cancellationToken)
    {
        await Dailies.CloseGuildLeveAsync(cancellationToken).ConfigureAwait(false);
        await Task.Delay(600, cancellationToken).ConfigureAwait(false);
        await EndTalkAsync(cancellationToken).ConfigureAwait(false);
        await _game.WaitIdleAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Switches the open list to a job and waits for its rows; null when they do not come up.</summary>
    private async Task<IReadOnlyList<LeveListRow>?> ShowLeveJobAsync(LeveNpc issuer, uint jobId, IReadOnlyList<LeveInfo> all, CancellationToken cancellationToken)
    {
        if (!await Dailies.SelectGuildLeveJobAsync(jobId, cancellationToken).ConfigureAwait(false))
            _log.Information($"[Leves] The {JobNames.Name(jobId)} button could not be pressed.");
        IReadOnlyList<LeveListRow>? rows = null;
        var empty = 0;
        for (var i = 0; i < 12; i++)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            rows = await Dailies.ReadGuildLevePageAsync(cancellationToken).ConfigureAwait(false);
            // Empty for a moment while the page changes.
            empty = rows is { Count: 0 } ? empty + 1 : 0;
            if (empty >= 4 || (rows is { Count: > 0 } && LeveOffers.Match(rows, jobId, issuer, all) is not null))
                return rows;
        }

        _log.Warning($"[Leves] {JobNames.Name(jobId)} page at {issuer.Name} not readable: "
                     + (rows is null ? "no rows" : string.Join(" | ", rows.Select(static r => $"{r.Name}/{r.Level}"))));
        return null;
    }

    private const int LevesPriced = 60;

    /// <summary>Set by the plugin: cheapest listing per item in the data center.</summary>
    public Func<IReadOnlyCollection<uint>, CancellationToken, Task<IReadOnlyDictionary<uint, int>>>? MarketPrices { get; set; }

    /// <summary>
    /// Cost of one hand-in item per leve item (null when prices cannot be read: then only the pay
    /// counts), and the prices themselves.
    /// </summary>
    private async Task<(IReadOnlyDictionary<uint, double>? Costs, IReadOnlyDictionary<uint, int> Prices)> LeveItemCostsAsync(
        IReadOnlyList<LeveInfo> leves, CancellationToken cancellationToken)
    {
        var none = new Dictionary<uint, int>();
        if (MarketPrices is not { } prices || leves.Count == 0)
            return (null, none);
        var items = leves.Select(static l => l.ItemId).ToHashSet();
        var recipes = LeveRecipes().Where(p => items.Contains(p.Key)).ToDictionary(static p => p.Key, static p => p.Value);
        var wanted = items.Concat(recipes.Values.SelectMany(static r => r.Materials.Select(static m => m.ItemId))).Where(static id => id > 1).Distinct().ToArray();
        IReadOnlyDictionary<uint, int> found;
        try
        {
            found = await prices(wanted, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning($"[Leves] Prices not readable, leves are picked by their pay only: {ex.Message}");
            return (null, none);
        }

        if (found.Count == 0)
            return (null, none);
        var result = new Dictionary<uint, double>();
        foreach (var item in items)
        {
            var materials = new List<(double?, int)>();
            var yield = 1;
            if (recipes.TryGetValue(item, out var recipe))
            {
                yield = recipe.Yield;
                foreach (var (id, quantity) in recipe.Materials)
                    materials.Add((found.TryGetValue(id, out var price) ? price : null, quantity));
            }

            if (LevePlanner.ItemCost(found.TryGetValue(item, out var product) ? product : null, materials, yield) is { } cost)
                result[item] = cost;
        }

        return (result, found);
    }

    /// <summary>Accepts the leves at their issuer; returns the ids that came into the journal.</summary>
    private async Task<HashSet<uint>> AcceptAtIssuerAsync(
        IReadOnlyList<LeveInfo> leves, LevePlanRequest request, HashSet<uint> acceptedNow, CancellationToken cancellationToken)
    {
        var issuer = leves[0].Issuer!;
        var result = new HashSet<uint>();
        foreach (var byMenu in leves.GroupBy(static l => (Crafting: l.Kind == LeveKind.Craft, Large: l.AllowanceCost > 1)))
        {
            await OpenLeveListAsync(issuer, byMenu.Key.Crafting, byMenu.Key.Large, cancellationToken).ConfigureAwait(false);
            try
            {
                foreach (var leve in byMenu)
                {
                    if (await AcceptOneAsync(leve, request, acceptedNow, cancellationToken).ConfigureAwait(false))
                        result.Add(leve.LeveId);
                }
            }
            finally
            {
                await CloseLeveListAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        return result;
    }

    private async Task<bool> AcceptOneAsync(LeveInfo leve, LevePlanRequest request, HashSet<uint> acceptedNow, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Making the items took a while: the allowances and the journal are looked at again.
        var (allowances, journal) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
        if (journal.Any(a => a.LeveId == leve.LeveId))
            return true;
        if (journal.Count >= LevePlanner.JournalSize || LevePlanner.Budget(allowances, request) < leve.AllowanceCost)
        {
            Report($"理符：限额剩 {allowances}、日志 {journal.Count} 个，不接 {leve.Name}");
            return false;
        }

        var all = await LevesAsync().ConfigureAwait(false);
        // A page that was planned unseen is still tried by name, as it is shown.
        var rows = await ShowLeveJobAsync(leve.Issuer!, leve.JobId, all, cancellationToken).ConfigureAwait(false)
                   ?? await Dailies.ReadGuildLevePageAsync(cancellationToken).ConfigureAwait(false) ?? [];
        var row = LeveOffers.RowOf(rows, leve);
        if (row < 0)
        {
            _log.Information($"[Leves] {leve.Name} not offered on the {JobNames.Name(leve.JobId)} page: {string.Join(" | ", rows.Select(static r => r.Name))}");
            Report($"理符：{leve.Name} 不在发行人的列表里（列表变了，或等级段、剧情没开）");
            return false;
        }

        Report($"理符：接 {leve.Name}");
        if (!await Dailies.SelectGuildLeveAsync(row, leve.LeveId, cancellationToken).ConfigureAwait(false)
            || !await _game.WaitAddonAsync(DailiesDriver.JournalDetailAddon, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))
            return false;
        await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        if (!await Dailies.AcceptLeveAsync(leve.LeveId, cancellationToken).ConfigureAwait(false))
            return false;
        for (var i = 0; i < 20; i++)
        {
            // From here on the leve can come in at any moment: it is remembered even when the run is stopped now.
            await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
            var answer = await AnswerLeveYesnoAsync(leve.AllowanceCost > 1 ? LeveStage.AcceptLarge : LeveStage.Accept, CancellationToken.None).ConfigureAwait(false);
            var (_, accepted) = await Dailies.ReadLeveStateAsync(CancellationToken.None).ConfigureAwait(false);
            if (accepted.Any(a => a.LeveId == leve.LeveId))
            {
                acceptedNow.Add(leve.LeveId);
                await RememberLeveAsync(leve.LeveId).ConfigureAwait(false);
                return true;
            }

            if (answer is false)
                return false;
        }

        return false;
    }

    /// <summary>
    /// Yes on the confirmations known for what is being done, no on every other (and the player is told
    /// what it said). Null when none is open.
    /// </summary>
    private async Task<bool?> AnswerLeveYesnoAsync(LeveStage stage, CancellationToken cancellationToken)
    {
        var text = await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false);
        if (text is null)
            return null;
        if (LevePrompts.IsYes(stage, text))
            // Still the same question in the frame it is answered.
            return await _game.ConfirmYesnoAsync([text], cancellationToken).ConfigureAwait(false) ? true : null;
        _log.Information($"[Leves] Confirmation refused ({stage}): {text}");
        Report($"理符：没有点「是」（{LevePrompts.Plain(text)}）");
        await _game.FireCallbackAsync("SelectYesno", [1], cancellationToken).ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// Talks to the client and works the windows until the leve is gone from the journal: picks
    /// the leve in the client's menu, fills the 上交 window (repeats included), answers the HQ /
    /// continue prompts and closes the result. HQ goes in only when it is the run's own
    /// (<paramref name="ownHq"/> = HQ the player had before), a melded piece never.
    /// </summary>
    private async Task<bool> HandInLeveAsync(LeveInfo leve, bool preferHq, int ownHq, CancellationToken cancellationToken)
    {
        var client = leve.Client!;
        await GoToNpcAsync(client.TerritoryId, client.Position, client.Name, ZoneName(client.TerritoryId), cancellationToken).ConfigureAwait(false);
        await _game.WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        if (!await _game.InteractByNpcIdAsync(client.NpcId, cancellationToken).ConfigureAwait(false))
            throw new ProgressionException($"没能和{client.Name}交谈。");
        var fills = 0;
        var rewards = 0;
        var hqAllowed = false;
        for (var i = 0; i < 120; i++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            var (_, accepted) = await Dailies.ReadLeveStateAsync(cancellationToken).ConfigureAwait(false);
            var inJournal = accepted.Any(a => a.LeveId == leve.LeveId);
            if (await Dailies.TakeLeveRewardAsync(rewards, cancellationToken).ConfigureAwait(false))
            {
                rewards++;
                continue;
            }

            if (!inJournal)
            {
                await EndTalkAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (await _game.IsAddonReadyAsync(NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false))
            {
                var hqNow = await _game.ReadItemCountAsync(leve.ItemId, true, cancellationToken).ConfigureAwait(false);
                hqAllowed = HandInChoice.HqAllowed(preferHq, ownHq, hqNow, leve.ItemCount);
                var choice = new HandInChoice(hqAllowed ? HandInQuality.PreferHq : HandInQuality.Nq);
                if (fills > leve.HandIns + 1 || !await Trade.FillAndHandOverAsync(choice, cancellationToken).ConfigureAwait(false))
                {
                    Report($"理符：{leve.Name} 的物品放不进上交窗口{(hqAllowed ? "（镶了魔晶石的不交）" : "（原有的优质品和镶了魔晶石的不交）")}");
                    await _game.CloseAddonAsync(NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false);
                    await EndTalkAsync(cancellationToken).ConfigureAwait(false);
                    return false;
                }

                fills++;
                continue;
            }

            // Only the prompt about the run's own HQ gets a yes (not the player's HQ, melded pieces, pieces of a gear set …).
            var answer = await AnswerLeveYesnoAsync(hqAllowed ? LeveStage.HandInHq : LeveStage.HandIn, cancellationToken).ConfigureAwait(false);
            if (answer is false)
            {
                Report($"理符：{leve.Name} 没有交");
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                await _game.CloseAddonAsync(NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false);
                await EndTalkAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }

            if (answer is not null)
                continue;
            // Several leves for this client: pick ours by name; nothing else to pick → talk on.
            var menu = await Dailies.ReadMenuAsync(cancellationToken).ConfigureAwait(false);
            if (menu.Count > 0)
            {
                var index = MenuText.Find(menu, [leve.Name]);
                if (index < 0 && LeveMenus.Row(menu, LeveMenus.Continue) >= 0)
                {
                    // 批发 / 大量: the next hand-in of the same leve.
                    var hqNow = await _game.ReadItemCountAsync(leve.ItemId, true, cancellationToken).ConfigureAwait(false);
                    var usable = await _game.ReadItemCountAsync(leve.ItemId, false, cancellationToken).ConfigureAwait(false)
                                 + (preferHq ? Math.Max(0, hqNow - ownHq) : 0);
                    var enough = usable >= Math.Max(1, leve.ItemCount);
                    index = LeveMenus.ContinueRow(menu, enough);
                    if (!enough)
                    {
                        Report($"理符：{leve.Name} 还能再交，但 {ItemName(leve.ItemId)} 不够了，先留在日志里");
                        if (index >= 0)
                            await Dailies.PickMenuAsync(index, cancellationToken).ConfigureAwait(false);
                        await EndTalkAsync(cancellationToken).ConfigureAwait(false);
                        return false;
                    }
                }

                if (index < 0)
                {
                    _log.Information($"[Leves] {client.Name} menu has no {leve.Name}: {string.Join(" | ", menu)}");
                    await EndTalkAsync(cancellationToken).ConfigureAwait(false);
                    return false;
                }

                await Dailies.PickMenuAsync(index, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false);
        }

        _log.Warning($"[Leves] Hand-in of {leve.Name} did not finish (fills={fills}).");
        await EndTalkAsync(cancellationToken).ConfigureAwait(false);
        return false;
    }

    private string ZoneName(uint territoryId)
        => _data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(territoryId)?.PlaceName.ValueNullable?.Name.ExtractText()
           ?? territoryId.ToString();
}
