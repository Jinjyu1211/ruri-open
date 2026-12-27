using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Planning;

public sealed class OrderExpander : IOrderExpander
{
    private const int MaxDependencyDepth = 64;
    private readonly IRecipeProvider _recipeProvider;
    private readonly IMaterialSourceClassifier? _sourceClassifier;

    public OrderExpander(
        IRecipeProvider recipeProvider,
        IMaterialSourceClassifier? sourceClassifier = null)
    {
        _recipeProvider = recipeProvider;
        _sourceClassifier = sourceClassifier;
    }

    public Task<ExpansionResult> ExpandAsync(Order order, InventorySnapshot inventory)
        => ExpandAsync(new[] { order }, inventory, RecipeSelectionContext.Unrestricted);

    public Task<ExpansionResult> ExpandAsync(
        Order order,
        InventorySnapshot inventory,
        RecipeSelectionContext selectionContext)
        => ExpandAsync(new[] { order }, inventory, selectionContext);

    public Task<ExpansionResult> ExpandAsync(IReadOnlyList<Order> orders, InventorySnapshot inventory)
        => ExpandAsync(orders, inventory, RecipeSelectionContext.Unrestricted);

    public Task<ExpansionResult> ExpandAsync(
        IReadOnlyList<Order> orders,
        InventorySnapshot inventory,
        RecipeSelectionContext selectionContext)
    {
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(selectionContext);

        if (!inventory.IsAvailable)
        {
            return Task.FromResult(new ExpansionResult
            {
                Success = false,
                ErrorMessage = inventory.UnavailableReason ?? "读不到背包",
            });
        }

        var ledger = new InventoryLedger(inventory);
        var subOrders = new List<ExpandedSubOrder>();
        var errors = new List<string>();

        foreach (var order in orders)
        {
            if (order.ItemId == 0 || order.Quantity <= 0)
            {
                errors.Add($"无效订单：物品 {order.ItemId}，数量 {order.Quantity}");
                continue;
            }
            if (!Enum.IsDefined(order.SourceIntent))
            {
                errors.Add($"物品 {order.ItemId} 的来源设置无效（{(int)order.SourceIntent}）");
                continue;
            }
            if (order.Collectable && order.SkipIfEnough)
            {
                errors.Add(
                    $"物品 {order.ItemId} 是收藏品订单，不能用“补到目标数量”");
                continue;
            }
            if (order.PreferredClassJobId.HasValue
                && (order.SourceIntent != OrderSourceIntent.Craft
                    || order.PreferredClassJobId.Value is < 8 or > 15))
            {
                errors.Add($"物品 {order.ItemId} 指定的制作职业无效");
                continue;
            }
            if (order.SourceIntent is OrderSourceIntent.Gather or OrderSourceIntent.Fisher
                && (order.PreferredRecipeId.HasValue || order.QuickSynth))
            {
                errors.Add(
                    $"物品 {order.ItemId} 指定了来源 {order.SourceIntent}，不能再用配方或简易制作");
                continue;
            }

            // A failed order must not consume inventory needed by a later independent order.
            var transaction = ledger.Clone();
            var errorCount = errors.Count;
            var root = ExpandRecursive(
                order.ItemId,
                order.Quantity,
                order.Hq,
                order.Collectable,
                order.QuickSynth,
                order.PreferredRecipeId,
                order.SourceIntent,
                order.MaterialSourceOverrides,
                order.FreshGatherMaterialIds,
                order.MaterialQualityOverrides,
                order.MaterialFallbackPolicies,
                order.MaxUnitPrice,
                order.MaterialMaxUnitPrices,
                order.MaterialMarketTargets,
                order.PreferredClassJobId,
                order.FishingPresetName,
                order.SkipIfEnough,
                selectionContext,
                transaction,
                new HashSet<uint>(),
                errors,
                depth: 0,
                isIntermediate: false,
                freshSubtree: order.FreshMaterials,
                freshStock: order.FreshMaterials);

            subOrders.Add(root);
            if (errors.Count == errorCount)
                ledger = transaction;
        }

        return Task.FromResult(new ExpansionResult
        {
            Success = errors.Count == 0,
            ErrorMessage = errors.Count == 0 ? null : string.Join("; ", errors),
            SubOrders = subOrders,
        });
    }

