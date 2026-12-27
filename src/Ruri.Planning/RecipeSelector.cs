using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Planning;

/// <summary>
/// The single automatic recipe choice shared by the dependency expander and the material strategy
/// optimizer. 413 client items have alternative recipes whose ingredients differ (usually the
/// crystal element, sometimes quantities or yield). The optimizer used to price the lowest recipe
/// id while the expander executes the current job's recipe, so a strategy could price and choose
/// sources for materials the executed recipe never uses, and leave the materials it does use on
/// default sources.
/// </summary>
public static class RecipeSelector
{
    /// <summary>Automatic candidates in preference order (current job first, then recipe id).</summary>
    public static IReadOnlyList<CraftRecipe> Candidates(
        IRecipeProvider recipeProvider,
        uint itemId,
        uint? preferredClassJobId,
        RecipeSelectionContext selectionContext)
        => recipeProvider.FindRecipes(itemId)
            .Where(recipe => recipe.ItemResultId == itemId)
            .Where(recipe => !preferredClassJobId.HasValue
                || recipe.ClassJobId == preferredClassJobId.Value)
            .Where(recipe => preferredClassJobId.HasValue
                || selectionContext.Allows(recipe.ClassJobId))
            .OrderBy(recipe => preferredClassJobId.HasValue
                ? 0
                : selectionContext.GetPreferenceRank(recipe.ClassJobId))
            .ThenBy(recipe => recipe.RecipeId)
            .ToList();

    /// <summary>The first candidate that supports the requested result kind, or null.</summary>
    public static CraftRecipe? Select(
        IRecipeProvider recipeProvider,
        uint itemId,
        bool requireHq,
        bool collectable,
        bool quickSynth,
        uint? preferredClassJobId,
        RecipeSelectionContext selectionContext)
        => FirstSupporting(
            Candidates(recipeProvider, itemId, preferredClassJobId, selectionContext),
            requireHq,
            collectable,
            quickSynth);

    public static CraftRecipe? FirstSupporting(
        IEnumerable<CraftRecipe> candidates,
        bool requireHq,
        bool collectable,
        bool quickSynth)
        => candidates.FirstOrDefault(recipe
            => (!requireHq || recipe.CanHq)
               && (!collectable || recipe.IsCollectable)
               && (!quickSynth || recipe.CanQuickSynth));
}
