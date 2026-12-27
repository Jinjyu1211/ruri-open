namespace Ruri.Adapters.Dalamud;

/// <summary>Chooses the condition model family of a recipe from its RecipeLevelTable flags.</summary>
internal static class RecipeConditionPolicy
{
    /// <summary>Normal, Good, Excellent and Poor: the ordinary (non-expert) condition set.</summary>
    internal const uint OrdinaryConditionFlags = 15;

    /// <summary>
    /// True when the recipe must use the expert condition model. ConditionsFlag 15 recipes
    /// use the ordinary set even when the sheet marks them expert (Artisan applies the same
    /// override). Conversely, flags that allow conditions outside the ordinary set (Centered,
    /// Sturdy, Pliant, Malleable, Primed, Good Omen) need the expert model even when the sheet
    /// does not mark the recipe expert — e.g. the ConditionsFlag 995 Cosmic Exploration
    /// recipes — otherwise the first Sturdy/Pliant observation is an unmodelled condition and
    /// the craft stops.
    /// </summary>
    internal static bool UsesExpertConditions(bool sheetIsExpert, uint conditionsFlag)
        => conditionsFlag != OrdinaryConditionFlags
           && (sheetIsExpert || (conditionsFlag & ~OrdinaryConditionFlags) != 0);
}
