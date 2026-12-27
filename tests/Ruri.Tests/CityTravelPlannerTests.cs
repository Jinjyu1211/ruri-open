using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Ruri.Core.Travel;
using Xunit;

namespace Ruri.Tests;

/// <summary>Crystal positions are those of the CN client's level files (2026-11-24).</summary>
public sealed class CityTravelPlannerTests
{
    private const uint Crystarium = 819;
    private const uint LimsaLower = 129;
    private const uint LimsaUpper = 128;
    private const uint Firmament = 886;

    private static readonly CityCrystal[] CrystariumNet =
    [
        MainCrystal(133, Crystarium, -65, 4.5f, 0), Shard(149, Crystarium, -6.1f, -7.7f, 148.7f), Shard(150, Crystarium, -107.4f, 0, -58.7f),
        Shard(151, Crystarium, 64.9f, 0, -18.2f), Shard(152, Crystarium, 35.5f, 0, 222.6f), Shard(153, Crystarium, 66.6f, 36, -131.1f),
        Shard(154, Crystarium, -52.5f, 20, -173.3f), Shard(155, Crystarium, -54.4f, -37.7f, -241.1f),
    ];

    private static readonly CityCrystal[] LimsaNet =
    [
        MainCrystal(8, LimsaLower, -84, 20.8f, 0), Shard(41, LimsaUpper, 16.1f, 40.8f, 68.8f), Shard(42, LimsaUpper, -56.5f, 44.5f, -131.4f),
        Shard(43, LimsaLower, -335.2f, 12.6f, 56.4f), Shard(44, LimsaLower, -179.4f, 4.8f, 183), Shard(48, LimsaUpper, -5.2f, 44.7f, -218),
        Shard(49, LimsaLower, -213.6f, 16.7f, 51.8f),
        Shard(93, LimsaUpper, -19.4f, 92, -9.9f) with { CanBoard = false },
    ];

    private static CityCrystal MainCrystal(uint id, uint territory, float x, float y, float z) => new(id, territory, new Vector3(x, y, z), 1, true, true);

    private static CityCrystal Shard(uint id, uint territory, float x, float y, float z) => new(id, territory, new Vector3(x, y, z), 1, false, true);

    private static (uint Teleport, uint From, uint To)? Choose(
        IReadOnlyList<CityCrystal> net, uint here, Vector3 at, uint goal, Vector3? to, bool teleport = true,
        Func<Vector3, Vector3, float?>? length = null, float gain = CityTravelPlanner.TaskGain)
        => CityTravelPlanner.Choose(new CityQuestion
        {
            Territory = here,
            Position = at,
            GoalTerritory = goal,
            Goal = to,
            Crystals = net,
            MayTeleport = teleport,
            PathLength = length,
            MinimumGain = gain,
        }) is { } route ? (route.Teleport?.Id ?? 0, route.From?.Id ?? 0, route.To?.Id ?? 0) : null;

    private static readonly Vector3 CraftingHall = new(-49, 20, -180);

    [Fact]
    public void FromElsewhere_TeleportsAndRides()
        => Assert.Equal((133u, 133u, 154u), Choose(CrystariumNet, 129, default, Crystarium, CraftingHall));

    [Fact]
    public void AtTheMainCrystal_RidesInsteadOfWalking()
        => Assert.Equal((0u, 133u, 154u), Choose(CrystariumNet, Crystarium, new Vector3(-60, 4, 5), Crystarium, CraftingHall));

    [Fact]
    public void NearTheMainCrystal_Walks()
        => Assert.Equal((0u, 0u, 0u), Choose(CrystariumNet, Crystarium, new Vector3(-60, 4, 5), Crystarium, new Vector3(-20, 0, 30)));

    [Fact]
    public void InTheCity_TheNearestCrystalReplacesTheTeleport()
        => Assert.Equal((0u, 152u, 154u), Choose(CrystariumNet, Crystarium, new Vector3(30, 0, 215), Crystarium, CraftingHall));

    [Fact]
    public void FarFromEveryCrystal_TeleportsOnlyWhenItPays()
    {
        var far = new Vector3(400, 0, 600);
        Assert.Equal((133u, 133u, 154u), Choose(CrystariumNet, Crystarium, far, Crystarium, CraftingHall));
        Assert.Equal((0u, 152u, 154u), Choose(CrystariumNet, Crystarium, far, Crystarium, CraftingHall, teleport: false));
    }

    [Fact]
    public void OnlyAttunedCrystals()
    {
        var net = CrystariumNet.Select(c => c.Id == 154 ? c with { Attuned = false } : c).ToArray();
        Assert.NotEqual(154u, Choose(net, Crystarium, new Vector3(-60, 4, 5), Crystarium, CraftingHall)!.Value.To);
        Assert.NotEqual(154u, Choose(net, 129, default, Crystarium, CraftingHall)!.Value.To);
        Assert.Null(Choose([.. net.Select(static c => c with { Attuned = false })], 129, default, Crystarium, CraftingHall));
    }

