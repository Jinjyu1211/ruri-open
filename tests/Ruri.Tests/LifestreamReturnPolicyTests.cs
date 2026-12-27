using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class LifestreamReturnPolicyTests
{
    [Fact]
    public void PrivateEstateTarget_PrefersTheSameTeleportEntryUsedByLifestream()
    {
        var staleNativeTarget = new ReturnHouseLocation(339, 21, 4, 18, 0x1002);
        var lifestreamTarget = new ReturnHouseLocation(339, 21, 4, 17, 0x1001);

        var resolved = LifestreamPrivateEstateResolver.Resolve(
            lifestreamTarget,
            staleNativeTarget);

        Assert.Equal(lifestreamTarget, resolved);

        var snapshot = LifestreamReturnLocationSnapshot.Known(
            current: lifestreamTarget,
            owned: resolved,
            isInsideHouse: false,
            isInsideInn: false);
        Assert.False(LifestreamReturnPolicy.Evaluate(
            GatherCompletionDestination.PrivateEstate,
            snapshot).ShouldDispatch);
    }

    [Fact]
    public void PrivateEstateTarget_FallsBackToHousingManagerWhenTeleportListIsUnavailable()
    {
        var nativeTarget = new ReturnHouseLocation(339, 21, 4, 17, 0x1001);

        var resolved = LifestreamPrivateEstateResolver.Resolve(
            teleportListEstate: null,
            housingManagerEstate: nativeTarget);

        Assert.Equal(nativeTarget, resolved);
    }

    [Fact]
    public void PrivateEstate_IsSkippedOnlyWhenTheCurrentPlotMatchesTheOwnedHouse()
    {
        var owned = new ReturnHouseLocation(339, 21, 4, 17, 0x1001);
        var current = new ReturnHouseLocation(339, 21, 4, 17, 0x1001);
        var snapshot = LifestreamReturnLocationSnapshot.Known(
            current,
            owned,
            isInsideHouse: false,
            isInsideInn: false);

        var decision = LifestreamReturnPolicy.Evaluate(
            GatherCompletionDestination.PrivateEstate,
            snapshot);

        Assert.False(decision.ShouldDispatch);
        Assert.Contains("已在私人住宅", decision.Detail);
    }

    [Fact]
    public void ResidentialDistrictWithoutTheOwnedPlot_StillDispatchesHome()
    {
        var owned = new ReturnHouseLocation(339, 21, 4, 17, 0x1001);
        var current = new ReturnHouseLocation(339, 21, 4, 18, 0x1002);
        var snapshot = LifestreamReturnLocationSnapshot.Known(
            current,
            owned,
            isInsideHouse: false,
            isInsideInn: false);

        var decision = LifestreamReturnPolicy.Evaluate(
            GatherCompletionDestination.PrivateEstate,
            snapshot);

        Assert.True(decision.ShouldDispatch);
    }

    [Fact]
    public void ResidentialPlotSentinel_NearOwnedEntrance_SkipsDuplicateHomeTeleport()
    {
        var owned = new ReturnHouseLocation(339, 1172, 26, 44, 0x4940153001A002C);
        var sentinel = new ReturnHouseLocation(339, 1172, 26, 127, 0x4940153001A00FF);
        var snapshot = LifestreamReturnLocationSnapshot.Known(
                sentinel,
                owned,
                isInsideHouse: false,
                isInsideInn: false)
            with
            {
                CurrentPosition = new ReturnLocationPoint(105.0f, 3.0f, -42.0f),
            };

        var decision = LifestreamReturnPolicy.Evaluate(
            GatherCompletionDestination.PrivateEstate,
            snapshot,
            privateEstateEntrance: new ReturnLocationPoint(110.0f, 3.0f, -42.0f));

        Assert.False(decision.ShouldDispatch);
        Assert.Contains("入口附近", decision.Detail);
    }

    [Fact]
    public void ResidentialPlotSentinel_FarFromOwnedEntrance_StillDispatchesHome()
    {
        var owned = new ReturnHouseLocation(339, 1172, 26, 44, 0x4940153001A002C);
        var sentinel = new ReturnHouseLocation(339, 1172, 26, 127, 0x4940153001A00FF);
        var snapshot = LifestreamReturnLocationSnapshot.Known(
                sentinel,
                owned,
                isInsideHouse: false,
                isInsideInn: false)
            with
            {
                CurrentPosition = new ReturnLocationPoint(50.0f, 3.0f, -42.0f),
            };

        var decision = LifestreamReturnPolicy.Evaluate(
            GatherCompletionDestination.PrivateEstate,
            snapshot,
            privateEstateEntrance: new ReturnLocationPoint(110.0f, 3.0f, -42.0f));

        Assert.True(decision.ShouldDispatch);
    }

    [Fact]
    public void ResidentialPlotSentinel_NearOwnedEntrance_UsesCurrentHouseWardWhenPlotSnapshotIsUnavailable()
    {
        var owned = new ReturnHouseLocation(339, 1172, 26, 44, 0x4940153001A002C);
        var sentinel = new ReturnHouseLocation(339, 1172, 26, 127, 0x4940153001A00FF);
        var snapshot = new LifestreamReturnLocationSnapshot(
            IsKnown: true,
            CurrentTerritoryId: 339,
            CurrentWorldId: 1172,
            HasCurrentResidentialPlot: false,
            CurrentWard: 0,
            CurrentPlot: 0,
            IsInsideHouse: false,
            IsInsideInn: false,
            CurrentHouse: sentinel,
            PrivateEstate: owned)
        {
            CurrentPosition = new ReturnLocationPoint(105.0f, 3.0f, -42.0f),
        };

        var decision = LifestreamReturnPolicy.Evaluate(
            GatherCompletionDestination.PrivateEstate,
            snapshot,
            privateEstateEntrance: new ReturnLocationPoint(110.0f, 3.0f, -42.0f));

        Assert.False(decision.ShouldDispatch);
        Assert.Contains("入口附近", decision.Detail);
    }

    [Fact]
    public void IndoorHouseWithDifferentInstanceTerritoryMatchesByOwnedPlotIdentity()
    {
        var owned = new ReturnHouseLocation(339, 21, 4, 17, 0x1001);
        var indoor = new ReturnHouseLocation(339, 21, 4, 17, 0x2001);
        var snapshot = new LifestreamReturnLocationSnapshot(
            IsKnown: true,
            CurrentTerritoryId: 339,
            CurrentWorldId: 21,
            HasCurrentResidentialPlot: false,
            CurrentWard: 0,
            CurrentPlot: 0,
            IsInsideHouse: true,
            IsInsideInn: false,
            CurrentHouse: indoor,
            PrivateEstate: owned);

        var decision = LifestreamReturnPolicy.Evaluate(
            GatherCompletionDestination.PrivateEstate,
            snapshot);

        Assert.False(decision.ShouldDispatch);
    }

    [Fact]
    public void InsideInn_IsSkippedButCityOutsideTheInnStillDispatches()
    {
        var inside = LifestreamReturnLocationSnapshot.Known(
            current: null,
            owned: null,
            isInsideHouse: false,
            isInsideInn: true);
        var outside = inside with { IsInsideInn = false };

        Assert.False(LifestreamReturnPolicy.Evaluate(
            GatherCompletionDestination.Inn,
            inside).ShouldDispatch);
        Assert.True(LifestreamReturnPolicy.Evaluate(
            GatherCompletionDestination.Inn,
            outside).ShouldDispatch);
    }

    [Fact]
    public void UnknownLocationDispatchesOnceInsteadOfSilentlySkipping()
    {
        var decision = LifestreamReturnPolicy.Evaluate(
            GatherCompletionDestination.PrivateEstate,
            LifestreamReturnLocationSnapshot.Unknown);

        Assert.True(decision.ShouldDispatch);
        Assert.Contains("位置未知", decision.Detail);
    }
}
