using Ruri.Core.Crafting;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class SolverConsumableBoostTests
{
    private static readonly PlayerCraftingStats BaseStats = new(1_000, 2_000, 500);

    private static CraftingConsumableCandidate Food(uint id, bool hq, int controlMax)
        => new(id, $"Food {id}", CraftingConsumableKind.Food, hq,
            [new CraftingStatBonus(CraftingStat.Control, 10, controlMax)], (ushort)(id + (hq ? 100u : 0u)));

    private static CraftingConsumableCandidate Medicine(uint id, bool hq, int cpMax)
        => new(id, $"Medicine {id}", CraftingConsumableKind.Medicine, hq,
            [new CraftingStatBonus(CraftingStat.CraftingPoints, 5, cpMax)], (ushort)(id + (hq ? 100u : 0u)));

    private static GameState State(PlayerCraftingStats current, IReadOnlyList<CraftingStatBonus>? bonuses = null, bool resolved = true)
        => new()
        {
            Craftsmanship = current.Craftsmanship,
            Control = current.Control,
            MaxCraftingPoints = current.CraftingPoints,
            ActiveCraftingBonuses = bonuses ?? [],
            CraftingBuffsResolved = resolved,
        };

    [Fact]
    public void Resolve_ReplacesActiveBuffWithSimulatedChoice_WithoutStacking()
    {
        // Game currently has a +100 control buff; the solver simulates a +100 HQ food.
        var state = State(BaseStats with { Control = 2_100 },
            [new CraftingStatBonus(CraftingStat.Control, 10, 100)]);
        var catalog = new[] { Food(1, false, 100), Food(1, true, 100) };
        var preference = new CraftingConsumablePreference
        {
            Mode = CraftingConsumableChoiceMode.Specific,
            ItemId = 1,
            Quality = CraftingConsumableQuality.HqOnly,
        };

        var boost = SolverConsumableResolver.Resolve(
            state, catalog, preference, CraftingConsumablePreference.Off);

        Assert.True(boost.BaseStatsKnown);
        Assert.Equal(BaseStats, boost.BaseStats);
        Assert.Equal(BaseStats with { Control = 2_100 }, boost.EffectiveStats);
        Assert.Equal("Food 1 HQ", boost.Describe());
    }

    [Fact]
    public void Resolve_AppliesFoodAndMedicineFromUnbuffedStats()
    {
        var catalog = new[]
        {
            Food(1, false, 100),
            Medicine(2, false, 50),
        };

        var boost = SolverConsumableResolver.Resolve(
            State(BaseStats), catalog,
            CraftingConsumablePreference.Default,
            CraftingConsumablePreference.Default);

        Assert.Equal(BaseStats, boost.BaseStats);
        Assert.Equal(new PlayerCraftingStats(1_000, 2_100, 525), boost.EffectiveStats);
        Assert.Equal("Food 1 NQ + Medicine 2 NQ", boost.Describe());
    }

    [Fact]
    public void Resolve_OffPreferences_KeepCurrentStats()
    {
        var current = BaseStats with { Control = 2_100 };
        var boost = SolverConsumableResolver.Resolve(
            State(current, [new CraftingStatBonus(CraftingStat.Control, 10, 100)]),
            [Food(1, false, 100)],
            CraftingConsumablePreference.Off,
            CraftingConsumablePreference.Off);

        Assert.True(boost.IsEmpty);
        Assert.Equal(BaseStats, boost.BaseStats);
        Assert.Equal(current, boost.EffectiveStats);
        Assert.Equal("不使用食物/药酒", boost.Describe());
    }

    [Fact]
    public void Resolve_UnresolvedActiveBuff_MarksBaseStatsUnknown()
    {
        var current = BaseStats with { Control = 2_100 };
        var boost = SolverConsumableResolver.Resolve(
            State(current, resolved: false),
            null,
            CraftingConsumablePreference.Default,
            CraftingConsumablePreference.Default);

        Assert.False(boost.BaseStatsKnown);
        Assert.True(boost.IsEmpty);
        Assert.Equal(current, boost.EffectiveStats);
    }

    [Fact]
    public void Resolve_AutoChoosesHighestEffectiveGain()
    {
        var weak = Food(1, false, 20);
        var strong = Food(2, false, 90);

        var boost = SolverConsumableResolver.Resolve(
            State(BaseStats),
            [weak, strong],
            CraftingConsumablePreference.Default,
            CraftingConsumablePreference.Off);

        Assert.Same(strong, boost.Food);
        Assert.Equal(BaseStats with { Control = 2_090 }, boost.EffectiveStats);
    }
}
