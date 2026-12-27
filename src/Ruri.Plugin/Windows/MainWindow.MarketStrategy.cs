using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Interface;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Planning.Market;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 材料策略: acquisition strategy selector and the background cost / time estimate.
public sealed partial class MainWindow
{
    private static readonly string[] StrategyLabels = ["自给自足", "性价比优先", "速度优先"];
    private static readonly AcquisitionStrategy[] StrategyValues =
    [
        AcquisitionStrategy.SelfSufficient,
        AcquisitionStrategy.ValueFirst,
        AcquisitionStrategy.SpeedFirst,
    ];

    private static readonly string?[] StrategyTooltips = StrategyValues
        .Select(strategy => (string?)UiText.AcquisitionStrategyDescription(strategy))
        .ToArray();

    // Material strategy estimate (thread pool, cancellable, latest generation wins).
    private volatile MaterialStrategyResult? _strategyResult;
    private volatile string? _strategyError;
    private volatile bool _strategyLoading;
    private long _strategyGeneration;
    private string? _strategyEstimateKey;
    private CancellationTokenSource? _strategyCts;

    // Inputs of the last key build. The key (all orders as JSON + the whole inventory)
    // is only rebuilt when one of these changes, never on every frame.
    private long _ordersRevision;
    private long _estimateKeyOrdersRevision = -1;
    private long _estimateKeyInventoryVersion = -1;
    private AcquisitionStrategy _estimateKeyStrategy;
    private MarketPurchaseScope _estimateKeyScope;

    private void DrawMarketStrategy()
    {
        using var card = LuminLayout.Card("plan-strategy");
        LuminLayout.CardTitle("材料策略", FontAwesomeIcon.Coins, "决定材料优先自产还是从交易板购买");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        EnsureStrategyEstimate();

        var current = Array.IndexOf(StrategyValues, _configuration.AcquisitionStrategy);
        var chosen = LuminWidgets.ChoicePills(
            "##strategy",
            StrategyLabels,
            Math.Max(0, current),
            tooltips: StrategyTooltips,
            width: MathF.Min(Dalamud.Bindings.ImGui.ImGui.GetContentRegionAvail().X, LuminTheme.S(420)));
        if (chosen is { } index && StrategyValues[index] != _configuration.AcquisitionStrategy)
        {
            _configuration.AcquisitionStrategy = StrategyValues[index];
            _strategyEstimateKey = null;
            _estimateKeyOrdersRevision = -1;
            _host.SaveConfiguration();
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (_strategyLoading)
        {
            LuminFeedback.Loading("正在更新市场估算…");
        }
        else if (!string.IsNullOrWhiteSpace(_strategyError))
        {
            LuminFeedback.Banner("strategy-error", LuminTone.Bad, FormatItemNames(_strategyError) ?? _strategyError!);
        }
        else if (_strategyResult is { Success: true } strategy)
        {
            var estimate = strategy.Estimate;
            var now = DateTimeOffset.UtcNow;
            LuminFeedback.StatTiles("estimate",
            [
                new LuminStat("预计金币", UiFormat.Gil(estimate.EstimatedGil, estimate.HasUnpricedPurchases), estimate.HasUnpricedPurchases ? LuminTone.Warn : LuminTone.Neutral,
                    estimate.HasUnpricedPurchases ? "部分采购没有报价，实际花费可能更高。" : null),
                new LuminStat("预计耗时", UiFormat.Duration(estimate.EstimatedDuration)),
                new LuminStat("步骤", $"购 {estimate.PurchaseSteps} · 制 {estimate.CraftSteps} · 采 {estimate.GatherSteps}", Tooltip: "购买 / 制作 / 采集步骤数"),
                new LuminStat("行情更新", estimate.OldestQuoteAt is { } quotedAt ? UiFormat.Age(quotedAt, now) : "无需报价", estimate.HasStaleQuotes ? LuminTone.Warn : LuminTone.Neutral,
                    "Universalis 上这些物品挂单最近一次被玩家上传的时间（取最旧的一项）。Ruri 每 10 分钟重新查询，但冷门物品只有有人在游戏里打开市场板才会更新，所以可能显示几十小时前。"),
            ]);
            if (estimate.HasStaleQuotes)
            {
                LuminLayout.Gap(LuminTheme.SpaceXs);
                LuminFeedback.Banner("stale-quotes", LuminTone.Warn, "部分物品的 Universalis 行情超过 20 分钟没有玩家上传，价格仅用于估算；实际购买仍按游戏内挂单和限价校验。");
            }
        }

        var actual = _host.OrderMetrics;
        if (actual.StartedAt is not null)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.StatTiles("actual",
            [
                new LuminStat(actual.IsRunning ? "实际金币（进行中）" : "实际金币", UiFormat.Gil(actual.ActualGil), actual.IsRunning ? LuminTone.Info : LuminTone.Neutral),
                new LuminStat("实际耗时", UiFormat.Duration(actual.ActualDuration)),
                new LuminStat("待确认采购", actual.PendingPurchaseCount.ToString(), actual.PendingPurchaseCount > 0 ? LuminTone.Warn : LuminTone.Neutral),
            ]);
        }
    }

