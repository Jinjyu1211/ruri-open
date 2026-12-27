using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Catalog;
using Ruri.Core.Interfaces;
using Ruri.Core.Market;
using Ruri.Core.Models;

namespace Ruri.Planning.Market;

public sealed class MaterialStrategyOptimizer
{
    private const int MaxDepth = 64;
    private static readonly TimeSpan DefaultQuoteMaximumAge = TimeSpan.FromMinutes(20);

    private readonly IRecipeProvider _recipeProvider;
    private readonly IMaterialSourceClassifier _sourceClassifier;
    private readonly StrategyTimingProfile _timing;
    private readonly IVendorCatalog? _vendorCatalog;

    /// <param name="vendorCatalog">
    /// NPC shop index; gil-shop materials then compete with the market on price. Null keeps
    /// NPC shops a manual-only (unpriced) source.
    /// </param>
    public MaterialStrategyOptimizer(
        IRecipeProvider recipeProvider,
        IMaterialSourceClassifier sourceClassifier,
        StrategyTimingProfile? timing = null,
        IVendorCatalog? vendorCatalog = null)
    {
        _vendorCatalog = vendorCatalog;
        _recipeProvider = recipeProvider ?? throw new ArgumentNullException(nameof(recipeProvider));
        _sourceClassifier = sourceClassifier ?? throw new ArgumentNullException(nameof(sourceClassifier));
        _timing = timing ?? StrategyTimingProfile.Default;
    }

    /// <param name="selectionContext">
    /// The recipe choice of the execution (<see cref="OrderExpander"/>), normally
    /// <see cref="RecipeSelectionContext.ForAutomaticJobSwitch"/> of the current job; null keeps the
    /// unrestricted lowest-recipe-id choice.
    /// </param>
    public IReadOnlyList<uint> CollectMarketCandidateItemIds(
        IReadOnlyList<Order> orders,
        RecipeSelectionContext? selectionContext = null)
    {
        ArgumentNullException.ThrowIfNull(orders);
        var context = selectionContext ?? RecipeSelectionContext.Unrestricted;
        var result = new HashSet<uint>();
        foreach (var order in orders)
        {
            if (order.ItemId == 0)
                continue;
            Collect(order.ItemId, order.PreferredRecipeId, order.PreferredClassJobId, context, result,
                new HashSet<uint>(), depth: 0);
        }

        return result.Order().ToArray();
    }

    public MaterialStrategyResult Optimize(
        IReadOnlyList<Order> orders,
        InventorySnapshot inventory,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        AcquisitionStrategy strategy,
        DateTimeOffset now,
        TimeSpan? quoteMaximumAge = null,
        bool allowStaleQuotes = true,
        MarketPurchaseScope purchaseScope = MarketPurchaseScope.SameDataCenter,
        string? currentWorld = null,
        RecipeSelectionContext? selectionContext = null)
    {
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(quotes);
        if (!Enum.IsDefined(strategy))
            throw new ArgumentOutOfRangeException(nameof(strategy));
        if (!inventory.IsAvailable)
            return MaterialStrategyResult.Failed(inventory.UnavailableReason ?? "读不到背包。");

        // CurrentWorld scope no longer pre-restricts quotes here: PlanMarket prefers the
        // home world's own listings first and only falls back to sibling worlds in the
        // same data center when local depth runs short (surfaced in the purchase popup).

        var maximumAge = quoteMaximumAge ?? DefaultQuoteMaximumAge;
        if (maximumAge <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(quoteMaximumAge));

        var ledger = new InventoryLedger(inventory);
        var marketQuantities = new Dictionary<MarketDepthKey, int>();
        var marketTargets = new Dictionary<MarketDepthKey, MarketPurchaseTarget>();
        var optimizedOrders = new List<Order>(orders.Count);
        var manualAcquisitionItemIds = new HashSet<uint>();
        var total = Candidate.Empty(new PlanningState(ledger));
        DateTimeOffset? oldestQuote = null;

        foreach (var order in orders)
        {
            if (order.ItemId == 0 || order.Quantity <= 0)
                return MaterialStrategyResult.Failed($"物品 {order.ItemId} 的订单无效。");

            var state = new PlanningState(
                ledger.Clone(),
                order.MaterialSourceOverrides,
                order.MaterialMaxUnitPrices,
                order.MaxUnitPrice,
                marketQuantities,
                marketTargets,
                order.MaterialMarketTargets,
                order.MaterialQualityOverrides,
                manualAcquisitionItemIds,
                purchaseScope,
                currentWorld,
                selectionContext ?? RecipeSelectionContext.Unrestricted)
            {
                // Materials execution makes in full instead of taking from the bag; the plan
                // has to count them the same way or the quantities below them drift apart.
                FreshStock = order.FreshMaterials,
                FreshItems =
                [
                    .. order.FreshGatherMaterialIds,
                    .. order.FreshMaterials
                        ? order.MaterialSourceOverrides
                            .Where(pin => pin.Value == MaterialSourceType.GatherThenCraft)
                            .Select(pin => pin.Key)
                        : [],
                ],
            };
            // "Use bag items first" off: the whole tree is gathered / crafted fresh, as execution does.
            var rootPin = order.MaterialSourceOverrides.GetValueOrDefault(order.ItemId, MaterialSourceType.Unknown);
            if (order.FreshMaterials
                && order.SourceIntent is OrderSourceIntent.Automatic or OrderSourceIntent.Craft
                && rootPin is MaterialSourceType.Unknown or MaterialSourceType.Craft or MaterialSourceType.GatherThenCraft
                && (order.PreferredRecipeId is { } recipeId
                    ? _recipeProvider.GetRecipe(recipeId)
                    : RecipeSelector.Select(
                        _recipeProvider,
                        order.ItemId,
                        order.Hq,
                        order.Collectable,
                        order.QuickSynth,
                        order.PreferredClassJobId,
                        state.SelectionContext)) is { } rootRecipe)
            {
                PinGatherBelow(rootRecipe, order.Hq, state, [order.ItemId]);
            }
            var candidate = PlanRoot(
                order,
                state,
                quotes,
                strategy,
                now,
                maximumAge,
                allowStaleQuotes,
                out var error);
            if (candidate is null)
            {
                return MaterialStrategyResult.Failed(
                    error ?? $"物品 {order.ItemId} 没有可用的获取方式。",
                    manualAcquisitionItemIds.Order().ToArray());
            }

            ledger = candidate.State.Inventory;
            marketQuantities = new Dictionary<MarketDepthKey, int>(candidate.State.MarketQuantities);
            marketTargets = new Dictionary<MarketDepthKey, MarketPurchaseTarget>(candidate.State.MarketTargets);
            total = total.Add(candidate with { State = total.State });
            oldestQuote = Min(oldestQuote, candidate.OldestQuoteAt);
            optimizedOrders.Add(order with
            {
                MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>(candidate.State.SourceChoices),
                MaterialQualityOverrides = new Dictionary<uint, bool>(candidate.State.QualityChoices),
                MaterialMaxUnitPrices = new Dictionary<uint, int>(candidate.State.PriceCeilings),
                MaterialMarketTargets = candidate.State.MarketTargets.Values
                    .OrderBy(target => target.ItemId)
                    .ThenBy(target => target.Hq)
                    .ToArray(),
                MaterialFallbackPolicies = BuildFallbackPolicies(
                    order,
                    candidate.State,
                    quotes,
                    strategy,
                    now,
                    maximumAge,
                    allowStaleQuotes),
            });
        }

        return new MaterialStrategyResult
        {
            Success = true,
            Orders = optimizedOrders,
            Estimate = new StrategyEstimate
            {
                EstimatedGil = total.Gil,
                EstimatedDuration = total.Duration,
                PurchaseSteps = total.PurchaseSteps,
                CraftSteps = total.CraftSteps,
                GatherSteps = total.GatherSteps,
                OldestQuoteAt = oldestQuote,
                HasUnpricedPurchases = total.HasUnpricedPurchases,
                HasStaleQuotes = total.HasStaleQuotes,
            },
        };
    }

