using System;
using System.Linq;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class MateriaExtractionPolicyTests
{
    [Theory]
    [InlineData(1u, 10000, true)]
    [InlineData(1u, 9999, false)]
    [InlineData(0u, 10000, false)]
    public void IsExtractableEquippedItem_UsesSpiritbondInsteadOfMeldedMateria(
        uint itemId,
        ushort spiritbond,
        bool expected)
    {
        Assert.Equal(expected, MateriaExtractionPolicy.IsExtractableEquippedItem(itemId, spiritbond));
    }

    [Theory]
    [InlineData(false, false, false, 1, MateriaExtractionAction.OpenMenu)]
    [InlineData(true, true, false, 1, MateriaExtractionAction.ConfirmExtraction)]
    [InlineData(true, false, true, 1, MateriaExtractionAction.Wait)]
    [InlineData(true, false, false, 1, MateriaExtractionAction.TriggerTopRow)]
    [InlineData(true, false, false, 0, MateriaExtractionAction.CloseMenu)]
    [InlineData(false, false, false, 0, MateriaExtractionAction.Complete)]
    public void SelectAction_FollowsNativeMaterializeFlow(
        bool menuOpen,
        bool dialogOpen,
        bool occupied,
        int readyCount,
        MateriaExtractionAction expected)
    {
        Assert.Equal(
            expected,
            MateriaExtractionPolicy.SelectAction(menuOpen, dialogOpen, occupied, readyCount));
    }
    private static MateriaExtractionCandidate Candidate(string container, short slot, uint itemId = 1)
        => new(itemId, "x", container, slot, 100, 0);

    private static MaterializeListRow Row(string container, short slot, ushort spiritbond, uint itemId = 1)
        => new(container, slot, itemId, spiritbond);

    [Fact]
    public void ReadyRowSkipsItemsThatAreNotFullySpiritbonded()
    {
        // The native list keeps freshly extracted (0%) gear at the top.
        var rows = new[]
        {
            Row("EquippedItems", 0, 0),
            Row("EquippedItems", 2, 9_999),
            Row("EquippedItems", 3, 10_000),
        };

        Assert.Equal(2, MateriaExtractionPolicy.FindReadyRow(rows, null));
        Assert.Equal(-1, MateriaExtractionPolicy.FindReadyRow(rows, Candidate("EquippedItems", 2)));
        Assert.Equal(2, MateriaExtractionPolicy.FindReadyRow(rows, Candidate("EquippedItems", 3)));
    }

    [Fact]
    public void EquippedPageExhaustedStepsToTheNextCategoryInsteadOfClickingTheTopRow()
    {
        // Regression: 12 equipped + 38 armoury candidates; after the 12th extraction the top
        // row was gear at 0%, and clicking it raised "精炼度未达" and interrupted the event.
        var rows = Enumerable.Range(0, 12).Select(i => Row("EquippedItems", (short)i, 0)).ToArray();
        var candidates = new[] { Candidate("ArmoryBody", 4), Candidate("ArmoryMainHand", 1) };

        var step = MateriaExtractionPolicy.NextStep(0, rows, candidates, null, []);

        Assert.Equal(MateriaExtractionStepKind.NextCategory, step.Kind);
    }

    [Fact]
    public void ExtractsTheReadyRowOfTheDisplayedCategory()
    {
        // Live AgentMaterialize sorts ready rows first, but the row is found by content, not position.
        var rows = new[] { Row("ArmoryBody", 0, 500), Row("ArmoryBody", 4, 10_000) };
        var step = MateriaExtractionPolicy.NextStep(3, rows, [Candidate("ArmoryBody", 4)], null, []);

        Assert.Equal(MateriaExtractionStepKind.Extract, step.Kind);
        Assert.Equal(1, step.Value);
        Assert.Equal("ArmoryBody", step.Row!.Container);
    }

    [Fact]
    public void ListShowingTheCandidateNotReadyWaitsAndNeverClicks()
    {
        var rows = new[] { Row("EquippedItems", 0, 0), Row("EquippedItems", 3, 0) };
        var step = MateriaExtractionPolicy.NextStep(0, rows, [Candidate("EquippedItems", 3)], null, []);

        Assert.Equal(MateriaExtractionStepKind.WaitForList, step.Kind);
    }

    [Fact]
    public void CyclingBackToASeenCategoryStopsInsteadOfLooping()
    {
        var rows = new[] { Row("EquippedItems", 0, 0) };
        var unlisted = new[] { Candidate("ArmoryBody", 4) };

        Assert.Equal(MateriaExtractionStepKind.NextCategory, MateriaExtractionPolicy.NextStep(0, rows, unlisted, null, [5, 6]).Kind);
        Assert.Equal(MateriaExtractionStepKind.Done, MateriaExtractionPolicy.NextStep(0, rows, unlisted, null, [0, 1, 2]).Kind);
    }

    [Fact]
    public void NoReachableCandidateLeftIsDone()
    {
        var rows = new[] { Row("EquippedItems", 0, 0) };

        Assert.Equal(MateriaExtractionStepKind.Done, MateriaExtractionPolicy.NextStep(0, rows, [], null, []).Kind);
        // A targeted extraction ignores other full gear.
        Assert.Equal(
            MateriaExtractionStepKind.Done,
            MateriaExtractionPolicy.NextStep(0, rows, [Candidate("ArmoryBody", 1)], Candidate("EquippedItems", 3), []).Kind);
        // Bag gear is never listed by the native window.
        Assert.Equal(MateriaExtractionStepKind.Done, MateriaExtractionPolicy.NextStep(0, rows, [Candidate("Inventory1", 1)], null, []).Kind);
    }

    [Fact]
    public void EquippedAndArmouryContainersAreListedButBagsAreNot()
    {
        foreach (var container in new[]
                 {
                     "EquippedItems", "ArmoryMainHand", "ArmoryOffHand", "ArmoryHead", "ArmoryBody", "ArmoryHands",
                     "ArmoryLegs", "ArmoryFeets", "ArmoryEar", "ArmoryNeck", "ArmoryWrist", "ArmoryRings",
                 })
            Assert.True(MateriaExtractionPolicy.IsListedContainer(container), container);
        Assert.False(MateriaExtractionPolicy.IsListedContainer("Inventory1"));
    }

    [Theory]
    [InlineData(false, false, false, false, true)]
    [InlineData(true, false, false, false, false)]
    [InlineData(false, true, false, false, false)]
    [InlineData(false, false, true, false, false)]
    [InlineData(false, false, false, true, false)]
    public void ExtractionSettlesOnlyWhenItemResetAndAnimationIsOver(
        bool stillCandidate, bool rowStillReady, bool dialogOpen, bool occupied, bool expected)
    {
        Assert.Equal(expected, MateriaExtractionPolicy.IsSettled(stillCandidate, rowStillReady, dialogOpen, occupied));
    }

    [Fact]
    public void IterationCapScalesWithTheCandidateCount()
    {
        var fixedPart = MateriaExtractionPolicy.MaxCategories + 8;
        Assert.Equal(fixedPart, MateriaExtractionPolicy.MaxIterations(0));
        Assert.Equal(80 + fixedPart, MateriaExtractionPolicy.MaxIterations(40));
    }

    [Fact]
    public void BetweenCraftExtractionNeedsUnlockAFreeSlotAndACandidate()
    {
        var gear = new[] { new MateriaExtractionCandidate(1, "x", "ArmoryBody", 0, 100, 0) };

        Assert.True(MateriaExtractionPolicy.ShouldExtract(new MateriaExtractionStatusSnapshot(gear, 5, true)));
        Assert.False(MateriaExtractionPolicy.ShouldExtract(new MateriaExtractionStatusSnapshot(gear, 0, true)));
        Assert.False(MateriaExtractionPolicy.ShouldExtract(new MateriaExtractionStatusSnapshot(gear, -1, true)));
        Assert.False(MateriaExtractionPolicy.ShouldExtract(new MateriaExtractionStatusSnapshot(gear, 5, false)));
        Assert.False(MateriaExtractionPolicy.ShouldExtract(new MateriaExtractionStatusSnapshot(Array.Empty<MateriaExtractionCandidate>(), 5, true)));
    }
}