    private void EnsureStrategyEstimate()
    {
        if (_orders.Count == 0 || !_host.IsRecipeDataReady || !_host.IsItemCatalogReady)
        {
            CancelStrategyEstimate();
            _strategyResult = null;
            _strategyError = null;
            _strategyEstimateKey = null;
            _estimateKeyOrdersRevision = -1;
            return;
        }

        EnsureInventorySnapshot();
        var snapshot = _inventorySnapshot;
        if (snapshot is not { IsAvailable: true })
        {
            CancelStrategyEstimate();
            _strategyResult = null;
            _strategyError = snapshot?.UnavailableReason ?? "库存尚未读取。";
            // Forget the key so the estimate restarts as soon as the inventory is back.
            _strategyEstimateKey = null;
            _estimateKeyOrdersRevision = -1;
            return;
        }

        var strategy = _configuration.AcquisitionStrategy;
        var scope = _configuration.MarketPurchaseScope;
        if (_estimateKeyOrdersRevision == _ordersRevision
            && _estimateKeyInventoryVersion == _inventoryVersion
            && _estimateKeyStrategy == strategy
            && _estimateKeyScope == scope)
        {
            return;
        }

        _estimateKeyOrdersRevision = _ordersRevision;
        _estimateKeyInventoryVersion = _inventoryVersion;
        _estimateKeyStrategy = strategy;
        _estimateKeyScope = scope;

        var imports = _orders.Select(static order => order.ToImport()).ToArray();
        var json = JsonSerializer.Serialize(imports, JsonOptions);
        var inventoryKey = string.Join(
            ';',
            snapshot.Items
                .OrderBy(static pair => pair.Key)
                .Select(static pair => $"{pair.Key}:{pair.Value.Total}:{pair.Value.Hq}"));
        var key = MarketPlanningUiPolicy.BuildEstimateKey(strategy, scope, json, inventoryKey);
        if (string.Equals(_strategyEstimateKey, key, StringComparison.Ordinal))
            return;

        CancelStrategyEstimate();
        _strategyEstimateKey = key;
        _strategyLoading = true;
        _strategyError = null;
        var generation = Interlocked.Increment(ref _strategyGeneration);
        var cancellation = new CancellationTokenSource();
        _strategyCts = cancellation;
        var token = cancellation.Token;
        // Preparation runs synchronously until its first real await (import, inventory,
        // HQ fallback preflight); start it on the thread pool so the frame never waits.
        _ = Task.Run(() => RefreshStrategyEstimateAsync(json, snapshot, generation, token));
    }

    private async Task RefreshStrategyEstimateAsync(
        string json,
        InventorySnapshot snapshot,
        long generation,
        CancellationToken cancellationToken)
    {
        try
        {
            var prepared = await _host.PrepareOrderStrategyAsync(json, snapshot, cancellationToken)
                .ConfigureAwait(false);
            if (generation != Interlocked.Read(ref _strategyGeneration) || cancellationToken.IsCancellationRequested)
                return;
            _strategyResult = prepared.Result;
            _strategyError = prepared.Result.Success
                ? null
                : prepared.Result.ErrorMessage ?? "无法生成材料策略。";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (generation != Interlocked.Read(ref _strategyGeneration))
                return;
            _strategyResult = null;
            _strategyError = $"市场估算失败：{ex.Message}";
            _logger.Error(ex, "Market strategy estimate failed");
        }
        finally
        {
            if (generation == Interlocked.Read(ref _strategyGeneration))
                _strategyLoading = false;
        }
    }

    private void CancelStrategyEstimate()
    {
        // Bumping the generation detaches any in-flight estimate from the UI state.
        Interlocked.Increment(ref _strategyGeneration);
        _strategyCts?.Cancel();
        _strategyCts?.Dispose();
        _strategyCts = null;
        _strategyLoading = false;
    }
}