    private IReadOnlyDictionary<uint, MaterialFallbackPolicy> BuildFallbackPolicies(
        Order order,
        PlanningState state,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        AcquisitionStrategy strategy,
        DateTimeOffset now,
        TimeSpan quoteMaximumAge,
        bool allowStaleQuotes)
    {
        var policies = new Dictionary<uint, MaterialFallbackPolicy>(order.MaterialFallbackPolicies);
        foreach (var (itemId, source) in state.SourceChoices)
        {
            if (source != MaterialSourceType.MarketBoard)
                continue;

            var requireHq = state.QualityChoices.TryGetValue(itemId, out var configuredHq)
                ? configuredHq
                : itemId == order.ItemId && order.Hq;
            var current = policies.TryGetValue(itemId, out var configuredPolicy)
                ? configuredPolicy
                : new MaterialFallbackPolicy();
            var nqProven = current.AllowNqMarketPurchase && current.NqQualityProven;
            var gatherSafe = !requireHq || nqProven;
            var gatheringKind = _sourceClassifier.ClassifyGathering(itemId);
            var allowGather = gatherSafe
                              && _sourceClassifier.Classify(itemId) == MaterialSourceType.Gather
                              && gatheringKind is GatheringSourceKind.Land or GatheringSourceKind.Fisher
                              && (current.AllowGather || strategy == AcquisitionStrategy.SpeedFirst);
            var nqTarget = nqProven
                ? TrySelectNqFallbackTarget(
                    itemId,
                    state,
                    quotes,
                    now,
                    quoteMaximumAge,
                    allowStaleQuotes)
                : null;

            if (nqProven || allowGather || nqTarget is not null)
            {
                policies[itemId] = current with
                {
                    AllowNqMarketPurchase = nqProven,
                    NqQualityProven = nqProven,
                    AllowGather = allowGather,
                    GatheringKind = allowGather ? gatheringKind : GatheringSourceKind.None,
                    NqMarketTarget = nqTarget,
                };
            }
        }

        return policies;
    }

    private static MarketPurchaseTarget? TrySelectNqFallbackTarget(
        uint itemId,
        PlanningState state,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        DateTimeOffset now,
        TimeSpan quoteMaximumAge,
        bool allowStaleQuotes)
    {
        if (!quotes.TryGetValue(itemId, out var quote))
            return null;

        state.MarketQuantities.TryGetValue(new MarketDepthKey(itemId, true), out var hqQuantity);
        state.MarketQuantities.TryGetValue(new MarketDepthKey(itemId, false), out var nqQuantity);
        var quantity = Math.Max(1, Math.Max(hqQuantity, nqQuantity));
        if (!quote.TryCalculateCheapestWorldCost(
                quantity,
                hq: false,
                now,
                quoteMaximumAge,
                out _,
                out var worldId,
                out var worldName)
            && (!allowStaleQuotes
                || !quote.TryCalculateCheapestWorldCost(
                    quantity,
                    hq: false,
                    now,
                    TimeSpan.MaxValue,
                    out _,
                    out worldId,
                    out worldName)))
        {
            return null;
        }

        return new MarketPurchaseTarget
        {
            ItemId = itemId,
            Hq = false,
            WorldId = worldId,
            WorldName = worldName,
        };
    }

