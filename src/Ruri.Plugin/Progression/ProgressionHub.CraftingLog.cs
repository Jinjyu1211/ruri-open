using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Models;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>Crafting log completion: craft each missing recipe once through the order pipeline.</summary>
internal sealed partial class ProgressionHub
{
    public sealed record CraftingLogRequest(
        uint JobId,
        bool IncludeExpert,
        bool IncludeMasterBooks,
        bool Discard,
        int MinFreeSlots,
        IReadOnlyCollection<uint> KeepItems)
    {
        public int MaxItems { get; init; } = 20;
    }

    public sealed record CraftingLogPreview(int Total, int Done, CraftingLogPlan Plan)
    {
        public uint JobId { get; init; }
        public bool IncludeExpert { get; init; }
        public bool IncludeMasterBooks { get; init; }
        public int MaxItems { get; init; }
        public DateTimeOffset ReadAt { get; init; } = DateTimeOffset.UtcNow;

        public bool Matches(CraftingLogRequest request)
            => JobId == request.JobId && IncludeExpert == request.IncludeExpert
               && IncludeMasterBooks == request.IncludeMasterBooks && MaxItems == request.MaxItems;
    }

    private const int CraftingLogBatch = 10;

    private volatile CraftingLogPreview? _craftingLogPreview;
    public CraftingLogPreview? LastCraftingLogPreview => _craftingLogPreview;

    public async Task<CraftingLogPreview> PreviewCraftingLogAsync(CraftingLogRequest request, CancellationToken cancellationToken)
    {
        if (!JobNames.IsCrafter(request.JobId))
            throw new ProgressionException("制作笔记只支持八个制作职业。");
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var entries = catalogs.CraftingLog.Where(entry => entry.ClassJobId == request.JobId).ToArray();
        var done = await _game.ReadCompletedRecipesAsync(entries.Select(static entry => entry.RecipeId), cancellationToken)
            .ConfigureAwait(false);
        var books = await _game.ReadUnlockedSecretBooksAsync(
                entries.Select(static entry => entry.SecretBookId).Where(static id => id != 0).Distinct(), cancellationToken)
            .ConfigureAwait(false);
        var quests = await _game.ReadCompletedQuestsAsync(
                entries.Select(static entry => entry.RequiredQuestId).Where(static id => id != 0).Distinct(), cancellationToken)
            .ConfigureAwait(false);
        var levels = await _game.ReadJobLevelsAsync([request.JobId], cancellationToken).ConfigureAwait(false);
        var marked = entries.Select(entry => entry with
        {
            Completed = done.Contains(entry.RecipeId),
            BookUnlocked = entry.SecretBookId == 0 || books.Contains(entry.SecretBookId),
            QuestDone = entry.RequiredQuestId == 0 || quests.Contains(entry.RequiredQuestId),
        }).ToArray();
        var plan = CraftingLogPlanner.Plan(marked, request.JobId, levels.GetValueOrDefault(request.JobId), new CraftingLogOptions
        {
            IncludeExpert = request.IncludeExpert,
            IncludeMasterBooks = request.IncludeMasterBooks,
            MaxItems = request.MaxItems,
        });
        var preview = new CraftingLogPreview(entries.Length, marked.Count(static entry => entry.Completed), plan)
        {
            JobId = request.JobId,
            IncludeExpert = request.IncludeExpert,
            IncludeMasterBooks = request.IncludeMasterBooks,
            MaxItems = request.MaxItems,
        };
        _craftingLogPreview = preview;
        return preview;
    }

