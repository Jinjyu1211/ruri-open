using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Models;
using Ruri.Core.Timing;
using Ruri.Planning.Market;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

// 收益: material costs vs. product sale prices for the workspace orders or a plan, with a fine-tune
// table that pins each material's source (buy / gather / craft). The choice is stored on the orders
// (MaterialSourceOverrides), so the plan check and the execution follow it.
public sealed partial class MainWindow
{
    private const int ProfitFromOrders = 0;
    private const int ProfitFromPlan = 1;

    private static readonly string[] ProfitSubjectLabels = ["当前订单", "方案"];
    private static readonly TimeSpan ProfitDebounce = TimeSpan.FromMilliseconds(600);

    private int _profitSubject = ProfitFromOrders;
    private int? _profitPresetIndex;
    private volatile ProfitAnalysis? _profitResult;
    private volatile bool _profitLoading;
    private string? _profitKey;
    private string? _pendingProfitKey;
    private DateTime _profitDueAt;
    private CancellationTokenSource? _profitCts;
    private long _profitGeneration;

    private void DrawProfitPage()
    {
        using (LuminLayout.Card("profit-subject"))
        {
            LuminLayout.CardTitle("收益计算", FontAwesomeIcon.ChartLine, "交易板材料价格对比成品售价");
            LuminLayout.Gap(LuminTheme.SpaceXs);
            var picked = LuminWidgets.ChoicePills("##profit-subject", ProfitSubjectLabels, _profitSubject, width: MathF.Min(ImGui.GetContentRegionAvail().X, LuminTheme.S(240)));
            if (picked is { } subject)
                _profitSubject = subject;

            if (_profitSubject == ProfitFromPlan)
            {
                ImGui.SameLine(0, LuminTheme.S(10));
                DrawProfitPresetSelector();
            }

            var json = ProfitSubjectJson(out var emptyReason);
            ImGui.SameLine(0, LuminTheme.S(10));
            var refreshWidth = LuminButtons.Width("刷新价格", FontAwesomeIcon.Sync);
            if (LuminButtons.Button(
                    "profit-refresh",
                    "刷新价格",
                    FontAwesomeIcon.Sync,
                    LuminButtonKind.Secondary,
                    refreshWidth,
                    enabled: json is not null && !_profitLoading,
                    tooltip: "重新从交易板读取价格并重新计算",
                    disabledReason: emptyReason ?? "正在计算…"))
            {
                StartProfitAnalysis(json!, force: true);
            }

            if (json is null)
            {
                LuminLayout.Gap(LuminTheme.SpaceXs);
                LuminWidgets.Caption(emptyReason ?? string.Empty);
            }
            else
            {
                ScheduleProfitAnalysis(json);
            }
        }

        var result = _profitResult;
        LuminLayout.Gap(LuminTheme.SpaceS);
        if (_profitLoading && result is null)
        {
            LuminFeedback.Loading("正在计算材料与售价…");
            return;
        }

        if (result is null)
            return;
        if (!result.Success)
        {
            LuminFeedback.Banner("profit-error", LuminTone.Bad, FormatItemNames(result.Error) ?? result.Error ?? "无法计算收益。");
            return;
        }

        DrawProfitSummary(result);
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawProfitProducts(result);
        LuminLayout.Gap(LuminTheme.SpaceS);
        DrawProfitMaterials(result);
        LuminLayout.Gap(LuminTheme.SpaceXs);
        LuminWidgets.Caption("收益 = 成品当前最低售价 × 数量 × 95%（扣 5% 税）- 材料花费。价格来自当前大区的交易板，时间为估算。");
    }