    private Candidate? PlanRoot(
        Order order,
        PlanningState state,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        AcquisitionStrategy strategy,
        DateTimeOffset now,
        TimeSpan quoteMaximumAge,
        bool allowStaleQuotes,
        out string? error)
    {
        error = null;
        var consumed = order.SkipIfEnough
            ? state.Inventory.Consume(order.ItemId, order.Quantity, order.Hq)
            : 0;
        var deficit = order.Quantity - consumed;
        if (deficit == 0)
            return Candidate.Empty(state);

        if (state.SourceChoices.TryGetValue(order.ItemId, out var forcedRoot)
            && forcedRoot != MaterialSourceType.Unknown)
        {
            return PlanForced(
                order.ItemId,
                deficit,
                order.Hq,
                forcedRoot,
                state,
                quotes,
                now,
                quoteMaximumAge,
                allowStaleQuotes,
                new HashSet<uint>(),
                depth: 0,
                out error,
                strategy);
        }

        switch (order.SourceIntent)
        {
            case OrderSourceIntent.Purchase:
                if (strategy == AcquisitionStrategy.SelfSufficient)
                {
                    error = "自给自足策略不允许从市场板购买。";
                    return null;
                }
                return PlanMarket(
                    order.ItemId,
                    deficit,
                    order.Hq,
                    state,
                    quotes,
                    now,
                    quoteMaximumAge,
                    allowStaleQuotes,
                    out error);
            case OrderSourceIntent.Gather:
            case OrderSourceIntent.Fisher:
                return PlanGather(order.ItemId, deficit, order.Hq, state, out error);
        }

        var recipe = order.PreferredRecipeId is { } recipeId
            ? _recipeProvider.GetRecipe(recipeId)
            : RecipeSelector.Select(
                _recipeProvider,
                order.ItemId,
                order.Hq,
                order.Collectable,
                order.QuickSynth,
                order.PreferredClassJobId,
                state.SelectionContext);
        if (recipe is null || recipe.ItemResultId != order.ItemId)
        {
            if (order.SourceIntent == OrderSourceIntent.Automatic
                && _sourceClassifier.Classify(order.ItemId) == MaterialSourceType.Gather)
            {
                return PlanGather(order.ItemId, deficit, order.Hq, state, out error);
            }

            error = $"目标物品 {order.ItemId} 没有可用的制作配方。";
            return null;
        }

        return PlanCraft(
            order.ItemId,
            deficit,
            order.Hq,
            recipe,
            state,
            quotes,
            strategy,
            now,
            quoteMaximumAge,
            allowStaleQuotes,
            new HashSet<uint>(),
            depth: 0,
            recordSourceChoice: false,
            out error);
    }

    private void Collect(
        uint itemId,
        uint? preferredRecipeId,
        uint? preferredClassJobId,
        RecipeSelectionContext selectionContext,
        HashSet<uint> result,
        HashSet<uint> path,
        int depth)
    {
        if (itemId == 0 || depth > MaxDepth)
            return;
        result.Add(itemId);
        if (!path.Add(itemId))
            return;

        try
        {
            var recipe = preferredRecipeId is { } recipeId
                ? _recipeProvider.GetRecipe(recipeId)
                : RecipeSelector.Select(_recipeProvider, itemId, requireHq: false, collectable: false,
                    quickSynth: false, preferredClassJobId, selectionContext);
            if (recipe?.ItemResultId != itemId)
                return;
            foreach (var (ingredientId, quantity) in recipe.Ingredients)
            {
                if (ingredientId != 0 && quantity > 0)
                    Collect(ingredientId, null, null, selectionContext, result, path, depth + 1);
            }
        }
        finally
        {
            path.Remove(itemId);
        }
    }

    private Candidate? PlanDependency(
        uint itemId,
        int quantity,
        bool hq,
        PlanningState incomingState,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        AcquisitionStrategy strategy,
        DateTimeOffset now,
        TimeSpan quoteMaximumAge,
        bool allowStaleQuotes,
        HashSet<uint> dependencyPath,
        int depth,
        out string? error)
    {
        error = null;
        if (depth > MaxDepth)
        {
            error = $"物品 {itemId} 的材料依赖层级超过上限。";
            return null;
        }

        var state = incomingState.Clone();
        var consumed = state.FreshItems.Contains(itemId) ? 0 : state.Inventory.Consume(itemId, quantity, hq);
        var deficit = quantity - consumed;
        if (deficit == 0)
            return Candidate.Empty(state);

        if (!dependencyPath.Add(itemId))
        {
            error = $"物品 {itemId} 存在循环材料依赖。";
            return null;
        }

        try
        {
            if (state.SourceChoices.TryGetValue(itemId, out var forced)
                && forced != MaterialSourceType.Unknown)
            {
                return PlanForced(
                    itemId,
                    deficit,
                    hq,
                    forced,
                    state,
                    quotes,
                    now,
                    quoteMaximumAge,
                    allowStaleQuotes,
                    dependencyPath,
                    depth,
                    out error,
                    strategy);
            }

            var candidates = new List<Candidate>();
            string? craftError = null;
            string? gatherError = null;
            string? marketError = null;
            var recipe = SelectRecipe(itemId, hq, state.SelectionContext);
            if (recipe is not null)
            {
                var craft = PlanCraft(
                    itemId,
                    deficit,
                    hq,
                    recipe,
                    state.Clone(),
                    quotes,
                    strategy,
                    now,
                    quoteMaximumAge,
                    allowStaleQuotes,
                    dependencyPath,
                    depth,
                    recordSourceChoice: true,
                    out craftError);
                if (craft is not null)
                    candidates.Add(craft);
            }

            var classifiedSource = _sourceClassifier.Classify(itemId);
            if (classifiedSource == MaterialSourceType.Gather)
            {
                var gather = PlanGather(itemId, deficit, hq, state.Clone(), out gatherError);
                if (gather is not null)
                    candidates.Add(gather);
            }

            // SelfSufficient still buys from the market when the item has no self-supply
            // route at all (no recipe, not gatherable — e.g. market/vendor-only
            // essences). Without this the plan just fails; with it the purchase flows
            // into the existing purchase-confirmation popup for the user to review.
            var marketAllowedUnderSelfSufficient = recipe is null
                                                   && classifiedSource != MaterialSourceType.Gather;
            if (strategy != AcquisitionStrategy.SelfSufficient
                || marketAllowedUnderSelfSufficient)
            {
                var market = PlanMarket(
                    itemId,
                    deficit,
                    hq,
                    state.Clone(),
                    quotes,
                    now,
                    quoteMaximumAge,
                    allowStaleQuotes,
                    out marketError);
                if (market is not null)
                    candidates.Add(market);
            }

            // NQ gil-shop materials: a fixed NPC price beats a thin or overpriced market. Only
            // unlocked, placed vendors outside housing wards are chosen automatically (Omni cannot
            // path inside a ward and the wards are not on the teleport list, 2026-11-22: 黑铁锭
            // is only sold by ward 素材商人); a pin may still use any offer.
            if (!hq
                && (strategy != AcquisitionStrategy.SelfSufficient || marketAllowedUnderSelfSufficient)
                && _vendorCatalog?.BestGilOffer(itemId) is { RequiresUnlock: false, HasLocation: true, IsHousingDistrict: false } vendorOffer)
            {
                candidates.Add(PlanVendor(itemId, deficit, hq, state.Clone(), out _, vendorOffer)!);
            }

            if (candidates.Count == 0)
            {
                if (strategy == AcquisitionStrategy.SelfSufficient
                    && recipe is null
                    && classifiedSource != MaterialSourceType.Gather)
                {
                    state.ManualAcquisitionItemIds.Add(itemId);
                }

                var nestedReason = craftError ?? gatherError ?? marketError;
                var reason = nestedReason is null
                    ? $"物品 {itemId} 没有可用的获取途径。"
                    : $"物品 {itemId} 没有可用的获取途径：{nestedReason}";
                error = strategy == AcquisitionStrategy.SelfSufficient
                    ? $"{reason} 自给自足策略默认不购买；如需常规市场购买请切换到性价比优先或速度优先。"
                    : reason;
                return null;
            }

            return SelectCandidate(candidates, strategy);
        }
        finally
        {
            dependencyPath.Remove(itemId);
        }
    }