    /// <summary>The bag as it is when a run starts; null when it cannot be read, then the run discards nothing.</summary>
    private async Task<BagSnapshot?> ReadDiscardBaselineAsync(CancellationToken cancellationToken)
    {
        try
        {
            return new BagSnapshot(await _game.ReadBagAndArmouryAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning($"[Discard] Bag not readable at the start, nothing will be discarded: {ex.Message}");
            return null;
        }
    }

    /// <summary>Bag and gear-set items for a discard decision; null (= discard nothing) when either is not fully readable.</summary>
    private async Task<(IReadOnlyList<BagStack> Inventory, IReadOnlySet<uint> Gearsets)?> ReadDiscardStateAsync(CancellationToken cancellationToken)
    {
        try
        {
            var gearsets = await _game.ReadGearsetItemIdsAsync(cancellationToken).ConfigureAwait(false);
            if (gearsets.Count == 0)
            {
                // Runs switch jobs through gear sets, so an empty list means it was not read.
                _log.Warning("[Discard] Gear sets read empty, nothing discarded.");
                return null;
            }

            return (await _game.ReadBagAndArmouryAsync(cancellationToken).ConfigureAwait(false), gearsets);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning($"[Discard] Bag or gear sets not readable, nothing discarded: {ex.Message}");
            return null;
        }
    }

    public async Task<string> RunCraftingLogAsync(CraftingLogRequest request, CancellationToken cancellationToken)
    {
        await SwitchJobAsync(request.JobId, cancellationToken).ConfigureAwait(false);
        var preview = await PreviewCraftingLogAsync(request, cancellationToken).ConfigureAwait(false);
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var name = JobNames.Name(request.JobId);
        if (preview.Plan.Count == 0)
        {
            var text = $"{name}制作笔记没有可补的配方（已完成 {preview.Done}/{preview.Total}，跳过 {preview.Plan.Skipped.Count} 个）。";
            Report(text);
            return text;
        }

        // What this run brings in (log products in the bag or armoury, leftover bought
        // materials) is thrown away once later recipes no longer need it; anything owned before
        // the run, taken from a retainer, gear-set pieces and the keep list stay.
        var before = request.Discard ? await ReadDiscardBaselineAsync(cancellationToken).ConfigureAwait(false) : null;
        var recipesByItem = catalogs.CraftingLog.ToLookup(static entry => entry.ItemId);
        var keep = request.KeepItems.ToHashSet();
        int completed = 0, failed = 0, discarded = 0, index = 0;
        var failures = new List<string>();
        var todo = preview.Plan.Todo.ToList();
        // Failed recipes keep their materials until the run ends.
        var failedEntries = new List<CraftingLogEntry>();
        void Publish(int at, string current, bool finished = false)
            => _logRun = new LogRunProgress("craft", request.JobId, at, todo.Count, current, completed, failed, discarded, finished);
        Publish(0, "准备中");
        async Task DiscardRunItemsAsync(IEnumerable<CraftingLogEntry> remaining, string why)
        {
            if (before is null || await ReadDiscardStateAsync(cancellationToken).ConfigureAwait(false) is not { } state)
                return;
            var stacks = CraftingLogDiscardPolicy.Select(state.Inventory, before, todo, remaining, recipesByItem, state.Gearsets, keep,
                IsExcludedFromGains, Ruri.Adapters.Dalamud.ProgressionGame.IsDiscardable);
            if (stacks.Count == 0)
                return;
            Report($"{why}：丢弃本次补笔记买的剩余材料和做出的成品 {stacks.Count} 组");
            discarded += await _game.DiscardAsync(stacks, cancellationToken).ConfigureAwait(false);
        }

        // Batches of recipes in one order: one purchase round per batch instead of one per
        // recipe. Whatever a batch leaves incomplete is retried on its own once.
        for (var start = 0; start < todo.Count; start += CraftingLogBatch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false) < request.MinFreeSlots)
                await DiscardRunItemsAsync(todo.Skip(start).Concat(failedEntries), "背包空格不够").ConfigureAwait(false);
            var batch = todo.Skip(start).Take(CraftingLogBatch).ToList();
            index += batch.Count;
            Publish(start + 1, batch.Count == 1 ? batch[0].Name : $"{batch[0].Name} 等 {batch.Count} 个（一起买材料）");
            Report($"制作笔记 {index}/{todo.Count}：这批 {batch.Count} 个（{batch[0].Name} 等，{batch[0].Level}–{batch[^1].Level} 级）");
            var (ok, detail) = await CraftManyAsync(batch.Select(static e => (e.ItemId, e.RecipeId, e.Collectable)).ToArray(), request.JobId, cancellationToken)
                .ConfigureAwait(false);
            if (!ok)
            {
                _log.Warning($"[CraftingLog] Batch from {batch[0].Name} stopped: {detail}");
                // The player is busy (retainer bell, cutscene, combat...): retrying each recipe
                // would only fail the same way.
                if (detail?.Contains("安全检查未通过", StringComparison.Ordinal) == true)
                    throw new ProgressionException($"角色现在不能制作：{detail}");
            }

            var done = await _game.ReadCompletedRecipesAsync(batch.Select(static e => e.RecipeId), cancellationToken).ConfigureAwait(false);
            foreach (var entry in batch)
            {
                if (done.Contains(entry.RecipeId))
                {
                    completed++;
                    continue;
                }

                Report($"制作笔记：单独再试 {entry.Name}（{entry.Level} 级）");
                Publish(start + batch.IndexOf(entry) + 1, $"单独再试 {entry.Name}");
                // The market can run dry mid-purchase (ListingsExhausted): the short material is
                // then made or gathered instead (2026-11-22, 黑铁连接板 had one listing left).
                var sources = new Dictionary<uint, MaterialSourceType>();
                string? error = null;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        await CraftAsync(entry.ItemId, entry.RecipeId, request.JobId, 1, hq: false, collectable: entry.Collectable, cancellationToken, sources)
                            .ConfigureAwait(false);
                        error = null;
                        break;
                    }
                    catch (ProgressionException ex)
                    {
                        error = ex.Message;
                        if (MarketShortage.ShortItem(ex.Message) is not { } shortItem || sources.ContainsKey(shortItem))
                            break;
                        var craftable = catalogs.CraftingLog.Any(recipe => recipe.ItemId == shortItem);
                        sources[shortItem] = craftable ? MaterialSourceType.Craft : MaterialSourceType.Gather;
                        Report($"市场上 {ItemName(shortItem)} 不够：改为自己{(craftable ? "制作" : "采集")}后再做 {entry.Name}");
                    }
                }

