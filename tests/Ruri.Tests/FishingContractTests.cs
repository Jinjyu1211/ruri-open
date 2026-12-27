using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Integrations;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class FishingContractTests
{
    [Fact]
    public void FishLocationQuery_RejectsZeroItemId()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FishLocationQuery(0));
    }

    [Fact]
    public void FishLocationSnapshot_PreservesMissingWorldPositionAsUnavailableData()
    {
        var spot = new FishSpotSnapshot(
            SpotId: 10,
            Name: "Test Fishing Spot",
            TerritoryId: 400,
            MapId: 12,
            MapX: 23.4f,
            MapY: 18.2f,
            Radius: 5,
            ClosestAetheryteId: 70,
            ClosestAetheryteName: "Test Aetheryte",
            WorldPositions: Array.Empty<FishingWorldPosition>(),
            Window: null);

        var snapshot = new FishLocationSnapshot(
            ItemId: 123,
            Name: "Test Fish",
            InitialBaitId: 456,
            InitialBaitName: "Test Bait",
            BestSpot: spot,
            Spots: new[] { spot });

        Assert.False(snapshot.HasWorldPosition);
        Assert.Empty(snapshot.BestSpot!.WorldPositions);
        Assert.Equal(23.4f, snapshot.BestSpot.MapX);
    }

    [Fact]
    public async Task FishingDataProviderContract_ExposesStructuredUnavailableResult()
    {
        var result = FishLocationResult.Unavailable("GatherBuddyReborn is not loaded.");

        Assert.False(result.Success);
        Assert.Null(result.Snapshot);
        Assert.Equal("GatherBuddyReborn is not loaded.", result.Detail);
        await Task.CompletedTask;
    }
}