    private Candidate? PlanForced(
        uint itemId,
        int quantity,
        bool hq,
        MaterialSourceType source,
        PlanningState state,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        DateTimeOffset now,
        TimeSpan quoteMaximumAge,
        bool allowStaleQuotes,
        HashSet<uint> dependencyPath,
        int depth,
        out string? error,
        AcquisitionStrategy strategy = AcquisitionStrategy.ValueFirst)
    {
        if (source is (MaterialSourceType.MarketBoard or MaterialSourceType.Vendor)
            && strategy == AcquisitionStrategy.SelfSufficient)
        {
            error = $"自给自足策略不允许「{source}」购买。";
            return null;
        }

        return source switch
        {
            MaterialSourceType.MarketBoard => PlanMarket(
                itemId, quantity, hq, state, quotes, now, quoteMaximumAge, allowStaleQuotes, out error),
            MaterialSourceType.Vendor => PlanVendor(itemId, quantity, hq, state, out error),
            MaterialSourceType.Gather => PlanGather(itemId, quantity, hq, state, out error),
            // Priced like a craft whose gatherable materials are gathered (as execution does);
            // the pin itself is kept so execution knows to gather below it.
            MaterialSourceType.GatherThenCraft => PlanGatherThenCraft(
                itemId,
                quantity,
                hq,
                SelectRecipe(itemId, hq, state.SelectionContext),
                state,
                quotes,
                strategy,
                now,
                quoteMaximumAge,
                allowStaleQuotes,
                dependencyPath,
                depth,
                recordSourceChoice: false,
                out error),
            MaterialSourceType.Craft => PlanCraft(
                itemId,
                quantity,
                hq,
                SelectRecipe(itemId, hq, state.SelectionContext),
                state,
                quotes,
                strategy,
                now,
                quoteMaximumAge,
                allowStaleQuotes,
                dependencyPath,
                depth,
                recordSourceChoice: true,
                out error),
            _ => UnsupportedForced(source, itemId, out error),
        };
    }

    private Candidate? PlanCraft(
        uint itemId,
        int quantity,
        bool hq,
        CraftRecipe? recipe,
        PlanningState state,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        AcquisitionStrategy strategy,
        DateTimeOffset now,
        TimeSpan quoteMaximumAge,
        bool allowStaleQuotes,
        HashSet<uint> dependencyPath,
        int depth,
        bool recordSourceChoice,
        out string? error)
    {
        error = null;
        if (recipe is null || recipe.ItemResultId != itemId || recipe.AmountResult <= 0)
        {
            error = $"物品 {itemId} 没有可用的有效制作配方。";
            return null;
        }

        if (recordSourceChoice)
            state.SourceChoices[itemId] = MaterialSourceType.Craft;
        var craftCount = DivideRoundUp(quantity, recipe.AmountResult);
        var result = new Candidate(
            state,
            0,
            Multiply(_timing.CraftRound, craftCount),
            PurchaseSteps: 0,
            CraftSteps: 1,
            GatherSteps: 0,
            OldestQuoteAt: null,
            ChosenSource: MaterialSourceType.Craft);

        foreach (var (ingredientId, ingredientPerCraft) in recipe.Ingredients)
        {
            if (ingredientId == 0 || ingredientPerCraft <= 0)
                continue;
            int required;
            try
            {
                required = checked(ingredientPerCraft * craftCount);
            }
            catch (OverflowException)
            {
                error = $"配方 {recipe.RecipeId} 的材料数量溢出。";
                return null;
            }

            var qualityMetadata = recipe.IngredientQuality.FirstOrDefault(
                ingredient => ingredient.ItemId == ingredientId);
            var ingredientCanHq = qualityMetadata?.CanBeHq == true;
            var ingredientHq = result.State.QualityChoices.TryGetValue(
                ingredientId,
                out var configuredQuality)
                ? configuredQuality
                : hq && ingredientCanHq;
            if (ingredientHq && !ingredientCanHq)
            {
                error = $"配方 {recipe.RecipeId} 的材料 {ingredientId} 不能使用 HQ。";
                return null;
            }
            if (ingredientHq)
                result.State.QualityChoices[ingredientId] = true;

            var dependency = PlanDependency(
                ingredientId,
                required,
                hq: ingredientHq,
                result.State,
                quotes,
                strategy,
                now,
                quoteMaximumAge,
                allowStaleQuotes,
                dependencyPath,
                depth + 1,
                out error);
            if (dependency is null)
                return null;
            result = result.Add(dependency);
        }

        int produced;
        try
        {
            produced = checked(craftCount * recipe.AmountResult);
        }
        catch (OverflowException)
        {
            error = $"配方 {recipe.RecipeId} 的制作产出数量溢出。";
            return null;
        }

        result.State.Inventory.Add(itemId, produced, hq);
        if (result.State.Inventory.Consume(itemId, quantity, hq) != quantity)
        {
            error = $"制作的物品 {itemId} 库存模拟不一致。";
            return null;
        }

        return result;
    }