    private void DrawProfitPresetSelector()
    {
        var presets = _host.Presets;
        var preview = _profitPresetIndex is { } index && index >= 0 && index < presets.Count ? presets[index].Name : "请选择方案";
        ImGui.SetNextItemWidth(MathF.Min(ImGui.GetContentRegionAvail().X - LuminTheme.S(130), LuminTheme.S(300)));
        if (!ImGui.BeginCombo("##profitPreset", preview))
            return;
        for (var i = 0; i < presets.Count; i++)
        {
            if (ImGui.Selectable($"{presets[i].Name} · {presets[i].Orders.Count} 项##profit-preset-{presets[i].Id}", _profitPresetIndex == i))
                _profitPresetIndex = i;
        }

        if (presets.Count == 0)
            ImGui.TextColored(LuminTheme.TextMuted, "还没有本地方案。");
        ImGui.EndCombo();
    }

    /// <summary>Orders JSON of the chosen subject, or null with the reason it cannot be computed.</summary>
    private string? ProfitSubjectJson(out string? reason)
    {
        reason = null;
        if (_profitSubject == ProfitFromOrders)
        {
            if (_orders.Count == 0)
            {
                reason = "工作台里还没有订单；也可以切到“方案”计算一个方案。";
                return null;
            }

            return _orderJson;
        }

        var presets = _host.Presets;
        if (_profitPresetIndex is not { } index || index < 0 || index >= presets.Count)
        {
            reason = presets.Count == 0 ? "还没有本地方案。" : "选择一个方案后开始计算。";
            return null;
        }

        var orders = presets[index].Orders.Where(static o => o.Enabled).ToArray();
        if (orders.Length == 0)
        {
            reason = "这个方案没有启用的订单。";
            return null;
        }

        return JsonSerializer.Serialize(orders, JsonOptions);
    }

    /// <summary>Recomputes when the subject changed, after a short pause so edits do not refetch per keystroke.</summary>
    private void ScheduleProfitAnalysis(string json)
    {
        if (string.Equals(json, _profitKey, StringComparison.Ordinal))
            return;
        var now = MonotonicClock.UtcNow;
        if (!string.Equals(json, _pendingProfitKey, StringComparison.Ordinal))
        {
            _pendingProfitKey = json;
            _profitDueAt = now + (_profitKey is null ? TimeSpan.Zero : ProfitDebounce);
        }

        if (now >= _profitDueAt && !_host.IsOperationRunning)
            StartProfitAnalysis(json, force: false);
    }

    private void StartProfitAnalysis(string json, bool force)
    {
        _profitKey = json;
        _pendingProfitKey = null;
        _profitCts?.Cancel();
        _profitCts?.Dispose();
        var cts = new CancellationTokenSource();
        _profitCts = cts;
        var generation = Interlocked.Increment(ref _profitGeneration);
        _profitLoading = true;
        _ = Task.Run(async () =>
        {
            ProfitAnalysis result;
            try
            {
                result = await _host.AnalyzeProfitAsync(json, force, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "Profit analysis failed");
                result = ProfitAnalysis.Failed($"收益计算失败：{ex.Message}");
            }

            if (Interlocked.Read(ref _profitGeneration) != generation)
                return;
            _profitResult = result;
            _profitLoading = false;
        });
    }