    /// <summary>
    /// Whether a material is made in full instead of taking bag stock first. Only with "use bag
    /// items first" switched off (or an explicit fresh-gather list): then gathered and crafted NQ
    /// materials are made fresh, while HQ needs and buy-only materials still use the bag.
    /// A "gather" / "gather then craft" pin alone only picks the source of the shortfall.
    /// </summary>
    private bool IsFresh(
        uint itemId,
        bool requireHq,
        bool freshStock,
        IReadOnlyDictionary<uint, MaterialSourceType> sourceOverrides,
        IReadOnlyCollection<uint> freshGatherMaterials)
    {
        if (sourceOverrides.GetValueOrDefault(itemId, MaterialSourceType.Unknown) == MaterialSourceType.Gather
            && freshGatherMaterials.Contains(itemId))
            return true;

        return freshStock
            && !requireHq
            && (IsGatherable(itemId) || _recipeProvider.FindRecipes(itemId).Count > 0);
    }

    private bool IsGatherable(uint itemId)
        => _sourceClassifier?.Classify(itemId) == MaterialSourceType.Gather;

    private ExpandedSubOrder ExpandRecursive(
        uint itemId,
        int quantity,
        bool requireHq,
        bool collectable,
        bool quickSynth,
        uint? preferredRecipeId,
        OrderSourceIntent sourceIntent,
        IReadOnlyDictionary<uint, MaterialSourceType> sourceOverrides,
        IReadOnlyCollection<uint> freshGatherMaterials,
        IReadOnlyDictionary<uint, bool> qualityOverrides,
        IReadOnlyDictionary<uint, MaterialFallbackPolicy> fallbackPolicies,
        int maxUnitPrice,
        IReadOnlyDictionary<uint, int> materialMaxUnitPrices,
        IReadOnlyList<MarketPurchaseTarget> materialMarketTargets,
        uint? preferredClassJobId,
        string? fishingPresetName,
        bool useAvailableStock,
        RecipeSelectionContext selectionContext,
        InventoryLedger ledger,
        HashSet<uint> dependencyPath,
        List<string> errors,
        int depth,
        bool isIntermediate,
        bool freshSubtree,
        bool freshStock)
    {
        if (depth > MaxDependencyDepth)
        {
            errors.Add($"物品 {itemId} 的依赖层级超过上限");
            return Unsupported(itemId, quantity, requireHq, collectable, quickSynth);
        }

        var consumed = useAvailableStock ? ledger.Consume(itemId, quantity, requireHq) : 0;
        var deficit = quantity - consumed;
        if (deficit == 0)
        {
            return new ExpandedSubOrder
            {
                ItemId = itemId,
                Quantity = quantity,
                ProducedQuantity = quantity,
                RequireHq = requireHq,
                Collectable = collectable,
                QuickSynth = quickSynth,
                Source = MaterialSourceType.Inventory,
            };
        }

        if (!dependencyPath.Add(itemId))
        {
            errors.Add($"物品 {itemId} 存在循环依赖");
            return Unsupported(itemId, deficit, requireHq, collectable, quickSynth);
        }

        try
        {
            var configuredSource = sourceOverrides.GetValueOrDefault(itemId, MaterialSourceType.Unknown);
            // Below a "gather then craft" material every gatherable material is gathered and every
            // craftable one crafted, whatever the planner picked; HQ needs keep the normal route.
            // The order's own item is never forced: its source intent and pin decide.
            var forceFresh = freshSubtree && isIntermediate && !requireHq;
            var forcedSource = forceFresh && IsGatherable(itemId)
                ? MaterialSourceType.Gather
                : configuredSource == MaterialSourceType.GatherThenCraft
                  || forceFresh && _recipeProvider.FindRecipes(itemId).Count > 0
                    ? MaterialSourceType.Craft
                    : configuredSource != MaterialSourceType.Unknown
                        ? configuredSource
                        : sourceIntent == OrderSourceIntent.Purchase
                            ? MaterialSourceType.MarketBoard
                            : MaterialSourceType.Unknown;
            var freshBelow = freshSubtree || configuredSource == MaterialSourceType.GatherThenCraft;
            var itemMaxUnitPrice = materialMaxUnitPrices.TryGetValue(itemId, out var configuredMaxUnitPrice)
                ? configuredMaxUnitPrice
                : maxUnitPrice;
            var marketTarget = materialMarketTargets.FirstOrDefault(target
                => target.ItemId == itemId && target.Hq == requireHq);
            var fallbackPolicy = fallbackPolicies.TryGetValue(itemId, out var configuredFallback)
                ? NormalizeFallbackPolicy(configuredFallback, itemId, requireHq)
                : new MaterialFallbackPolicy();

            if (forcedSource is MaterialSourceType.Vendor or MaterialSourceType.MarketBoard or MaterialSourceType.Gather)
            {
                var forcedExternal = TryExpandForcedSource(
                    itemId,
                    deficit,
                    requireHq,
                    collectable,
                    quickSynth,
                    forcedSource,
                    itemMaxUnitPrice,
                    marketTarget,
                    fallbackPolicy,
                    ledger,
                    errors,
                    fishingPresetName);
                if (forcedExternal != null)
                    return forcedExternal;

                return Unsupported(itemId, deficit, requireHq, collectable, quickSynth);
            }

            if (sourceIntent is OrderSourceIntent.Gather or OrderSourceIntent.Fisher)
            {
                var forcedExternal = TryExpandExternalSource(
                    itemId,
                    deficit,
                    requireHq,
                    collectable,
                    quickSynth,
                    ledger,
                    errors,
                    requiredGatheringIntent: sourceIntent,
                    fishingPresetName: fishingPresetName);
                if (forcedExternal != null)
                    return forcedExternal;

                errors.Add($"物品 {itemId} 不支持指定的「{sourceIntent}」来源");
                return Unsupported(itemId, deficit, requireHq, collectable, quickSynth);
            }

            if (sourceIntent == OrderSourceIntent.Automatic
                && !preferredRecipeId.HasValue
                && _recipeProvider.FindRecipes(itemId).Count == 0)
            {
                var external = TryExpandExternalSource(
                    itemId,
                    deficit,
                    requireHq,
                    collectable,
                    quickSynth,
                    ledger,
                    errors,
                    requiredGatheringIntent: null,
                    fishingPresetName: fishingPresetName);
                if (external != null)
                    return external;
            }

            var recipe = SelectRecipe(
                itemId,
                preferredRecipeId,
                requireHq,
                collectable,
                quickSynth,
                preferredClassJobId,
                selectionContext,
                errors);
            if (recipe == null)
                return Unsupported(itemId, deficit, requireHq, collectable, quickSynth);

            // Root orders remain user-controlled. NQ, non-collectable intermediate crafts can
            // safely use quick synthesis when the selected client recipe supports it.
            quickSynth = quickSynth
                         || (isIntermediate && !requireHq && !collectable && recipe.CanQuickSynth);

            if (recipe.AmountResult <= 0)
            {
                errors.Add($"配方 {recipe.RecipeId} 的产出数量无效（{recipe.AmountResult}）");
                return Unsupported(itemId, deficit, requireHq, collectable, quickSynth);
            }

            int craftCount;
            int producedQuantity;
            try
            {
                craftCount = DivideRoundUp(deficit, recipe.AmountResult);
                producedQuantity = checked(craftCount * recipe.AmountResult);
            }
            catch (OverflowException)
            {
                errors.Add($"配方 {recipe.RecipeId} 的产出数量溢出");
                return Unsupported(itemId, deficit, requireHq, collectable, quickSynth);
            }
            var dependencies = new List<ExpandedSubOrder>();
            var errorCount = errors.Count;

            foreach (var (ingredientId, ingredientQuantity) in recipe.Ingredients)
            {
                if (ingredientId == 0 || ingredientQuantity <= 0)
                    continue;

                int requiredIngredientQuantity;
                try
                {
                    requiredIngredientQuantity = checked(ingredientQuantity * craftCount);
                }
                catch (OverflowException)
                {
                    errors.Add($"配方 {recipe.RecipeId} 的材料数量溢出");
                    continue;
                }

                var qualityMetadata = recipe.IngredientQuality.FirstOrDefault(
                    ingredient => ingredient.ItemId == ingredientId);
                var ingredientCanHq = qualityMetadata?.CanBeHq == true;
                var ingredientRequireHq = qualityOverrides.TryGetValue(
                    ingredientId,
                    out var configuredQuality)
                    ? configuredQuality
                    : requireHq && ingredientCanHq;
                if (ingredientRequireHq && !ingredientCanHq)
                {
                    errors.Add($"配方 {recipe.RecipeId} 的材料 {ingredientId} 不能使用 HQ");
                    continue;
                }

                dependencies.Add(ExpandRecursive(
                    ingredientId,
                    requiredIngredientQuantity,
                    requireHq: ingredientRequireHq,
                    collectable: false,
                    quickSynth: false,
                    preferredRecipeId: null,
                    sourceIntent: OrderSourceIntent.Automatic,
                    sourceOverrides,
                    freshGatherMaterials,
                    qualityOverrides,
                    fallbackPolicies,
                    maxUnitPrice,
                    materialMaxUnitPrices,
                    materialMarketTargets,
                    preferredClassJobId: null,
                    fishingPresetName: null,
                    // Bag stock is used first unless "use bag items first" is off for the order.
                    useAvailableStock: !IsFresh(ingredientId, ingredientRequireHq, freshStock, sourceOverrides, freshGatherMaterials),
                    selectionContext,
                    ledger,
                    dependencyPath,
                    errors,
                    depth + 1,
                    isIntermediate: true,
                    freshSubtree: freshBelow,
                    freshStock: freshStock));
            }

            // Only successful dependency trees may create planned stock. Any yield surplus is
            // retained in the ledger and can satisfy a later order in the same batch.
            if (errors.Count == errorCount)
            {
                ledger.Add(itemId, producedQuantity, requireHq);
                var fulfilled = ledger.Consume(itemId, deficit, requireHq);
                if (fulfilled != deficit)
                    errors.Add($"物品 {itemId} 的库存账目内部不一致");
            }

            return new ExpandedSubOrder
            {
                ItemId = itemId,
                Quantity = deficit,
                CraftCount = craftCount,
                ProducedQuantity = producedQuantity,
                RequireHq = requireHq,
                Collectable = collectable,
                QuickSynth = quickSynth,
                RecipeId = recipe.RecipeId,
                Source = MaterialSourceType.Craft,
                FishingPresetName = fishingPresetName,
                MaxUnitPrice = itemMaxUnitPrice,
                Dependencies = dependencies,
            };
        }
        finally
        {
            dependencyPath.Remove(itemId);
        }
    }

