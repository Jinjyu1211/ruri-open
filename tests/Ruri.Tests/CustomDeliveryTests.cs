using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Dailies;
using Xunit;

namespace Ruri.Tests;

public sealed class CustomDeliveryTests
{
    [Fact]
    public void Plan_SpendsTheWeekOnTheNewestClientsFirst()
    {
        var used = new int[12];
        used[11] = 2; // 缇索加 already got 2 this week
        var visits = CustomDeliveries.Plan(10, used, Enumerable.Range(1, 12).ToHashSet());
        Assert.Equal(new[] { (12, 4), (11, 6) }, visits.Select(v => (v.Npc.Row, v.Deliveries)).ToArray());
        Assert.Empty(CustomDeliveries.Plan(0, used, Enumerable.Range(1, 12).ToHashSet()));
        // 红 (sea floor) comes last even though she is unlocked.
        var onlyLow = CustomDeliveries.Plan(12, new int[12], new HashSet<int> { 3, 1 });
        Assert.Equal(new[] { 1, 3 }, onlyLow.Select(v => v.Npc.Row).ToArray());
    }

    [Fact]
    public void View_ShowsThePlannedClientsFirstAndTheLockedOnesLast()
    {
        var used = new int[12];
        used[11] = 2;
        used[0] = 6;
        var ranks = Enumerable.Repeat(1, 12).ToArray();
        var unlocked = new HashSet<int> { 1, 11, 12 };
        var visits = CustomDeliveries.Plan(10, used, unlocked, ranks);
        var view = CustomDeliveries.View(10, used, unlocked, ranks, visits, System.DateTimeOffset.UnixEpoch);
        Assert.Equal((10, 12), (view.Remaining, view.Rows.Count));
        Assert.Equal([(12, 2, 4), (11, 0, 6), (1, 6, 0)], view.Rows.Where(static r => r.Unlocked).Select(static r => (r.Npc.Row, r.Used, r.Planned)));
        // The rank bytes of locked clients read 1: not shown as a rank.
        Assert.All(view.Rows.Skip(3), static r => Assert.Equal((false, 0, 0), (r.Unlocked, r.Rank, r.Planned)));
        Assert.Equal(12, CustomDeliveries.View(99, [], unlocked, [], [], System.DateTimeOffset.UnixEpoch).Remaining);
    }

    [Fact]
    public void Choose_TakesTheBestPayingMakeableRequest()
    {
        var requests = new[]
        {
            new CustomDeliveryRequest(0, 100, "a", 100, 200, 300, false, 1, 50),
            new CustomDeliveryRequest(1, 101, "b", 100, 200, 300, true, 1, 80),
            new CustomDeliveryRequest(2, 102, "c", 100, 200, 300, false, 1, 90),
        };
        Assert.Equal(1, CustomDeliveries.Choose(requests, r => r.Slot < 2)!.Slot);
        Assert.Null(CustomDeliveries.Choose(requests, _ => false));
    }

    [Fact]
    public void Plan_PrefersTheHigherRankBecauseThePayGrowsWithIt()
    {
        var ranks = new int[12];
        ranks[0] = 5;
        ranks[11] = 1;
        ranks[10] = 5;
        var visits = CustomDeliveries.Plan(12, new int[12], new HashSet<int> { 1, 11, 12 }, ranks);
        Assert.Equal(new[] { 11, 1 }, visits.Select(v => v.Npc.Row).ToArray());
    }

    [Fact]
    public void ByTravel_StartsInTheCurrentZoneAndKeepsZonesTogether()
    {
        var visits = new[] { 9, 1, 7, 4 }.Select(row => new CustomDeliveryVisit(CustomDeliveries.Clients[row - 1], 3)).ToList();
        Assert.Equal(new[] { 1, 4, 9, 7 }, CustomDeliveries.ByTravel(visits, 478).Select(v => v.Npc.Row).ToArray());
        Assert.Equal(new[] { 9, 1, 4, 7 }, CustomDeliveries.ByTravel(visits, 0).Select(v => v.Npc.Row).ToArray());
    }

    [Fact]
    public void UntilRankUp_MatchesTheSheets()
    {
        // Rank 1: 90 at 30 each (3 deliveries, seen 2026-11-23); rank 2: 480 at 80.
        Assert.Equal(3, CustomDeliveries.UntilRankUp(0, 90, 30));
        Assert.Equal(1, CustomDeliveries.UntilRankUp(410, 480, 80));
        Assert.Equal(int.MaxValue, CustomDeliveries.UntilRankUp(0, 0, 0));
        Assert.Equal(int.MaxValue, CustomDeliveries.UntilRankUp(-1, 480, 80));
        Assert.Equal(int.MaxValue, CustomDeliveries.UntilRankUp(500, 480, 80));
    }

    [Fact]
    public void StillRequested_OnlyFailsWhenTheOpenWindowAsksForSomethingElse()
    {
        var choice = new CustomDeliveryRequest(0, 100, "a", 54, 108, 162, false, 2, 140);
        Assert.True(CustomDeliveries.StillRequested([], choice));
        Assert.True(CustomDeliveries.StillRequested([choice, choice with { Slot = 1, ItemId = 7 }], choice));
        Assert.False(CustomDeliveries.StillRequested([choice with { ItemId = 101 }, choice with { Slot = 1 }], choice));
    }
}
