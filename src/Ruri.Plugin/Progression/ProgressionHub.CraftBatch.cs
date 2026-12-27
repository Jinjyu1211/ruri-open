using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Dailies;
using Ruri.Core.Models;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>
/// Several crafts of a daily run in one order: one purchase round (the planner groups it by world),
/// one trip to the crafting place, crafts grouped by job. Whatever it leaves unmade is done by the
/// caller one item at a time, as before. (2026-11-23: one order per job cost a purchase round over
/// 2–4 worlds and an estate teleport each, about 45 s on top of the craft itself.)
/// </summary>
internal sealed partial class ProgressionHub
{
    /// <summary>
    /// Set by the plugin: which materials of HQ orders are proven to be fine as NQ (item id of the
    /// order → material id → HQ). Uses the live stats for the current job, cautious ones for others.
    /// </summary>
    public Func<string, CancellationToken, Task<IReadOnlyDictionary<uint, IReadOnlyDictionary<uint, bool>>>>? PlanMaterialQualities { get; set; }

    /// <summary>Set by the plugin: turn-in tiers of a collectable recipe (empty = none known).</summary>
    public Func<uint, IReadOnlyList<int>>? CollectableTiers { get; set; }

    /// <summary>
    /// Without tiers the solver has no quality target and the copies come out worthless (2026-11-23),
    /// so nothing is bought or made then.
    /// </summary>
    private bool HasCollectableTiers(uint recipeId) => CollectableTiers?.Invoke(recipeId) is { Count: > 0 };

    private ILookup<uint, CraftingLogEntry>? _recipesByProduct;

    private ILookup<uint, CraftingLogEntry> RecipesByProduct(ProgressionCatalogs catalogs)
        => _recipesByProduct ??= catalogs.CraftingLog.ToLookup(static entry => entry.ItemId);

    private HashSet<uint> NewMaterials(uint itemId, uint recipeId, ProgressionCatalogs catalogs, IReadOnlySet<uint> inBag)
    {
        var recipes = RecipesByProduct(catalogs);
        var recipe = recipes[itemId].FirstOrDefault(e => e.RecipeId == recipeId) ?? recipes[itemId].FirstOrDefault();
        return CraftBatching.NewMaterials(recipe?.Ingredients ?? [], id => recipes[id].FirstOrDefault()?.Ingredients, inBag);
    }

    /// <summary>Items with a plain stack in the bag: buying more of them takes no new slot.</summary>
    private async Task<HashSet<uint>> PlainStacksAsync(CancellationToken cancellationToken)
        => (await _game.ReadBagAsync(cancellationToken).ConfigureAwait(false))
            .Where(static s => !s.Hq && !s.Collectable).Select(static s => s.ItemId).ToHashSet();

    /// <summary>Material stacks a recipe still has to bring into the bag.</summary>
    private async Task<int> NewMaterialCountAsync(uint itemId, uint recipeId, ProgressionCatalogs catalogs, CancellationToken cancellationToken)
        => NewMaterials(itemId, recipeId, catalogs, await PlainStacksAsync(cancellationToken).ConfigureAwait(false)).Count;

    private CraftNeed? CraftNeedFor(uint itemId, uint jobId, int quantity, bool hq, ProgressionCatalogs catalogs)
    {
        var recipe = RecipesByProduct(catalogs)[itemId].OrderByDescending(entry => entry.ClassJobId == jobId).FirstOrDefault();
        return recipe is null ? null : new CraftNeed(itemId, recipe.RecipeId, recipe.ClassJobId, quantity, hq, false)
        {
            Stacks = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(itemId)?.EquipSlotCategory.RowId is null or 0,
        };
    }