    private Candidate? PlanGather(
        uint itemId,
        int quantity,
        bool hq,
        PlanningState state,
        out string? error)
    {
        if (hq)
        {
            error = $"物品 {itemId} 使用采集无法保证 HQ。";
            return null;
        }
        if (_sourceClassifier.Classify(itemId) != MaterialSourceType.Gather)
        {
            error = $"当前客户端数据中物品 {itemId} 不可采集。";
            return null;
        }

        error = null;
        state.SourceChoices[itemId] = MaterialSourceType.Gather;
        return new Candidate(
            state,
            0,
            _timing.GatherSetup + Multiply(_timing.GatherPerItem, quantity),
            PurchaseSteps: 0,
            CraftSteps: 0,
            GatherSteps: 1,
            OldestQuoteAt: null,
            ChosenSource: MaterialSourceType.Gather);
    }

    private Candidate? PlanMarket(
        uint itemId,
        int quantity,
        bool hq,
        PlanningState state,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        DateTimeOffset now,
        TimeSpan quoteMaximumAge,
        bool allowStaleQuotes,
        out string? error)
    {
        error = null;
        if (!quotes.TryGetValue(itemId, out var quote))
        {
            error = $"物品 {itemId} 没有可用的市场报价。";
            return null;
        }

        var key = new MarketDepthKey(itemId, hq);
        state.MarketQuantities.TryGetValue(key, out var previouslyPlanned);
        var cumulativeQuantity = checked(previouslyPlanned + quantity);
        var usedStaleQuote = false;
        if (!state.MarketTargets.TryGetValue(key, out var target))
        {
            // CurrentWorld scope prefers the home world's own listings. When the home
            // world's depth falls short, fall back to the cheapest world in the SAME
            // data center (never cross-DC); the cross-world target surfaces in the
            // purchase confirmation popup for the user to approve before buying.
            var plannedFromCurrentWorld = false;
            uint fallbackWorldId = 0;
            string? fallbackWorldName = null;
            if (state.PurchaseScope == MarketPurchaseScope.CurrentWorld
                && !string.IsNullOrWhiteSpace(state.CurrentWorld))
            {
                var localQuote = quote.RestrictToWorld(state.CurrentWorld);
                var localOk = localQuote.TryCalculateCost(
                    cumulativeQuantity,
                    hq,
                    now,
                    quoteMaximumAge,
                    out _);
                if (!localOk && allowStaleQuotes)
                {
                    localOk = localQuote.TryCalculateCost(
                        cumulativeQuantity,
                        hq,
                        now,
                        TimeSpan.MaxValue,
                        out _);
                    if (localOk)
                        usedStaleQuote = true;
                }

                if (localOk)
                {
                    plannedFromCurrentWorld = true;
                    target = new MarketPurchaseTarget
                    {
                        ItemId = itemId,
                        Hq = hq,
                        WorldId = CurrentWorldIdFromQuote(quote, state.CurrentWorld),
                        WorldName = state.CurrentWorld.Trim(),
                    };
                    state.MarketTargets[key] = target;
                }
            }

            if (!plannedFromCurrentWorld
                && !quote.TryCalculateCheapestWorldCost(
                    cumulativeQuantity,
                    hq,
                    now,
                    quoteMaximumAge,
                    out _,
                    out fallbackWorldId,
                    out fallbackWorldName))
            {
                if (!allowStaleQuotes
                    || !quote.TryCalculateCheapestWorldCost(
                        cumulativeQuantity,
                        hq,
                        now,
                        TimeSpan.MaxValue,
                        out _,
                        out fallbackWorldId,
                        out fallbackWorldName))
                {
                    quote.TryCalculateCost(
                        cumulativeQuantity,
                        hq,
                        now,
                        quoteMaximumAge,
                        out var diagnosticCost);
                    error = diagnosticCost.Failure == MarketQuoteFailure.Stale
                        ? $"物品 {itemId} 的市场报价已过期。"
                        : $"大区 {quote.DataCenter} 中没有任何单一服务器的在售数量足够（含当前服务器 {state.CurrentWorld}）：物品 {itemId} 需要 {cumulativeQuantity} 个"
                          + $"{(hq ? "HQ" : "NQ")}。";
                    return null;
                }

                usedStaleQuote = true;
            }

            if (!plannedFromCurrentWorld)
            {
                target = new MarketPurchaseTarget
                {
                    ItemId = itemId,
                    Hq = hq,
                    WorldId = fallbackWorldId,
                    WorldName = fallbackWorldName ?? string.Empty,
                };
                state.MarketTargets[key] = target;
            }
        }

        if (target is null)
        {
            error = $"物品 {itemId} 的市场目标服务器为空。";
            return null;
        }

        if (!quote.TryCalculateCostForWorld(
                cumulativeQuantity,
                hq,
                target.WorldId,
                target.WorldName,
                now,
                quoteMaximumAge,
                out var cumulativeCost))
        {
            if (!allowStaleQuotes
                || cumulativeCost.Failure != MarketQuoteFailure.Stale
                || !quote.TryCalculateCostForWorld(
                    cumulativeQuantity,
                    hq,
                    target.WorldId,
                    target.WorldName,
                    now,
                    TimeSpan.MaxValue,
                    out cumulativeCost))
            {
                error = $"物品 {itemId} 在 {target.WorldName} 的市场报价计算失败：{cumulativeCost.Failure}。";
                return null;
            }

            usedStaleQuote = true;
        }

        var priorTotal = 0;
        var priorListings = 0;
        if (previouslyPlanned > 0)
        {
            if (!quote.TryCalculateCostForWorld(
                    previouslyPlanned,
                    hq,
                    target.WorldId,
                    target.WorldName,
                    now,
                    quoteMaximumAge,
                    out var priorCost))
            {
                if (!allowStaleQuotes
                    || priorCost.Failure != MarketQuoteFailure.Stale
                    || !quote.TryCalculateCostForWorld(
                        previouslyPlanned,
                        hq,
                        target.WorldId,
                        target.WorldName,
                        now,
                        TimeSpan.MaxValue,
                        out priorCost))
                {
                    error = $"物品 {itemId} 的历史市场深度数据已不可用。";
                    return null;
                }

                usedStaleQuote = true;
            }
            priorTotal = priorCost.TotalPrice;
            priorListings = priorCost.ListingCount;
        }

        state.MarketQuantities[key] = cumulativeQuantity;
        state.SourceChoices[itemId] = MaterialSourceType.MarketBoard;
        var hardLimit = state.HardPriceCeilings.TryGetValue(itemId, out var itemLimit)
            ? itemLimit
            : state.DefaultHardPriceCeiling;
        if (hardLimit > 0)
        {
            if (cumulativeCost.MaximumUnitPrice > hardLimit)
            {
                error = $"物品 {itemId} 的市场报价需要单价 "
                    + $"{cumulativeCost.MaximumUnitPrice}，超过了硬上限 {hardLimit}。";
                return null;
            }
        }
        var executionCeiling = hardLimit > 0 ? hardLimit : 0;
        if (executionCeiling > 0)
        {
            state.PriceCeilings[itemId] = state.PriceCeilings.TryGetValue(itemId, out var currentCeiling)
                ? Math.Max(currentCeiling, executionCeiling)
                : executionCeiling;
        }
        else
        {
            state.PriceCeilings.Remove(itemId);
        }
        var newListings = Math.Max(1, cumulativeCost.ListingCount - priorListings);
        var oldest = Min(quote.LastUploadAt, cumulativeCost.OldestListingReviewAt);
        return new Candidate(
            state,
            checked((long)cumulativeCost.TotalPrice - priorTotal),
            _timing.MarketSetup + Multiply(_timing.MarketPerListing, newListings),
            PurchaseSteps: 1,
            CraftSteps: 0,
            GatherSteps: 0,
            OldestQuoteAt: oldest,
            ChosenSource: MaterialSourceType.MarketBoard,
            HasStaleQuotes: usedStaleQuote);
    }

