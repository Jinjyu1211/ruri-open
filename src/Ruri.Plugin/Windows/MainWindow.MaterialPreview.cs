using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Ruri.Core.Catalog;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Preview;
using Ruri.Planning;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using Ruri.Core.Timing;

namespace Ruri.Windows;

// Direct-material preview for the selected item plus the lazily computed recursive tree.
public sealed partial class MainWindow
{
    // Cached inventory snapshot (250 ms) and its version for preview invalidation.
    private static readonly TimeSpan InventoryCacheInterval = TimeSpan.FromMilliseconds(250);
    private InventorySnapshot? _inventorySnapshot;
    private DateTime _inventorySnapshotAt;
    private long _inventoryVersion;

    // Material preview cache: rebuilt only when selection inputs change.
    private long _lastPreviewInventoryVersion = -1;
    private uint _lastPreviewItemId;
    private int _lastPreviewQuantity;
    private bool _lastPreviewHq;
    private bool _lastPreviewCollectable;
    private bool _lastPreviewTargetMode;
    private uint? _lastPreviewRecipeId;
    private OrderSourceIntent _lastPreviewSource;
    private MaterialPreview? _preview;

    // Recursive dependency tree (computed on the thread pool, never awaited on the UI thread).
    private bool _recursiveTreeRequested;
    private volatile bool _recursiveTreeLoading;
    private volatile ExpansionResult? _recursiveTree;
    private long _recursiveTreeGeneration;
    private CancellationTokenSource? _recursiveTreeCts;

    private static readonly MaterialSourceType[] MaterialSourceCandidates =
    [
        MaterialSourceType.Unknown,
        MaterialSourceType.Craft,
        MaterialSourceType.GatherThenCraft,
        MaterialSourceType.Gather,
        MaterialSourceType.Vendor,
        MaterialSourceType.MarketBoard,
    ];

