using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

/// <summary>
/// Simulates the two native navigation chains end to end, offline:
/// 1. The estate return's ward detection — reproduces the logged failure where the
///    player stood on the district road (plot == -1) inside ward 26 and the raw ward
///    collapsed to 0, causing a spurious ward switch + Lifestream fallback.
/// 2. The world-visit UI chain's stage machine — walks the exact dialog sequence the
///    game produces (aetheryte menu -> world select -> confirm -> loading).
/// </summary>
public sealed class NativeTeleportChainTests
{
    private static ReturnHouseLocation Estate(byte ward = 26, byte plot = 44)
        => new(339, 1172, ward, plot, 0x4940153001A002C);

    private static LifestreamReturnLocationSnapshot RoadSnapshot(
        byte? currentHouseWard = 26,
        byte rawWard = 0,
        bool hasPlot = false)
        => new(
            IsKnown: true,
            CurrentTerritoryId: 339,
            CurrentWorldId: 1172,
            HasCurrentResidentialPlot: hasPlot,
            CurrentWard: rawWard,
            CurrentPlot: hasPlot ? (byte)44 : (byte)0,
            IsInsideHouse: false,
            IsInsideInn: false,
            CurrentHouse: currentHouseWard is { } ward
                ? new ReturnHouseLocation(339, 1172, ward, 127, 0x11)
                : null,
            PrivateEstate: Estate());

    [Fact]
    public void EstateWard_OnDistrictRoad_UsesCurrentHouseWard()
    {
        // The exact logged state at 17:37:38: territory reached, plot invalid because
        // the player stands on the road, but the current house id carries ward 26.
        var snapshot = RoadSnapshot(currentHouseWard: 26, rawWard: 0, hasPlot: false);

        Assert.Equal(26, snapshot.WardFor(Estate()));
    }

    [Fact]
    public void EstateWard_WithValidPlot_UsesRawWard()
    {
        var snapshot = RoadSnapshot(currentHouseWard: 3, rawWard: 26, hasPlot: true);

        Assert.Equal(26, snapshot.WardFor(Estate()));
    }

    [Fact]
    public void EstateWard_CurrentHouseInOtherDistrict_DoesNotLeak()
    {
        var snapshot = new LifestreamReturnLocationSnapshot(
            IsKnown: true,
            CurrentTerritoryId: 339,
            CurrentWorldId: 1172,
            HasCurrentResidentialPlot: false,
            CurrentWard: 0,
            CurrentPlot: 0,
            IsInsideHouse: false,
            IsInsideInn: false,
            CurrentHouse: new ReturnHouseLocation(340, 1172, 12, 5, 0x22),
            PrivateEstate: Estate());

        Assert.Equal(0, snapshot.WardFor(Estate()));
    }

    [Fact]
    public void EstateWard_NoSignalsAtAll_IsUnknown()
    {
        var snapshot = RoadSnapshot(currentHouseWard: null, rawWard: 0, hasPlot: false);

        Assert.Equal(0, snapshot.WardFor(Estate()));
    }

    [Fact]
    public void FullEstateReturnChain_ArrivingInOwnWard_CompletesWithoutWardSwitch()
    {
        // Simulated poll sequence after Telepo.Teleport(estate aetheryte, sub):
        // territory 339 reached, player on the road of their own ward.
        var polls = new List<LifestreamReturnLocationSnapshot>
        {
            RoadSnapshot(currentHouseWard: 26),
            RoadSnapshot(currentHouseWard: 26),
            RoadSnapshot(currentHouseWard: 26),
        };

        foreach (var snapshot in polls)
        {
            var ward = snapshot.WardFor(Estate());
            Assert.True(ward != 0 && ward == Estate().Ward,
                "arrival in the estate's own ward must be detected on every poll");
        }
    }

    [Fact]
    public void WorldVisitChain_FromScratch_TeleportsThenInteracts()
    {
        var stage = WorldVisitUiStage.Idle;

        stage = WorldVisitUiChain.Advance(stage, Obs(aetheryteNearby: false));
        Assert.Equal(WorldVisitUiStage.TeleportToAetheryte, stage);

        stage = WorldVisitUiChain.Advance(stage, Obs(aetheryteNearby: false, playerReady: false));
        Assert.Equal(WorldVisitUiStage.WaitForAetheryteArrival, stage);

        stage = WorldVisitUiChain.Advance(
            stage,
            Obs(aetheryteNearby: true, aetheryteInInteractRange: true, playerReady: true));
        Assert.Equal(WorldVisitUiStage.InteractAetheryte, stage);
    }

