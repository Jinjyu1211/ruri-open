using Ruri.Core.Crafting;

namespace Ruri.Tests;

/// <summary>
/// Named, self-built fixtures for solver tests. Only public formula knowledge is used; no
/// restricted tables are copied. Fixture 1 is a low-level recipe, fixture 2 a high-level
/// multi-buff recipe, fixture 3 an expert/condition recipe.
/// </summary>
public static class SolverFixtures
{
    /// <summary>低等级普通配方：小数值、需要修耐久才能完成的进度目标。</summary>
    public static CraftState LowLevelNormalRecipe => new()
    {
        ItemId = 1001,
        RecipeId = 2001,
        ClassJobId = 15,
        StatCraftsmanship = 300,
        StatControl = 250,
        StatCP = 200,
        StatLevel = 50,
        UnlockedManipulation = false,
        Specialist = false,
        CraftLevel = 20,
        CraftDurability = 70,
        CraftProgress = 400,
        CraftQualityMax = 800,
        CraftProgressDivider = 100,
        CraftProgressModifier = 100,
        CraftQualityDivider = 100,
        CraftQualityModifier = 100,
        CanHq = true,
        RequireHq = false,
        IsExpert = false,
        IsCollectable = false,
        RequiredQuality = 0,
        InitialQuality = 0,
    };

    /// <summary>高等级多 buff 配方：品质上限高，需要 buff 组合才能高质量完成。</summary>
    public static CraftState HighLevelBuffRecipe => new()
    {
        ItemId = 1002,
        RecipeId = 2002,
        ClassJobId = 15,
        StatCraftsmanship = 3000,
        StatControl = 2800,
        StatCP = 600,
        StatLevel = 90,
        UnlockedManipulation = true,
        Specialist = false,
        CraftLevel = 90,
        CraftDurability = 70,
        CraftProgress = 6000,
        CraftQualityMax = 10000,
        CraftProgressDivider = 130,
        CraftProgressModifier = 100,
        CraftQualityDivider = 130,
        CraftQualityModifier = 100,
        CanHq = true,
        RequireHq = false,
        IsExpert = false,
        IsCollectable = false,
        RequiredQuality = 0,
        InitialQuality = 0,
    };

    /// <summary>专家配方：使用专家条件模型（待实机核对），必须产生条件策略树。</summary>
    public static CraftState ExpertConditionRecipe => new()
    {
        ItemId = 1003,
        RecipeId = 2003,
        ClassJobId = 15,
        StatCraftsmanship = 3200,
        StatControl = 3000,
        StatCP = 700,
        StatLevel = 100,
        UnlockedManipulation = true,
        Specialist = true,
        CraftLevel = 90,
        CraftDurability = 60,
        CraftProgress = 7000,
        CraftQualityMax = 12000,
        CraftProgressDivider = 130,
        CraftProgressModifier = 100,
        CraftQualityDivider = 130,
        CraftQualityModifier = 100,
        CanHq = true,
        RequireHq = false,
        IsExpert = true,
        ConditionFlags = 1491,
        IsCollectable = false,
        RequiredQuality = 0,
        InitialQuality = 0,
    };
}