    /// <summary>Resolves the current world's row id from the quote listings by name.</summary>
    private static uint CurrentWorldIdFromQuote(MarketPriceQuote quote, string currentWorld)
    {
        foreach (var listing in quote.Listings)
        {
            if (string.Equals(listing.WorldName.Trim(), currentWorld.Trim(), StringComparison.OrdinalIgnoreCase))
                return listing.WorldId;
        }

        return 0;
    }

    private Candidate? PlanVendor(
        uint itemId,
        int quantity,
        bool hq,
        PlanningState state,
        out string? error,
        VendorOffer? offer = null)
    {
        if (hq)
        {
            error = $"NPC 商店无法提供物品 {itemId} 的 HQ。";
            return null;
        }

        error = null;
        // A pinned NPC source is priced from the catalog when the item is a gil-shop item;
        // exchange-only items (scrips, seals) stay unpriced.
        offer ??= _vendorCatalog?.BestGilOffer(itemId);
        state.SourceChoices[itemId] = MaterialSourceType.Vendor;
        return new Candidate(
            state,
            offer?.CostFor(quantity) ?? 0,
            _timing.VendorSetup + Multiply(_timing.VendorPerItem, quantity),
            PurchaseSteps: 1,
            CraftSteps: 0,
            GatherSteps: 0,
            OldestQuoteAt: null,
            ChosenSource: MaterialSourceType.Vendor,
            HasUnpricedPurchases: offer is null);
    }

    private Candidate SelectCandidate(IReadOnlyList<Candidate> candidates, AcquisitionStrategy strategy)
    {
        return strategy switch
        {
            AcquisitionStrategy.SpeedFirst => candidates
                .OrderBy(candidate => candidate.Duration)
                .ThenBy(candidate => candidate.Gil)
                .ThenBy(candidate => SourceRank(candidate.ChosenSource))
                .First(),
            AcquisitionStrategy.SelfSufficient => candidates
                .Where(candidate => candidate.PurchaseSteps == 0)
                .OrderBy(candidate => candidate.Duration)
                .ThenBy(candidate => SourceRank(candidate.ChosenSource))
                .First(),
            _ => candidates
                .OrderBy(candidate => candidate.Gil
                    + (decimal)candidate.Duration.TotalMinutes * _timing.ValueOfMinuteGil)
                .ThenBy(candidate => candidate.Gil)
                .ThenBy(candidate => candidate.Duration)
                .ThenBy(candidate => SourceRank(candidate.ChosenSource))
                .First(),
        };
    }

    /// <summary>The dependency recipe the expander would execute (see <see cref="RecipeSelector"/>).</summary>
    private Candidate? PlanGatherThenCraft(
        uint itemId,
        int quantity,
        bool hq,
        CraftRecipe? recipe,
        PlanningState state,
        IReadOnlyDictionary<uint, MarketPriceQuote> quotes,
        AcquisitionStrategy strategy,
        DateTimeOffset now,
        TimeSpan quoteMaximumAge,
        bool allowStaleQuotes,
        HashSet<uint> dependencyPath,
        int depth,
        bool recordSourceChoice,
        out string? error)
    {
        if (recipe is not null)
            PinGatherBelow(recipe, hq, state, new HashSet<uint> { itemId });
        return PlanCraft(itemId, quantity, hq, recipe, state, quotes, strategy, now, quoteMaximumAge,
            allowStaleQuotes, dependencyPath, depth, recordSourceChoice, out error);
    }