    [Fact]
    public void WorldVisitChain_ArrivalNearButOutsideInteractRange_ApproachesAetheryte()
    {
        var stage = WorldVisitUiStage.WaitForAetheryteArrival;

        stage = WorldVisitUiChain.Advance(
            stage,
            Obs(aetheryteNearby: true, aetheryteInInteractRange: false, playerReady: true));
        Assert.Equal(WorldVisitUiStage.ApproachAetheryte, stage);

        stage = WorldVisitUiChain.Advance(
            stage,
            Obs(aetheryteNearby: true, aetheryteInInteractRange: true, playerReady: true));
        Assert.Equal(WorldVisitUiStage.InteractAetheryte, stage);
    }

    [Theory]
    [InlineData(10f, 0f, true, true)]
    [InlineData(20f, 0f, true, false)]
    [InlineData(0f, 20f, true, false)]
    [InlineData(31f, 0f, false, false)]
    public void WorldVisitAetheryteProximityPolicy_SeparatesDiscoveryFromInteraction(
        float horizontalDistance,
        float verticalDistance,
        bool expectedNearby,
        bool expectedInInteractRange)
    {
        var proximity = WorldVisitAetheryteProximityPolicy.Classify(
            horizontalDistance,
            verticalDistance);

        Assert.Equal(expectedNearby, proximity.Nearby);
        Assert.Equal(expectedInInteractRange, proximity.InInteractRange);
    }

    [Fact]
    public void WorldVisitChain_MenuToConfirmToLoading()
    {
        var stage = WorldVisitUiStage.InteractAetheryte;

        stage = WorldVisitUiChain.Advance(
            stage,
            Obs(aetheryteMenuOpen: true, visitEntryAvailable: true));
        Assert.Equal(WorldVisitUiStage.SelectVisitEntry, stage);

        stage = WorldVisitUiChain.Advance(stage, Obs(worldSelectOpen: true, worldSelectHasTarget: true));
        Assert.Equal(WorldVisitUiStage.SelectWorld, stage);

        stage = WorldVisitUiChain.Advance(stage, Obs(worldSelectOpen: true, confirmOpen: true));
        Assert.Equal(WorldVisitUiStage.ConfirmVisit, stage);

        // Closing the confirmation dialog only means the request was accepted by the
        // UI. The server-side visit dispatch can begin on a later framework tick.
        stage = WorldVisitUiChain.Advance(stage, Obs());
        Assert.Equal(WorldVisitUiStage.WaitForVisitDispatch, stage);

        stage = WorldVisitUiChain.Advance(stage, Obs(transitionStarted: true));
        Assert.Equal(WorldVisitUiStage.Dispatched, stage);
        Assert.Equal(WorldVisitUiStage.Dispatched,
            WorldVisitUiChain.Advance(stage, Obs(transitionStarted: true)));
    }

    [Fact]
    public void WorldVisitChain_MenuWithoutVisitEntry_ClosesThenTeleportsToGateway()
    {
        // Residential and aethernet crystals can open SelectString, but do not expose
        // the world-visit entry. The chain must recover immediately instead of waiting
        // in SelectVisitEntry until its 45-second stage timeout.
        var stage = WorldVisitUiStage.InteractAetheryte;

        stage = WorldVisitUiChain.Advance(
            stage,
            Obs(aetheryteMenuOpen: true, visitEntryAvailable: false));
        Assert.Equal(WorldVisitUiStage.CloseInvalidAetheryteMenu, stage);

        stage = WorldVisitUiChain.Advance(
            stage,
            Obs(aetheryteMenuOpen: true, visitEntryAvailable: false));
        Assert.Equal(WorldVisitUiStage.CloseInvalidAetheryteMenu, stage);

        stage = WorldVisitUiChain.Advance(stage, Obs());
        Assert.Equal(WorldVisitUiStage.TeleportToAetheryte, stage);
    }

    [Fact]
    public void WorldVisitChain_AetheryteTeleportLoading_DoesNotDispatch()
    {
        // Live-observed bug: the teleport to the aetheryte raises BetweenAreas, which
        // used to short-circuit every stage to Dispatched before the visit even began.
        var stage = WorldVisitUiStage.WaitForAetheryteArrival;
        stage = WorldVisitUiChain.Advance(stage, Obs(transitionStarted: true, playerReady: false));
        Assert.NotEqual(WorldVisitUiStage.Dispatched, stage);

        stage = WorldVisitUiStage.InteractAetheryte;
        stage = WorldVisitUiChain.Advance(
            stage,
            Obs(
                transitionStarted: true,
                aetheryteMenuOpen: true,
                visitEntryAvailable: true));
        Assert.Equal(WorldVisitUiStage.SelectVisitEntry, stage);
    }

