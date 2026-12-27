using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Crafting;
using Ruri.Core.Models;
using Ruri.Crafting.Execution;

namespace Ruri.SolverBench;

/// <summary>Synthetic crafter stat profile (documented as synthetic, not a gear guarantee).</summary>
internal sealed record StatProfile(
    string Name,
    int Level,
    int Craftsmanship,
    int Control,
    int Cp,
    bool UnlockedManipulation = true,
    bool Specialist = false)
{
    public static readonly IReadOnlyDictionary<string, StatProfile> All = new Dictionary<string, StatProfile>(StringComparer.OrdinalIgnoreCase)
    {
        // 2026-09-23 audit profile (also the 36086 live failure stats).
        ["audit"] = new("audit", 100, 5865, 5577, 791),
        // Mid gear level-100 crafter (roughly unmelded crafted gear).
        ["mid"] = new("mid", 100, 4500, 4300, 650),
        // 2026-11-23 cosmic BSM (recipe 38005 live failure stats).
        ["bsm1123"] = new("bsm1123", 100, 4103, 4520, 641),
        // Lower-level job: level 90 with late-6.x style stats; only recipes <= level 90.
        ["low90"] = new("low90", 90, 4045, 3964, 601),
        // Older job: level 70 crafter; only recipes <= level 70.
        ["low70"] = new("low70", 70, 2100, 2000, 520),
    };
}

/// <summary>Order goal variant applied to a recipe group.</summary>
internal enum GoalVariant
{
    /// <summary>NQ order: complete only.</summary>
    Nq,

    /// <summary>HQ order (max quality) from zero initial quality.</summary>
    Hq0,

    /// <summary>HQ order (max quality) with all HQ-capable materials HQ (typical HQ-material start).</summary>
    HqMat,

    /// <summary>Collectable order at the highest collectability tier (client CollectablesShopRefine), HQ-material start.</summary>
    CollectHigh,
}

/// <summary>Solver-relevant recipe parameters; recipes with an equal key are solved identically.</summary>
internal readonly record struct GroupKey(
    int Level,
    int Durability,
    int Progress,
    int QualityMax,
    int ProgressDivider,
    int ProgressModifier,
    int QualityDivider,
    int QualityModifier,
    bool IsExpert,
    ushort ConditionFlags,
    bool CanHq,
    int RequiredQuality,
    int MaterialQualityFactor,
    bool IsCollectable,
    string CollectableTiers)
{
    public static GroupKey From(BenchRecipe recipe)
    {
        var r = recipe.Recipe;
        return new GroupKey(r.CraftLevel, r.CraftDurability, r.CraftProgress, r.CraftQualityMax,
            r.CraftProgressDivider, r.CraftProgressModifier, r.CraftQualityDivider, r.CraftQualityModifier,
            r.IsExpert, r.IsExpert ? r.ConditionFlags : (ushort)0, r.CanHq, r.RequiredQuality,
            r.MaterialQualityFactor, r.IsCollectable, string.Join('/', recipe.CollectableThresholds));
    }
}

internal sealed record RecipeGroup(int Index, GroupKey Key, BenchRecipe Representative, IReadOnlyList<uint> RecipeIds)
{
    public static List<RecipeGroup> Build(IEnumerable<BenchRecipe> recipes)
    {
        return recipes
            .GroupBy(GroupKey.From)
            .Select(group => (Key: group.Key, Members: group.OrderBy(r => r.Recipe.RecipeId).ToList()))
            .OrderBy(group => group.Key.Level)
            .ThenBy(group => group.Members[0].Recipe.RecipeId)
            .Select((group, index) => new RecipeGroup(index, group.Key, group.Members[0],
                group.Members.Select(member => member.Recipe.RecipeId).ToArray()))
            .ToList();
    }
}

/// <summary>A concrete solve input: craft state + starting quality.</summary>
internal sealed record Scenario(RecipeGroup Group, StatProfile Profile, GoalVariant Goal, CraftState Craft, int StartingQuality)
{
    public string Id => $"{Profile.Name}/{Goal}/g{Group.Index}/r{Group.Representative.Recipe.RecipeId}";

    public static Scenario? Create(RecipeGroup group, StatProfile profile, GoalVariant goal)
    {
        var recipe = group.Representative.Recipe;
        if (recipe.CraftLevel > profile.Level)
            return null;
        var requireHq = goal is GoalVariant.Hq0 or GoalVariant.HqMat;
        if (requireHq && !recipe.CanHq)
            return null;
        if (goal == GoalVariant.CollectHigh && (!recipe.IsCollectable || group.Representative.CollectableThresholds.Count == 0))
            return null;

        var required = goal == GoalVariant.CollectHigh
            ? Math.Min(recipe.CraftQualityMax, group.Representative.CollectableThresholds[^1])
            : recipe.RequiredQuality;
        // Mirrors NativeCraftStepExecutor.BuildCraftState (plus the collectable threshold the
        // benchmark injects for the CollectHigh variant).
        var craft = new CraftState
        {
            ItemId = recipe.ItemResultId,
            RecipeId = recipe.RecipeId,
            ClassJobId = recipe.ClassJobId,
            StatCraftsmanship = profile.Craftsmanship,
            StatControl = profile.Control,
            StatCP = profile.Cp,
            StatLevel = profile.Level,
            UnlockedManipulation = profile.UnlockedManipulation,
            Specialist = profile.Specialist,
            CraftLevel = recipe.CraftLevel,
            CraftDurability = recipe.CraftDurability,
            CraftProgress = recipe.CraftProgress,
            CraftQualityMax = recipe.CraftQualityMax,
            CraftProgressDivider = recipe.CraftProgressDivider,
            CraftProgressModifier = recipe.CraftProgressModifier,
            CraftQualityDivider = recipe.CraftQualityDivider,
            CraftQualityModifier = recipe.CraftQualityModifier,
            CanHq = recipe.CanHq,
            RequireHq = requireHq,
            IsExpert = recipe.IsExpert,
            ConditionFlags = recipe.ConditionFlags,
            IsCollectable = goal == GoalVariant.CollectHigh,
            // NQ/HQ orders keep the sheet RequiredQuality exactly as the plugin does.
            RequiredQuality = required,
        };

        var start = goal is GoalVariant.HqMat or GoalVariant.CollectHigh
            ? FullHqMaterialQuality(recipe)
            : 0;
        return new Scenario(group, profile, goal, craft, start);
    }

    /// <summary>Starting quality when every HQ-capable ingredient is HQ (real calculator).</summary>
    public static int FullHqMaterialQuality(CraftRecipe recipe)
    {
        var inventory = new InventorySnapshot
        {
            Items = recipe.IngredientQuality
                .GroupBy(ingredient => ingredient.ItemId)
                .ToDictionary(group => group.Key, group => (999, 999)),
        };
        return CraftStartingQualityCalculator.Calculate(recipe, inventory);
    }
}