    /// <summary>Pins every NQ material below a recipe to gather (or craft, when not gatherable).</summary>
    private void PinGatherBelow(CraftRecipe recipe, bool hq, PlanningState state, HashSet<uint> path)
    {
        foreach (var (ingredientId, _) in recipe.Ingredients)
        {
            if (!path.Add(ingredientId))
                continue;

            var ingredientHq = state.QualityChoices.TryGetValue(ingredientId, out var configured)
                ? configured
                : hq && recipe.IngredientQuality.Any(q => q.ItemId == ingredientId && q.CanBeHq);
            // Mirrors execution: gathered and crafted NQ materials below the pin are made in full;
            // HQ needs and buy-only materials keep using bag stock. A source the user (or an
            // earlier part of the plan) already set for the item is kept.
            var existing = state.SourceChoices.GetValueOrDefault(ingredientId, MaterialSourceType.Unknown);
            if (!ingredientHq && _sourceClassifier.Classify(ingredientId) == MaterialSourceType.Gather)
            {
                if (existing == MaterialSourceType.Unknown)
                    state.SourceChoices[ingredientId] = MaterialSourceType.Gather;
                if (state.FreshStock)
                    state.FreshItems.Add(ingredientId);
            }
            else if (!ingredientHq && _recipeProvider.FindRecipes(ingredientId).Count > 0)
            {
                if (state.FreshStock)
                    state.FreshItems.Add(ingredientId);
                if (SelectRecipe(ingredientId, ingredientHq, state.SelectionContext) is { } sub)
                {
                    if (existing == MaterialSourceType.Unknown)
                        state.SourceChoices[ingredientId] = MaterialSourceType.Craft;
                    PinGatherBelow(sub, ingredientHq, state, path);
                }
            }

            path.Remove(ingredientId);
        }
    }

    private CraftRecipe? SelectRecipe(uint itemId, bool requireHq, RecipeSelectionContext selectionContext)
        => RecipeSelector.Select(_recipeProvider, itemId, requireHq, collectable: false, quickSynth: false,
            preferredClassJobId: null, selectionContext);

    private static Candidate? UnsupportedForced(MaterialSourceType source, uint itemId, out string? error)
    {
        error = $"物品 {itemId} 指定的「{source}」来源无法估价。";
        return null;
    }

    private static int DivideRoundUp(int numerator, int denominator)
        => checked((numerator + denominator - 1) / denominator);

    private static TimeSpan Multiply(TimeSpan value, int multiplier)
        => TimeSpan.FromTicks(checked(value.Ticks * multiplier));

    private static int SourceRank(MaterialSourceType source) => source switch
    {
        MaterialSourceType.Inventory => 0,
        MaterialSourceType.Craft => 1,
        MaterialSourceType.Gather => 2,
        MaterialSourceType.MarketBoard => 3,
        _ => 4,
    };

    private static DateTimeOffset? Min(DateTimeOffset? left, DateTimeOffset? right)
        => left is null ? right : right is null ? left : left < right ? left : right;

    private sealed class PlanningState
    {
        public PlanningState(InventoryLedger inventory)
            : this(
                inventory,
                (IReadOnlyDictionary<uint, MaterialSourceType>?)null,
                (IReadOnlyDictionary<uint, int>?)null,
                0,
                (IReadOnlyDictionary<MarketDepthKey, int>?)null,
                (IReadOnlyDictionary<MarketDepthKey, MarketPurchaseTarget>?)null,
                (IReadOnlyList<MarketPurchaseTarget>?)null,
                (IReadOnlyDictionary<uint, bool>?)null)
        {
        }

        public PlanningState(
            InventoryLedger inventory,
            IReadOnlyDictionary<uint, MaterialSourceType>? sourceChoices,
            IReadOnlyDictionary<uint, int>? hardPriceCeilings,
            int defaultHardPriceCeiling,
            IReadOnlyDictionary<MarketDepthKey, int>? marketQuantities = null,
            IReadOnlyDictionary<MarketDepthKey, MarketPurchaseTarget>? marketTargets = null,
            IReadOnlyList<MarketPurchaseTarget>? configuredMarketTargets = null,
            IReadOnlyDictionary<uint, bool>? qualityChoices = null,
            HashSet<uint>? manualAcquisitionItemIds = null,
            MarketPurchaseScope purchaseScope = MarketPurchaseScope.SameDataCenter,
            string? currentWorld = null,
            RecipeSelectionContext? selectionContext = null)
        {
            Inventory = inventory;
            SelectionContext = selectionContext ?? RecipeSelectionContext.Unrestricted;
            SourceChoices = sourceChoices is null
                ? []
                : new Dictionary<uint, MaterialSourceType>(sourceChoices);
            HardPriceCeilings = hardPriceCeilings is null
                ? []
                : new Dictionary<uint, int>(hardPriceCeilings);
            DefaultHardPriceCeiling = Math.Max(0, defaultHardPriceCeiling);
            PriceCeilings = [];
            MarketQuantities = marketQuantities is null
                ? []
                : new Dictionary<MarketDepthKey, int>(marketQuantities);
            MarketTargets = marketTargets is null
                ? []
                : new Dictionary<MarketDepthKey, MarketPurchaseTarget>(marketTargets);
            QualityChoices = qualityChoices is null
                ? []
                : new Dictionary<uint, bool>(qualityChoices);
            ManualAcquisitionItemIds = manualAcquisitionItemIds ?? [];
            PurchaseScope = purchaseScope;
            CurrentWorld = currentWorld?.Trim() ?? string.Empty;
            if (configuredMarketTargets is not null)
            {
                foreach (var target in configuredMarketTargets.Where(target
                             => target.ItemId != 0 && !string.IsNullOrWhiteSpace(target.WorldName)))
                    MarketTargets[new MarketDepthKey(target.ItemId, target.Hq)] = target;
            }
        }

        private PlanningState(
            InventoryLedger inventory,
            Dictionary<uint, MaterialSourceType> sourceChoices,
            Dictionary<uint, int> hardPriceCeilings,
            int defaultHardPriceCeiling,
            Dictionary<uint, int> priceCeilings,
            Dictionary<MarketDepthKey, int> marketQuantities,
            Dictionary<MarketDepthKey, MarketPurchaseTarget> marketTargets,
            Dictionary<uint, bool> qualityChoices,
            HashSet<uint> manualAcquisitionItemIds,
            MarketPurchaseScope purchaseScope,
            string currentWorld,
            RecipeSelectionContext selectionContext)
        {
            Inventory = inventory;
            SelectionContext = selectionContext;
            SourceChoices = sourceChoices;
            HardPriceCeilings = hardPriceCeilings;
            DefaultHardPriceCeiling = defaultHardPriceCeiling;
            PriceCeilings = priceCeilings;
            MarketQuantities = marketQuantities;
            MarketTargets = marketTargets;
            QualityChoices = qualityChoices;
            ManualAcquisitionItemIds = manualAcquisitionItemIds;
            PurchaseScope = purchaseScope;
            CurrentWorld = currentWorld;
        }

