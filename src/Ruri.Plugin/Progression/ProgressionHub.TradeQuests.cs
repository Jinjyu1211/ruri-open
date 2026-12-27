using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Catalog;
using Ruri.Core.Dailies;
using Ruri.Core.Progression;
using Ruri.Quests.Model;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 70–100 trade quest lines (水晶都 中庸工艺馆 / 萨雷安魔法大学 / 图莱尤拉 珠串万货街) and what the class
/// quests need made beforehand: everything the coming quests of a job ask for is bought and made in one
/// order; items whose material the NPC hands out are made by the quest engine after accepting.
/// Pending Manual Validation.
/// </summary>
internal sealed partial class ProgressionHub
{
    /// <summary>One item a quest step asks for.</summary>
    private sealed record QuestItemNeed(uint ItemId, int Count, bool Hq, bool Collectable, int MinimumCollectability, uint RecipeId, uint RecipeJob);

    private HashSet<uint>? _gatherableItems;

    private ItemSources SourcesOf(uint itemId)
    {
        var item = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(itemId);
        _gatherableItems ??= _data.GetExcelSheet<Lumina.Excel.Sheets.GatheringItem>()
            .Select(static row => row.Item.RowId).Where(static id => id != 0).ToHashSet();
        return new ItemSources(item?.IsUntradable ?? true, _gatherableItems.Contains(itemId), _vendors.IsSoldByVendor(itemId));
    }

    private bool CanMakeNow(uint itemId, uint job, ProgressionCatalogs catalogs)
        => QuestItemPreparation.CanMakeNow(
            itemId,
            id => RecipesByProduct(catalogs)[id].OrderByDescending(entry => entry.ClassJobId == job).FirstOrDefault()?.Ingredients,
            SourcesOf);

    private async Task<QuestPath?> QuestPathAsync(uint questId)
        => QuestElementId.FromQuestRow(questId) is { } id && (await QuestPaths.GetAsync().ConfigureAwait(false)).Get(id) is { Disabled: false } path
            ? path
            : null;

    /// <summary>
    /// Items of a quest that are still missing and can be made right now: the book's turn-ins and the
    /// craft steps of the quest path from the current sequence on.
    /// </summary>
    private async Task<IReadOnlyList<QuestItemNeed>> MissingMakeableAsync(
        ClassQuest quest, uint job, ProgressionCatalogs catalogs, CancellationToken cancellationToken)
    {
        if (!JobNames.IsCrafter(job))
            return [];
        var path = await QuestPathAsync(quest.QuestId).ConfigureAwait(false);
        var sequence = await Journal.IsQuestAcceptedAsync(quest.QuestId, cancellationToken).ConfigureAwait(false)
            ? await Journal.QuestSequenceAsync(quest.QuestId, cancellationToken).ConfigureAwait(false)
            : (byte)0;
        var crafts = (path?.Sequences ?? []).SelectMany(static s => s.Steps.Select(step => (s.Sequence, Step: step)))
            .Where(static s => s.Step is { Type: QuestStepType.Craft, ItemId: not null })
            .Select(static s => new QuestCraftStep(s.Sequence, s.Step.ItemId!.Value, Math.Max(1, s.Step.ItemCount ?? 1)))
            .ToArray();

        var items = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        var result = new List<QuestItemNeed>();
        foreach (var wanted in QuestItemPreparation.Wanted(quest, crafts, sequence))
        {
            if (!CanMakeNow(wanted.ItemId, job, catalogs))
                continue;
            var recipe = RecipesByProduct(catalogs)[wanted.ItemId].OrderByDescending(entry => entry.ClassJobId == job).First();
            var item = items.GetRowOrDefault(wanted.ItemId);
            var collectable = item?.AlwaysCollectable ?? false;
            // The engine's craft steps want high quality whenever the item can have it (the path data does not say).
            var hq = !collectable && (wanted.Hq || item?.CanBeHq == true && crafts.Any(step => step.ItemId == wanted.ItemId));
            var minimum = collectable && CollectableTiers?.Invoke(recipe.RecipeId) is { Count: > 0 } tiers ? tiers.Min() / 10 : 0;
            var missing = wanted.Count - await OwnedForQuestAsync(wanted.ItemId, hq, collectable, minimum, cancellationToken).ConfigureAwait(false);
            if (missing > 0)
                result.Add(new QuestItemNeed(wanted.ItemId, missing, hq, collectable, minimum, recipe.RecipeId, recipe.ClassJobId));
        }

        return result;
    }