    private void DrawProfitSummary(ProfitAnalysis result)
    {
        var profitTone = result.Profit > 0 ? LuminTone.Good : result.Profit < 0 ? LuminTone.Bad : LuminTone.Neutral;
        var units = result.Products.Sum(static p => p.Quantity);
        LuminFeedback.StatTiles("profit-summary",
        [
            new LuminStat("成品售价（税后）", $"{result.RevenueAfterTax:N0}", LuminTone.Info, $"税前 {result.Revenue:N0}"),
            new LuminStat("材料花费", $"{result.MaterialCost:N0}", LuminTone.Neutral,
                result.InventoryValue > 0 || result.InventoryValueIncomplete
                    ? $"按材料策略实际要买的材料\n另用背包材料，市价约 {result.InventoryValue:N0}{(result.InventoryValueIncomplete ? "+" : string.Empty)}"
                    : "按材料策略实际要买的材料"),
            new LuminStat("预计收益", $"{result.Profit:N0}", profitTone,
                (units > 0 ? $"每件约 {result.Profit / units:N0}" : string.Empty)
                + (result.InventoryValue > 0
                    ? $"\n背包材料按市价计入后约 {result.ProfitAfterInventory:N0}"
                    : string.Empty)),
            new LuminStat(
                result.MeasuredSteps > 0 ? "预计耗时（含实测）" : "预计耗时",
                UiFormat.Duration(result.Duration),
                LuminTone.Neutral,
                $"制作 {result.CraftSteps} 步 · 采集 {result.GatherSteps} 步 · 购买 {result.PurchaseSteps} 步"
                + (result.MeasuredSteps > 0
                    ? $"\n其中 {result.MeasuredSteps}/{result.TimedSteps} 个制作 / 采集步骤用的是你自己实际做过的耗时，其余按步数估算。"
                    : "\n历史记录里还没有这些配方的实际耗时，按步数估算。")),
        ], 150f);
        if (result.HasUnpriced)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Banner("profit-unpriced", LuminTone.Warn, "有物品在交易板上没有挂单或数量不够，合计可能偏低或偏高。");
        }

