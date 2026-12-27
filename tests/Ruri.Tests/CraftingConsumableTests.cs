using System;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Xunit;

namespace Ruri.Tests;

public sealed class CraftingConsumableTests
{
    [Fact]
    public async Task ExecuteAsync_RetriesTransientRefusal_ThenWaitsForConfirmation()
    {
        var useAttempts = 0;
        var stateReads = 0;

        var result = await CraftingConsumableUseCoordinator.ExecuteAsync(
            readState: _ =>
            {
                stateReads++;
                return Task.FromResult(new CraftingConsumableActionState(
                    CanUse: true,
                    IsConfirmed: useAttempts >= 2 && stateReads >= 4,
                    Detail: "ready"));
            },
            tryUse: _ => Task.FromResult(++useAttempts >= 2),
            delay: (_, _) => Task.CompletedTask,
            pollInterval: TimeSpan.FromMilliseconds(100),
            maxUsePolls: 5,
            maxConfirmationPolls: 5);

        Assert.True(result.Success);
        Assert.True(result.Accepted);
        Assert.True(result.Confirmed);
        Assert.Equal(2, result.UseAttempts);
        Assert.Equal(4, stateReads);
    }

    [Fact]
    public async Task ExecuteAsync_MedicineRefreshWaitCoversTheThirtySecondCooldownBoundary()
    {
        var stateReads = 0;
        var useAttempts = 0;
        var pollInterval = TimeSpan.FromMilliseconds(100);

        var result = await CraftingConsumableUseCoordinator.ExecuteAsync(
            readState: _ =>
            {
                stateReads++;
                return Task.FromResult(new CraftingConsumableActionState(
                    CanUse: stateReads > 300,
                    IsConfirmed: useAttempts > 0,
                    Detail: stateReads > 300 ? "ready" : "recast"));
            },
            tryUse: _ => Task.FromResult(++useAttempts > 0),
            delay: (_, _) => Task.CompletedTask,
            pollInterval,
            maxUsePolls: CraftingConsumableUsePolicy.GetReadyPollLimit(
                CraftingConsumableKind.Medicine,
                pollInterval),
            maxConfirmationPolls: 5);

        Assert.True(result.Success);
        Assert.Equal(1, result.UseAttempts);
        Assert.Equal(302, stateReads);
    }

    [Fact]
    public void Apply_StacksFoodAndMedicineFromSameUnbuffedStats_WithPercentCaps()
    {
        var baseStats = new PlayerCraftingStats(
            Craftsmanship: 1_000,
            Control: 2_000,
            CraftingPoints: 500);
        var food = new CraftingConsumableCandidate(
            10,
            "Crafting food",
            CraftingConsumableKind.Food,
            IsHq: false,
            [
                new CraftingStatBonus(CraftingStat.Craftsmanship, Percent: 21, Maximum: 80),
                new CraftingStatBonus(CraftingStat.Control, Percent: 4, Maximum: 92),
            ],
            StatusParam: 100);
        var medicine = new CraftingConsumableCandidate(
            20,
            "Crafting medicine",
            CraftingConsumableKind.Medicine,
            IsHq: false,
            [new CraftingStatBonus(CraftingStat.Control, Percent: 5, Maximum: 21)],
            StatusParam: 200);

        var result = CraftingConsumableCalculator.Apply(baseStats, food, medicine);

        Assert.Equal(1_080, result.Craftsmanship);
        Assert.Equal(2_101, result.Control);
        Assert.Equal(500, result.CraftingPoints);
    }

    [Fact]
    public void EffectiveBonus_FloorsPercentageBeforeApplyingMaximum()
    {
        var bonus = new CraftingStatBonus(CraftingStat.CraftingPoints, Percent: 7, Maximum: 100);

        Assert.Equal(23, bonus.EffectiveBonus(333));
    }

    [Fact]
    public void SelectBest_PrefersCandidateWithLargestRealGainAtCurrentStats()
    {
        var stats = new PlayerCraftingStats(1_000, 2_000, 500);
        var lowerCap = new CraftingConsumableCandidate(
            1, "Lower cap", CraftingConsumableKind.Food, false,
            [new CraftingStatBonus(CraftingStat.Control, 10, 50)], 1);
        var higherEffectiveGain = new CraftingConsumableCandidate(
            2, "Higher gain", CraftingConsumableKind.Food, false,
            [new CraftingStatBonus(CraftingStat.Control, 4, 92)], 2);

        var selected = CraftingConsumableSelector.SelectBest(
            [lowerCap, higherEffectiveGain],
            CraftingConsumableKind.Food,
            stats);

        Assert.Same(higherEffectiveGain, selected);
    }

