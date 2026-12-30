namespace Ruri.Core.Crafting;

/// <summary>
/// Immutable craft state — recipe parameters and player stats.
/// Populated by adapter layer, consumed by Crafting solvers.
/// </summary>
public sealed record CraftState
{
    // Player stats
    public int StatCraftsmanship { get; init; }
    public int StatControl { get; init; }
    public int StatCP { get; init; }
    public int StatLevel { get; init; }
    public bool UnlockedManipulation { get; init; }
    public bool Specialist { get; init; }
    /// <summary>Equipped tool raises Good-condition quality from 1.5x to 1.75x.</summary>
    public bool HasEnhancedGoodCondition { get; init; }

    // Recipe parameters
    public uint ItemId { get; init; }
    public uint RecipeId { get; init; }
    public uint ClassJobId { get; init; }
    public int CraftLevel { get; init; }
    public int CraftDurability { get; init; }
    public int CraftProgress { get; init; }
    public int CraftQualityMax { get; init; }
    public int CraftProgressDivider { get; init; }
    public int CraftProgressModifier { get; init; }
    public int CraftQualityDivider { get; init; }
    public int CraftQualityModifier { get; init; }
    public bool CanHq { get; init; }
    public bool RequireHq { get; init; }
    public bool IsExpert { get; init; }
    /// <summary>RecipeLevelTable.ConditionsFlag used to select expert condition odds.</summary>
    public ushort ConditionFlags { get; init; }
    public bool IsCollectable { get; init; }
    public int RequiredQuality { get; init; }
    public int InitialQuality { get; init; }

    /// <summary>Mission preference above the preflight floor. Zero keeps normal order semantics.</summary>
    public int LiveQualityTarget { get; init; }
}
