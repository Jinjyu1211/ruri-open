using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Catalog;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Progression;
using Ruri.Core.Quests;
using Ruri.Core.Relic;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 古武 (relic tools): 莫雯卓越工具, 天钢工具 and 辉煌工具. For each job: find the stage from the tools
/// the character owns, make / gather the collectables the stage needs (wearing the stage's tool),
/// hand them in for tokens, and run the repeatable upgrade quest with the quest engine. Every step
/// starts from what the bag holds, so a stopped run goes on where it was. The owner's gear sets are
/// never changed: the relic tool is put on for the work and the job's set comes back at the end.
/// Data from the client sheets (<see cref="RelicCatalogBuilder"/>). Pending Manual Validation.
/// </summary>
internal sealed partial class ProgressionHub
{
    private readonly Dictionary<RelicLine, RelicLineCatalog> _relicCatalogs = [];
    private RelicCatalogBuilder? _relicBuilder;
    private bool _relicToolWorn;

    /// <param name="BuyTool">Buy a job's first tool when none is owned (750 scrips / 80000 gil).</param>
    public sealed record RelicToolRequest(RelicLine Line, IReadOnlyList<uint> Jobs, bool ToTheEnd, bool BuyMaterials, bool DryRun = false, bool Unlock = true,
        bool BuyTool = false);

    /// <summary>One job's row on the 古武 page.</summary>
    /// <param name="ToolPrice">What the first tool costs when the job has none; null = it has one, or none is sold.</param>
    public sealed record RelicJobView(uint JobId, string Stage, string Next, IReadOnlyList<string> Needs, int ScripCost, bool Runnable, string? Blocker,
        string? ToolPrice = null, bool NeedsUnlock = false);

    /// <summary>Set by the plugin: puts the current job's saved gear set back on.</summary>
    public Func<CancellationToken, Task>? RestoreJobGear { get; set; }

    /// <summary>Set by the plugin: only accepts a quest with the quest engine (null result = no path).</summary>
    public Func<uint, Action<string>, CancellationToken, Task<Ruri.Quests.Engine.QuestRunResult?>>? AcceptQuestWithEngine { get; set; }

    internal async Task<RelicLineCatalog> RelicCatalogAsync(RelicLine line)
    {
        lock (_relicCatalogs)
        {
            if (_relicCatalogs.TryGetValue(line, out var cached))
                return cached;
        }

        var quests = await QuestCatalogAsync().ConfigureAwait(false);
        var built = await Task.Run(() =>
        {
            _relicBuilder ??= new RelicCatalogBuilder(_data.Excel, quests);
            return _relicBuilder.Build(line);
        }).ConfigureAwait(false);
        _log.Information($"[Relic] {line}: {built.Stages.Count} stages, {built.Chains.Count} chains.");
        lock (_relicCatalogs)
            _relicCatalogs[line] = built;
        return built;
    }

    /// <summary>Owned item ids (bag, armoury, equipped) and per-item counts (collectables excluded).</summary>
    private async Task<(HashSet<uint> Owned, Dictionary<uint, int> Counts)> ReadRelicInventoryAsync(CancellationToken cancellationToken)
    {
        var all = await _game.ReadBagAndArmouryAsync(cancellationToken).ConfigureAwait(false);
        var owned = all.Select(static s => s.ItemId).ToHashSet();
        var counts = all.Where(static s => !s.Collectable).GroupBy(static s => s.ItemId).ToDictionary(static g => g.Key, static g => g.Sum(static s => s.Quantity));
        foreach (var hq in all.Where(static s => !s.Collectable && s.Hq).GroupBy(static s => s.ItemId))
            counts[hq.Key + RelicToken.HqOffset] = hq.Sum(static s => s.Quantity);
        return (owned, counts);
    }

    public async Task<IReadOnlyList<RelicJobView>> ReadRelicToolsAsync(RelicLine line, CancellationToken cancellationToken)
    {
        var catalog = await RelicCatalogAsync(line).ConfigureAwait(false);
        var (owned, counts) = await ReadRelicInventoryAsync(cancellationToken).ConfigureAwait(false);
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var prerequisiteDone = catalog.PrerequisiteQuestId == 0
            || (await _game.ReadCompletedQuestsAsync([catalog.PrerequisiteQuestId], cancellationToken).ConfigureAwait(false)).Count > 0;
        var views = new List<RelicJobView>();
        var jobs = line == RelicLine.Resplendent ? JobNames.Crafters : JobNames.All;
        foreach (var job in jobs)
            views.Add(Describe(catalog, catalogs, job, owned, counts, prerequisiteDone));
        return views;
    }

    private RelicJobView Describe(RelicLineCatalog catalog, ProgressionCatalogs catalogs, uint job, HashSet<uint> owned, Dictionary<uint, int> counts, bool prerequisiteDone)
    {
        var unlock = prerequisiteDone ? null : $"要先做前置任务「{QuestName(catalog.PrerequisiteQuestId)}」";
        if (catalog.Line == RelicLine.Resplendent)
        {
            var chain = catalog.Chains.FirstOrDefault(c => c.JobId == job);
            if (chain is null)
                return new RelicJobView(job, "—", "—", [], 0, false, "没有这个职业的辉煌工具数据");
            if (owned.Contains(chain.ToolItemId))
                return new RelicJobView(job, chain.ToolName, "已完成", [], 0, false, null);
            var plan = ChainPlanFor(chain, counts);
            var needs = chain.Steps.Select((s, k) => $"{s.Source.CollectableName} ×{plan.Crafts[k]}").Append($"{ItemName(chain.FinalMaterialId)} {counts.GetValueOrDefault(chain.FinalMaterialId)}/{chain.FinalNeeded}").ToList();
            var offer = catalogs.Exchanges.Find(chain.Steps[0].MaterialId, ScripIds.PurpleCrafter);
            return new RelicJobView(job, "未完成", chain.ToolName, needs, RelicToolPlanner.ScripCost(plan.BuyFirst, offer?.UnitCost ?? 0), prerequisiteDone,
                unlock, NeedsUnlock: !prerequisiteDone);
        }

        var stages = catalog.StagesFor(job);
        var progress = RelicToolPlanner.Progress(job, stages, owned.Contains, id => counts.GetValueOrDefault(id));
        if (progress.Finished)
            return new RelicJobView(job, stages[^1].ToToolName, "已完成", [], 0, false, null);
        if (progress.Next is not { } next)
            return new RelicJobView(job, "—", "—", [], 0, false, "没有这个职业的数据");
        var lines = new List<string>();
        var scrips = 0;
        foreach (var token in next.Tokens)
        {
            var have = progress.TokensHeld.GetValueOrDefault(token.CountKey);
            var crafts = RelicToolPlanner.CollectablesNeeded(token, have);
            lines.Add(token switch
            {
                { Source: { ShopId: not 0 } src } => $"{token.Name} {have}/{token.Needed}（{src.CollectableName} ×{crafts}，≥{src.TopThreshold}）",
                { Exchange: { } swap } => $"{token.Name} {have}/{token.Needed}（{swap.RawName} {counts.GetValueOrDefault(swap.RawItemId)}/{Math.Max(0, token.Needed - have) * swap.PerToken}）",
                _ => $"{token.Name} {have}/{token.Needed}",
            });
            if (token.Source is { RecipeId: not 0 } recipeSource && ScripMaterialFor(recipeSource.RecipeId, catalogs) is { } material)
            {
                var missing = Math.Max(0, crafts * material.PerCraft - counts.GetValueOrDefault(material.ItemId));
                scrips += RelicToolPlanner.ScripCost(missing, material.Offer.UnitCost);
            }
        }

        var first = progress.HasNoTool && next.Step == stages[0].Step;
        var price = first ? FirstToolPrice(catalog.Line, next.FromTool, job, catalogs) : null;
        var automatic = RelicStageBlocker(next);
        var blocker = unlock
            ?? (progress.HasNoTool ? $"背包和兵装库里没有 {next.FromToolName}" : automatic);
        return new RelicJobView(job, first ? "未开始" : next.FromToolName, next.ToToolName, lines, scrips, blocker is null, blocker,
            prerequisiteDone && automatic is null ? price : null, !prerequisiteDone);
    }