        public InventoryLedger Inventory { get; }
        public Dictionary<uint, MaterialSourceType> SourceChoices { get; }
        public Dictionary<uint, int> HardPriceCeilings { get; }
        public int DefaultHardPriceCeiling { get; }
        public Dictionary<uint, int> PriceCeilings { get; }
        public Dictionary<MarketDepthKey, int> MarketQuantities { get; }
        public Dictionary<MarketDepthKey, MarketPurchaseTarget> MarketTargets { get; }
        public Dictionary<uint, bool> QualityChoices { get; }
        public HashSet<uint> ManualAcquisitionItemIds { get; }

        /// <summary>Items planned without using bag stock (see <see cref="Order.FreshGatherMaterialIds"/>).</summary>
        public HashSet<uint> FreshItems { get; init; } = [];

        /// <summary>"Use bag items first" is off for the order.</summary>
        public bool FreshStock { get; init; }
        public MarketPurchaseScope PurchaseScope { get; }
        public string CurrentWorld { get; }
        public RecipeSelectionContext SelectionContext { get; }

        public PlanningState Clone()
            => new(
                Inventory.Clone(),
                new Dictionary<uint, MaterialSourceType>(SourceChoices),
                new Dictionary<uint, int>(HardPriceCeilings),
                DefaultHardPriceCeiling,
                new Dictionary<uint, int>(PriceCeilings),
                new Dictionary<MarketDepthKey, int>(MarketQuantities),
                new Dictionary<MarketDepthKey, MarketPurchaseTarget>(MarketTargets),
                new Dictionary<uint, bool>(QualityChoices),
                ManualAcquisitionItemIds,
                PurchaseScope,
                CurrentWorld,
                SelectionContext)
            {
                FreshItems = [.. FreshItems],
                FreshStock = FreshStock,
            };
    }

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

        private InventoryLedger(Dictionary<uint, ItemCount> items) => _items = items;

        public InventoryLedger Clone() => new(_items.ToDictionary(pair => pair.Key, pair => pair.Value));

        public int Consume(uint itemId, int quantity, bool hq)
        {
            if (quantity <= 0 || !_items.TryGetValue(itemId, out var count))
                return 0;

            int consumed;
            if (hq)
            {
                consumed = Math.Min(quantity, count.Hq);
                count = count with { Total = count.Total - consumed, Hq = count.Hq - consumed };
            }
            else
            {
                consumed = Math.Min(quantity, count.Total);
                var nq = count.Total - count.Hq;
                var consumedHq = Math.Max(0, consumed - nq);
                count = count with { Total = count.Total - consumed, Hq = count.Hq - consumedHq };
            }

            if (count.Total == 0)
                _items.Remove(itemId);
            else
                _items[itemId] = count;
            return consumed;
        }

        public void Add(uint itemId, int quantity, bool hq)
        {
            _items.TryGetValue(itemId, out var current);
            _items[itemId] = new ItemCount(
                checked(current.Total + quantity),
                checked(current.Hq + (hq ? quantity : 0)));
        }

        private readonly record struct ItemCount(int Total, int Hq);
    }

    private sealed record Candidate(
        PlanningState State,
        long Gil,
        TimeSpan Duration,
        int PurchaseSteps,
        int CraftSteps,
        int GatherSteps,
        DateTimeOffset? OldestQuoteAt,
        MaterialSourceType ChosenSource,
        bool HasUnpricedPurchases = false,
        bool HasStaleQuotes = false)
    {
        public static Candidate Empty(PlanningState state)
            => new(state, 0, TimeSpan.Zero, 0, 0, 0, null, MaterialSourceType.Inventory);

        public Candidate Add(Candidate other)
            => new(
                other.State,
                checked(Gil + other.Gil),
                Duration + other.Duration,
                checked(PurchaseSteps + other.PurchaseSteps),
                checked(CraftSteps + other.CraftSteps),
                checked(GatherSteps + other.GatherSteps),
                Min(OldestQuoteAt, other.OldestQuoteAt),
                ChosenSource,
                HasUnpricedPurchases || other.HasUnpricedPurchases,
                HasStaleQuotes || other.HasStaleQuotes);
    }

    private readonly record struct MarketDepthKey(uint ItemId, bool Hq);
}

public sealed record StrategyTimingProfile
{
    public static StrategyTimingProfile Default { get; } = new();

    public TimeSpan CraftRound { get; init; } = TimeSpan.FromSeconds(45);
    public TimeSpan GatherSetup { get; init; } = TimeSpan.FromSeconds(120);
    public TimeSpan GatherPerItem { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan MarketSetup { get; init; } = TimeSpan.FromSeconds(90);
    public TimeSpan MarketPerListing { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan VendorSetup { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan VendorPerItem { get; init; } = TimeSpan.FromSeconds(2);
    public decimal ValueOfMinuteGil { get; init; } = 1_000m;
    public decimal PriceToleranceRate { get; init; } = 0.05m;
    public int MaximumPriceToleranceGil { get; init; } = 5_000;
}

public sealed record StrategyEstimate
{
    public long EstimatedGil { get; init; }
    public TimeSpan EstimatedDuration { get; init; }
    public int PurchaseSteps { get; init; }
    public int CraftSteps { get; init; }
    public int GatherSteps { get; init; }
    public DateTimeOffset? OldestQuoteAt { get; init; }
    public bool HasUnpricedPurchases { get; init; }
    public bool HasStaleQuotes { get; init; }
}

public sealed record MaterialStrategyResult
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public IReadOnlyList<Order> Orders { get; init; } = Array.Empty<Order>();
    public IReadOnlyList<uint> ManualAcquisitionItemIds { get; init; } = Array.Empty<uint>();
    public StrategyEstimate Estimate { get; init; } = new();

    public static MaterialStrategyResult Failed(
        string error,
        IReadOnlyList<uint>? manualAcquisitionItemIds = null)
        => new()
        {
            ErrorMessage = error,
            ManualAcquisitionItemIds = manualAcquisitionItemIds ?? Array.Empty<uint>(),
        };
}
