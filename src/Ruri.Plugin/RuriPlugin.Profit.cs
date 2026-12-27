using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Catalog;
using Ruri.Core.Execution;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Planning;
using Ruri.Planning.Market;

namespace Ruri;

// 收益: profit analysis of a set of orders (the workspace orders or a plan) on top of the same
// strategy + plan preparation the execution uses, so material choices and overrides match.
public sealed partial class RuriPlugin
{
    internal async Task<ProfitAnalysis> AnalyzeProfitAsync(string json, bool forceRefresh, CancellationToken cancellationToken)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var imported = new OrderImporter(_configuration.DefaultAmountMode).ImportFromJson(json);
        if (!imported.Success)
            return ProfitAnalysis.Failed(imported.ErrorMessage ?? "订单导入失败。");
        if (imported.Orders.Count == 0)
            return ProfitAnalysis.Failed("没有可计算的订单。");

        var prepared = await PrepareOrderStrategyAsync(json, cancellationToken: cancellationToken, forceMarketRefresh: forceRefresh)
            .ConfigureAwait(false);
        if (!prepared.Result.Success || prepared.Plan is null)
            return ProfitAnalysis.Failed(prepared.Result.ErrorMessage ?? "无法生成执行计划。");

        OperationProgress.Report("收益：读取交易板价格");
        var identity = await ReadCurrentMarketIdentityAsync(cancellationToken).ConfigureAwait(false);
        var scope = MarketQuoteScope.ResolveSameDataCenter(identity.DataCenter ?? string.Empty, identity.CurrentWorld ?? string.Empty);
        if (string.IsNullOrWhiteSpace(scope))
            scope = MarketQuoteScope.Resolve(_configuration.MarketPurchaseScope, identity.DataCenter ?? string.Empty, identity.CurrentWorld ?? string.Empty);
        if (string.IsNullOrWhiteSpace(scope))
            return ProfitAnalysis.Failed("无法确定当前大区，交易板价格不可用（请先登录角色）。");

        var products = imported.Orders.Select(static o => new ProfitProduct(o.ItemId, o.Quantity, o.Hq)).ToArray();
        // Same recipe choice as the strategy step (current job first).
        var recipeContext = RecipeSelectionContext.ForAutomaticJobSwitch(_gameStateProvider.GetState().CurrentClassJobId);
        CraftRecipe? LadderRecipe(uint itemId)
            => RecipeSelector.Select(_recipeProvider, itemId, requireHq: false, collectable: false, quickSynth: false, null, recipeContext);
        var ladderIds = SourceLadder.TreeItemIds(products, LadderRecipe, SourceOptions);
        var ids = products.Select(static p => p.ItemId)
            .Concat(prepared.Plan.Steps.Select(static s => s.ItemId))
            .Concat(ProfitTreeBuilder.IngredientIds(prepared.Plan.Steps, _recipeProvider.GetRecipe))
            .Concat(ladderIds)
            .Where(static id => id != 0)
            .Distinct()
            .ToArray();
        // The strategy step already refreshed market candidates when it was asked to; only a
        // self-sufficient strategy (which fetches nothing) needs the forced refresh here.
        var quotes = await _marketPriceService.GetQuotesAsync(
                scope,
                ids,
                forceRefresh && _configuration.AcquisitionStrategy == AcquisitionStrategy.SelfSufficient,
                cancellationToken)
            .ConfigureAwait(false);

        var overrides = new Dictionary<uint, MaterialSourceType>();
        foreach (var order in imported.Orders)
        {
            foreach (var (itemId, source) in order.MaterialSourceOverrides)
                overrides[itemId] = source;
        }

        // The player's own measured craft / gather times replace the step estimate where they exist.
        var timingKeys = prepared.Plan.Steps.Select(ProfitCalculator.TimingKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var measured = timingKeys.Count == 0
            ? new Dictionary<string, ProductionTimingSummary>()
            : ProductionTimings.Summarize(_productionHistoryStore.Query(), timingKeys, id => _itemCatalog.Find(id)?.IsFish == true);

        var analysis = ProfitCalculator.Calculate(
            products,
            prepared.Plan.Steps,
            quotes,
            prepared.Result.Estimate,
            overrides,
            SourceOptions,
            measured,
            recipeById: _recipeProvider.GetRecipe,
            vendors: _vendorCatalog);
        return analysis.Success
            ? analysis with { Ladder = SourceLadder.Build(products, LadderRecipe, SourceOptions, quotes) }
            : analysis;
    }

    private MaterialSourceOptions SourceOptions(uint itemId)
    {
        var item = _itemCatalog.Find(itemId);
        return new MaterialSourceOptions(
            Craft: _recipeProvider.FindRecipes(itemId).Count > 0,
            Gather: item?.IsGatherable == true,
            Market: IsMarketable(itemId),
            Vendor: _vendorCatalog.IsSoldByVendor(itemId));
    }

    private bool IsMarketable(uint itemId)
    {
        var row = _profitDataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(itemId);
        return row is { } item && !item.IsUntradable && item.ItemSearchCategory.RowId != 0;
    }
}