    [Fact]
    public void WorldVisitAetherytePolicy_OnlyAllowsWorldVisitGateways()
    {
        Assert.True(WorldVisitAetherytePolicy.IsGateway(2));
        Assert.True(WorldVisitAetherytePolicy.IsGateway(8));
        Assert.True(WorldVisitAetherytePolicy.IsGateway(9));
        Assert.False(WorldVisitAetherytePolicy.IsGateway(59));
        Assert.False(WorldVisitAetherytePolicy.IsGateway(70));
    }

    [Fact]
    public void WorldVisitAetherytePolicy_PicksCheapestEligibleGateway()
    {
        var candidates = new[]
        {
            new WorldVisitAetheryteCandidate(59, 100, 0, false, false),
            new WorldVisitAetheryteCandidate(2, 900, 0, false, false),
            new WorldVisitAetheryteCandidate(8, 500, 0, false, false),
            new WorldVisitAetheryteCandidate(9, 700, 0, false, false),
        };

        Assert.Equal(8u, WorldVisitAetherytePolicy.PickCheapest(candidates));
    }

    [Fact]
    public void WorldVisitAetherytePolicy_AllowsFreeGatewayAndRejectsInvalidEntries()
    {
        var candidates = new[]
        {
            new WorldVisitAetheryteCandidate(2, 0, 0, false, false),
            new WorldVisitAetheryteCandidate(8, 500, 1, false, false),
            new WorldVisitAetheryteCandidate(9, 600, 0, true, false),
        };

        Assert.Equal(2u, WorldVisitAetherytePolicy.PickCheapest(candidates));
        Assert.Equal(
            0u,
            WorldVisitAetherytePolicy.PickCheapest(
                candidates.Where(candidate => candidate.AetheryteId != 2)));
    }

    [Fact]
    public void WorldVisitChain_TeleportDispatchFailureAbortsWithoutStageTimeout()
    {
        Assert.True(WorldVisitUiChain.ShouldAbortAfterActionFailure(
            WorldVisitUiStage.TeleportToAetheryte));
        Assert.False(WorldVisitUiChain.ShouldAbortAfterActionFailure(
            WorldVisitUiStage.InteractAetheryte));
        Assert.False(WorldVisitUiChain.ShouldAbortAfterActionFailure(
            WorldVisitUiStage.SelectVisitEntry));
    }

    [Fact]
    public void WorldVisitChain_ConfirmClosed_WaitsForVisitDispatchWithoutReopeningAetheryte()
    {
        var stage = WorldVisitUiStage.ConfirmVisit;

        // Live visits close SelectYesno before WaitingToVisitOtherWorld appears. The
        // chain must not treat that short gap as a rejection and click the crystal again.
        stage = WorldVisitUiChain.Advance(stage, Obs());
        Assert.Equal(WorldVisitUiStage.WaitForVisitDispatch, stage);

        stage = WorldVisitUiChain.Advance(stage, Obs());
        Assert.Equal(WorldVisitUiStage.WaitForVisitDispatch, stage);

        stage = WorldVisitUiChain.Advance(stage, Obs(transitionStarted: true));
        Assert.Equal(WorldVisitUiStage.Dispatched, stage);
    }

    [Fact]
    public void WorldVisitChain_ResumesFromOpenWorldSelect()
    {
        // A previous attempt left WorldTravelSelect open (the log's stale-dialog case):
        // interacting must not be required again.
        var stage = WorldVisitUiStage.InteractAetheryte;
        stage = WorldVisitUiChain.Advance(stage, Obs(worldSelectOpen: true, worldSelectHasTarget: true));
        Assert.Equal(WorldVisitUiStage.SelectWorld, stage);
    }

    [Fact]
    public void WorldSelectCallback_MatchesAddonSlots()
    {
        // Lifestream fires (0, index + 2): the addon's world slots start after two
        // header rows.
        Assert.Equal(2, WorldVisitUiChain.WorldSelectCallbackValue(0));
        Assert.Equal(5, WorldVisitUiChain.WorldSelectCallbackValue(3));
    }

    private static WorldVisitUiObservations Obs(
        bool transitionStarted = false,
        bool aetheryteNearby = false,
        bool aetheryteInInteractRange = false,
        bool playerReady = true,
        bool aetheryteMenuOpen = false,
        bool worldSelectOpen = false,
        bool confirmOpen = false,
        bool worldSelectHasTarget = false,
        bool visitEntryAvailable = false)
        => new(
            TransitionStarted: transitionStarted,
            AetheryteNearby: aetheryteNearby,
            AetheryteInInteractRange: aetheryteInInteractRange,
            PlayerReady: playerReady,
            AetheryteMenuOpen: aetheryteMenuOpen,
            WorldSelectOpen: worldSelectOpen,
            ConfirmOpen: confirmOpen,
            WorldSelectHasTarget: worldSelectHasTarget,
            VisitEntryAvailable: visitEntryAvailable);
}
