using System;
using Ruri.Adapters.Dalamud;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Focused tests for the pure session-start policy used by
/// <see cref="Ruri.Adapters.Dalamud.DalamudCraftActionExecutor"/> when it starts a
/// craft session: the recipe note's material fill is verified against the ingredient
/// assignment sums before the synthesis confirmation is sent. The native adapter itself
/// requires a live game, so only the decision logic is exercised offline (the same pattern
/// used by the other linked adapter sources).
/// </summary>
public class DalamudCraftActionExecutorTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, true, false)]
    public void ActiveCraftSession_ExcludesPreparingBetweenCrafts(
        bool crafting,
        bool preparingToCraft,
        bool expected)
        => Assert.Equal(
            expected,
            CraftSessionStartPolicy.IsActiveCraftSession(crafting, preparingToCraft));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecipeAgentOpen_IsRequiredForFreshAndBetweenCraftSessions(bool preparingToCraft)
        => Assert.True(CraftSessionStartPolicy.ShouldOpenRecipeAgent(preparingToCraft));

    [Theory]
    [InlineData(0u, true)]
    [InlineData(1u, false)]
    [InlineData(57u, false)]
    public void LimitedActionAvailability_UsesTheGameActionStatus(uint actionStatus, bool expected)
        => Assert.Equal(
            expected,
            CraftSessionStartPolicy.ResolveLimitedActionAvailability(
                canExecuteAction: true,
                mappingResolved: true,
                actionManagerAvailable: true,
                actionStatus));

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void LimitedActionAvailability_IsUnknownUnlessItCanBeReadAuthoritatively(
        bool canExecuteAction,
        bool mappingResolved,
        bool actionManagerAvailable)
        => Assert.Null(CraftSessionStartPolicy.ResolveLimitedActionAvailability(
            canExecuteAction,
            mappingResolved,
            actionManagerAvailable,
            actionStatus: 0));

    [Fact]
    public void RecipeActivation_UsesSelectedRecipeWhenActiveCraftIdIsZero()
    {
        var state = new CraftSessionStartPolicy.RecipeActivationState(
            AddonVisible: true,
            AddonReady: true,
            RecipeListReady: true,
            SelectedRecipeId: 37825,
            ActiveCraftRecipeId: 0);

        Assert.True(state.Matches(37825));
    }

    [Fact]
    public void RecipeActivation_RejectsStaleActiveCraftIdWhenSelectionDiffers()
    {
        var state = new CraftSessionStartPolicy.RecipeActivationState(
            AddonVisible: true,
            AddonReady: true,
            RecipeListReady: true,
            SelectedRecipeId: 37824,
            ActiveCraftRecipeId: 37825);

        Assert.False(state.Matches(37825));
    }

    [Theory]
    [InlineData(new byte[] { }, 0u)]
    [InlineData(new byte[] { 0, 0, 0, 0, 0, 0 }, 0u)]
    [InlineData(new byte[] { 1, 2, 3 }, 6u)]
    [InlineData(new byte[] { 255, 255, 255, 255, 255, 255 }, 1530u)]
    public void SumAssigned_TotalsAllSlots(byte[] amounts, uint expected)
        => Assert.Equal(expected, CraftSessionStartPolicy.SumAssigned(amounts));

    [Fact]
    public void IsHqFillApplied_ReturnsFalseWhenNothingIsAssignedHq()
        => Assert.False(CraftSessionStartPolicy.IsHqFillApplied(0u));

    [Theory]
    [InlineData(1u)]
    [InlineData(3u)]
    [InlineData(12u)]
    public void IsHqFillApplied_ReturnsTrueWhenAnySlotIsAssignedHq(uint hqSum)
        => Assert.True(CraftSessionStartPolicy.IsHqFillApplied(hqSum));

    [Fact]
    public void MaterialAssignment_HqPreferenceUsesHqFirstThenNqFallback()
    {
        Assert.True(CraftSessionStartPolicy.TryResolveMaterialAssignment(
            preferHq: true,
            availableNq: 5,
            availableHq: 2,
            required: 3,
            out var assignment));

        Assert.Equal((1, 2), (assignment.Nq, assignment.Hq));
    }

    [Fact]
    public void MaterialAssignment_HqPreferenceFallsBackToNqWhenHqIsShort()
    {
        Assert.True(CraftSessionStartPolicy.TryResolveMaterialAssignment(
            preferHq: true,
            availableNq: 5,
            availableHq: 1,
            required: 3,
            out var assignment));

        Assert.Equal((2, 1), (assignment.Nq, assignment.Hq));
    }

    [Fact]
    public void MaterialAssignment_NqPreferenceUsesNqFirstThenHqFallback()
    {
        Assert.True(CraftSessionStartPolicy.TryResolveMaterialAssignment(
            preferHq: false,
            availableNq: 1,
            availableHq: 5,
            required: 3,
            out var assignment));

        Assert.Equal((1, 2), (assignment.Nq, assignment.Hq));
    }

    [Fact]
    public void MaterialAssignment_RejectsShortSlot()
    {
        Assert.False(CraftSessionStartPolicy.TryResolveMaterialAssignment(
            preferHq: true,
            availableNq: 1,
            availableHq: 1,
            required: 3,
            out _));
    }

    [Fact]
    public void MaterialAssignment_ReplacesPrefilledNqWithRequestedHq()
    {
        Assert.True(CraftSessionStartPolicy.TryResolveMaterialAssignment(
            preferHq: true,
            availableNq: 1,
            availableHq: 1,
            required: 1,
            assignedNq: 1,
            assignedHq: 0,
            out var assignment,
            out var requiresReplacement));

        Assert.Equal((0, 1), (assignment.Nq, assignment.Hq));
        Assert.True(requiresReplacement);
    }

    [Fact]
    public void MaterialAssignment_ReplacesPrefilledHqWithRequestedNq()
    {
        Assert.True(CraftSessionStartPolicy.TryResolveMaterialAssignment(
            preferHq: false,
            availableNq: 1,
            availableHq: 1,
            required: 1,
            assignedNq: 0,
            assignedHq: 1,
            out var assignment,
            out var requiresReplacement));

        Assert.Equal((1, 0), (assignment.Nq, assignment.Hq));
        Assert.True(requiresReplacement);
    }

    [Theory]
    [InlineData(0, false, 0)]
    [InlineData(5, false, 5)]
    [InlineData(0, true, 0x10000)]
    [InlineData(5, true, 0x10005)]
    public void MaterialCallbackIndex_UsesHighBitForHq(int ingredientIndex, bool hq, int expected)
        => Assert.Equal(expected, CraftSessionStartPolicy.GetMaterialCallbackIndex(ingredientIndex, hq));

    [Fact]
    public void MaxFillAttempts_IsBounded()
        => Assert.InRange(CraftSessionStartPolicy.MaxFillAttempts, 1, 5);

    [Fact]
    public void FillSettleDelay_IsBounded()
        => Assert.InRange(
            CraftSessionStartPolicy.FillSettleDelay,
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromSeconds(2));

    [Fact]
    public void SelectGearsetForJob_ReturnsNullWhenNoCandidates()
        => Assert.Null(CraftSessionStartPolicy.SelectGearsetForJob(
            9u,
            Array.Empty<CraftSessionStartPolicy.GearsetCandidate>()));

    [Fact]
    public void SelectGearsetForJob_ReturnsNullWhenNoCandidateMatchesJob()
        => Assert.Null(CraftSessionStartPolicy.SelectGearsetForJob(
            9u,
            new[]
            {
                new CraftSessionStartPolicy.GearsetCandidate(1, 8, false),
                new CraftSessionStartPolicy.GearsetCandidate(2, 10, false),
            }));

    [Fact]
    public void SelectGearsetForJob_SkipsMainHandMissingCandidates()
        => Assert.Null(CraftSessionStartPolicy.SelectGearsetForJob(
            9u,
            new[]
            {
                new CraftSessionStartPolicy.GearsetCandidate(1, 9, true),
                new CraftSessionStartPolicy.GearsetCandidate(2, 9, true),
            }));

    [Fact]
    public void SelectGearsetForJob_PicksFirstMatchingGearsetWithMainHand()
        => Assert.Equal(
            3,
            CraftSessionStartPolicy.SelectGearsetForJob(
                9u,
                new[]
                {
                    new CraftSessionStartPolicy.GearsetCandidate(1, 8, false),
                    new CraftSessionStartPolicy.GearsetCandidate(2, 9, true),
                    new CraftSessionStartPolicy.GearsetCandidate(3, 9, false),
                    new CraftSessionStartPolicy.GearsetCandidate(4, 9, false),
                }));
}