    private CraftRecipe? SelectRecipe(
        uint itemId,
        uint? preferredRecipeId,
        bool requireHq,
        bool collectable,
        bool quickSynth,
        uint? preferredClassJobId,
        RecipeSelectionContext selectionContext,
        List<string> errors)
    {
        if (quickSynth && (requireHq || collectable))
        {
            errors.Add($"物品 {itemId} 使用快速制作无法保证要求的品质");
            return null;
        }

        if (preferredRecipeId.HasValue)
        {
            var preferred = _recipeProvider.GetRecipe(preferredRecipeId.Value);
            if (preferred?.ItemResultId != itemId)
            {
                errors.Add($"指定配方 {preferredRecipeId.Value} 无法产出物品 {itemId}");
                return null;
            }

            if (preferredClassJobId.HasValue && preferred.ClassJobId != preferredClassJobId.Value)
            {
                errors.Add(
                    $"指定的配方 {preferred.RecipeId} 属于职业 {preferred.ClassJobId}，不是要求的职业 {preferredClassJobId.Value}");
                return null;
            }

            if (requireHq && !preferred.CanHq)
            {
                errors.Add($"指定配方 {preferred.RecipeId} 无法产出物品 {itemId} 的 HQ");
                return null;
            }

            if (collectable && !preferred.IsCollectable)
            {
                errors.Add($"指定配方 {preferred.RecipeId} 不支持收藏品");
                return null;
            }

            if (quickSynth && !preferred.CanQuickSynth)
            {
                errors.Add($"指定配方 {preferred.RecipeId} 不支持快速制作");
                return null;
            }

            return preferred;
        }

        var candidates = RecipeSelector.Candidates(
            _recipeProvider,
            itemId,
            preferredClassJobId,
            selectionContext);

        var selected = RecipeSelector.FirstSupporting(candidates, requireHq, collectable, quickSynth);

        if (selected == null)
        {
            var capability = requireHq ? "可产出 HQ 的"
                : collectable ? "收藏品"
                : quickSynth ? "快速制作"
                : string.Empty;
            var classJobScope = preferredClassJobId.HasValue
                ? $"（指定职业 {preferredClassJobId.Value}）"
                : selectionContext.HasClassJobRestriction
                    ? "（当前/允许的职业范围内）"
                    : string.Empty;
            errors.Add($"未找到物品 {itemId} 可用的{capability}配方{classJobScope}");
        }

        return selected;
    }

