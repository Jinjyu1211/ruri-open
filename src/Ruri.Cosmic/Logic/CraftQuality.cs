using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Logic;

/// <summary>
/// One quality a mission craft can aim for, and the mission rating multiplier (research data scales
/// 5/4/1 with gold/silver/bronze) it is expected to give when every craft reaches it.
/// </summary>
public readonly record struct CraftQualityTarget(int Quality, double Multiplier);

/// <summary>
/// Quality targets of cosmic mission crafts. Mission score follows the quality of what is handed in,
/// and gold needs nearly the full score of every item (2 items: 1600–2000 of 2000; 3 items:
/// 2400–3000 of 3000), so every craft of a mission (its materials too: they raise the product's
/// starting quality and count a little themselves) aims as high as the preflight can prove.
/// </summary>
public static class CraftQuality
{
    public const double GoldMultiplier = 5;
    public const double SilverMultiplier = 4;
    public const double BronzeMultiplier = 1;

    /// <summary>Score of one item at its top tier (gold of the one-item missions is 1000, of the two-item ones 2000).</summary>
    public const int ItemScore = 1000;

    /// <summary>
    /// Targets, best first; empty when the craft is completion only. Collectables use their own
    /// low/mid/high tiers (percent of the maximum quality); other products aim for full quality (HQ)
    /// with two partial steps below. <paramref name="aimMax"/>: the tiers were met before and the
    /// mission still missed gold, so full quality is tried first.
    /// </summary>
    public static IReadOnlyList<CraftQualityTarget> Targets(CraftRecipeInfo recipe, TurnInGoal goal, CraftStrategy strategy, bool aimMax)
    {
        if (strategy == CraftStrategy.ProgressOnly || recipe.Quality <= 0)
            return [];
        var list = new List<CraftQualityTarget>();
        var tiers = recipe.QualityTierPercents.Where(static p => p > 0).Distinct().OrderByDescending(static p => p).ToArray();
        if (tiers.Length == 0)
        {
            list.Add(new(recipe.Quality, GoldMultiplier));
            list.Add(new(AtPercent(recipe.Quality, 85), 2));
            list.Add(new(AtPercent(recipe.Quality, 60), BronzeMultiplier));
            return list.DistinctBy(static t => t.Quality).ToArray();
        }

        if (aimMax || strategy == CraftStrategy.MaximizeQuality)
            list.Add(new(recipe.Quality, GoldMultiplier));
        var wanted = goal switch
        {
            TurnInGoal.Silver => SilverMultiplier,
            TurnInGoal.Bronze => BronzeMultiplier,
            _ => GoldMultiplier,
        };
        for (var i = 0; i < tiers.Length; i++)
        {
            var multiplier = i switch
            {
                0 => GoldMultiplier,
                1 when tiers.Length > 2 => SilverMultiplier,
                _ => BronzeMultiplier,
            };
            if (multiplier <= wanted || list.Count > 0)
                list.Add(new(AtPercent(recipe.Quality, tiers[i]), multiplier));
        }

        return list.DistinctBy(static t => t.Quality).ToArray();
    }

    private static int AtPercent(int quality, int percent) => (int)Math.Min(quality, (quality * (long)percent + 99) / 100);

    /// <summary>
    /// Multiplier the proven qualities promise, or null when one of the mission's recipes was not
    /// evaluated yet. <paramref name="proven"/>: the highest target proven for a recipe (0 =
    /// completion only, -1 = not even that).
    /// </summary>
    public static double? ProvenMultiplier(MissionInfo m, MissionSettings? settings, Func<uint, int?> proven)
    {
        double? worst = null;
        foreach (var recipe in m.Products.Concat(m.PreCrafts))
        {
            if (proven(recipe.RecipeId) is not { } quality)
                return null;
            double value = quality < 0 || m.BronzeScore > 0 ? 0 : BronzeMultiplier;
            foreach (var target in Targets(recipe, settings?.Goal ?? TurnInGoal.Gold, CraftStrategy.Default, settings?.Stats.AimMax == true))
            {
                if (quality < target.Quality)
                    continue;
                value = target.Multiplier;
                break;
            }

            worst = worst is { } w ? Math.Min(w, value) : value;
        }

        return worst;
    }

    /// <summary>Crafts one run of the mission makes (the required products and their materials).</summary>
    public static int CraftCount(MissionInfo m)
    {
        if (m.Products.Count == 0)
            return 0;
        var products = m.Products.Sum(static p => p.Required);
        return m.PreCrafts.Count == 0 ? products : products + m.PreCrafts[0].Required * m.Products[0].Required;
    }
}