    private static readonly PlayerCraftingStats SelectStats = new(1_000, 2_000, 500);

    private static CraftingConsumableCandidate Food(uint id, bool hq, int maximum)
        => new(id, $"Food {id}", CraftingConsumableKind.Food, hq,
            [new CraftingStatBonus(CraftingStat.Control, 10, maximum)], (ushort)(id + (hq ? 100u : 0u)));

    [Fact]
    public void Select_AutoKeepsHighestGain()
    {
        var weak = Food(1, false, 20);
        var strong = Food(2, false, 90);

        var selected = CraftingConsumableSelector.Select(
            [weak, strong], CraftingConsumableKind.Food, SelectStats, new CraftingConsumablePreference());

        Assert.Same(strong, selected);
    }

    [Fact]
    public void Select_SpecificUsesOnlyTheChosenItem_HqFirst()
    {
        var strong = Food(2, true, 90);
        var chosenNq = Food(1, false, 20);
        var chosenHq = Food(1, true, 25);
        var preference = new CraftingConsumablePreference { Mode = CraftingConsumableChoiceMode.Specific, ItemId = 1 };

        Assert.Same(chosenHq, CraftingConsumableSelector.Select(
            [strong, chosenNq, chosenHq], CraftingConsumableKind.Food, SelectStats, preference));

        preference.Quality = CraftingConsumableQuality.NqOnly;
        Assert.Same(chosenNq, CraftingConsumableSelector.Select(
            [strong, chosenNq, chosenHq], CraftingConsumableKind.Food, SelectStats, preference));
    }

    [Fact]
    public void Select_SpecificItemMissingFromBagsNeverFallsBack()
    {
        var preference = new CraftingConsumablePreference { Mode = CraftingConsumableChoiceMode.Specific, ItemId = 7 };

        Assert.Null(CraftingConsumableSelector.Select(
            [Food(2, true, 90)], CraftingConsumableKind.Food, SelectStats, preference));
    }

    [Fact]
    public void Select_HqOnlyAutoSkipsNq()
    {
        var nq = Food(2, false, 90);
        var hq = Food(1, true, 30);
        var preference = new CraftingConsumablePreference { Quality = CraftingConsumableQuality.HqOnly };

        Assert.Same(hq, CraftingConsumableSelector.Select(
            [nq, hq], CraftingConsumableKind.Food, SelectStats, preference));
        Assert.Null(CraftingConsumableSelector.Select(
            [nq], CraftingConsumableKind.Food, SelectStats, preference));
    }

    [Theory]
    [InlineData(CraftingConsumableChoiceMode.None, 0u)]
    [InlineData(CraftingConsumableChoiceMode.None, 1u)]
    [InlineData(CraftingConsumableChoiceMode.Specific, 0u)]
    public void Select_DisabledChoiceUsesNothing(CraftingConsumableChoiceMode mode, uint itemId)
    {
        var preference = new CraftingConsumablePreference { Mode = mode, ItemId = itemId };

        Assert.True(preference.IsDisabled);
        Assert.Null(CraftingConsumableSelector.Select(
            [Food(1, true, 90)], CraftingConsumableKind.Food, SelectStats, preference));
    }

    [Fact]
    public void Select_NullPreferenceIsAuto()
    {
        var strong = Food(2, false, 90);

        Assert.Same(strong, CraftingConsumableSelector.Select(
            [Food(1, false, 20), strong], CraftingConsumableKind.Food, SelectStats, null));
    }

    [Fact]
    public void Select_SpecificIgnoresOtherKind()
    {
        var medicine = new CraftingConsumableCandidate(
            1, "Medicine", CraftingConsumableKind.Medicine, true,
            [new CraftingStatBonus(CraftingStat.CraftingPoints, 6, 20)], 1);
        var preference = new CraftingConsumablePreference { Mode = CraftingConsumableChoiceMode.Specific, ItemId = 1 };

        Assert.Null(CraftingConsumableSelector.Select(
            [medicine], CraftingConsumableKind.Food, SelectStats, preference));
    }

    [Fact]
    public void Preference_OffUsesNothing_AndNewConfigurationIsNotChosenYet()
    {
        Assert.True(CraftingConsumablePreference.Off.IsDisabled);
        Assert.Null(CraftingConsumableSelector.Select(
            [Food(1, true, 90)], CraftingConsumableKind.Food, SelectStats, CraftingConsumablePreference.Off));
        Assert.False(new Ruri.Core.Models.PluginConfiguration().ConsumablesChosen);
    }
}
