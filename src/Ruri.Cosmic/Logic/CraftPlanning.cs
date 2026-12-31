using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;

namespace Ruri.Cosmic.Logic;

public enum CraftDecisionKind : byte
{
    Craft,
    OutOfMaterials,
    Nothing,
}

public readonly record struct CraftDecision(CraftDecisionKind Kind, CraftRecipeInfo? Recipe = null, int Count = 0)
{
    public static CraftDecision Make(CraftRecipeInfo r, int count) => new(CraftDecisionKind.Craft, r, Math.Max(1, count));
    public static readonly CraftDecision OutOfMaterials = new(CraftDecisionKind.OutOfMaterials);
    public static readonly CraftDecision Nothing = new(CraftDecisionKind.Nothing);
}

/// <summary>What to craft next for a crafting mission, using real per-craft ingredient amounts.</summary>
public static class CraftPlanner
{
    public static CraftDecision Next(MissionInfo m, Func<uint, int> held, Func<uint, int>? productCount = null)
    {
        if (m.Products.Count == 0)
            return CraftDecision.Nothing;

        if (m.PreCrafts.Count > 0)
        {
            var pre = m.PreCrafts[0];
            var main = m.Products[0];
            var mainCraftable = main.CraftableCount(held);
            if (mainCraftable >= 1)
            {
                var have = held(main.ItemId);
                var gap = main.Required - have;
                return CraftDecision.Make(main, gap > 0 ? Math.Min(gap, mainCraftable) : 1);
            }

            var preCraftable = pre.CraftableCount(held);
            if (preCraftable >= 1)
            {
                var want = pre.Required - held(pre.ItemId);
                if (main.Required > 1 && held(main.ItemId) == 0)
                    want *= main.Required;
                return CraftDecision.Make(pre, Math.Clamp(want, 1, preCraftable));
            }

            return CraftDecision.OutOfMaterials;
        }

        foreach (var p in m.Products)
        {
            var gap = p.Required - (productCount ?? held)(p.ItemId);
            if (gap <= 0)
                continue;
            var craftable = p.CraftableCount(held);
            if (craftable < 1)
                return CraftDecision.OutOfMaterials;
            return CraftDecision.Make(p, Math.Min(gap, craftable));
        }

        var first = m.Products[0];
        return first.CraftableCount(held) >= 1 ? CraftDecision.Make(first, 1) : CraftDecision.OutOfMaterials;
    }

    /// <summary>
    /// Resolve the craft settings for one recipe: global standard/expert profile unless the recipe
    /// overrides it; leveling forces progress-only.
    /// </summary>
    public static CraftProfile Resolve(CraftRecipeInfo recipe, MissionSettings settings, EffectiveSettings effective, RunMode mode)
    {
        CraftProfile profile;
        if (settings.Recipes.TryGetValue(recipe.RecipeId, out var rs) && !rs.UseGlobal)
            profile = rs.Profile.Clone();
        else
            profile = (recipe.IsExpert ? effective.ExpertCraft : effective.StandardCraft).Clone();
        if (mode == RunMode.Leveling && profile.Strategy != CraftStrategy.MaximizeQuality)
            profile.Strategy = CraftStrategy.ProgressOnly;
        return profile;
    }
}

public enum DualAction : byte
{
    Wait,
    Abandon,
    Gather,
    Craft,
}

public readonly record struct DualDecision(DualAction Action, int Pieces, IReadOnlyList<ItemAmount> Missing);

/// <summary>Dual-class (gather + craft) planning: pieces per goal (Gold 3 / Silver 2 / Bronze 1).</summary>
public static class DualClassPlanner
{
    public static int PiecesFor(TurnInGoal goal) => goal switch
    {
        TurnInGoal.Silver => 2,
        TurnInGoal.Bronze => 1,
        _ => 3,
    };

    public static DualDecision Next(MissionInfo m, TurnInGoal goal, Func<uint, int> held, bool solverBusy)
    {
        if (solverBusy)
            return new(DualAction.Wait, 0, []);
        if (m.Products.Count == 0)
            return new(DualAction.Abandon, 0, []);
        var product = m.Products[0];
        var pieces = PiecesFor(goal);
        if (held(product.ItemId) >= pieces)
            pieces = 1;

        var missing = new List<ItemAmount>();
        foreach (var ing in product.Ingredients)
        {
            if (ing.ItemId == MoonRegistry.CosmicCrateItemId)
            {
                if (held(ing.ItemId) <= 0)
                    return new(DualAction.Abandon, pieces, []);
                continue;
            }

            var need = ing.Amount * pieces;
            var have = held(ing.ItemId);
            if (have < need)
                missing.Add(new ItemAmount(ing.ItemId, need - have));
        }

        return missing.Count > 0 ? new(DualAction.Gather, pieces, missing) : new(DualAction.Craft, pieces, []);
    }

    /// <summary>While fishing for a dual mission: stop once every non-crate material covers the pieces.</summary>
    public static bool FishingDone(MissionInfo m, TurnInGoal goal, Func<uint, int> held)
    {
        if (m.Products.Count == 0)
            return true;
        var product = m.Products[0];
        var pieces = PiecesFor(goal);
        if (held(product.ItemId) >= pieces)
            pieces = 1;
        return product.Ingredients.Where(i => i.ItemId != MoonRegistry.CosmicCrateItemId).All(i => held(i.ItemId) >= i.Amount * pieces);
    }
}