    private async Task<int> OwnedForQuestAsync(uint itemId, bool hq, bool collectable, int minimum, CancellationToken cancellationToken)
    {
        if (!collectable)
        {
            return await _game.ReadItemCountAsync(itemId, true, cancellationToken).ConfigureAwait(false)
                   + (hq ? 0 : await _game.ReadItemCountAsync(itemId, false, cancellationToken).ConfigureAwait(false));
        }

        var low = minimum > 0 ? await _game.ReadLowCollectablesAsync(itemId, minimum, cancellationToken).ConfigureAwait(false) : [];
        return await CollectableCountAsync(itemId, cancellationToken).ConfigureAwait(false) - low.Sum(static stack => stack.Quantity);
    }

    /// <summary>
    /// Makes what the coming trade quests of the job need, in one order (one purchase round). Problems are
    /// reported; each quest checks its own items again. Quests already prepared this run are left alone.
    /// </summary>
    private async Task PrepareTradeQuestsAsync(
        uint job, int level, IReadOnlySet<uint> completed, IReadOnlySet<uint> skipped, HashSet<uint> prepared, CancellationToken cancellationToken)
    {
        if (!JobNames.IsCrafter(job))
            return;
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var needs = new List<CraftNeed>();
        foreach (var quest in QuestItemPreparation.Upcoming(Book, job, level, completed, skipped).Where(q => prepared.Add(q.QuestId)))
        {
            foreach (var need in await MissingMakeableAsync(quest, job, catalogs, cancellationToken).ConfigureAwait(false))
            {
                // Without a collectability to aim for the copies come out worthless: nothing is bought then.
                if (need.Collectable && need.MinimumCollectability <= 0)
                    continue;
                needs.Add(new CraftNeed(need.ItemId, need.RecipeId, need.RecipeJob, need.Count, need.Hq, need.Collectable)
                {
                    Stacks = !need.Collectable,
                });
            }
        }

        // One item alone is made by the quest itself.
        if (needs.Count < 2)
            return;
        Report($"{JobNames.Name(job)}交易任务：先一起准备 {needs.Count} 种上交物品（{string.Join("、", needs.Take(6).Select(n => $"{ItemName(n.ItemId)}×{n.Quantity}"))}）");
        using var inPlace = Ruri.Core.Execution.CraftInPlace.Begin();
        try
        {
            await CraftTogetherAsync(needs, catalogs, "交易任务", cancellationToken).ConfigureAwait(false);
        }
        catch (ProgressionException ex)
        {
            Report($"一起准备交易任务物品：{ex.Message}；改为做到哪个任务再准备。");
        }
    }

    /// <summary>The quest's items that can be made before accepting. Null when ready, otherwise why not.</summary>
    private async Task<string?> MakeQuestItemsAsync(ClassQuest quest, uint job, ProgressionCatalogs catalogs, CancellationToken cancellationToken)
    {
        using var inPlace = Ruri.Core.Execution.CraftInPlace.Begin();
        foreach (var need in await MissingMakeableAsync(quest, job, catalogs, cancellationToken).ConfigureAwait(false))
        {
            if (need.Collectable && need.MinimumCollectability <= 0)
                return $"读不到 {ItemName(need.ItemId)} 的收藏价值要求，没有买材料也没有做";
            Report($"「{quest.Name}」需要 {ItemName(need.ItemId)}{NeedText(need)}，还差 {need.Count} 个");
            await SwitchJobAsync(need.RecipeJob, cancellationToken).ConfigureAwait(false);
            await CraftWithFallbackAsync(need.ItemId, need.RecipeId, need.RecipeJob, need.Count, need.Hq, "职业任务", cancellationToken).ConfigureAwait(false);
        }

        // Without a path nobody makes the rest after accepting (the quest material is handed out then).
        if (await QuestPathAsync(quest.QuestId).ConfigureAwait(false) is not null)
            return null;
        foreach (var turnIn in quest.TurnIns)
        {
            if (!CanMakeNow(turnIn.ItemId, job, catalogs)
                && await _game.ReadItemCountAsync(turnIn.ItemId, turnIn.Hq, cancellationToken).ConfigureAwait(false) < turnIn.Count)
                return $"{ItemName(turnIn.ItemId)} 的材料要接了任务才给，而 ruri 没有这个任务的路径";
        }

        return null;
    }

