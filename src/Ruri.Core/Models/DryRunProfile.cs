namespace Ruri.Core.Models;

/// <summary>Player stats used only for deterministic offline craft simulation.</summary>
public sealed record DryRunProfile
{
    public int Craftsmanship { get; init; }
    public int Control { get; init; }
    public int CraftingPoints { get; init; }
    public int Level { get; init; }
    public uint ClassJobId { get; init; }
    public bool UnlockedManipulation { get; init; }
    public bool Specialist { get; init; }

    /// <summary>
    /// True when the stats exclude food/medicine, so the plan check adds the consumables the
    /// craft will use. False for explicit profiles and for stats that may already include them.
    /// </summary>
    public bool IsBaseStats { get; init; }

    /// <summary>Food/medicine the plan check added to these stats (for messages); null when none were considered.</summary>
    public string? Consumables { get; init; }

    public bool IsUsable => Craftsmanship > 0 && Control > 0 && CraftingPoints > 0 && Level > 0;

    /// <summary>
    /// Live stats of the current job. Manipulation/specialist must be copied too: without them
    /// the plan check simulated every craft without Manipulation while execution had it.
    /// </summary>
    public static DryRunProfile FromGameState(GameState state) => new()
    {
        Craftsmanship = state.Craftsmanship,
        Control = state.Control,
        CraftingPoints = state.MaxCraftingPoints,
        Level = state.CurrentLevel,
        ClassJobId = state.CurrentClassJobId,
        UnlockedManipulation = state.UnlockedManipulation,
        Specialist = state.Specialist,
    };

    /// <summary>
    /// Live stats of the current job without the active food/medicine buffs; the buffed stats
    /// (<see cref="IsBaseStats"/> false) when a buff could not be read.
    /// </summary>
    public static DryRunProfile FromGameStateBase(GameState state)
    {
        var profile = FromGameState(state);
        return state.BaseCraftingStats is { } baseStats
            ? profile with
            {
                Craftsmanship = baseStats.Craftsmanship,
                Control = baseStats.Control,
                CraftingPoints = baseStats.CraftingPoints,
                IsBaseStats = true,
            }
            : profile;
    }

    /// <summary>Stats recorded the last time this character was on <paramref name="snapshot"/>'s job.</summary>
    public static DryRunProfile FromCrafterStats(CrafterStatsSnapshot snapshot) => new()
    {
        Craftsmanship = snapshot.Craftsmanship,
        Control = snapshot.Control,
        CraftingPoints = snapshot.CraftingPoints,
        Level = snapshot.Level,
        ClassJobId = snapshot.ClassJobId,
        UnlockedManipulation = snapshot.UnlockedManipulation,
        Specialist = snapshot.Specialist,
        IsBaseStats = snapshot.IsBaseStats,
    };
}