    private void DrawMaterialPreview()
    {
        var preview = _preview;
        if (preview == null)
            return;

        switch (preview.State)
        {
            case MaterialPreviewState.NoRecipe:
                LuminWidgets.TextWrapped(LuminTheme.TextSecondary, preview.ErrorMessage ?? "该来源不需要制作材料。");
                return;
            case MaterialPreviewState.InventoryUnavailable:
                LuminFeedback.Banner("inventory-unavailable", LuminTone.Bad, preview.ErrorMessage ?? "库存不可用。");
                return;
            case MaterialPreviewState.InvalidRequest:
                LuminFeedback.Banner("preview-invalid", LuminTone.Warn, preview.ErrorMessage ?? "当前设置无法生成材料预览。");
                return;
        }

        LuminWidgets.TextWrapped(
            LuminTheme.TextSecondary,
            preview.Materials.Count == 0
                ? $"需要制作 {preview.CraftCount} 次（共 {preview.ProducedOutput} 个）；该配方无需材料。"
                : $"需要制作 {preview.CraftCount} 次（共 {preview.ProducedOutput} 个），直接材料如下。");
        if (preview.Materials.Count == 0)
            return;

        var deficits = preview.Materials.Count(material => material.Deficit > 0);
        if (deficits > 0)
            LuminFeedback.Chip($"{deficits} 种材料有缺口", LuminTone.Warn, FontAwesomeIcon.ExclamationTriangle);
        else
            LuminFeedback.Chip("材料齐全", LuminTone.Good, FontAwesomeIcon.CheckCircle);

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (LuminWidgets.Switch(
                "优先使用背包物品",
                _newUseBagMaterials
                    ? "背包里有的材料先用，不够的再采集 / 制作 / 购买。"
                    : "不用背包里现成的：能采集的全部采集，能制作的中间材料重新制作；只能购买的照旧先用背包。",
                ref _newUseBagMaterials))
            ResetRecursiveTree();

        var compact = LuminTheme.ToDesign(ImGui.GetContentRegionAvail().X) < 560;
        var rowHeight = MathF.Max(ImGui.GetFrameHeight(), LuminTheme.S(LuminTheme.RowIconSize)) + LuminTheme.S(12);
        var columns = compact
            ? new[]
            {
                LuminColumn.Fill("材料", 2f),
                LuminColumn.Fixed("需要", 52, true),
                LuminColumn.Fixed("库存", 70, true),
                LuminColumn.Fixed("缺口", 52, true),
                LuminColumn.Fixed("来源", 136),
            }
            : new[]
            {
                LuminColumn.Fill("材料", 2.2f),
                LuminColumn.Fixed("需要", 52, true),
                LuminColumn.Fixed("NQ", 48, true),
                LuminColumn.Fixed("HQ", 48, true),
                LuminColumn.Fixed("总计", 52, true),
                LuminColumn.Fixed("缺口", 56, true),
                LuminColumn.Fixed("来源", 170),
            };
        var tableHeight = Math.Clamp(
            ImGui.GetTextLineHeight() + LuminTheme.S(18) + preview.Materials.Count * rowHeight,
            LuminTheme.S(120),
            LuminTheme.S(380));
        if (LuminTable.Begin("##materialPreview", columns, tableHeight))
        {
            foreach (var material in preview.Materials)
            {
                var entry = _itemCatalog.Find(material.ItemId);
                using var id = LuminScope.Id((int)material.ItemId);
                LuminTable.PlainRow(rowHeight);
                ImGui.TableSetColumnIndex(0);
                DrawItemIcon(entry?.IconId ?? 0, LuminTheme.S(LuminTheme.RowIconSize));
                ImGui.SameLine(0, LuminTheme.S(8));
                ImGui.AlignTextToFramePadding();
                LuminWidgets.TextEllipsis(LuminTheme.TextPrimary, entry?.Name ?? $"物品 #{material.ItemId}");

                var deficitColor = material.Deficit == 0
                    ? LuminPalette.ToneText(LuminTone.Good)
                    : material.Deficit * 2 >= material.Required
                        ? LuminPalette.ToneText(LuminTone.Bad)
                        : LuminPalette.ToneText(LuminTone.Warn);
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                LuminTable.NumberCell(material.Required.ToString("N0"));
                if (compact)
                {
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    LuminTable.NumberCell(material.HqAvailable > 0
                        ? $"{material.TotalAvailable:N0}/{material.HqAvailable:N0}"
                        : material.TotalAvailable.ToString("N0"), LuminTheme.TextSecondary);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip($"总数 {material.TotalAvailable} / NQ {material.NqAvailable} / HQ {material.HqAvailable}");
                }
                else
                {
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    LuminTable.NumberCell(material.NqAvailable.ToString("N0"), LuminTheme.TextSecondary);
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    LuminTable.NumberCell(material.HqAvailable.ToString("N0"), LuminTheme.TextSecondary);
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    LuminTable.NumberCell(material.TotalAvailable.ToString("N0"));
                }

                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                LuminTable.NumberCell(material.Deficit == 0 ? "—" : material.Deficit.ToString("N0"), deficitColor);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(material.Deficit == 0
                        ? "库存足够"
                        : $"还缺 {material.Deficit}；总数 {material.TotalAvailable} / NQ {material.NqAvailable} / HQ {material.HqAvailable}");

                ImGui.TableNextColumn();
                DrawMaterialSourceCombo(material.ItemId, entry);
            }

            LuminTable.End();
        }

        if (_newMaterialSourceOverrides.Values.Contains(MaterialSourceType.MarketBoard))
        {
            LuminLayout.Gap(LuminTheme.SpaceXs);
            LuminLayout.FormRow("交易板单价上限", 110f);
            LuminInputs.QuantityStepper("newMaterialMaxPrice", ref _newMaxUnitPrice, 0, int.MaxValue, 110f, 100, 1000);
            LuminLayout.FormHint("0 表示不设上限，购买当前最低价。", 110f);
        }

        LuminLayout.Gap(LuminTheme.SpaceXs);
        if (ImGui.CollapsingHeader("递归材料树（展开计算完整依赖）##recursiveTree"))
        {
            if (!_recursiveTreeRequested)
            {
                _recursiveTreeRequested = true;
                _recursiveTreeLoading = true;
                StartRecursiveTree();
            }

            if (_recursiveTreeLoading)
                LuminFeedback.Loading("正在计算递归依赖…");
            else if (_recursiveTree is { SubOrders.Count: > 0 })
            {
                foreach (var subOrder in _recursiveTree.SubOrders)
                    DrawRecursiveSubOrder(subOrder, 0);
            }
            else
                LuminWidgets.Caption("无递归依赖。");
        }
    }