    private static int DivideRoundUp(int value, int divisor)
        => value / divisor + (value % divisor == 0 ? 0 : 1);

    private ExpandedSubOrder? TryExpandForcedSource(
        uint itemId,
        int quantity,
        bool requireHq,
        bool collectable,
        bool quickSynth,
        MaterialSourceType source,
        int maxUnitPrice,
        MarketPurchaseTarget? marketTarget,
        MaterialFallbackPolicy fallbackPolicy,
        InventoryLedger ledger,
        List<string> errors,
        string? fishingPresetName)
    {
        if (quickSynth)
        {
            errors.Add($"物品 {itemId} 的快速制作不支持「{source}」来源");
            return null;
        }

        if (source == MaterialSourceType.Gather)
        {
            var external = TryExpandExternalSource(
                itemId,
                quantity,
                requireHq,
                collectable,
                quickSynth,
                ledger,
                errors,
                requiredGatheringIntent: null,
                fishingPresetName: fishingPresetName);
            if (external?.Source == MaterialSourceType.Gather)
                return external;
            errors.Add($"采集来源不可用于物品 {itemId}。");
            return null;
        }

        if (source == MaterialSourceType.Vendor && (requireHq || collectable))
        {
            errors.Add($"NPC 商店来源不能保证 HQ/收藏品结果（物品 {itemId}）。");
            return null;
        }

        ledger.Add(itemId, quantity, hq: requireHq);
        var fulfilled = ledger.Consume(itemId, quantity, requireHq);
        if (fulfilled != quantity)
        {
            errors.Add($"购买的物品 {itemId} 库存账目内部不一致");
            return null;
        }

        return new ExpandedSubOrder
        {
            ItemId = itemId,
            Quantity = quantity,
            ProducedQuantity = quantity,
            RequireHq = requireHq,
            Collectable = collectable,
            QuickSynth = false,
            Source = source,
            GatheringKind = source == MaterialSourceType.Gather
                ? _sourceClassifier?.ClassifyGathering(itemId) ?? GatheringSourceKind.Unknown
                : GatheringSourceKind.None,
            FishingPresetName = fishingPresetName,
            MaxUnitPrice = source == MaterialSourceType.MarketBoard ? maxUnitPrice : 0,
            MarketWorldId = source == MaterialSourceType.MarketBoard ? marketTarget?.WorldId ?? 0 : 0,
            MarketWorldName = source == MaterialSourceType.MarketBoard ? marketTarget?.WorldName : null,
            FallbackPolicy = source == MaterialSourceType.MarketBoard
                ? fallbackPolicy
                : new MaterialFallbackPolicy(),
        };
    }