    /// <summary>
    /// Makes as much of the needs as it can in combined orders; returns how many of each were made.
    /// Fewer than two needs: nothing is done (the caller's own single order is the same).
    /// </summary>
    private async Task<IReadOnlyDictionary<CraftNeed, int>> CraftTogetherAsync(
        IReadOnlyList<CraftNeed> needs, ProgressionCatalogs catalogs, string purpose, CancellationToken cancellationToken, int maxOrders = int.MaxValue)
    {
        var made = new Dictionary<CraftNeed, int>();
        // The same item twice cannot be told apart in the bag: leave those to the single orders.
        var waiting = needs.Where(static n => n.Quantity > 0).GroupBy(static n => n.ItemId).Where(static g => g.Count() == 1)
            .Select(static g => g.Single()).OrderBy(static n => n.JobId).ToList();
        for (var done = 0; done < maxOrders && waiting.Count >= 2;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var inBag = await PlainStacksAsync(cancellationToken).ConfigureAwait(false);
            var free = await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false);
            var materials = waiting.ToDictionary(static n => n, n => NewMaterials(n.ItemId, n.RecipeId, catalogs, inBag));
            var batch = CraftBatching.NextBatch(waiting, n => materials[n], free);
            waiting.RemoveAll(batch.Contains);
            if (batch.Count < 2)
            {
                _log.Information($"[CraftBatch] {purpose}: {string.Join("、", batch.Select(n => $"{ItemName(n.ItemId)} 新材料 {materials[n].Count} 种"))} 单独做，背包空位 {free}。");
                continue;
            }

            done++;
            if (!await CraftBatchAsync(batch, made, purpose, cancellationToken).ConfigureAwait(false))
                break;
        }