    private string QuestName(uint questId)
        => _data.GetExcelSheet<Lumina.Excel.Sheets.Quest>().GetRowOrDefault(questId)?.Name.ExtractText().Trim() is { Length: > 0 } name
            ? QuestMenuText.Normalize(name)
            : questId.ToString();

    private static string? FirstToolPrice(RelicLine line, uint tool, uint job, ProgressionCatalogs catalogs)
        => line switch
        {
            RelicLine.Splendorous => FirstToolOffer(tool, job, catalogs) is { } offer ? $"{offer.UnitCost} {offer.CostName}" : null,
            // 德尼斯 (GilShop 263022).
            RelicLine.Skysteel => $"{SkysteelToolGil} 金币",
            _ => null,
        };

    private const int SkysteelToolGil = 80000;

    private static ExchangeOffer? FirstToolOffer(uint tool, uint job, ProgressionCatalogs catalogs)
        => catalogs.Exchanges.Find(tool, JobNames.IsCrafter(job) ? ScripIds.PurpleCrafter : ScripIds.PurpleGatherer);

    /// <summary>Why ruri cannot get everything a stage needs by itself; null = it can.</summary>
    internal static string? RelicStageBlocker(RelicJobStage stage)
    {
        var crafter = JobNames.IsCrafter(stage.JobId);
        foreach (var token in stage.Tokens)
        {
            var blocker = token switch
            {
                { Needed: <= 0 } => $"不知道要多少个 {token.Name}",
                { Source: { ShopId: not 0 } source } => crafter && source.RecipeId == 0 ? $"没有 {source.CollectableName} 的配方" : null,
                { Source: { RecipeId: not 0 } } => crafter ? null : $"{token.Name} 要制作职业做",
                { Exchange: { RawFromDiadem: true } swap } => $"{swap.RawName} 要在云冠群岛采（{swap.PerToken} 个换 1 个），请自己准备 {token.Name}",
                { Exchange: not null } => crafter ? $"{token.Name} 的材料要采集职业采" : null,
                // Hidden crystals and sands, plain tokens of 天钢's first steps.
                { Source: null } => crafter ? $"{token.Name} 没有来源" : null,
                _ => $"{token.Name} 不能自动获取",
            };
            if (blocker is not null)
                return blocker;
        }

        return null;
    }

    /// <summary>Stages ruri runs by itself (everything else is shown with what it needs).</summary>
    internal static bool RelicStageRunnable(RelicJobStage stage) => RelicStageBlocker(stage) is null;

    /// <summary>The ingredient of a recipe sold for crafter scrips (卓越商会特选… / 改良用…原木), with its offer.</summary>
    private (uint ItemId, int PerCraft, ExchangeOffer Offer)? ScripMaterialFor(uint recipeId, ProgressionCatalogs catalogs)
    {
        foreach (var (id, per) in RecipeIngredients(recipeId))
        {
            if ((catalogs.Exchanges.Find(id, ScripIds.PurpleCrafter) ?? catalogs.Exchanges.Find(id, ScripIds.OrangeCrafter)) is { } offer)
                return (id, per, offer);
        }

        return null;
    }

    private IReadOnlyList<(uint ItemId, int PerCraft)> RecipeIngredients(uint recipeId)
    {
        if (_data.GetExcelSheet<Lumina.Excel.Sheets.Recipe>().GetRowOrDefault(recipeId) is not { } recipe)
            return [];
        var result = new List<(uint, int)>();
        for (var i = 0; i < recipe.Ingredient.Count; i++)
        {
            if (recipe.Ingredient[i].RowId != 0 && recipe.AmountIngredient[i] > 0)
                result.Add((recipe.Ingredient[i].RowId, recipe.AmountIngredient[i]));
        }

        return result;
    }

    private static (int[] Crafts, int BuyFirst) ChainPlanFor(RelicChain chain, IReadOnlyDictionary<uint, int> counts)
    {
        var held = chain.Steps.Select(s => counts.GetValueOrDefault(s.MaterialId)).Append(counts.GetValueOrDefault(chain.FinalMaterialId)).ToArray();
        return RelicToolPlanner.ChainPlan(chain.FinalNeeded, held, chain.Steps.Select(static s => s.PerCraft).ToArray(),
            chain.Steps.Select(static s => s.Source.TopReward).ToArray());
    }

    // ------------------------------------------------------------------ run

    public async Task<string> RunRelicToolsAsync(RelicToolRequest request, CancellationToken cancellationToken)
    {
        if (request.DryRun)
            return await PreviewRelicToolsAsync(request, cancellationToken).ConfigureAwait(false);
        var catalog = await RelicCatalogAsync(request.Line).ConfigureAwait(false);
        var done = new List<string>();
        try
        {
            foreach (var job in request.Jobs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = request.Line == RelicLine.Resplendent
                    ? await RunResplendentAsync(catalog, job, request, cancellationToken).ConfigureAwait(false)
                    : await RunQuestLineAsync(catalog, job, request, cancellationToken).ConfigureAwait(false);
                done.Add($"{JobNames.Name(job)}：{result}");
            }
        }
        finally
        {
            await RestoreRelicGearAsync().ConfigureAwait(false);
        }

        var summary = $"{RelicToolPlanner.LineName(request.Line)}：" + string.Join("；", done);
        Report(summary);
        return summary;
    }