    private static MaterialFallbackPolicy NormalizeFallbackPolicy(
        MaterialFallbackPolicy policy,
        uint itemId,
        bool requireHq)
    {
        var allowNq = policy.AllowNqMarketPurchase && policy.NqQualityProven;
        var target = allowNq
                     && policy.NqMarketTarget is { Hq: false } candidate
                     && candidate.ItemId == itemId
            ? candidate
            : null;
        var gatheringKind = policy.AllowGather
                            && policy.GatheringKind is GatheringSourceKind.Land or GatheringSourceKind.Fisher
            ? policy.GatheringKind
            : GatheringSourceKind.None;
        return policy with
        {
            AllowNqMarketPurchase = allowNq,
            NqQualityProven = allowNq,
            AllowGather = gatheringKind != GatheringSourceKind.None && (!requireHq || allowNq),
            GatheringKind = gatheringKind,
            NqMarketTarget = target,
        };
    }

    private ExpandedSubOrder? TryExpandExternalSource(
        uint itemId,
        int quantity,
        bool requireHq,
        bool collectable,
        bool quickSynth,
        InventoryLedger ledger,
        List<string> errors,
        OrderSourceIntent? requiredGatheringIntent,
        string? fishingPresetName)
    {
        var source = _sourceClassifier?.Classify(itemId) ?? MaterialSourceType.Unknown;
        if (requiredGatheringIntent.HasValue)
        {
            if (source != MaterialSourceType.Gather)
                return null;

            var gatheringKind = _sourceClassifier?.ClassifyGathering(itemId)
                ?? GatheringSourceKind.Unknown;
            var expectedKind = requiredGatheringIntent == OrderSourceIntent.Fisher
                ? GatheringSourceKind.Fisher
                : GatheringSourceKind.Land;
            if (gatheringKind != expectedKind)
                return null;
        }
        if (source is MaterialSourceType.Unknown or MaterialSourceType.Unsupported
            or MaterialSourceType.Inventory or MaterialSourceType.Craft)
        {
            return null;
        }

        if (quickSynth)
        {
            errors.Add($"物品 {itemId} 的快速制作需要制作类配方");
            return Unsupported(itemId, quantity, requireHq, collectable, quickSynth);
        }

        if (requireHq && source == MaterialSourceType.Gather)
        {
            errors.Add($"物品 {itemId} 使用采集无法保证 HQ 结果");
            return Unsupported(itemId, quantity, requireHq, collectable, quickSynth);
        }

        if (collectable && source == MaterialSourceType.Gather
            && _sourceClassifier?.IsCollectableGathering(itemId) != true)
        {
            errors.Add($"当前客户端数据中物品 {itemId} 不是可收藏的采集产物");
            return Unsupported(itemId, quantity, requireHq, collectable, quickSynth);
        }

        ledger.Add(itemId, quantity, hq: false);
        var fulfilled = ledger.Consume(itemId, quantity, requireHq: false);
        if (fulfilled != quantity)
        {
            errors.Add($"外部来源物品 {itemId} 的库存账目内部不一致");
            return Unsupported(itemId, quantity, requireHq, collectable, quickSynth);
        }

        return new ExpandedSubOrder
        {
            ItemId = itemId,
            Quantity = quantity,
            ProducedQuantity = quantity,
            RequireHq = requireHq,
            Collectable = collectable,
            QuickSynth = false,
            Source = source,
            GatheringKind = source == MaterialSourceType.Gather
                ? _sourceClassifier?.ClassifyGathering(itemId) ?? GatheringSourceKind.Unknown
                : GatheringSourceKind.None,
            FishingPresetName = fishingPresetName,
        };
    }