        if (_profitLoading)
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminFeedback.Loading("正在重新计算…");
        }
        else if (result.OldestQuoteAt is { } oldest)
        {
            LuminWidgets.Caption($"价格读取于 {FormatAge(oldest)}。");
        }
    }

    private void DrawProfitProducts(ProfitAnalysis result)
    {
        using var card = LuminLayout.Card("profit-products");
        LuminLayout.CardTitle("成品", FontAwesomeIcon.Gem);
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (!LuminTable.Begin("##profitProducts",
            [
                LuminColumn.Fill("物品", 2f),
                LuminColumn.Fixed("品质", 56),
                LuminColumn.Fixed("数量", 70, true),
                LuminColumn.Fixed("最低售价", 100, true),
                LuminColumn.Fixed("在售", 70, true),
                LuminColumn.Fixed("合计", 110, true),
            ]))
            return;

        foreach (var row in result.Products)
        {
            var item = _itemCatalog.Find(row.ItemId);
            LuminTable.PlainRow();
            ImGui.TableNextColumn();
            DrawItemIcon(item?.IconId ?? 0, LuminTheme.S(24), row.Hq);
            ImGui.SameLine(0, LuminTheme.S(8));
            ImGui.TextColored(LuminTheme.TextPrimary, item?.Name ?? $"物品 {row.ItemId}");
            ImGui.TableNextColumn();
            QualityCell(row.Hq);
            ImGui.TableNextColumn();
            LuminTable.NumberCell($"×{row.Quantity:N0}");
            ImGui.TableNextColumn();
            GilCell(row.UnitPrice);
            ImGui.TableNextColumn();
            LuminTable.NumberCell(row.ListingsAvailable > 0 ? $"{row.ListingsAvailable:N0}" : "—", LuminTheme.TextSecondary);
            ImGui.TableNextColumn();
            GilCell(row.Revenue);
        }

        LuminTable.End();
    }

    private void DrawProfitMaterials(ProfitAnalysis result)
    {
        using var card = LuminLayout.Card("profit-materials");
        LuminLayout.CardTitle("材料与来源", FontAwesomeIcon.SlidersH, "微调：改来源后自动重新计算，并保存到订单 / 方案");
        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (result.Materials.Count == 0 && result.Tree.Count == 0)
        {
            LuminWidgets.Caption("没有可显示的材料（成品没有制作配方，或计划里没有制作步骤）。");
            return;
        }

        if (result.Materials.Count > 0 && result.Materials.All(static r => r.Source == MaterialSourceType.Inventory))
        {
            LuminWidgets.Caption("背包里的材料已经够了，不需要采购、采集或制作；下面按交易板价格列出这些材料的价值。");
            LuminLayout.Gap(LuminTheme.SpaceXs);
        }

        var locked = _host.IsOperationRunning || _emergencyStop.IsTriggered;
        DrawProfitLadder(result.Ladder, locked);
        if (result.Tree.Count > 0)
        {
            var view = LuminWidgets.ChoicePills("##profit-view", ProfitViewLabels, _profitMaterialView, width: MathF.Min(ImGui.GetContentRegionAvail().X, LuminTheme.S(200)));
            if (view is { } picked)
                _profitMaterialView = picked;
            LuminLayout.Gap(LuminTheme.SpaceXs);
            if (_profitMaterialView == ProfitViewTree)
            {
                DrawProfitTree(result, locked);
                return;
            }
        }

        if (result.Materials.Count == 0)
        {
            LuminWidgets.Caption("计划里没有要准备的材料。");
            return;
        }

        if (!LuminTable.Begin("##profitMaterials",
            [
                LuminColumn.Fill("物品", 2f),
                LuminColumn.Fixed("品质", 56),
                LuminColumn.Fixed("数量", 70, true),
                LuminColumn.Fixed("来源", 150),
                LuminColumn.Fixed("最低单价", 96, true),
                LuminColumn.Fixed("买入要花", 110, true),
            ]))
            return;

        foreach (var row in result.Materials)
        {
            using var id = LuminScope.Id($"{row.ItemId}-{row.Hq}-{row.Source}");
            var item = _itemCatalog.Find(row.ItemId);
            LuminTable.PlainRow();
            ImGui.TableNextColumn();
            DrawItemIcon(item?.IconId ?? 0, LuminTheme.S(24), row.Hq);
            ImGui.SameLine(0, LuminTheme.S(8));
            ImGui.TextColored(LuminTheme.TextPrimary, item?.Name ?? $"物品 {row.ItemId}");
            ImGui.TableNextColumn();
            QualityCell(row.Hq);
            ImGui.TableNextColumn();
            LuminTable.NumberCell($"×{row.Quantity:N0}");
            ImGui.TableNextColumn();
            using (LuminScope.Disabled(locked))
                DrawMaterialSourceCombo(row);
            ImGui.TableNextColumn();
            GilCell(row.UnitPrice);
            ImGui.TableNextColumn();
            GilCell(row.MarketValue, row.Source == MaterialSourceType.MarketBoard ? null : LuminTheme.TextMuted);
        }

        LuminTable.End();
        LuminWidgets.Caption("“自动”按材料策略决定；“买入要花”是这些材料全部从交易板买的价格，方便和采集 / 制作比较。来源为“背包”的材料不花钱，不计入材料花费。");
    }

    private void DrawMaterialSourceCombo(ProfitMaterialRow row)
    {
        var options = ChoosableSources(row.ItemId, row.Options);
        if (!options.Craft && !options.Gather && !options.Vendor)
        {
            // Only buying is possible; nothing to choose.
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(LuminTheme.TextSecondary, MaterialSourceLabel(row.Source == MaterialSourceType.Vendor ? row.Source : MaterialSourceType.MarketBoard));
            return;
        }

        var label = row.Overridden ? MaterialSourceChoice(row.Pinned) : $"自动（{MaterialSourceLabel(row.Source)}）";
        ImGui.SetNextItemWidth(-1);
        if (!ImGui.BeginCombo("##source", label))
            return;

        if (ImGui.Selectable("自动", !row.Overridden))
            SetMaterialSource(row.ItemId, null);
        if (options.Market && ImGui.Selectable("购买", row.Pinned == MaterialSourceType.MarketBoard))
            SetMaterialSource(row.ItemId, MaterialSourceType.MarketBoard);
        if (options.Vendor && ImGui.Selectable(VendorChoiceLabel(row.ItemId), row.Pinned == MaterialSourceType.Vendor))
            SetMaterialSource(row.ItemId, MaterialSourceType.Vendor);
        if (options.Gather && ImGui.Selectable("采集", row.Pinned == MaterialSourceType.Gather))
            SetMaterialSource(row.ItemId, MaterialSourceType.Gather);
        if (options.Craft && ImGui.Selectable(MaterialSourceChoice(MaterialSourceType.Craft), row.Pinned == MaterialSourceType.Craft))
            SetMaterialSource(row.ItemId, MaterialSourceType.Craft);
        if (options.Craft && ImGui.Selectable(MaterialSourceChoice(MaterialSourceType.GatherThenCraft), row.Pinned == MaterialSourceType.GatherThenCraft))
            SetMaterialSource(row.ItemId, MaterialSourceType.GatherThenCraft);
        ImGui.EndCombo();
    }

    private static string MaterialSourceLabel(MaterialSourceType source) => source switch
    {
        MaterialSourceType.MarketBoard => "购买",
        MaterialSourceType.Vendor => "NPC",
        MaterialSourceType.Gather => "采集",
        MaterialSourceType.Craft => "制作",
        MaterialSourceType.Inventory => "背包",
        _ => UiText.MaterialSource(source),
    };

    /// <summary>Pins (or with null, releases) one material's source on every order of the subject.</summary>
    private void SetMaterialSource(uint itemId, MaterialSourceType? source)
    {
        ApplyProfitPins(new Dictionary<uint, MaterialSourceType?> { [itemId] = source });
        var name = _itemCatalog.Find(itemId)?.Name ?? $"物品 {itemId}";
        _statusMessage = source is { } chosen ? $"{name} 改为{MaterialSourceLabel(chosen)}。" : $"{name} 改回自动选择来源。";
    }

    /// <summary>Writes source pins (null releases one) to every order of the subject and saves them.</summary>
    private void ApplyProfitPins(IReadOnlyDictionary<uint, MaterialSourceType?> pins)
    {
        static void Apply(Dictionary<uint, MaterialSourceType> overrides, IReadOnlyDictionary<uint, MaterialSourceType?> pins)
        {
            foreach (var (itemId, source) in pins)
            {
                if (source is { } pinned)
                    overrides[itemId] = pinned;
                else
                    overrides.Remove(itemId);
            }
        }

        if (_profitSubject == ProfitFromOrders)
        {
            foreach (var order in _orders)
                Apply(order.MaterialSourceOverrides, pins);
            RebuildJson();
        }
        else if (_profitPresetIndex is { } index && index >= 0 && index < _host.Presets.Count)
        {
            var preset = _host.Presets[index];
            foreach (var order in preset.Orders)
                Apply(order.MaterialSourceOverrides, pins);
            preset.UpdatedAtUtc = DateTime.UtcNow;
            _host.SavePresets();
        }
    }

    /// <summary>The source pins the subject's orders carry now (merged like the analysis merges them).</summary>
    private Dictionary<uint, MaterialSourceType> ProfitSubjectPins()
    {
        var merged = new Dictionary<uint, MaterialSourceType>();
        IEnumerable<Dictionary<uint, MaterialSourceType>> pins = _profitSubject == ProfitFromOrders
            ? _orders.Select(static o => o.MaterialSourceOverrides)
            : _profitPresetIndex is { } index && index >= 0 && index < _host.Presets.Count
                ? _host.Presets[index].Orders.Where(static o => o.Enabled).Select(static o => o.MaterialSourceOverrides)
                : [];
        foreach (var overrides in pins)
        {
            foreach (var (itemId, source) in overrides)
                merged[itemId] = source;
        }

        return merged;
    }

    private static void QualityCell(bool hq)
        => ImGui.TextColored(hq ? LuminPalette.ToneText(LuminTone.Accent) : LuminTheme.TextMuted, hq ? "HQ" : "NQ");

    private static void GilCell(long? gil, Vector4? color = null)
        => LuminTable.NumberCell(gil is { } value ? $"{value:N0}" : "—", color ?? (gil is null ? LuminTheme.TextMuted : LuminTheme.TextPrimary));

    private void DisposeProfit()
    {
        _profitCts?.Cancel();
        _profitCts?.Dispose();
        _profitCts = null;
    }
}
