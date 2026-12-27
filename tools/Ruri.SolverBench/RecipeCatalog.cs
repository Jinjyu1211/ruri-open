using System;
using System.Collections.Generic;
using System.Linq;
using Lumina;
using Lumina.Data;
using Lumina.Excel.Sheets;
using Ruri.Core.Models;

namespace Ruri.SolverBench;

/// <summary>One mapped client recipe plus offline-only metadata used by the benchmark.</summary>
internal sealed record BenchRecipe(
    CraftRecipe Recipe,
    string ItemName,
    int RecipeLevelTableId,
    IReadOnlyList<int> CollectableThresholds);

/// <summary>
/// Reads the installed CN client Recipe sheet with Lumina. The mapping below mirrors
/// <c>src/Ruri.Adapters.Dalamud/LuminaRecipeProvider.MapRecipe</c> field by field so that the
/// benchmark feeds the solver exactly the values the plugin feeds it in game.
/// </summary>
internal static class RecipeCatalog
{
    public const string DefaultSqpack = @"C:\Program Files\上海数龙科技有限公司\最终幻想XIV\game\sqpack";

    public static List<BenchRecipe> Load(string sqpackPath)
    {
        var gameData = new GameData(sqpackPath, new LuminaOptions
        {
            DefaultExcelLanguage = Language.ChineseSimplified,
        });
        var sheet = gameData.GetExcelSheet<Recipe>()
            ?? throw new InvalidOperationException("Recipe sheet unavailable");
        var thresholds = LoadCollectableThresholds(gameData);

        var result = new List<BenchRecipe>();
        foreach (var row in sheet)
        {
            var mapped = MapRecipe(row);
            if (mapped is null)
                continue;
            string name;
            try { name = row.ItemResult.Value.Name.ExtractText(); }
            catch { name = $"Item{row.ItemResult.RowId}"; }
            thresholds.TryGetValue(mapped.ItemResultId, out var collectable);
            result.Add(new BenchRecipe(mapped, name, (int)row.RecipeLevelTable.RowId,
                collectable ?? (IReadOnlyList<int>)Array.Empty<int>()));
        }

        return result;
    }

    // Mirror of LuminaRecipeProvider.MapRecipe (keep in sync).
    private static CraftRecipe? MapRecipe(Recipe row)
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
            // Mirrors LuminaRecipeProvider.UsesExpertConditions: flags with conditions outside the
            // ordinary set (e.g. Cosmic Exploration 995) use the expert condition model.
            IsExpert = level.ConditionsFlag != 15
                && (row.IsExpert || (level.ConditionsFlag & ~15u) != 0),
            ConditionFlags = checked((ushort)level.ConditionsFlag),
            IsCollectable = row.ItemResult.Value.AlwaysCollectable,
            RequiredQuality = (int)row.RequiredQuality,
            MaterialQualityFactor = row.MaterialQualityFactor,
            Ingredients = ingredients.ToArray(),
            IngredientQuality = ingredientQuality.ToArray(),
        };
    }

    /// <summary>
    /// Collectable turn-in tiers (collectability × 10 = quality) from CollectablesShopItem →
    /// CollectablesShopRefine. Mirrors LuminaRecipeProvider.CollectableQualityTiers.
    /// </summary>
    private static Dictionary<uint, IReadOnlyList<int>> LoadCollectableThresholds(GameData gameData)
    {
        var result = new Dictionary<uint, IReadOnlyList<int>>();
        try
        {
            var shopItems = gameData.GetSubrowExcelSheet<CollectablesShopItem>();
            if (shopItems is null)
                return result;
            foreach (var rows in shopItems)
            {
                foreach (var subrow in rows)
                {
                    var itemId = subrow.Item.RowId;
                    if (itemId == 0 || subrow.CollectablesShopRefine.RowId == 0)
                        continue;
                    var refine = subrow.CollectablesShopRefine.Value;
                    var tiers = new[] { (int)refine.LowCollectability, (int)refine.MidCollectability, (int)refine.HighCollectability }
                        .Where(value => value > 0)
                        .Select(value => value * 10)
                        .Distinct()
                        .OrderBy(value => value)
                        .ToArray();
                    // Union across shops, like LuminaRecipeProvider.
                    if (tiers.Length > 0)
                        result[itemId] = result.TryGetValue(itemId, out var existing)
                            ? existing.Concat(tiers).Distinct().OrderBy(value => value).ToArray()
                            : tiers;
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[catalog] collectable thresholds unavailable: {ex.GetType().Name}: {ex.Message}");
        }

        return result;
    }
}