    private static ExpandedSubOrder Unsupported(
        uint itemId,
        int quantity,
        bool requireHq,
        bool collectable,
        bool quickSynth) => new()
        {
            ItemId = itemId,
            Quantity = quantity,
            ProducedQuantity = 0,
            RequireHq = requireHq,
            Collectable = collectable,
            QuickSynth = quickSynth,
            Source = MaterialSourceType.Unsupported,
        };

    private sealed class InventoryLedger
    {
        private readonly Dictionary<uint, ItemCount> _items;

        public InventoryLedger(InventorySnapshot snapshot)
        {
            _items = snapshot.Items.ToDictionary(
                pair => pair.Key,
                pair => new ItemCount(
                    Math.Max(0, pair.Value.Total),
                    Math.Clamp(pair.Value.Hq, 0, Math.Max(0, pair.Value.Total))));
        }

        private InventoryLedger(Dictionary<uint, ItemCount> items)
        {
            _items = items;
        }

        public InventoryLedger Clone()
            => new(_items.ToDictionary(pair => pair.Key, pair => pair.Value));

        public int Consume(uint itemId, int requested, bool requireHq)
        {
            if (requested <= 0 || !_items.TryGetValue(itemId, out var current))
                return 0;

            int consumed;
            if (requireHq)
            {
                consumed = Math.Min(requested, current.Hq);
                current = current with { Total = current.Total - consumed, Hq = current.Hq - consumed };
            }
            else
            {
                consumed = Math.Min(requested, current.Total);
                var nq = current.Total - current.Hq;
                var consumedHq = Math.Max(0, consumed - nq);
                current = current with { Total = current.Total - consumed, Hq = current.Hq - consumedHq };
            }

            if (current.Total == 0)
                _items.Remove(itemId);
            else
                _items[itemId] = current;

            return consumed;
        }

        public void Add(uint itemId, int quantity, bool hq)
        {
            if (quantity <= 0)
                return;

            _items.TryGetValue(itemId, out var current);
            _items[itemId] = new ItemCount(
                checked(current.Total + quantity),
                checked(current.Hq + (hq ? quantity : 0)));
        }

        private readonly record struct ItemCount(int Total, int Hq);
    }
}