    private void DrawMaterialSourceCombo(uint itemId, ItemCatalogEntry? item)
    {
        var craftable = _recipeProvider.FindRecipes(itemId).Count > 0;
        var gatherable = item?.IsGatherable == true;
        var vendorSold = _host.VendorCatalog.IsSoldByVendor(itemId);
        if (item != null && !craftable && !gatherable && !vendorSold)
        {
            // Neither craftable nor gatherable: the only route is buying, which the planner
            // picks on its own; there is nothing to choose.
            _newMaterialSourceOverrides.Remove(itemId);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(LuminTheme.TextSecondary, "购买");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("不能采集也不能制作，只能购买。");
            return;
        }

        var source = _newMaterialSourceOverrides.GetValueOrDefault(itemId, MaterialSourceType.Unknown);
        if (source is MaterialSourceType.Craft or MaterialSourceType.GatherThenCraft && !craftable
            || source == MaterialSourceType.Gather && !gatherable
            || source == MaterialSourceType.Vendor && !vendorSold && _host.VendorCatalog.IsInitialized)
        {
            source = MaterialSourceType.Unknown;
            _newMaterialSourceOverrides.Remove(itemId);
        }

        var previewLabel = source == MaterialSourceType.Unknown
            ? $"自动（{(item == null ? "未知" : GetSourceLabel(item))}）"
            : MaterialSourceChoice(source);
        ImGui.SetNextItemWidth(-1);
        if (!ImGui.BeginCombo($"##materialSource{itemId}", previewLabel))
            return;

        foreach (var candidate in MaterialSourceCandidates)
        {
            var available = candidate switch
            {
                MaterialSourceType.Craft or MaterialSourceType.GatherThenCraft => craftable,
                MaterialSourceType.Gather => gatherable,
                // Unknown catalog (game data still loading) keeps the old manual choice.
                MaterialSourceType.Vendor => vendorSold || !_host.VendorCatalog.IsInitialized,
                _ => true,
            };
            var selected = source == candidate;
            using (LuminScope.Disabled(!available))
            {
                var label = candidate == MaterialSourceType.Vendor && vendorSold
                    ? VendorChoiceLabel(itemId)
                    : MaterialSourceChoice(candidate);
                if (ImGui.Selectable(label, selected) && available)
                {
                    if (candidate == MaterialSourceType.Unknown)
                        _newMaterialSourceOverrides.Remove(itemId);
                    else
                        _newMaterialSourceOverrides[itemId] = candidate;
                    ResetRecursiveTree();
                }
            }

            if (selected)
                ImGui.SetItemDefaultFocus();
        }

        ImGui.EndCombo();
    }

    /// <summary>Source names in the choice lists; shared with the profit page.</summary>
    /// <summary>"NPC 商店（金币 120 · 利姆萨·罗敏萨下层甲板 艾恩盖兰德）" for the source pickers.</summary>
    private string VendorChoiceLabel(uint itemId)
    {
        var offer = _host.VendorCatalog.BestGilOffer(itemId)
                    ?? _host.VendorCatalog.GetOffers(itemId).FirstOrDefault();
        if (offer is null)
            return UiText.MaterialSource(MaterialSourceType.Vendor);
        var cost = offer.ReceiveCount > 1
            ? $"{offer.CostItemName} {offer.Cost:N0}/{offer.ReceiveCount}个"
            : $"{offer.CostItemName} {offer.Cost:N0}";
        var where = string.Join(' ', new[] { offer.TerritoryName, offer.NpcName }.Where(static part => !string.IsNullOrWhiteSpace(part)));
        return where.Length == 0 ? $"NPC 商店（{cost}）" : $"NPC 商店（{cost} · {where}）";
    }

    private static string MaterialSourceChoice(MaterialSourceType source) => source switch
    {
        MaterialSourceType.Craft => "制作（用背包材料）",
        MaterialSourceType.GatherThenCraft => "采集后制作",
        _ => UiText.MaterialSource(source),
    };

    private void DrawRecursiveSubOrder(ExpandedSubOrder node, int depth)
    {
        var name = _itemCatalog.Find(node.ItemId)?.Name ?? $"物品 #{node.ItemId}";
        if (depth > 0)
            ImGui.Indent(LuminTheme.S(16) * Math.Min(depth, 8));
        LuminIcons.Inline(depth == 0 ? FontAwesomeIcon.ChevronRight : FontAwesomeIcon.Minus, LuminTheme.TextMuted);
        ImGui.SameLine(0, LuminTheme.S(6));
        ImGui.TextColored(LuminTheme.TextPrimary, $"{name} ×{node.Quantity:N0}");
        ImGui.SameLine(0, LuminTheme.S(8));
        ImGui.TextColored(LuminTheme.TextMuted, $"#{node.ItemId} · {UiText.MaterialSource(node.Source)}");
        if (depth > 0)
            ImGui.Unindent(LuminTheme.S(16) * Math.Min(depth, 8));
        foreach (var dependency in node.Dependencies)
            DrawRecursiveSubOrder(dependency, depth + 1);
    }

    private void EnsureInventorySnapshot()
    {
        var now = MonotonicClock.UtcNow;
        if (_inventorySnapshot != null && now - _inventorySnapshotAt < InventoryCacheInterval)
            return;

        _inventorySnapshotAt = now;
        _inventorySnapshot = _host.InventoryProvider.GetSnapshot();
        _inventoryVersion++;
    }

