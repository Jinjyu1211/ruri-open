using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Integrations;
using Ruri.Core.Progression;
using Ruri.Core.Relic;

namespace Ruri.ProgressionRuns;

/// <summary>
/// 古武: what a run would do and cost for this character (changes nothing), and the single steps of a
/// stage for checking them one at a time in game (<c>/ruri p gw …</c>).
/// </summary>
internal sealed partial class ProgressionHub
{
    /// <summary>Single steps of a stage.</summary>
    internal enum RelicStep
    {
        /// <summary>Opens the hand-in window, reads its rows, presses nothing.</summary>
        Window,

        /// <summary>Puts the stage's tool on.</summary>
        Wear,

        /// <summary>Takes it off again (the job's gear set).</summary>
        TakeOff,

        /// <summary>Buys scrip material for n crafts.</summary>
        Buy,

        /// <summary>Crafts / gathers n collectables; nothing is handed in.</summary>
        Make,

        /// <summary>Hands in what the bag holds.</summary>
        HandIn,

        /// <summary>Only accepts the upgrade quest.</summary>
        Accept,

        /// <summary>Upgrade quest / exchange, when all tokens are there.</summary>
        Finish,

        /// <summary>Gets the first tool (box, or bought).</summary>
        Tool,
    }

    // ------------------------------------------------------------------ preview

    /// <summary>Everything a run would do, step by step, logged line by line. Reads only.</summary>
    public async Task<string> PreviewRelicToolsAsync(RelicToolRequest request, CancellationToken cancellationToken)
    {
        var catalog = await RelicCatalogAsync(request.Line).ConfigureAwait(false);
        var catalogs = await _catalogTask.ConfigureAwait(false);
        await RefreshBalancesAsync(cancellationToken).ConfigureAwait(false);
        var (owned, counts) = await ReadRelicInventoryAsync(cancellationToken).ConfigureAwait(false);
        var free = await _game.ReadFreeBagSlotsAsync(cancellationToken).ConfigureAwait(false);
        var lines = new List<string>
        {
            $"{RelicToolPlanner.LineName(request.Line)}预览：背包空 {free} 格，"
            + $"{ScripIds.Name(ScripIds.PurpleCrafter)} {Balance(ScripIds.PurpleCrafter)}，{ScripIds.Name(ScripIds.PurpleGatherer)} {Balance(ScripIds.PurpleGatherer)}",
            await DescribeChainAsync("前置任务", catalog.PrerequisiteQuestId, includeTarget: true, cancellationToken).ConfigureAwait(false),
        };
        var unlocked = (await _game.ReadCompletedQuestsAsync([catalog.PrerequisiteQuestId], cancellationToken).ConfigureAwait(false)).Count > 0;
        foreach (var job in request.Jobs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Line == RelicLine.Resplendent)
                await PreviewResplendentAsync(lines, catalog, catalogs, job, owned, counts, free, cancellationToken).ConfigureAwait(false);
            else
                await PreviewQuestLineAsync(lines, catalog, catalogs, job, request, owned, counts, free, unlocked, cancellationToken).ConfigureAwait(false);
        }