    private static string NeedText(QuestItemNeed need)
        => need.Hq ? "（HQ）" : need.Collectable ? $"（收藏价值 ≥{need.MinimumCollectability}）" : string.Empty;

    // ---------------------------------------------------------------- 状态 / 单跑

    private sealed record TradeState(int Level, HashSet<uint> Completed, IReadOnlyList<ClassQuest> Quests);

    private async Task<TradeState> ReadTradeStateAsync(uint job, CancellationToken cancellationToken)
    {
        var quests = Book.ForJob(job).Where(static quest => quest.IsTrade).ToArray();
        var ids = quests.SelectMany(static quest => quest.PreviousQuestIds.Append(quest.QuestId)).Distinct().ToArray();
        var level = (await _game.ReadJobLevelsAsync([job], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(job);
        return new TradeState(level, (await _game.ReadCompletedQuestsAsync(ids, cancellationToken).ConfigureAwait(false)).ToHashSet(), quests);
    }

    private string QuestNameOf(uint questId)
        => Book.Get(questId)?.Name
           ?? _data.GetExcelSheet<Lumina.Excel.Sheets.Quest>().GetRowOrDefault(questId)?.Name.ExtractText() ?? questId.ToString();

    private const string TradeJobsOnly = "交易职业任务只支持制作职业和采矿工、园艺工（捕鱼人请手动做）。";

    private static bool IsTradeJob(uint job) => JobNames.IsCrafter(job) || job is 16 or 17;

    /// <summary>Read-only: the job's trade quests that are not done, what opens next, what it needs and what is missing.</summary>
    public async Task<string> DescribeTradeQuestsAsync(uint job, CancellationToken cancellationToken)
    {
        if (!IsTradeJob(job))
            return TradeJobsOnly;
        var state = await ReadTradeStateAsync(job, cancellationToken).ConfigureAwait(false);
        var left = state.Quests.Where(q => !state.Completed.Contains(q.QuestId)).ToList();
        var head = $"{JobNames.Name(job)} {state.Level} 级，交易职业任务已完成 {state.Quests.Count - left.Count}/{state.Quests.Count}";
        if (left.Count == 0)
            return head + "；都已经做完了，没有要做的。";
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var upcoming = QuestItemPreparation.Upcoming(Book, job, state.Level, state.Completed, new HashSet<uint>());
        var lines = new List<string> { head };
        if (upcoming.Count == 0)
            lines.Add("现在没有能接的：" + string.Join("；", left.Take(4).Select(q => $"「{q.Name}」{BlockedText(q, state)}")));
        foreach (var (quest, index) in upcoming.Take(12).Select(static (q, i) => (q, i)))
            lines.Add($"{index + 1}. {await DescribeTradeQuestAsync(quest, job, catalogs, cancellationToken).ConfigureAwait(false)}");
        lines.AddRange(await DescribeCrystariumAsync(job, cancellationToken).ConfigureAwait(false));
        return string.Join("\n", lines);
    }

    private async Task<string> DescribeTradeQuestAsync(ClassQuest quest, uint job, ProgressionCatalogs catalogs, CancellationToken cancellationToken)
    {
        var path = await QuestPathAsync(quest.QuestId).ConfigureAwait(false);
        var accepted = await Journal.IsQuestAcceptedAsync(quest.QuestId, cancellationToken).ConfigureAwait(false);
        var steps = (path?.Sequences ?? []).SelectMany(static s => s.Steps).ToArray();
        var items = (await MissingMakeableAsync(quest, job, catalogs, cancellationToken).ConfigureAwait(false))
            .Select(n => $"还要做 {ItemName(n.ItemId)}×{n.Count}{NeedText(n)}").ToList();
        items.AddRange(steps.Where(s => s is { Type: QuestStepType.Craft, ItemId: not null } && !CanMakeNow(s.ItemId!.Value, job, catalogs))
            .Select(s => $"接了之后做 {ItemName(s.ItemId!.Value)}×{s.ItemCount ?? 1}（材料由任务给）"));
        items.AddRange(steps.SelectMany(static s => s.ItemsToGather)
            .Select(g => $"接了之后采 {ItemName(g.ItemId)}×{g.ItemCount}{(g.Collectability is > 0 ? $"（收藏价值 ≥{g.Collectability}）" : string.Empty)}"));
        return $"{quest.Level} 级「{quest.Name}」{quest.QuestId - 0x10000}{(accepted ? "（已接）" : string.Empty)} "
               + (path is null ? "没有路径" : $"{steps.Length} 步")
               + (items.Count > 0 ? "，" + string.Join("，", items) : "，不用准备物品")
               + (await WhyTradeQuestNotOfferedAsync(quest.QuestId, cancellationToken).ConfigureAwait(false) is { } closed ? $"（{closed}）" : string.Empty);
    }

    private string BlockedText(ClassQuest quest, TradeState state)
    {
        if (quest.Level > state.Level)
            return $"要 {quest.Level} 级";
        var missing = quest.PreviousQuestIds.Where(id => !state.Completed.Contains(id)).Select(QuestNameOf).ToList();
        return missing.Count > 0 ? $"前置没完成：{string.Join("、", missing)}" : "现在可以接";
    }

    /// <summary>Does the job's trade quests that are open now, in order, at most <paramref name="maxQuests"/>.</summary>
    public async Task<string> RunTradeQuestsAsync(uint job, int maxQuests, CancellationToken cancellationToken)
    {
        if (!IsTradeJob(job))
            throw new ProgressionException(TradeJobsOnly);
        if (await _cosmic.InCosmicTerritoryAsync(cancellationToken).ConfigureAwait(false))
            throw new ProgressionException("现在在宇宙探索星球上，先离开星球再做交易职业任务。");
        // Deliveries made by hand or on another character since.
        _crystariumSeen.Clear();
        var done = new List<string>();
        var skipped = new HashSet<uint>();
        var prepared = new HashSet<uint>();
        while (done.Count < maxQuests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = await ReadTradeStateAsync(job, cancellationToken).ConfigureAwait(false);
            if (state.Level <= 0)
                throw new ProgressionException($"{JobNames.Name(job)}还没有解锁。");
            var upcoming = QuestItemPreparation.Upcoming(Book, job, state.Level, state.Completed, skipped);
            if (upcoming.Count == 0)
            {
                if (done.Count > 0 || skipped.Count > 0)
                    break;
                return await DescribeTradeQuestsAsync(job, cancellationToken).ConfigureAwait(false);
            }

            // A short run prepares only what it will use.
            prepared.UnionWith(upcoming.Skip(maxQuests - done.Count).Select(static q => q.QuestId));
            await PrepareTradeQuestsAsync(job, state.Level, state.Completed, skipped, prepared, cancellationToken).ConfigureAwait(false);
            var quest = upcoming[0];
            if (await WhyTradeQuestNotOfferedAsync(quest.QuestId, cancellationToken).ConfigureAwait(false) is not null
                && await DeliverUntilOfferedAsync((ushort)(quest.QuestId - QuestRowOffset), job, cancellationToken).ConfigureAwait(false) is { } closed)
            {
                Report($"「{quest.Name}」现在接不到：{closed}");
                skipped.Add(quest.QuestId);
                continue;
            }

            Report($"{JobNames.Name(job)}：做交易职业任务「{quest.Name}」（{quest.Level} 级）");
            if (await DoClassQuestAsync(quest, job, state.Level, cancellationToken).ConfigureAwait(false))
                done.Add(quest.Name);
            else
                skipped.Add(quest.QuestId);
        }

        var summary = $"{JobNames.Name(job)}交易职业任务：完成 {done.Count} 个"
                      + (done.Count > 0 ? $"（{string.Join("、", done)}）" : string.Empty)
                      + (skipped.Count > 0 ? $"；没做成 {string.Join("、", skipped.Select(id => $"「{QuestNameOf(id)}」"))}，原因见上面的记录" : string.Empty);
        Report(summary);
        return summary;
    }
}