    private void EnsurePreview()
    {
        var selected = _selectedItem;
        if (selected == null)
        {
            _preview = null;
            return;
        }

        var targetMode = _newSkipIfEnough && !_newCollectable;
        var usesCrafting = _newSourceIntent is OrderSourceIntent.Automatic or OrderSourceIntent.Craft;
        var recipe = usesCrafting && _newPreferredRecipeId.HasValue
            ? _recipeProvider.GetRecipe(_newPreferredRecipeId.Value)
            : null;
        if (usesCrafting)
            recipe ??= _recipeProvider.FindRecipes(selected.ItemId).FirstOrDefault();
        var snapshot = _inventorySnapshot ?? new InventorySnapshot
        {
            IsAvailable = false,
            UnavailableReason = "库存尚未读取",
        };

        if (_preview != null
            && _lastPreviewItemId == selected.ItemId
            && _lastPreviewQuantity == _newQuantity
            && _lastPreviewHq == _newHq
            && _lastPreviewCollectable == _newCollectable
            && _lastPreviewTargetMode == targetMode
            && _lastPreviewRecipeId == recipe?.RecipeId
            && _lastPreviewSource == _newSourceIntent
            && _lastPreviewInventoryVersion == _inventoryVersion)
        {
            return;
        }

        _preview = MaterialPreviewCalculator.Calculate(
            selected.ItemId,
            _newQuantity,
            _newHq,
            _newCollectable,
            targetMode ? AmountMode.Restock : AmountMode.Absolute,
            recipe,
            snapshot);
        _lastPreviewItemId = selected.ItemId;
        _lastPreviewQuantity = _newQuantity;
        _lastPreviewHq = _newHq;
        _lastPreviewCollectable = _newCollectable;
        _lastPreviewTargetMode = targetMode;
        _lastPreviewRecipeId = recipe?.RecipeId;
        _lastPreviewSource = _newSourceIntent;
        _lastPreviewInventoryVersion = _inventoryVersion;
    }

    private void ResetRecursiveTree()
    {
        Interlocked.Increment(ref _recursiveTreeGeneration);
        _recursiveTreeCts?.Cancel();
        _recursiveTreeCts?.Dispose();
        _recursiveTreeCts = null;
        _recursiveTreeRequested = false;
        _recursiveTreeLoading = false;
        _recursiveTree = null;
    }

    /// <summary>
    /// Captures the request on the UI thread (the draft collections are UI-owned), then
    /// expands on the thread pool: the expander runs synchronously until its first await,
    /// which used to happen inside Draw. A newer request cancels the older one and the
    /// generation guard keeps a late result from overwriting the current tree.
    /// </summary>
    private void StartRecursiveTree()
    {
        var selected = _selectedItem;
        var snapshot = _inventorySnapshot;
        if (selected == null || snapshot is not { IsAvailable: true })
        {
            _recursiveTreeLoading = false;
            return;
        }

        var order = new Order
        {
            ItemId = selected.ItemId,
            Quantity = Math.Clamp(_newQuantity, 1, 999_999),
            Hq = _newHq,
            Collectable = _newCollectable,
            SkipIfEnough = _newSkipIfEnough && !_newCollectable,
            PreferredRecipeId = _newPreferredRecipeId,
            SourceIntent = _newSourceIntent,
            FishingPresetName = string.IsNullOrWhiteSpace(_newFishingPresetName) ? null : _newFishingPresetName.Trim(),
            MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>(_newMaterialSourceOverrides),
            FreshGatherMaterialIds = [.. _newMaterialSourceOverrides.Where(pin => pin.Value == MaterialSourceType.Gather).Select(pin => pin.Key)],
            MaxUnitPrice = _newMaxUnitPrice,
            FreshMaterials = !_newUseBagMaterials,
        };
        _recursiveTreeCts?.Cancel();
        _recursiveTreeCts?.Dispose();
        var cancellation = new CancellationTokenSource();
        _recursiveTreeCts = cancellation;
        var token = cancellation.Token;
        var generation = Interlocked.Increment(ref _recursiveTreeGeneration);
        _ = Task.Run(() => ExpandRecursiveTreeAsync(order, snapshot, generation, token));
    }

    private async Task ExpandRecursiveTreeAsync(Order order, InventorySnapshot snapshot, long generation, CancellationToken cancellationToken)
    {
        ExpansionResult? result = null;
        try
        {
            result = await _orchestrator.ExpandPreviewAsync(order, snapshot, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "Failed to expand recursive material tree.");
        }
        finally
        {
            // A newer request (selection or source change) owns the flags now.
            if (generation == Interlocked.Read(ref _recursiveTreeGeneration))
            {
                _recursiveTree = result;
                _recursiveTreeLoading = false;
            }
        }
    }
}
