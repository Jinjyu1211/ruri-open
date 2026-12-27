using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Dalamud.Plugin.Services;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Lumina.Excel.Sheets;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Maps the current client Recipe sheet to the Dalamud-free recipe model.
/// Formula fields follow the API 15 Artisan implementation (BSD-3-Clause),
/// independently adapted for this project.
/// </summary>
public sealed class LuminaRecipeProvider : IRecipeProvider
{
    private Dictionary<uint, List<CraftRecipe>> _recipesByItemId = new();
    private Dictionary<uint, CraftRecipe> _recipeByRecipeId = new();
    private readonly IDataManager _dataManager;
    private volatile bool _initialized;

    public bool IsInitialized => _initialized;

    public LuminaRecipeProvider(IDataManager dataManager)
    {
        _dataManager = dataManager;
    }

    public void InitializeFromLumina(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_initialized)
            return;

        var sheet = _dataManager.GetExcelSheet<Recipe>()
            ?? throw new InvalidOperationException("读不到游戏配方数据表（Recipe）。");
        var recipesByItemId = new Dictionary<uint, List<CraftRecipe>>();
        var recipesByRecipeId = new Dictionary<uint, CraftRecipe>();
        var collectableTiers = LoadCollectableQualityTiers(cancellationToken);

        foreach (var row in sheet)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var recipe = MapRecipe(row, collectableTiers);
            if (recipe is null)
                continue;

            if (!recipesByItemId.TryGetValue(recipe.ItemResultId, out var candidates))
            {
                candidates = new List<CraftRecipe>();
                recipesByItemId.Add(recipe.ItemResultId, candidates);
            }