                if (error is not null)
                {
                    failed++;
                    failedEntries.Add(entry);
                    failures.Add($"{entry.Name}：{error}");
                    _log.Warning($"[CraftingLog] {entry.Name} ({entry.RecipeId}) failed: {error}");
                    continue;
                }

                if ((await _game.ReadCompletedRecipesAsync([entry.RecipeId], cancellationToken).ConfigureAwait(false)).Count > 0)
                {
                    completed++;
                }
                else
                {
                    failed++;
                    failedEntries.Add(entry);
                    failures.Add($"{entry.Name}：做完了但笔记没有记为完成");
                }
            }

            _craftingLogPreview = preview with { Done = preview.Done + completed, ReadAt = DateTimeOffset.UtcNow };
            Publish(Math.Min(todo.Count, start + batch.Count), "这批做完");

            // Products of this batch and its leftovers, except what later batches and failed recipes still use.
            await DiscardRunItemsAsync(todo.Skip(start + batch.Count).Concat(failedEntries), "这批做完").ConfigureAwait(false);
        }

        await DiscardRunItemsAsync([], "补笔记结束").ConfigureAwait(false);
        Publish(todo.Count, "完成", finished: true);
        var summary = $"{name}制作笔记：新完成 {completed} 个，失败 {failed} 个，丢弃 {discarded} 组。";
        if (failures.Count > 0)
            summary += "\n" + string.Join("\n", failures.Take(5));
        Report(summary.Split('\n')[0]);
        return summary;
    }

    /// <summary>
    /// Leftovers of earlier crafting log runs (before the run ledger existed): log products of
    /// already-completed recipes of the given crafting jobs up to <paramref name="maxLevel"/>,
    /// plus their materials when <paramref name="includeMaterials"/>. Gear-set pieces, equipped
    /// gear, HQ/collectable stacks of materials and the keep list stay. Dry run only lists.
    /// </summary>
    public async Task<string> CleanCraftingLogLeftoversAsync(
        IReadOnlyCollection<uint> jobIds, int maxLevel, bool includeMaterials, bool dryRun,
        IReadOnlyCollection<uint> keepItems, CancellationToken cancellationToken)
    {
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var recipes = catalogs.CraftingLog.Where(entry => jobIds.Contains(entry.ClassJobId) && entry.Level <= maxLevel).ToArray();
        var done = await _game.ReadCompletedRecipesAsync(recipes.Select(static e => e.RecipeId), cancellationToken).ConfigureAwait(false);
        var completed = recipes.Where(e => done.Contains(e.RecipeId)).ToArray();
        var products = completed.Select(static e => e.ItemId).ToHashSet();
        var materials = includeMaterials
            ? completed.SelectMany(static e => e.Ingredients).Where(id => id > 19 && !products.Contains(id)).ToHashSet()
            : [];
        if (await ReadDiscardStateAsync(cancellationToken).ConfigureAwait(false) is not { } state)
            return "背包或套装还没读全，没有清理。";
        var keep = keepItems.ToHashSet();
        var stacks = state.Inventory.Where(stack => Ruri.Adapters.Dalamud.ProgressionGame.IsDiscardable(stack)
                                              && !state.Gearsets.Contains(stack.ItemId) && !keep.Contains(stack.ItemId)
                                              && (products.Contains(stack.ItemId)
                                                  || (materials.Contains(stack.ItemId) && !stack.Hq && !stack.Collectable)))
            .ToList();
        var list = string.Join("、", stacks.GroupBy(static s => s.ItemId)
            .Select(g => $"{ItemName(g.Key)}×{g.Sum(static s => s.Quantity)}{(products.Contains(g.Key) ? "" : "(材料)")}"));
        if (dryRun || stacks.Count == 0)
            return $"可清理 {stacks.Count} 组：{list}";
        // What an item is does not show where it came from (never touch what was owned
        // before); only the run ledger may throw things away (/ruri p newbag).
        return $"只能预览：这些不一定是任务新得到的，不会丢。共 {stacks.Count} 组：{list}";
    }
}