    /// <summary>Only the prerequisite chain of a line (and the first tool box on the current job).</summary>
    public async Task<string> UnlockRelicAsync(RelicLine line, CancellationToken cancellationToken)
    {
        var catalog = await RelicCatalogAsync(line).ConfigureAwait(false);
        return await RunQuestChainAsync(catalog.PrerequisiteQuestId, $"{RelicToolPlanner.LineName(line)}前置", includeTarget: true, cancellationToken)
                   .ConfigureAwait(false) ?? $"{RelicToolPlanner.LineName(line)}的前置任务都做完了";
    }

    private async Task<string> RunQuestLineAsync(RelicLineCatalog catalog, uint job, RelicToolRequest request, CancellationToken cancellationToken)
    {
        var upgraded = 0;
        for (var guard = 0; guard < 8; guard++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var catalogs = await _catalogTask.ConfigureAwait(false);
            var (owned, counts) = await ReadRelicInventoryAsync(cancellationToken).ConfigureAwait(false);
            var stages = catalog.StagesFor(job);
            var progress = RelicToolPlanner.Progress(job, stages, owned.Contains, id => counts.GetValueOrDefault(id));
            if (progress.Finished)
                return upgraded > 0 ? $"升了 {upgraded} 阶，已满" : "已经满阶";
            if (progress.Next is not { } next)
                return "没有数据";
            string Stopped(string why) => upgraded > 0 ? $"升了 {upgraded} 阶，{why}" : why;
            if (RelicStageBlocker(next) is { } manual)
                return Stopped(manual);

            // Prerequisite quest chain first, through the quest engine.
            if (request.Unlock && await RunQuestChainAsync(catalog.PrerequisiteQuestId, $"{RelicToolPlanner.LineName(catalog.Line)}前置", includeTarget: true,
                    cancellationToken).ConfigureAwait(false) is { } locked)
                return Stopped(locked);
            if (progress.HasNoTool)
            {
                if (await GetFirstToolAsync(catalog, next, job, request.BuyTool, catalogs, cancellationToken).ConfigureAwait(false) is { } noTool)
                    return Stopped(noTool);
                continue;
            }

            // One-time quests the stage needs (新时代新商品, 来者不善…) before its collectables and quest.
            // 改良天钢工具 wants to see the tool in hand.
            if (request.Unlock && next.QuestId != 0)
            {
                var plan = await PlanQuestChainAsync(next.QuestId, includeTarget: false, cancellationToken).ConfigureAwait(false);
                if (plan.Quests.Count > 0 || plan.Blocker is not null)
                {
                    await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
                    await WearToolAsync(job, next.FromTool, cancellationToken).ConfigureAwait(false);
                    if (await UnlockRelicStageAsync(next, cancellationToken).ConfigureAwait(false) is { } stageLocked)
                        return Stopped(stageLocked);
                }
            }

            Report($"{JobNames.Name(job)}：{next.FromToolName} → {next.ToToolName}");
            foreach (var token in next.Tokens)
                await GetTokenAsync(next, token, request.BuyMaterials, cancellationToken).ConfigureAwait(false);
            await FinishStageAsync(next, cancellationToken).ConfigureAwait(false);
            upgraded++;
            Report($"{JobNames.Name(job)} 换到了 {next.ToToolName}");
            if (!request.ToTheEnd)
                return $"升到 {next.ToToolName}";
        }

        return $"升了 {upgraded} 阶";
    }

    /// <summary>The job's first tool: from the quest's tool box, or bought when asked to. Null when it is there.</summary>
    private async Task<string?> GetFirstToolAsync(
        RelicLineCatalog catalog, RelicJobStage stage, uint job, bool buy, ProgressionCatalogs catalogs, CancellationToken cancellationToken)
    {
        var quests = await QuestCatalogAsync().ConfigureAwait(false);
        foreach (var box in quests.RewardItems(catalog.PrerequisiteQuestId))
        {
            if (await BagCountAsync(box, cancellationToken).ConfigureAwait(false) <= 0)
                continue;
            await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
            Report($"打开 {ItemName(box)}（{JobNames.Name(job)}）");
            // Refused is not final: seen live, the box opened although the game answered no.
            _ = await _game.UseItemAsync(box, cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < 20; i++)
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                if ((await ReadRelicInventoryAsync(cancellationToken).ConfigureAwait(false)).Owned.Contains(stage.FromTool))
                    return null;
                await _game.ConfirmYesnoAsync([ItemName(box), stage.FromToolName], cancellationToken).ConfigureAwait(false);
                // Refused for a moment after the job change (579, 2026-11-24): the box is still there then.
                if (i is 5 or 10 or 15 && await BagCountAsync(box, cancellationToken).ConfigureAwait(false) > 0)
                    _ = await _game.UseItemAsync(box, cancellationToken).ConfigureAwait(false);
            }

            return $"打开了 {ItemName(box)}，但没有拿到 {stage.FromToolName}（看一下背包）";
        }

        var price = FirstToolPrice(catalog.Line, stage.FromTool, job, catalogs);
        if (!buy || price is null)
            return $"背包和兵装库里没有 {stage.FromToolName}{(price is null ? string.Empty : $"（可以买一把：{price}）")}";
        Report($"买第一把 {stage.FromToolName}（{price}）");
        if (FirstToolOffer(stage.FromTool, job, catalogs) is { } offer)
        {
            await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
            if (Balance(offer.CostItemId) < offer.UnitCost)
                return $"{offer.CostName}不够：要 {offer.UnitCost}，有 {Balance(offer.CostItemId)}";
        }