            candidates.Add(recipe);
            recipesByRecipeId[recipe.RecipeId] = recipe;
        }

        foreach (var candidates in recipesByItemId.Values)
            candidates.Sort(static (left, right) => left.RecipeId.CompareTo(right.RecipeId));

        cancellationToken.ThrowIfCancellationRequested();
        _recipesByItemId = recipesByItemId;
        _recipeByRecipeId = recipesByRecipeId;
        _initialized = true;
    }

    /// <summary>
    /// Collectable turn-in tiers per item from CollectablesShopItem → CollectablesShopRefine,
    /// as quality thresholds (collectability × 10). An item listed by several shops gets the
    /// union of their tiers. Missing sheets degrade to "no tiers" (the recipe's own
    /// RequiredQuality is then the only collectable target, as before).
    /// </summary>
    private Dictionary<uint, IReadOnlyList<int>> LoadCollectableQualityTiers(CancellationToken cancellationToken)
    {
        var tiers = new Dictionary<uint, SortedSet<int>>();
        try
        {
            var shopItems = _dataManager.GetSubrowExcelSheet<CollectablesShopItem>();
            foreach (var rows in shopItems)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var subrow in rows)
                {
                    var itemId = subrow.Item.RowId;
                    if (itemId == 0 || subrow.CollectablesShopRefine.RowId == 0)
                        continue;
                    var refine = subrow.CollectablesShopRefine.Value;
                    foreach (var collectability in new[]
                             {
                                 (int)refine.LowCollectability,
                                 (int)refine.MidCollectability,
                                 (int)refine.HighCollectability,
                             })
                    {
                        if (collectability <= 0)
                            continue;
                        if (!tiers.TryGetValue(itemId, out var set))
                            tiers[itemId] = set = new SortedSet<int>();
                        set.Add(collectability * 10);
                    }
                }
            }

            // Custom delivery (老主顾) collectables are not sold back to the collectables shop: their
            // tiers come from SatisfactionSupply (2026-11-23: without them the solver crafted
            // collectability 0 and the client counted none of them).
            foreach (var rows in _dataManager.GetSubrowExcelSheet<SatisfactionSupply>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var subrow in rows)
                {
                    var itemId = subrow.Item.RowId;
                    if (itemId == 0)
                        continue;
                    foreach (var collectability in new[] { (int)subrow.CollectabilityLow, (int)subrow.CollectabilityMid, (int)subrow.CollectabilityHigh })
                    {
                        if (collectability <= 0)
                            continue;
                        if (!tiers.TryGetValue(itemId, out var set))
                            tiers[itemId] = set = new SortedSet<int>();
                        set.Add(collectability * 10);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Optional metadata: never block recipe loading on it.
            return new Dictionary<uint, IReadOnlyList<int>>();
        }

        try
        {
            // 天穹街 turn-ins: the recipes carry no required quality and the shop does not list them, so
            // without these the solver has no target and the copies come out below the lowest tier.
            foreach (var row in _dataManager.GetExcelSheet<HWDCrafterSupply>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var entry in row.HWDCrafterSupplyParams)
                {
                    var itemId = entry.ItemTradeIn.RowId;
                    if (itemId == 0)
                        continue;
                    foreach (var collectability in new[] { (int)entry.BaseCollectableRating, (int)entry.MidCollectableRating, (int)entry.HighCollectableRating })
                    {
                        if (collectability <= 0)
                            continue;
                        if (!tiers.TryGetValue(itemId, out var set))
                            tiers[itemId] = set = new SortedSet<int>();
                        set.Add(collectability * 10);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Optional metadata: the other tiers stay.
        }

        void Add(uint itemId, params int[] collectabilities)
        {
            foreach (var collectability in collectabilities)
            {
                if (itemId == 0 || collectability <= 0)
                    continue;
                if (!tiers.TryGetValue(itemId, out var set))
                    tiers[itemId] = set = new SortedSet<int>();
                set.Add(collectability * 10);
            }
        }

        try
        {
            // 萨雷安魔法大学 and 珠串万货街 deliveries (also the trade quests that ask for them).
            foreach (var row in _dataManager.GetExcelSheet<SharlayanCraftWorksSupply>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var entry in row.Item)
                    Add(entry.ItemId.RowId, entry.CollectabilityMid, entry.CollectabilityHigh);
            }

            foreach (var row in _dataManager.GetExcelSheet<BankaCraftWorksSupply>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var entry in row.Item)
                {
                    if (entry.Collectability.ValueNullable is { } refine)
                        Add(entry.ItemId.RowId, refine.CollectabilityLow, refine.CollectabilityMid, refine.CollectabilityHigh);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Optional metadata: the other tiers stay.
        }

        return tiers.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<int>)pair.Value.ToArray());
    }

    private static CraftRecipe? MapRecipe(Recipe row, IReadOnlyDictionary<uint, IReadOnlyList<int>> collectableTiers)
    {
        if (row.ItemResult.RowId == 0 || row.RecipeLevelTable.RowId == 0)
            return null;

        var level = row.RecipeLevelTable.Value;
        var ingredients = new List<(uint ItemId, int Quantity)>(row.Ingredient.Count);
        var ingredientQuality = new List<CraftIngredientQuality>(row.Ingredient.Count);

        for (var index = 0; index < row.Ingredient.Count; index++)
        {
            var itemId = row.Ingredient[index].RowId;
            var quantity = (int)row.AmountIngredient[index];
            if (itemId != 0 && quantity > 0)
            {
                ingredients.Add((itemId, quantity));
                var item = row.Ingredient[index].Value;
                ingredientQuality.Add(new CraftIngredientQuality(
                    itemId,
                    quantity,
                    item.CanBeHq,
                    checked((int)item.LevelItem.RowId)));
            }
        }

        return new CraftRecipe
        {
            RecipeId = row.RowId,
            ItemResultId = row.ItemResult.RowId,
            AmountResult = Math.Max(1, (int)row.AmountResult),
            // CraftType rows 0..7 correspond to ClassJob rows 8..15.
            ClassJobId = row.CraftType.RowId + 8,
            CraftLevel = level.ClassJobLevel,
            CraftDurability = level.Durability * row.DurabilityFactor / 100,
            CraftProgress = level.Difficulty * row.DifficultyFactor / 100,
            CraftQualityMax = (int)(level.Quality * row.QualityFactor / 100),
            CraftProgressDivider = level.ProgressDivider,
            CraftProgressModifier = level.ProgressModifier,
            CraftQualityDivider = level.QualityDivider,
            CraftQualityModifier = level.QualityModifier,
            CanHq = row.CanHq,
            CanQuickSynth = row.CanQuickSynth,
            // ConditionsFlag 15 is used by recipes that are marked expert in the sheet but
            // still use the ordinary condition set. Artisan applies the same compatibility
            // override so those recipes do not enter the expert-condition solver path.
            // Conversely, recipes not marked expert whose flags allow expert-only conditions
            // (Cosmic Exploration, ConditionsFlag 995) must use the expert condition model.
            IsExpert = RecipeConditionPolicy.UsesExpertConditions(row.IsExpert, level.ConditionsFlag),
            ConditionFlags = checked((ushort)level.ConditionsFlag),
            IsCollectable = row.ItemResult.Value.AlwaysCollectable,
            RequiredItemId = row.ItemRequired.RowId,
            RequiredQuality = (int)row.RequiredQuality,
            CollectableQualityTiers = collectableTiers.TryGetValue(row.ItemResult.RowId, out var tiers)
                ? tiers
                : Array.Empty<int>(),
            MaterialQualityFactor = row.MaterialQualityFactor,
            Ingredients = ingredients.ToArray(),
            IngredientQuality = ingredientQuality.ToArray(),
        };
    }

    public void AddRecipe(CraftRecipe recipe)
    {
        if (!_recipesByItemId.TryGetValue(recipe.ItemResultId, out var candidates))
        {
            candidates = new List<CraftRecipe>();
            _recipesByItemId.Add(recipe.ItemResultId, candidates);
        }

        candidates.RemoveAll(candidate => candidate.RecipeId == recipe.RecipeId);
        candidates.Add(recipe);
        candidates.Sort(static (left, right) => left.RecipeId.CompareTo(right.RecipeId));
        _recipeByRecipeId[recipe.RecipeId] = recipe;
    }

    public CraftRecipe? FindRecipe(uint itemId)
        => _recipesByItemId.TryGetValue(itemId, out var candidates) ? candidates[0] : null;

    public IReadOnlyList<CraftRecipe> FindRecipes(uint itemId)
        => _recipesByItemId.TryGetValue(itemId, out var candidates)
            ? candidates
            : Array.Empty<CraftRecipe>();

    public CraftRecipe? GetRecipe(uint recipeId)
        => _recipeByRecipeId.TryGetValue(recipeId, out var recipe) ? recipe : null;

    public bool HasRecipe(uint itemId) => _recipesByItemId.ContainsKey(itemId);
}