        return made;
    }

    /// <summary>One combined order with its retries; false when the player cannot craft at all right now.</summary>
    private async Task<bool> CraftBatchAsync(
        IReadOnlyList<CraftNeed> batch, Dictionary<CraftNeed, int> made, string purpose, CancellationToken cancellationToken)
    {
        if (await ReadMadeBaselineAsync(cancellationToken).ConfigureAwait(false) is not { } before)
            return false;
        Dictionary<uint, IReadOnlyDictionary<uint, bool>> qualities;
        try
        {
            await SwitchJobAsync(batch[0].JobId, cancellationToken).ConfigureAwait(false);
            qualities = await PlanBatchQualitiesAsync(batch, cancellationToken).ConfigureAwait(false);
            await SwitchJobAsync(batch[0].JobId, cancellationToken).ConfigureAwait(false);
        }
        catch (ProgressionException ex)
        {
            Report($"{purpose}：{ex.Message}");
            return false;
        }

        var sources = new Dictionary<uint, MaterialSourceType>();
        var open = batch.ToList();
        var purchaseRetried = false;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var todo = open.Where(n => made.GetValueOrDefault(n) < n.Quantity)
                .Select(n => (Need: n, Left: n.Quantity - made.GetValueOrDefault(n))).ToArray();
            if (todo.Length < 2)
                return true;
            Report($"{purpose}：{todo.Length} 种一起买材料、一起做（{string.Join("、", todo.Take(8).Select(t => $"{ItemName(t.Need.ItemId)}×{t.Left}"))}）");
            await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
            var orders = todo.Select(t => BatchOrder(t.Need, t.Left, sources, qualities)).ToArray();
            var result = await _runOrders(JsonSerializer.Serialize(orders, OrderJson), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Success)
            {
                // The pipeline confirmed every product in the bag.
                foreach (var (need, _) in todo)
                    made[need] = need.Quantity;
                return true;
            }

            _log.Warning($"[CraftBatch] {purpose}: {todo.Length} items stopped: {result.Detail}");
            if (await ReadMadeBaselineAsync(cancellationToken).ConfigureAwait(false) is not { } after)
                return false;
            foreach (var (need, _) in todo)
            {
                var count = Math.Clamp(MadeCount(need, after) - MadeCount(need, before), 0, need.Quantity);
                made[need] = Math.Max(count, made.GetValueOrDefault(need));
            }

            if (result.Detail?.Contains("安全检查未通过", StringComparison.Ordinal) == true)
                return false;
            if (MarketShortage.ShortItem(result.Detail) is { } shortItem)
            {
                if (!sources.TryAdd(shortItem, ShortageSource(shortItem)))
                    return true;
                Report($"{purpose}：市场上 {ItemName(shortItem)} 不够，改为自己{(sources[shortItem] == MaterialSourceType.Craft ? "制作" : "采集")}");
                continue;
            }

            if (CraftBatching.IsPurchaseTrouble(result.Detail))
            {
                // What was bought is in the bag: only the rest is bought again, once.
                if (purchaseRetried)
                    return true;
                purchaseRetried = true;
                continue;
            }

            // Crafts run in job order, so the first unfinished one is the one that failed: it gets its
            // own order later, the others go on together.
            if (open.FirstOrDefault(n => made.GetValueOrDefault(n) < n.Quantity) is { } failedNeed)
                open.Remove(failedNeed);
        }

        return true;
    }

    private Dictionary<string, object?> BatchOrder(
        CraftNeed need, int quantity, Dictionary<uint, MaterialSourceType> sources,
        Dictionary<uint, IReadOnlyDictionary<uint, bool>> qualities)
    {
        var order = BuildOrder(need.ItemId, need.RecipeId, need.JobId, quantity, need.Hq, need.Collectable);
        if (sources.Count > 0)
            order["MaterialSources"] = sources.ToDictionary(static pair => pair.Key, static pair => pair.Value);
        if (need.Hq && qualities.TryGetValue(need.ItemId, out var chosen) && chosen.Count > 0)
            order["MaterialQualities"] = chosen.ToDictionary(static pair => pair.Key, static pair => pair.Value);
        return order;
    }

    private MaterialSourceType ShortageSource(uint itemId)
        => Catalogs.CraftingLog.Any(recipe => recipe.ItemId == itemId) ? MaterialSourceType.Craft : MaterialSourceType.Gather;

    /// <summary>
    /// Which materials may be NQ. A job whose recorded stats are too cautious to prove it is switched
    /// to for a moment (about 2 s) and asked again with its real stats: HQ materials cost far more.
    /// </summary>
    private async Task<Dictionary<uint, IReadOnlyDictionary<uint, bool>>> PlanBatchQualitiesAsync(
        IReadOnlyList<CraftNeed> batch, CancellationToken cancellationToken)
    {
        var result = new Dictionary<uint, IReadOnlyDictionary<uint, bool>>();
        if (PlanMaterialQualities is not { } plan)
            return result;
        foreach (var group in batch.Where(static n => n.Hq).GroupBy(static n => n.JobId))
        {
            var json = JsonSerializer.Serialize(
                group.Select(n => BuildOrder(n.ItemId, n.RecipeId, n.JobId, n.Quantity, n.Hq, n.Collectable)).ToArray(), OrderJson);
            var chosen = await plan(json, cancellationToken).ConfigureAwait(false);
            if (group.Any(n => NeedsHqMaterials(n, chosen)) && await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false) != group.Key)
            {
                await SwitchJobAsync(group.Key, cancellationToken).ConfigureAwait(false);
                chosen = await plan(json, cancellationToken).ConfigureAwait(false);
            }

            foreach (var need in group)
            {
                if (chosen.TryGetValue(need.ItemId, out var materials))
                    result[need.ItemId] = materials;
            }
        }

        return result;
    }

    private bool NeedsHqMaterials(CraftNeed need, IReadOnlyDictionary<uint, IReadOnlyDictionary<uint, bool>> chosen)
    {
        if (_data.GetExcelSheet<Lumina.Excel.Sheets.Recipe>().GetRowOrDefault(need.RecipeId) is not { } recipe)
            return false;
        var materials = chosen.GetValueOrDefault(need.ItemId);
        return recipe.Ingredient.Any(i => i.RowId != 0 && i.ValueNullable?.CanBeHq == true
                                          && (materials is null || !materials.TryGetValue(i.RowId, out var hq) || hq));
    }

    private async Task<IReadOnlyList<BagStack>?> ReadMadeBaselineAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _game.ReadBagAndArmouryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            _log.Warning($"[CraftBatch] Bag not readable, items are made one by one: {ex.Message}");
            return null;
        }
    }

    private static int MadeCount(CraftNeed need, IReadOnlyList<BagStack> stacks)
        => stacks.Where(s => s.ItemId == need.ItemId && (!need.Hq || s.Hq)).Sum(static s => s.Quantity);

    /// <summary>A single craft order that makes or gathers a material itself when the market runs out of it.</summary>
    private async Task CraftWithFallbackAsync(uint itemId, uint recipeId, uint jobId, int quantity, bool hq, string purpose,
        CancellationToken cancellationToken)
    {
        var sources = new Dictionary<uint, MaterialSourceType>();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await CraftAsync(itemId, recipeId, jobId, quantity, hq, collectable: false, cancellationToken, sources).ConfigureAwait(false);
                return;
            }
            catch (ProgressionException ex)
            {
                // Purchases come before every craft, so after a shortage nothing has been made yet.
                if (attempt >= 2 || MarketShortage.ShortItem(ex.Message) is not { } shortItem || !sources.TryAdd(shortItem, ShortageSource(shortItem)))
                    throw;
                Report($"{purpose}：市场上 {ItemName(shortItem)} 不够，改为自己{(sources[shortItem] == MaterialSourceType.Craft ? "制作" : "采集")}");
            }
        }
    }
}