        await ExchangeRelicItemAsync(stage.FromTool, 1, catalog.ShopNpc, cancellationToken).ConfigureAwait(false);
        return null;
    }

    // ------------------------------------------------------------------ tokens

    /// <summary>Makes / gathers and hands in until the bag holds the stage's count of <paramref name="token"/>.</summary>
    private async Task GetTokenAsync(RelicJobStage stage, RelicToken token, bool buyMaterials, CancellationToken cancellationToken)
    {
        var failed = false;
        for (var round = 0; round < 40; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var have = await HeldTokensAsync(token, cancellationToken).ConfigureAwait(false);
            if (have >= token.Needed)
                return;
            if (token.Exchange is { } swap)
            {
                await GetExchangedTokenAsync(stage, token, swap, have, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (token.Source is not { } source)
            {
                // Hidden gathering items (改良用的水之碎晶…): gathered as they are.
                Report($"{token.Name} {have}/{token.Needed}：采集");
                await GatherRelicItemAsync(stage, token.ItemId, token.Needed - have, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (source.ShopId == 0)
            {
                // Plain crafted token (天钢 first two steps): stackable, the rest in one order.
                await CraftRelicItemAsync(stage.JobId, stage.FromTool, source, token.Needed - have, token.Needed - have, buyMaterials, cancellationToken, token.Hq)
                    .ConfigureAwait(false);
                continue;
            }

            var (held, heldValue) = await HeldRelicCollectablesAsync(source, cancellationToken).ConfigureAwait(false);
            var wanted = RelicToolPlanner.CollectablesNeeded(token, have + heldValue);
            // Collectables do not stack, and a batch's materials lie in the bag first.
            var free = await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false);
            var batch = JobNames.IsCrafter(stage.JobId)
                ? CollectableRoutePlanner.CraftBatch(wanted, free, RecipeIngredients(source.RecipeId).Count(static i => i.ItemId > 19))
                : Math.Min(wanted, Math.Max(0, free - GatherBagReserve));
            if (wanted > 0 && batch <= 0 && held == 0)
                throw new ProgressionException($"背包只剩 {free} 格，放不下收藏品，先清一下背包。");
            if (batch > 0)
            {
                try
                {
                    if (JobNames.IsCrafter(stage.JobId))
                        await CraftRelicItemAsync(stage.JobId, stage.FromTool, source, batch, wanted, buyMaterials, cancellationToken).ConfigureAwait(false);
                    else
                        await GatherRelicCollectableAsync(stage, source, batch, cancellationToken).ConfigureAwait(false);
                }
                catch (ProgressionException ex) when (!failed && !cancellationToken.IsCancellationRequested && !IsUnsafeFailure(ex.Message))
                {
                    // What is made already is handed in; a second failure ends the run.
                    failed = true;
                    if ((await HeldRelicCollectablesAsync(source, cancellationToken).ConfigureAwait(false)).Count == 0)
                        throw;
                    Report($"{ex.Message}；先交已经做好的");
                }
            }

            if (await HandInRelicCollectablesAsync(source, cancellationToken).ConfigureAwait(false) == 0)
                throw new ProgressionException($"{source.CollectableName} 没能上交（收藏价值不够或窗口没打开，看日志）。");
        }

        throw new ProgressionException($"{token.Name} 做了 40 轮还不够，停下。");
    }

    private async Task GetExchangedTokenAsync(RelicJobStage stage, RelicToken token, RelicTokenExchange swap, int have, CancellationToken cancellationToken)
    {
        var missing = token.Needed - have;
        var raw = await TokenCountAsync(swap.RawItemId, cancellationToken).ConfigureAwait(false);
        if (swap.RawMissing(missing, raw) is var need and > 0)
        {
            if (swap.RawFromDiadem)
                throw new ProgressionException($"{swap.RawName} 要在云冠群岛采，还差 {need} 个。");
            Report($"{swap.RawName} {raw}/{missing * swap.PerToken}：采集");
            await GatherRelicItemAsync(stage, swap.RawItemId, need, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ExchangeRelicItemAsync(token.ItemId, missing, _relicBuilder?.ShopNpcFor(swap.ShopId), cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> HeldTokensAsync(RelicToken token, CancellationToken cancellationToken)
        => token.Hq
            ? await _game.ReadItemCountAsync(token.ItemId, true, cancellationToken).ConfigureAwait(false)
            : await TokenCountAsync(token.ItemId, cancellationToken).ConfigureAwait(false);

    private async Task<int> TokenCountAsync(uint itemId, CancellationToken cancellationToken)
        => await _game.ReadItemCountAsync(itemId, false, cancellationToken).ConfigureAwait(false)
           + await _game.ReadItemCountAsync(itemId, true, cancellationToken).ConfigureAwait(false);

    /// <summary>Copies that can be handed in, and the tokens they give.</summary>
    private async Task<(int Count, int Value)> HeldRelicCollectablesAsync(RelicTokenSource source, CancellationToken cancellationToken)
    {
        var total = await CollectableCountAsync(source.CollectableItemId, cancellationToken).ConfigureAwait(false);
        if (total == 0)
            return (0, 0);
        async Task<int> AtLeast(int collectability)
            => total - (await _game.ReadLowCollectablesAsync(source.CollectableItemId, collectability, cancellationToken).ConfigureAwait(false))
                .Sum(static stack => stack.Quantity);
        var count = await AtLeast(source.LowThreshold).ConfigureAwait(false);
        var value = 0;
        var counted = 0;
        foreach (var tier in source.Thresholds.Where(static t => t > 0).Distinct().OrderDescending())
        {
            var atLeast = await AtLeast(tier).ConfigureAwait(false);
            value += (atLeast - counted) * source.RewardFor(tier);
            counted = atLeast;
        }

        return (count, value);
    }

    private async Task GatherRelicItemAsync(RelicJobStage stage, uint itemId, int count, CancellationToken cancellationToken)
    {
        await SwitchJobAsync(stage.JobId, cancellationToken).ConfigureAwait(false);
        await WearToolAsync(stage.JobId, stage.FromTool, cancellationToken).ConfigureAwait(false);
        var before = await TokenCountAsync(itemId, cancellationToken).ConfigureAwait(false);
        await RunRelicGatherAsync(stage.JobId, itemId, count, 0, cancellationToken).ConfigureAwait(false);
        if (await TokenCountAsync(itemId, cancellationToken).ConfigureAwait(false) <= before)
            throw new ProgressionException($"{ItemName(itemId)} 一个也没采到。");
    }

    /// <summary>卓越丸子: the only bait for 莫雯卓越's fish, sold by 秦娜娜 for gatherer scrips.</summary>
    private const uint SplendorousBait = 38808;

    /// <summary>The fishing engine buys baits sold for gil itself; this one only scrips buy.</summary>
    private async Task EnsureSplendorousBaitAsync(RelicJobStage stage, int fish, CancellationToken cancellationToken)
    {
        if (stage.Line != RelicLine.Splendorous || stage.JobId != 18)
            return;
        // Every cast uses one, and most casts land something else.
        if (await TokenCountAsync(SplendorousBait, cancellationToken).ConfigureAwait(false) >= fish)
            return;
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var offer = catalogs.Exchanges.Find(SplendorousBait, ScripIds.PurpleGatherer)
                    ?? throw new ProgressionException($"找不到 {ItemName(SplendorousBait)} 的工票兑换。");
        await BuyRelicMaterialAsync((SplendorousBait, 1, offer), Math.Clamp(fish * 3, 30, 200), allowed: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task GatherRelicCollectableAsync(RelicJobStage stage, RelicTokenSource source, int count, CancellationToken cancellationToken)
    {
        await EnsureSplendorousBaitAsync(stage, count, cancellationToken).ConfigureAwait(false);
        await SwitchJobAsync(stage.JobId, cancellationToken).ConfigureAwait(false);
        await WearToolAsync(stage.JobId, stage.FromTool, cancellationToken).ConfigureAwait(false);
        Report($"{source.CollectableName} ×{count}（收藏价值 ≥{source.TopThreshold}）");
        await RunRelicGatherAsync(stage.JobId, source.CollectableItemId, count, source.TopThreshold, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunRelicGatherAsync(uint job, uint itemId, int count, int collectability, CancellationToken cancellationToken)
    {
        var gathering = _gathering() ?? throw new ProgressionException("采集引擎不可用。");
        // Straight to the next batch or the hand-in, never home in between.
        using var inPlace = CraftInPlace.Begin();
        var result = await gathering.ExecuteGatherAsync(new GatherExecutionRequest(itemId, count)
        {
            Collectable = collectability > 0,
            MinimumCollectability = collectability,
            GatheringKind = job == 18 ? GatheringSourceKind.Fisher : GatheringSourceKind.Land,
            ReturnWhenDone = false,
        }, cancellationToken).ConfigureAwait(false);
        if (result.Disposition != ExternalRunDisposition.Completed)
            throw new ProgressionException($"采集 {ItemName(itemId)} ×{count} 失败：{result.Detail}", result.Deferred);
    }

    /// <summary>
    /// Crafts relic collectables (or plain tokens) wearing the required tool. The scrip material is
    /// bought first (when allowed), so the plan finds it in the bag.
    /// </summary>
    /// <param name="total">Crafts still wanted in all: their scrip material is bought in one trip.</param>
    private async Task CraftRelicItemAsync(uint job, uint tool, RelicTokenSource source, int count, int total, bool buyMaterials, CancellationToken cancellationToken, bool hq = false)
    {
        var collectable = source.ShopId != 0;
        // Without tiers the solver has no target and the copies come out worthless.
        if (collectable && !HasCollectableTiers(source.RecipeId))
            throw new ProgressionException($"{source.CollectableName} 的收藏价值档位没有读到，不做。");
        if (await EnsureRecipeBookAsync(source.RecipeId, cancellationToken).ConfigureAwait(false) is { } problem)
            throw new ProgressionException($"{source.CollectableName}：{problem}。");
        var catalogs = await _catalogTask.ConfigureAwait(false);
        if (ScripMaterialFor(source.RecipeId, catalogs) is { } material)
            await BuyRelicMaterialAsync(material, Math.Max(count, total), buyMaterials, cancellationToken).ConfigureAwait(false);

        await _game.WaitIdleAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
        await WearToolAsync(job, source.ToolRequired != 0 ? source.ToolRequired : tool, cancellationToken).ConfigureAwait(false);
        Report(collectable
            ? $"制作 {source.CollectableName} ×{count}（收藏价值 ≥{source.TopThreshold}{(source.Expert ? "，专家配方" : string.Empty)}）"
            : $"制作 {source.CollectableName}{(hq ? " HQ" : string.Empty)} ×{count}");
        // The worn tool stays on; a job switch for an intermediate is undone by WearRequiredItemAsync. Collectables may
        // eat: 辉煌 third parts could not reach even the lowest tier without food and medicine (2026-11-29).
        using var asIs = CraftInPlace.BeginAsIs(consumables: collectable);
        await CraftAsync(source.CollectableItemId, source.RecipeId, job, count, hq, collectable, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Exchanges the missing scrip material of <paramref name="crafts"/> crafts; stops before anything is spent when the scrips do not suffice.</summary>
    private async Task<int> BuyRelicMaterialAsync((uint ItemId, int PerCraft, ExchangeOffer Offer) material, int crafts, bool allowed, CancellationToken cancellationToken)
    {
        var missing = crafts * material.PerCraft - await TokenCountAsync(material.ItemId, cancellationToken).ConfigureAwait(false);
        if (missing <= 0)
            return 0;
        if (!allowed)
            throw new ProgressionException($"缺 {material.Offer.ItemName} {missing} 个（关了自动用工票兑换）。");
        await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
        var balance = Balance(material.Offer.CostItemId);
        if (missing * material.Offer.UnitCost > balance)
            throw new ProgressionException($"{material.Offer.CostName}不够：{material.Offer.ItemName} 还差 {missing} 个，要 {missing * material.Offer.UnitCost}，有 {balance}。");
        Report($"兑换 {material.Offer.ItemName} ×{missing}（{missing * material.Offer.UnitCost} {material.Offer.CostName}）");
        Report(await ExchangeAsync(material.Offer, missing, cancellationToken).ConfigureAwait(false));
        return missing;
    }

    // ------------------------------------------------------------------ the tool

    /// <summary>Wears <paramref name="tool"/> as the job's main hand. The gear set is left as it is.</summary>
    private async Task WearToolAsync(uint job, uint tool, CancellationToken cancellationToken)
    {
        if (tool == 0 || await _game.IsWornAsync(tool, cancellationToken).ConfigureAwait(false))
            return;
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        _relicToolWorn = true;
        Report($"{JobNames.Name(job)} 换上 {ItemName(tool)}");
        // Not always the tool: the crafts of allied societies ask for their gloves, hats…
        var slot = ClientCrafterGearReader.ToSlot(_data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(tool)?.EquipSlotCategory.ValueNullable);
        // Right after an exchange or a teleport the game can still refuse the move (2026-11-29: 天钢手锯+1 straight
        // after the 工票 exchange): a few tries before giving up.
        var worn = false;
        for (var attempt = 0; attempt < 4 && !worn; attempt++)
        {
            if (attempt > 0)
            {
                _log.Information($"[Relic] Equipping {tool} was not confirmed; try {attempt + 1}.");
                await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
            }

            worn = await _game.EquipAsync(tool, slot, 0, cancellationToken).ConfigureAwait(false)
                   || await _game.IsWornAsync(tool, cancellationToken).ConfigureAwait(false);
        }

        if (!worn)
            throw new ProgressionException($"没能装备 {ItemName(tool)}（不在背包/兵装库里？）。");
        // The job change (a tool of another job) and the new stats take a moment.
        for (var i = 0; i < 20 && await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false) != job; i++)
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The quest and the exchanges only take the tool from the bag or the armoury chest.</summary>
    private async Task TakeOffToolAsync(uint job, uint tool, CancellationToken cancellationToken)
    {
        async Task<bool> OffAsync() => (await _game.ReadMainHandsAsync(cancellationToken).ConfigureAwait(false)).Equipped != tool;
        if (await OffAsync().ConfigureAwait(false))
            return;
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        Report($"卸下 {ItemName(tool)}（交任务和兑换要放在背包/兵装库里）");
        var (setId, _) = await _game.FindGearsetAsync(job, cancellationToken).ConfigureAwait(false);
        if (setId >= 0 && await _game.EquipGearsetAsync(setId, cancellationToken).ConfigureAwait(false))
        {
            for (var i = 0; i < 12; i++)
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                if (await OffAsync().ConfigureAwait(false))
                    return;
            }
        }

        // The set has this very tool saved, or there is none: the job's best other tool.
        var level = (await _game.ReadJobLevelsAsync([job], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(job);
        var items = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        var (_, candidates) = await _game.ReadMainHandsAsync(cancellationToken).ConfigureAwait(false);
        var other = candidates.Distinct()
            .Where(id => id != tool && items.GetRowOrDefault(id) is { } row && row.EquipSlotCategory.ValueNullable?.MainHand == 1
                         && row.LevelEquip <= level && row.ClassJobCategory.ValueNullable is { } category && Allows(category, (byte)job))
            .OrderByDescending(id => items.GetRow(id).LevelItem.RowId).FirstOrDefault();
        if (other != 0 && await _game.EquipAsync(other, GearSlot.MainHand, 0, cancellationToken).ConfigureAwait(false) && await OffAsync().ConfigureAwait(false))
            return;
        throw new ProgressionException($"没有别的{JobNames.Name(job)}主工具可以换上，{ItemName(tool)} 卸不下来。");
    }

    /// <summary>
    /// Called by the craft executor before a recipe that only works with a certain tool in hand. Null
    /// when it is worn.
    /// </summary>
    internal async Task<string?> WearRequiredItemAsync(uint job, uint itemId, CancellationToken cancellationToken)
    {
        try
        {
            await WearToolAsync(job, itemId, cancellationToken).ConfigureAwait(false);
            return await _game.IsWornAsync(itemId, cancellationToken).ConfigureAwait(false)
                ? null
                : $"没能装备 {ItemName(itemId)}，这个配方要装着它做。";
        }
        catch (ProgressionException ex)
        {
            return ex.Message;
        }
    }

    private async Task RestoreRelicGearAsync()
    {
        if (!_relicToolWorn)
            return;
        _relicToolWorn = false;
        try
        {
            if (RestoreJobGear is { } restore)
                await restore(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning($"[Relic] The job's gear set was not put back on: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ hand-in

    /// <summary>Walks to an NPC of the lines (the Firmament has no aetheryte of its own).</summary>
    private async Task GoToRelicNpcAsync(QuestNpcLocation npc, CancellationToken cancellationToken)
    {
        if (npc.TerritoryId == Ruri.Core.Firmament.FirmamentPlanner.FirmamentTerritory)
            await GoToFirmamentAsync(cancellationToken).ConfigureAwait(false);
        await GoToQuestNpcAsync(npc, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens the collectable window that pays the token on the collectable's tab and reads its rows.</summary>
    private readonly Dictionary<uint, int> _relicHandInRow = [];

    /// <summary>The recipe of a synthesis left open, as the executor named it on a mismatch.</summary>
    private uint _openRecipeHint;

    private async Task<(IReadOnlyList<string> Labels, IReadOnlyList<int> Rows)> OpenRelicHandInAsync(RelicTokenSource source, CancellationToken cancellationToken)
    {
        var npc = _relicBuilder?.ShopNpcFor(source.ShopId) ?? throw new ProgressionException("不知道收藏品交给谁。");
        var shopName = _data.GetExcelSheet<Lumina.Excel.Sheets.CollectablesShop>().GetRowOrDefault(source.ShopId)?.Name.ExtractText() ?? string.Empty;
        await GoToRelicNpcAsync(npc, cancellationToken).ConfigureAwait(false);
        await OpenCollectablesWindowAsync(npc, shopName, cancellationToken).ConfigureAwait(false);
        await Task.Delay(600, cancellationToken).ConfigureAwait(false);
        await _game.CollectablesSelectTabAsync(source.Tab, cancellationToken).ConfigureAwait(false);
        await Task.Delay(800, cancellationToken).ConfigureAwait(false);
        var labels = await _game.CollectablesListAsync(cancellationToken).ConfigureAwait(false);
        var rows = RelicHandInRows.Candidates(labels, source.CollectableName, source.TabOrder);
        _log.Information($"[Relic] {shopName} tab {source.Tab}: [{string.Join(" | ", labels)}]; {source.CollectableName} → rows {string.Join("/", rows)}.");
        return (labels, rows);
    }

    /// <summary>Hands in every copy of the source collectable that reaches the lowest tier; verified by the bag.</summary>
    private async Task<int> HandInRelicCollectablesAsync(RelicTokenSource source, CancellationToken cancellationToken)
    {
        if ((await HeldRelicCollectablesAsync(source, cancellationToken).ConfigureAwait(false)).Count == 0)
            return 0;
        // A synthesis left open (2026-11-29: a state refresh timed out mid-craft) holds the character in place: the craft
        // step takes it over first, the hand-in comes after.
        if (await _game.Trade.IsVisibleAsync("Synthesis", cancellationToken).ConfigureAwait(false))
        {
            _log.Information($"[Relic] A synthesis is open; {source.CollectableName} is handed in after it.");
            return 0;
        }

        var count = 0;
        try
        {
            var (labels, found) = await OpenRelicHandInAsync(source, cancellationToken).ConfigureAwait(false);
            if (found.Count == 0)
                throw new ProgressionException($"窗口里没有 {source.CollectableName}（前置任务没做？）：{string.Join("、", labels)}");
            // The row that worked last time first (each wrong row costs a few seconds).
            var rows = _relicHandInRow.TryGetValue(source.CollectableItemId, out var known) && found.Contains(known)
                ? found.Where(r => r != known).Prepend(known).ToList()
                : found.ToList();
            var row = 0;
            for (var guard = 0; guard < 300 && row < rows.Count; guard++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((await HeldRelicCollectablesAsync(source, cancellationToken).ConfigureAwait(false)).Count == 0)
                    break;
                var before = await CollectableCountAsync(source.CollectableItemId, cancellationToken).ConfigureAwait(false);
                await _game.CollectablesSelectItemAsync(rows[row], cancellationToken).ConfigureAwait(false);
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                await _game.CollectablesSubmitAsync(cancellationToken).ConfigureAwait(false);
                var after = before;
                for (var wait = 0; wait < 15 && after >= before; wait++)
                {
                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                    after = await CollectableCountAsync(source.CollectableItemId, cancellationToken).ConfigureAwait(false);
                }

                if (await _game.ReadYesnoTextAsync(cancellationToken).ConfigureAwait(false) is { } prompt)
                {
                    await _game.CloseAddonAsync("SelectYesno", cancellationToken).ConfigureAwait(false);
                    throw new ProgressionException($"上交 {source.CollectableName} 时出现提示，停下：{prompt.Trim()}");
                }

                if (after >= before)
                {
                    _log.Warning($"[Relic] Hand-in of {source.CollectableName} (tab {source.Tab}, row {rows[row]}) not confirmed.");
                    // A row that worked once does not stop working: the window is in another state then.
                    if (count > 0)
                        break;
                    row++;
                    continue;
                }

                count += before - after;
                _relicHandInRow[source.CollectableItemId] = rows[row];
                Report($"上交 {source.CollectableName}（{count}）");
            }
        }
        finally
        {
            await CloseRelicWindowsAsync().ConfigureAwait(false);
        }

        return count;
    }

    private async Task CloseRelicWindowsAsync()
    {
        await _game.CloseAddonAsync(ProgressionGame.CollectablesShopAddon, CancellationToken.None).ConfigureAwait(false);
        await Task.Delay(500).ConfigureAwait(false);
        await CloseQuestMenuAsync(CancellationToken.None).ConfigureAwait(false);
        // Both the menu and the greeting come back a moment later; left open they block teleports and job switches.
        if (!await _game.WaitFreeAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false))
        {
            await CloseQuestMenuAsync(CancellationToken.None).ConfigureAwait(false);
            await _game.WaitFreeAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Talks to the NPC and picks the menu entry naming the collectable window.</summary>
    private async Task OpenCollectablesWindowAsync(QuestNpcLocation npc, string shopName, CancellationToken cancellationToken)
    {
        if (await _game.IsAddonReadyAsync(ProgressionGame.CollectablesShopAddon, cancellationToken).ConfigureAwait(false))
            return;
        await TalkToAsync(npc, cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(400, cancellationToken).ConfigureAwait(false);
            if (await _game.IsAddonReadyAsync(ProgressionGame.CollectablesShopAddon, cancellationToken).ConfigureAwait(false))
                return;
            var menu = await Journal.ReadMenuAsync(cancellationToken).ConfigureAwait(false);
            if (menu.Entries.Count > 0)
            {
                var index = shopName.Length == 0 ? -1 : QuestMenuText.FindEntry(menu.Entries, shopName);
                _log.Information($"[Relic] {npc.Name} menu: {string.Join(" | ", menu.Entries)} → {index}");
                if (index < 0)
                {
                    await CloseQuestMenuAsync(cancellationToken).ConfigureAwait(false);
                    throw new ProgressionException($"{npc.Name} 的菜单里没有“{shopName}”：{string.Join("、", menu.Entries)}");
                }

                await Journal.PickMenuEntryAsync(menu.Addon, index, cancellationToken).ConfigureAwait(false);
                await Task.Delay(600, cancellationToken).ConfigureAwait(false);
                continue;
            }

            await _game.AdvanceTalkAsync(cancellationToken).ConfigureAwait(false);
        }

        throw new ProgressionException($"{npc.Name} 的收藏品窗口没有打开。");
    }

    // ------------------------------------------------------------------ upgrade

    /// <summary>Upgrade quest (accepted and handed in by the quest engine) or the 天钢 shop exchange. Returns once the new tool is owned, otherwise throws.</summary>
    private async Task FinishStageAsync(RelicJobStage stage, CancellationToken cancellationToken)
    {
        foreach (var token in stage.Tokens)
        {
            var have = await HeldTokensAsync(token, cancellationToken).ConfigureAwait(false);
            if (have < token.Needed)
                throw new ProgressionException($"{token.Name}{(token.Hq ? "（要 HQ）" : string.Empty)} 只有 {have}/{token.Needed}。");
        }

        await SwitchJobAsync(stage.JobId, cancellationToken).ConfigureAwait(false);
        await TakeOffToolAsync(stage.JobId, stage.FromTool, cancellationToken).ConfigureAwait(false);
        if (stage.ExchangeOnly)
        {
            // The shop only counts what is in the main bag (2026-11-29: 天钢手锯 in the armoury chest, the game answered
            // 无法进行交易，必要道具不足).
            if (stage.FromTool != 0 && await _game.MoveGearToBagAsync(stage.FromTool, 1, cancellationToken).ConfigureAwait(false) > 0)
                Report($"把 {ItemName(stage.FromTool)} 从兵装库放进背包");
            await ExchangeRelicItemAsync(stage.ToTool, 1, _relicBuilder?.ShopNpcFor(RelicCatalogBuilder.SkysteelExchangeShops[0]), cancellationToken).ConfigureAwait(false);
            return;
        }

        var name = QuestName(stage.QuestId);
        if (await Journal.IsQuestAcceptedAsync(stage.QuestId, cancellationToken).ConfigureAwait(false)
            && await Journal.AcceptedJobAsync(stage.QuestId, cancellationToken).ConfigureAwait(false) is var acceptedAs and not 0
            && acceptedAs != stage.JobId)
            throw new ProgressionException($"任务「{name}」现在是用{JobNames.Name(acceptedAs)}接着的，先把那个职业做完（或自己放弃它）。");
        if (await RunWithEngineAsync(stage.QuestId, name, cancellationToken).ConfigureAwait(false) is not { } handedIn)
            throw new ProgressionException($"没有任务「{name}」的路径，请手动交。");
        for (var i = 0; i < 20; i++)
        {
            if ((await ReadRelicInventoryAsync(cancellationToken).ConfigureAwait(false)).Owned.Contains(stage.ToTool))
                return;
            if (!handedIn)
                break;
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }

        throw new ProgressionException($"任务「{name}」没有交成，没有拿到 {stage.ToToolName}（看上面的原因）。");
    }

    /// <summary>
    /// Buys <paramref name="count"/> of an item at an NPC's shop window (tool for tool, parts for raw
    /// items, the first tool) through Omni's NPC shop module; verified by what the character owns.
    /// </summary>
    private async Task ExchangeRelicItemAsync(uint itemId, int count, QuestNpcLocation? npc, CancellationToken cancellationToken)
    {
        if (npc is null)
            throw new ProgressionException($"不知道在哪里兑换 {ItemName(itemId)}。");
        var bridge = _npcShop ?? throw new ProgressionException($"请在{npc.Name}处手动兑换 {ItemName(itemId)}（Omni Toolbox 不可用）。");
        await GoToRelicNpcAsync(npc, cancellationToken).ConfigureAwait(false);
        async Task<int> CountAsync() => (await ReadRelicInventoryAsync(cancellationToken).ConfigureAwait(false)).Counts.GetValueOrDefault(itemId);
        var before = await CountAsync().ConfigureAwait(false);
        ExcludeFromGains(itemId);
        Report($"在{npc.Name}处兑换 {ItemName(itemId)} ×{count}");
        // Left open by an earlier try: finish that hand-over instead of asking Omni again (it refuses while it is open).
        if (await _game.Trade.IsVisibleAsync(Ruri.Adapters.Dalamud.NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false)
            && await _game.Trade.FillAndHandOverAsync(cancellationToken).ConfigureAwait(false))
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                if (await CountAsync().ConfigureAwait(false) - before >= count)
                    return;
            }
        }

        var request = await bridge.RequestPurchaseAsync(itemId, (uint)count, npc.NpcId, cancellationToken).ConfigureAwait(false);
        if (!request.Accepted)
            throw new ProgressionException($"请在{npc.Name}处手动兑换 {ItemName(itemId)} ×{count}（{OmniIpcText.Explain(request.Error)}）。");
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(3);
        var ended = 0;
        var handOvers = 0;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
            if (await CountAsync().ConfigureAwait(false) - before >= count)
                return;
            // Exchanges that take gear (天钢 +1: old tool + HQ tokens) open the 任务需求 (Request) window, which Omni
            // leaves alone (2026-11-29, stuck there): fill the slots and press 交换.
            if (handOvers < 3 && await _game.Trade.IsVisibleAsync(Ruri.Adapters.Dalamud.NpcTradeDriver.RequestAddon, cancellationToken).ConfigureAwait(false))
            {
                handOvers++;
                Report($"交出 {ItemName(itemId)} 要的物品");
                if (!await _game.Trade.FillAndHandOverAsync(cancellationToken).ConfigureAwait(false))
                    _log.Warning($"[Relic] 任务需求 window for {itemId} did not take the items (try {handOvers}).");
            }
            if (request.OperationId is not { } id
                || await bridge.GetOperationAsync(id, cancellationToken).ConfigureAwait(false) is not { } last)
                continue;
            if (last.State is OmniOperationState.Failed or OmniOperationState.Cancelled)
                throw new ProgressionException($"在{npc.Name}处兑换 {ItemName(itemId)} 失败：{OmniIpcText.Explain(last.Error)}。");
            // Give the bag a moment to show the item before judging.
            if (last.State is OmniOperationState.Succeeded or OmniOperationState.Unconfirmed && ++ended >= 5)
                throw new ProgressionException($"Omni 结束了兑换（{OmniIpcText.Explain(last.Error)}），但没有多出 {ItemName(itemId)}，请看一下背包。窗口：{await _game.DescribeAddonsAsync(cancellationToken).ConfigureAwait(false)}");
        }

        throw new ProgressionException($"{ItemName(itemId)} 的兑换没有确认，请看一下背包。");
    }

    // ------------------------------------------------------------------ 辉煌工具

    private async Task<string> RunResplendentAsync(RelicLineCatalog catalog, uint job, RelicToolRequest request, CancellationToken cancellationToken)
    {
        var chain = catalog.Chains.FirstOrDefault(c => c.JobId == job);
        if (chain is null)
            return "没有数据";
        if ((await ReadRelicInventoryAsync(cancellationToken).ConfigureAwait(false)).Owned.Contains(chain.ToolItemId))
            return "已完成";
        if (request.Unlock && await RunQuestChainAsync(catalog.PrerequisiteQuestId, $"{RelicToolPlanner.LineName(catalog.Line)}前置", includeTarget: true,
                cancellationToken).ConfigureAwait(false) is { } locked)
            return locked;
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var stateTimeouts = 0;
        for (var guard = 0; guard < 60; guard++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (_, counts) = await ReadRelicInventoryAsync(cancellationToken).ConfigureAwait(false);
            if (counts.GetValueOrDefault(chain.FinalMaterialId) >= chain.FinalNeeded)
            {
                await ExchangeRelicItemAsync(chain.ToolItemId, 1, catalog.ShopNpc, cancellationToken).ConfigureAwait(false);
                return $"换到了 {chain.ToolName}";
            }

            // A synthesis left open by a stopped run: finished first (the craft step takes it over), nothing else can move.
            if (await _game.Trade.IsVisibleAsync("Synthesis", cancellationToken).ConfigureAwait(false))
            {
                var open = chain.Steps.FirstOrDefault(k => k.Source.RecipeId == _openRecipeHint)
                           ?? chain.Steps.FirstOrDefault(k => counts.GetValueOrDefault(k.MaterialId) > 0) ?? chain.Steps[0];
                Report($"先做完开着的 {open.Source.CollectableName}");
                try
                {
                    await CraftRelicItemAsync(job, 0, open.Source, 1, 1, false, cancellationToken).ConfigureAwait(false);
                }
                catch (ProgressionException ex) when (++stateTimeouts <= 3
                    && System.Text.RegularExpressions.Regex.Match(ex.Message, @"游戏里的配方 (\d+) 和要做的") is { Success: true } m)
                {
                    // Guessed the wrong step: the executor named the recipe that is open.
                    _openRecipeHint = uint.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                }

                continue;
            }

            // Collectables left over from a stopped run first.
            var leftover = 0;
            foreach (var old in chain.Steps)
                leftover += await HandInRelicCollectablesAsync(old.Source, cancellationToken).ConfigureAwait(false);
            if (leftover > 0)
                continue;

            var plan = ChainPlanFor(chain, counts);
            // Everything of the first material at once, then a whole step in one order, then the next step:
            // the fewest trips. A step whose materials are all there is done to its end before the next.
            if (plan.BuyFirst > 0)
            {
                var first = chain.Steps[0];
                var offer = catalogs.Exchanges.Find(first.MaterialId, ScripIds.PurpleCrafter)
                            ?? throw new ProgressionException($"找不到 {first.MaterialName} 的工票兑换。");
                await BuyRelicMaterialAsync((first.MaterialId, 1, offer), plan.BuyFirst + counts.GetValueOrDefault(first.MaterialId), request.BuyMaterials, cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }

            var step = Enumerable.Range(0, chain.Steps.Count)
                .FirstOrDefault(k => plan.Crafts[k] > 0 && counts.GetValueOrDefault(chain.Steps[k].MaterialId) >= chain.Steps[k].PerCraft, -1);
            if (step < 0)
                return "计划算不出下一步（材料数据不对？）";
            var s = chain.Steps[step];
            var free = await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false);
            var batch = CollectableRoutePlanner.CraftBatch(
                Math.Min(plan.Crafts[step], counts.GetValueOrDefault(s.MaterialId) / Math.Max(1, s.PerCraft)), free, 1);
            if (batch <= 0)
                throw new ProgressionException($"背包只剩 {free} 格，放不下收藏品，先清一下背包。");
            try
            {
                await CraftRelicItemAsync(job, 0, s.Source, batch, batch, request.BuyMaterials, cancellationToken).ConfigureAwait(false);
            }
            catch (ProgressionException ex) when (ex.Message.Contains("等待制作状态刷新超时", StringComparison.Ordinal) && ++stateTimeouts <= 3)
            {
                // The game did the action but its state did not come through (2026-11-29, twice in 40 crafts): the open
                // synthesis is taken over at the top of the loop and the batch goes on.
                _log.Warning($"[Relic] {ex.Message} Taking the synthesis over ({stateTimeouts}/3).");
                continue;
            }
            if (await HandInRelicCollectablesAsync(s.Source, cancellationToken).ConfigureAwait(false) == 0)
                throw new ProgressionException($"{s.Source.CollectableName} 没能上交（收藏价值不够？看日志）。");
        }

        return "未完成（循环上限）";
    }
}
