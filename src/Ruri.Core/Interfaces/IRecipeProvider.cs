using System;
using System.Collections.Generic;
using Ruri.Core.Models;

namespace Ruri.Core.Interfaces;

/// <summary>
/// Provides recipe data. Implemented by Adapters.Dalamud using Lumina.
/// </summary>
public interface IRecipeProvider
{
    /// <summary>Find a recipe that produces the given item.</summary>
    CraftRecipe? FindRecipe(uint itemId);

    /// <summary>
    /// Find every recipe that produces an item. Implementations should return candidates in
    /// a stable order. The default preserves compatibility with single-recipe providers.
    /// </summary>
    IReadOnlyList<CraftRecipe> FindRecipes(uint itemId)
    {
        var recipe = FindRecipe(itemId);
        return recipe == null ? Array.Empty<CraftRecipe>() : new[] { recipe };
    }

    /// <summary>Get recipe by ID.</summary>
    CraftRecipe? GetRecipe(uint recipeId);

    /// <summary>Check if an item can be crafted (has a recipe).</summary>
    bool HasRecipe(uint itemId);
}