        foreach (var line in lines)
            _log.Information($"[Relic] {line}");
        return string.Join("\n", lines);
    }

    private async Task<string> DescribeChainAsync(string label, uint questId, bool includeTarget, CancellationToken cancellationToken)
    {
        if (questId == 0)
            return $"{label}：没有";
        var plan = await PlanQuestChainAsync(questId, includeTarget, cancellationToken).ConfigureAwait(false);
        if (plan.Quests.Count == 0)
            return plan.Blocker is { } blocked ? $"{label}：{blocked}" : $"{label}：都做完了";
        var library = await QuestPaths.GetAsync().ConfigureAwait(false);
        var text = plan.Quests.Select(q =>
        {
            var has = Ruri.Quests.Model.QuestElementId.FromQuestRow(q.QuestId) is { } id && library.Get(id) is { Disabled: false };
            return $"{q.Name}({q.QuestId}{(has ? string.Empty : "，没有路径")})";
        });
        return $"{label}：要做 {plan.Quests.Count} 个：{string.Join(" → ", text)}{(plan.Blocker is { } after ? $"；{after}" : string.Empty)}";
    }

    private async Task PreviewQuestLineAsync(
        List<string> lines, RelicLineCatalog catalog, ProgressionCatalogs catalogs, uint job, RelicToolRequest request,
        HashSet<uint> owned, Dictionary<uint, int> counts, int free, bool unlocked, CancellationToken cancellationToken)
    {
        var name = JobNames.Name(job);
        var stages = catalog.StagesFor(job);
        var progress = RelicToolPlanner.Progress(job, stages, owned.Contains, id => counts.GetValueOrDefault(id));
        if (progress.Next is not { } next)
        {
            lines.Add($"{name}：{(progress.Finished ? $"已经是 {stages[^1].ToToolName}" : "没有数据")}");
            return;
        }

        lines.Add($"{name}：{next.FromToolName} → {next.ToToolName}（第 {next.Step}/{stages[^1].Step} 阶）");
        if (progress.HasNoTool)
        {
            var boxes = (await QuestCatalogAsync().ConfigureAwait(false)).RewardItems(catalog.PrerequisiteQuestId).Where(id => counts.GetValueOrDefault(id) > 0).ToArray();
            var price = FirstToolPrice(catalog.Line, next.FromTool, job, catalogs);
            lines.Add(boxes.Length > 0
                ? $"  没有 {next.FromToolName}：会打开 {ItemName(boxes[0])}"
                : $"  没有 {next.FromToolName}：{(!unlocked ? "前置任务会给第一把的工具箱" : request.BuyTool ? $"会买一把（{price}）" : $"不会自动买（{price}，加 buytool 才买）")}");
        }

        if (next.QuestId != 0)
            lines.Add("  " + await DescribeChainAsync("这一阶的前置任务", next.QuestId, includeTarget: false, cancellationToken).ConfigureAwait(false));
        foreach (var token in next.Tokens)
            await PreviewTokenAsync(lines, catalogs, job, next, token, counts, free, cancellationToken).ConfigureAwait(false);
        if (RelicStageBlocker(next) is { } blocker)
            lines.Add($"  不能自动完成：{blocker}");
        if (next.ExchangeOnly)
        {
            lines.Add($"  最后：卸下 {next.FromToolName}，在{_relicBuilder?.ShopNpcFor(RelicCatalogBuilderShop(next))?.Name ?? "NPC"}处兑换 {next.ToToolName}（交出旧工具和材料）");
        }
        else
        {
            var accepted = await Journal.IsQuestAcceptedAsync(next.QuestId, cancellationToken).ConfigureAwait(false);
            var by = accepted ? await Journal.AcceptedJobAsync(next.QuestId, cancellationToken).ConfigureAwait(false) : 0;
            lines.Add($"  最后：卸下 {next.FromToolName}（换回套装的主手），任务「{QuestName(next.QuestId)}」"
                      + $"{(accepted ? $"已用{JobNames.Name(by)}接着" : "现在没接")}，交出 {next.FromToolName} 和上面的部件，得到 {next.ToToolName}");
        }

        if (request.ToTheEnd)
        {
            var rest = stages.Where(s => s.Step > next.Step).ToArray();
            var scrips = rest.Sum(s => s.Tokens.Sum(t => t.Source is { RecipeId: not 0 } src && ScripMaterialFor(src.RecipeId, catalogs) is { } m
                ? RelicToolPlanner.ScripCost(RelicToolPlanner.CollectablesNeeded(t, counts.GetValueOrDefault(t.ItemId)) * m.PerCraft, m.Offer.UnitCost)
                : 0));
            lines.Add($"  之后还有 {rest.Length} 阶，制作职业再要约 {scrips} 紫票：{string.Join(" → ", rest.Select(static s => s.ToToolName))}");
        }
    }

    private static uint RelicCatalogBuilderShop(RelicJobStage stage)
        => Ruri.Adapters.Dalamud.RelicCatalogBuilder.SkysteelExchangeShops[Math.Clamp(stage.Step - 1, 0, 1)];

    private async Task PreviewTokenAsync(
        List<string> lines, ProgressionCatalogs catalogs, uint job, RelicJobStage stage, RelicToken token, Dictionary<uint, int> counts, int free,
        CancellationToken cancellationToken)
    {
        var have = counts.GetValueOrDefault(token.CountKey);
        if (have >= token.Needed)
        {
            lines.Add($"  {token.Name}：{have}/{token.Needed}，够了");
            return;
        }

        if (token.Exchange is { } swap)
        {
            var raw = counts.GetValueOrDefault(swap.RawItemId);
            lines.Add($"  {token.Name}：{have}/{token.Needed}，采 {swap.RawName} ×{swap.RawMissing(token.Needed - have, raw)}（有 {raw}），"
                      + $"在{_relicBuilder?.ShopNpcFor(swap.ShopId)?.Name}处 {swap.PerToken} 个换 1 个");
            return;
        }

        if (token.Source is not { } source)
        {
            lines.Add($"  {token.Name}：{have}/{token.Needed}，装着 {stage.FromToolName} 采 {token.Needed - have} 个");
            return;
        }

        if (source.ShopId == 0)
        {
            lines.Add($"  {token.Name}：{have}/{token.Needed}，装着 {stage.FromToolName} 做 {token.Needed - have} 个");
            await PreviewMaterialsAsync(lines, catalogs, source, token.Needed - have, counts, cancellationToken).ConfigureAwait(false);
            return;
        }

        var (held, value) = await HeldRelicCollectablesAsync(source, cancellationToken).ConfigureAwait(false);
        var crafts = RelicToolPlanner.CollectablesNeeded(token, have + value);
        var tiers = string.Join("、", source.Thresholds.Select((t, i) => (t, r: source.Rewards.ElementAtOrDefault(i))).Where(static p => p.t > 0).Select(static p => $"{p.t}→{p.r}"));
        lines.Add($"  {token.Name}：{have}/{token.Needed}；{source.CollectableName} 背包里能交 {held} 个（值 {value}），"
                  + $"再{(source.RecipeId != 0 ? "做" : job == 18 ? "钓" : "采")} {crafts} 个（收藏价值 {tiers}，按最高档算{(source.Expert ? "，专家配方" : string.Empty)}），"
                  + $"装着 {(source.ToolRequired != 0 ? ItemName(source.ToolRequired) : stage.FromToolName)}，交给{_relicBuilder?.ShopNpcFor(source.ShopId)?.Name}");
        if (source.RecipeId == 0)
        {
            if (job == 18 && stage.Line == RelicLine.Splendorous && crafts > 0)
                lines.Add($"    {ItemName(SplendorousBait)} 有 {counts.GetValueOrDefault(SplendorousBait)}，每批不够时用大地紫票补（2 票一个，有 {Balance(ScripIds.PurpleGatherer)}）");
            var perTrip = Math.Max(0, free - GatherBagReserve);
            lines.Add(perTrip == 0 ? "    背包没有空位" : $"    背包一次放 {perTrip} 个，分 {(crafts + perTrip - 1) / perTrip} 趟");
            return;
        }

        if (await MissingRecipeBookAsync(source.RecipeId, cancellationToken).ConfigureAwait(false) is { } book)
            lines.Add("    " + await DescribeRecipeBookAsync(book, cancellationToken).ConfigureAwait(false));
        if (!HasCollectableTiers(source.RecipeId))
            lines.Add("    收藏价值档位没有读到：不会做");
        var batch = CollectableRoutePlanner.CraftBatch(crafts, free, RecipeIngredients(source.RecipeId).Count(static i => i.ItemId > 19));
        if (crafts > 0)
            lines.Add(batch <= 0 ? "    背包没有空位" : $"    背包一次做 {batch} 个，分 {(crafts + batch - 1) / batch} 批");
        await PreviewMaterialsAsync(lines, catalogs, source, crafts, counts, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>What the crafts use: scrip material first (with the balance), then the rest with what the bag lacks and its market price.</summary>
    private async Task PreviewMaterialsAsync(
        List<string> lines, ProgressionCatalogs catalogs, RelicTokenSource source, int crafts, Dictionary<uint, int> counts, CancellationToken cancellationToken)
    {
        if (crafts <= 0)
            return;
        var scrip = ScripMaterialFor(source.RecipeId, catalogs);
        if (scrip is { } material)
        {
            var missing = Math.Max(0, crafts * material.PerCraft - counts.GetValueOrDefault(material.ItemId));
            var cost = missing * material.Offer.UnitCost;
            var balance = Balance(material.Offer.CostItemId);
            lines.Add($"    {material.Offer.ItemName} 有 {counts.GetValueOrDefault(material.ItemId)}，再换 {missing} 个 = {cost} {material.Offer.CostName}"
                      + $"（有 {balance}{(cost > balance ? "，不够，会停下" : string.Empty)}）");
        }

        var totals = RelicToolPlanner.MaterialTotals(RecipeIngredients(source.RecipeId), crafts);
        var rest = totals.Where(t => t.Key != scrip?.ItemId).Select(t => (Id: t.Key, Need: t.Value, Missing: Math.Max(0, t.Value - counts.GetValueOrDefault(t.Key)))).ToArray();
        IReadOnlyDictionary<uint, int> prices = new Dictionary<uint, int>();
        try
        {
            if (MarketPrices is { } read && rest.Where(static r => r.Missing > 0 && r.Id > 19).Select(static r => r.Id).ToArray() is { Length: > 0 } ids)
                prices = await read(ids, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _log.Warning($"[Relic] Prices not readable: {ex.Message}");
        }

        var parts = rest.Select(r => r.Missing == 0
            ? $"{ItemName(r.Id)} ×{r.Need}（够）"
            : r.Id <= 19
                ? $"{ItemName(r.Id)} ×{r.Need}（差 {r.Missing}）"
                : $"{ItemName(r.Id)} ×{r.Need}（差 {r.Missing}{(prices.TryGetValue(r.Id, out var p) ? $"，市场约 {p}/个" : string.Empty)}）");
        lines.Add($"    其它材料：{string.Join("、", parts)}");
        var gil = rest.Sum(r => prices.TryGetValue(r.Id, out var p) ? (long)p * r.Missing : 0);
        if (gil > 0)
            lines.Add($"    差的材料全部从市场买约 {gil} 金币（半成品也可以自己做，按材料来源设置）");
    }

    private async Task PreviewResplendentAsync(
        List<string> lines, RelicLineCatalog catalog, ProgressionCatalogs catalogs, uint job, HashSet<uint> owned, Dictionary<uint, int> counts, int free,
        CancellationToken cancellationToken)
    {
        if (catalog.Chains.FirstOrDefault(c => c.JobId == job) is not { } chain)
        {
            lines.Add($"{JobNames.Name(job)}：没有数据");
            return;
        }

        if (owned.Contains(chain.ToolItemId))
        {
            lines.Add($"{JobNames.Name(job)}：已经有 {chain.ToolName}");
            return;
        }

        var plan = ChainPlanFor(chain, counts);
        var offer = catalogs.Exchanges.Find(chain.Steps[0].MaterialId, ScripIds.PurpleCrafter);
        var cost = RelicToolPlanner.ScripCost(plan.BuyFirst, offer?.UnitCost ?? 0);
        lines.Add($"{JobNames.Name(job)}：{chain.ToolName}，换 {chain.Steps[0].MaterialName} ×{plan.BuyFirst} = {cost} 紫票（有 {Balance(ScripIds.PurpleCrafter)}）");
        for (var k = 0; k < chain.Steps.Count; k++)
        {
            var s = chain.Steps[k];
            var (held, value) = await HeldRelicCollectablesAsync(s.Source, cancellationToken).ConfigureAwait(false);
            lines.Add($"  第 {k + 1} 步：{s.MaterialName} 有 {counts.GetValueOrDefault(s.MaterialId)}，做 {s.Source.CollectableName} ×{plan.Crafts[k]}"
                      + $"（每个用 {s.PerCraft} 个，收藏价值 ≥{s.Source.TopThreshold} 给 {s.Source.TopReward} 个{(s.Source.Expert ? "，专家配方" : string.Empty)}），背包里能交 {held} 个（值 {value}）");
            if (await MissingRecipeBookAsync(s.Source.RecipeId, cancellationToken).ConfigureAwait(false) is { } book)
                lines.Add("    " + await DescribeRecipeBookAsync(book, cancellationToken).ConfigureAwait(false));
            await PreviewMaterialsAsync(lines, catalogs, s.Source, plan.Crafts[k], counts, cancellationToken).ConfigureAwait(false);
        }

        lines.Add($"  背包一次做 {CollectableRoutePlanner.CraftBatch(plan.Crafts.Max(), free, 1)} 个；{ItemName(chain.FinalMaterialId)} "
                  + $"{counts.GetValueOrDefault(chain.FinalMaterialId)}/{chain.FinalNeeded}，够了在{catalog.ShopNpc?.Name}处兑换");
    }

    // ------------------------------------------------------------------ single steps

    /// <summary>One step of the job's current stage.</summary>
    public async Task<string> RunRelicStepAsync(RelicLine line, uint job, RelicStep step, int count, CancellationToken cancellationToken)
    {
        var catalog = await RelicCatalogAsync(line).ConfigureAwait(false);
        var catalogs = await _catalogTask.ConfigureAwait(false);
        var (owned, counts) = await ReadRelicInventoryAsync(cancellationToken).ConfigureAwait(false);
        if (line == RelicLine.Resplendent)
            return await RunResplendentStepAsync(catalog, catalogs, job, step, count, cancellationToken).ConfigureAwait(false);
        var progress = RelicToolPlanner.Progress(job, catalog.StagesFor(job), owned.Contains, id => counts.GetValueOrDefault(id));
        if (progress.Next is not { } next)
            return progress.Finished ? "已经满阶" : "没有数据";
        var source = next.Tokens.Select(static t => t.Source).FirstOrDefault(static s => s is { ShopId: not 0 }) ?? next.Tokens.Select(static t => t.Source).FirstOrDefault(static s => s is not null);
        count = Math.Max(1, count);
        switch (step)
        {
            case RelicStep.Tool:
                return progress.HasNoTool
                    ? await GetFirstToolAsync(catalog, next, job, buy: true, catalogs, cancellationToken).ConfigureAwait(false) ?? $"有了 {next.FromToolName}"
                    : $"已经有 {next.FromToolName}";
            case RelicStep.Wear:
                await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
                await WearToolAsync(job, next.FromTool, cancellationToken).ConfigureAwait(false);
                return $"装着 {next.FromToolName}";
            case RelicStep.TakeOff:
                await TakeOffToolAsync(job, next.FromTool, cancellationToken).ConfigureAwait(false);
                await RestoreRelicGearAsync().ConfigureAwait(false);
                return $"卸下了 {next.FromToolName}";
            case RelicStep.Accept:
                if (next.QuestId == 0)
                    return "这一阶没有任务，是兑换";
                if (AcceptQuestWithEngine is not { } accept)
                    return "任务引擎不可用";
                await SwitchJobAsync(job, cancellationToken).ConfigureAwait(false);
                return (await accept(next.QuestId, Report, cancellationToken).ConfigureAwait(false))?.Detail ?? "没有这个任务的路径";
            case RelicStep.Finish:
                try
                {
                    await FinishStageAsync(next, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await RestoreRelicGearAsync().ConfigureAwait(false);
                }

                return $"换到了 {next.ToToolName}";
            default:
                return source is null
                    ? "这一阶没有要做的收藏品"
                    : await RunRelicSourceStepAsync(next.JobId, next, source, step, count, catalogs, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<string> RunResplendentStepAsync(
        RelicLineCatalog catalog, ProgressionCatalogs catalogs, uint job, RelicStep step, int count, CancellationToken cancellationToken)
    {
        if (catalog.Chains.FirstOrDefault(c => c.JobId == job) is not { } chain)
            return "没有数据";
        if (step == RelicStep.Finish)
        {
            await ExchangeRelicItemAsync(chain.ToolItemId, 1, catalog.ShopNpc, cancellationToken).ConfigureAwait(false);
            return $"换到了 {chain.ToolName}";
        }

        var (_, counts) = await ReadRelicInventoryAsync(cancellationToken).ConfigureAwait(false);
        var current = chain.Steps[0];
        foreach (var s in chain.Steps)
        {
            if ((await HeldRelicCollectablesAsync(s.Source, cancellationToken).ConfigureAwait(false)).Count > 0
                || counts.GetValueOrDefault(s.MaterialId) >= s.PerCraft)
                current = s;
        }

        return await RunRelicSourceStepAsync(job, null, current.Source, step, Math.Max(1, count), catalogs, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> RunRelicSourceStepAsync(
        uint job, RelicJobStage? stage, RelicTokenSource source, RelicStep step, int count, ProgressionCatalogs catalogs, CancellationToken cancellationToken)
    {
        switch (step)
        {
            case RelicStep.Window:
                try
                {
                    var (labels, rows) = await OpenRelicHandInAsync(source, cancellationToken).ConfigureAwait(false);
                    return $"窗口第 {source.Tab} 页 [{string.Join("、", labels.Select(Ruri.Core.Quests.QuestMenuText.Normalize))}]，"
                           + $"{source.CollectableName} 试第 {string.Join("/", rows)} 行";
                }
                finally
                {
                    // "window 9" leaves it open to look at.
                    if (count != 9)
                        await CloseRelicWindowsAsync().ConfigureAwait(false);
                }

            case RelicStep.Buy:
                return ScripMaterialFor(source.RecipeId, catalogs) is { } material
                    ? $"换了 {await BuyRelicMaterialAsync(material, count, allowed: true, cancellationToken).ConfigureAwait(false)} 个 {material.Offer.ItemName}"
                    : "不用工票材料";
            case RelicStep.Make:
                var before = await MadeCountAsync().ConfigureAwait(false);
                try
                {
                    if (source.RecipeId != 0)
                        await CraftRelicItemAsync(job, stage?.FromTool ?? 0, source, count, count, buyMaterials: true, cancellationToken).ConfigureAwait(false);
                    else if (stage is not null)
                        await GatherRelicCollectableAsync(stage, source, count, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    await RestoreRelicGearAsync().ConfigureAwait(false);
                }

                var made = await MadeCountAsync().ConfigureAwait(false) - before;
                // A part that is not handed in anywhere counts itself.
                if (source.ShopId == 0)
                    return $"{source.CollectableName} 多了 {made} 个";
                var (held, value) = await HeldRelicCollectablesAsync(source, cancellationToken).ConfigureAwait(false);
                return $"{source.CollectableName} 多了 {made} 个，"
                       + $"背包里能交 {held} 个（值 {value} 个部件）";
            case RelicStep.HandIn:
                return $"上交了 {await HandInRelicCollectablesAsync(source, cancellationToken).ConfigureAwait(false)} 个 {source.CollectableName}";
            default:
                return "没有这一步";
        }

        async Task<int> MadeCountAsync() => source.ShopId != 0
            ? await CollectableCountAsync(source.CollectableItemId, cancellationToken).ConfigureAwait(false)
            : await _game.ReadItemCountAsync(source.CollectableItemId, false, cancellationToken).ConfigureAwait(false)
              + await _game.ReadItemCountAsync(source.CollectableItemId, true, cancellationToken).ConfigureAwait(false);
    }
}