    [Fact]
    public void DistrictsWithoutAnAetheryte()
    {
        var guild = new Vector3(0, 45, -230);
        Assert.Equal((8u, 8u, 48u), Choose(LimsaNet, 400, default, LimsaUpper, guild));
        Assert.Equal((0u, 49u, 48u), Choose(LimsaNet, LimsaLower, new Vector3(-210, 16, 50), LimsaUpper, guild));
        // Nothing but the aethernet leads up there.
        Assert.Null(Choose(LimsaNet, 400, default, LimsaUpper, guild, teleport: false));
    }

    [Fact]
    public void BackDown_TheAethernetBeatsTheTeleport()
        => Assert.Equal((0u, 41u, 8u), Choose(LimsaNet, LimsaUpper, new Vector3(14, 40, 65), LimsaLower, new Vector3(-90, 20, 10)));

    [Fact]
    public void NoGoal_TheFastestWayIn()
        => Assert.Equal(41u, Choose(LimsaNet, LimsaLower, new Vector3(-84, 20, 5), LimsaUpper, null)!.Value.To);

    [Fact]
    public void HiddenPlacesAreOnlyDestinations()
    {
        Assert.Equal((0u, 8u, 93u), Choose(LimsaNet, LimsaLower, new Vector3(-84, 20, 5), LimsaUpper, new Vector3(-15, 92, -5)));
        Assert.NotEqual(93u, Choose(LimsaNet, LimsaUpper, new Vector3(-19, 92, -9), LimsaLower, new Vector3(-84, 20, 5))!.Value.From);
    }

    [Fact]
    public void TheFirmamentOpensOnlyAtFoundation()
    {
        CityCrystal[] net =
        [
            MainCrystal(70, 418, -64, 11.2f, 44), Shard(80, 418, 45.8f, 24.6f, 1), Shard(87, 419, 0, 16.5f, -32.5f),
            Shard(100001, Firmament, 9.9f, -15.2f, 173.5f) with { CanBoard = false, OnlyFrom = 70 },
            Shard(2011373, Firmament, 0, -16, 100) with { Network = 1000 }, Shard(2011385, Firmament, 100, 0, -200) with { Network = 1000 },
        ];
        var potkin = new Vector3(10, -16, 160);
        Assert.Equal((70u, 70u, 100001u), Choose(net, 129, default, Firmament, potkin));
        Assert.Equal((0u, 70u, 100001u), Choose(net, 418, new Vector3(-60, 11, 40), Firmament, potkin));
        Assert.Equal((70u, 70u, 100001u), Choose(net, 419, new Vector3(0, 16, -30), Firmament, potkin));
        Assert.Equal((0u, 2011373u, 2011385u), Choose(net, Firmament, new Vector3(0, -16, 105), Firmament, new Vector3(100, 0, -195)));
    }

    [Fact]
    public void RealLengthsDecide()
    {
        var at = new Vector3(-60, 4, 5);
        Assert.Equal((0u, 0u, 0u), Choose(CrystariumNet, Crystarium, at, Crystarium, CraftingHall, length: (from, _) => from == at ? 90 : null));
        // The counter is on the other side of a wall.
        Assert.NotEqual(154u, Choose(CrystariumNet, Crystarium, at, Crystarium, CraftingHall,
            length: (from, _) => from == CrystariumNet[6].Position ? float.PositiveInfinity : null)!.Value.To);
        // Nothing known leads there: the walk is tried as before.
        Assert.Equal((0u, 0u, 0u), Choose(CrystariumNet, Crystarium, at, Crystarium, CraftingHall, length: (_, _) => float.PositiveInfinity));
    }

    [Fact]
    public void QuestStepsWantMore()
    {
        var at = new Vector3(-60, 4, 5);
        float? Length(Vector3 from, Vector3 to) => from == at && to == CraftingHall ? 150 : from == at ? 5 : null;
        Assert.Equal(154u, Choose(CrystariumNet, Crystarium, at, Crystarium, CraftingHall, false, Length)!.Value.To);
        Assert.Equal(0u, Choose(CrystariumNet, Crystarium, at, Crystarium, CraftingHall, false, Length, CityTravelPlanner.QuestGain)!.Value.To);
    }

    [Fact]
    public void Shortlist_NearThePlayerAndNearTheGoal()
    {
        var (board, leave) = CityTravelPlanner.Shortlist(new CityQuestion
        {
            Territory = Crystarium,
            Position = new Vector3(-60, 4, 5),
            GoalTerritory = Crystarium,
            Goal = CraftingHall,
            Crystals = CrystariumNet,
        }, 2, 3);
        Assert.Equal(133u, board[0].Id);
        Assert.Equal(154u, leave[0].Id);
        Assert.Equal((2, 3), (board.Count, leave.Count));
    }
}
