using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Inventory;
using Ruri.Core.Models;
using Xunit;

namespace Ruri.Tests;

public sealed class RetainerSupplyTests
{
    private const uint Ore = 5111;
    private const uint Log = 5380;

    [Fact]
    public void BagTargets_SumsPendingAcquisitionStepsOnTopOfTheBag()
    {
        var steps = new List<PlanStep>
        {
            new() { Type = StepType.Purchase, ItemId = Ore, Quantity = 10 },
            new() { Type = StepType.Gather, ItemId = Ore, Quantity = 5 },
            new() { Type = StepType.Purchase, ItemId = Log, Quantity = 3, RequireHq = true },
            new() { Type = StepType.Craft, ItemId = 9999, Quantity = 1 },
            new() { Type = StepType.Gather, ItemId = 777, Quantity = 2, Collectable = true },
            new() { Type = StepType.Purchase, ItemId = 888, Quantity = 4, Status = StepStatus.Completed },
        };
        // Bag: 2 NQ + 1 HQ ore, 4 HQ logs.
        int Bag(uint id, bool hq) => (id, hq) switch { (Ore, false) => 2, (Ore, true) => 1, (Log, true) => 4, _ => 0 };
        var targets = RetainerSupplyPolicy.BagTargets(steps, Bag);
        Assert.Equal(new[] { (Ore, false, 18), (Log, true, 7) }, targets.Select(t => (t.ItemId, t.HqOnly, t.Quantity)).ToArray());
    }

    [Fact]
    public void ShouldVisit_OnlyWhenTheCacheHelpsOrUncachedOncePerSession()
    {
        var shortfall = new[] { new RetainerMaterialNeed(Ore, false, 10) };
        var holdings = new[] { new RetainerHolding(1, "甲", true, [new ListableItemStack(Log, false, 5, true)]) };
        Assert.False(RetainerSupplyPolicy.ShouldVisit([], holdings, 3, true, false));
        Assert.False(RetainerSupplyPolicy.ShouldVisit(shortfall, holdings, 0, true, false));
        Assert.True(RetainerSupplyPolicy.ShouldVisit(shortfall, holdings, 2, true, false));
        Assert.False(RetainerSupplyPolicy.ShouldVisit(shortfall, holdings, 2, true, true));
        Assert.False(RetainerSupplyPolicy.ShouldVisit(shortfall, holdings, 2, false, false));
        var covering = new[] { new RetainerHolding(1, "甲", true, [new ListableItemStack(Ore, false, 5, true)]) };
        Assert.True(RetainerSupplyPolicy.ShouldVisit(shortfall, covering, 0, false, true));
    }
}

public sealed class RetainerSupplyCooldownTests
{
    [Fact]
    public void TripAllowed_CooldownUnlessRetainersCoverMost()
    {
        var now = new System.DateTimeOffset(2026, 11, 23, 0, 0, 0, System.TimeSpan.Zero);
        var shortfall = new[] { new RetainerMaterialNeed(5111, false, 10) };
        var little = new[] { new RetainerHolding(1, "甲", true, [new ListableItemStack(5111, false, 2, true)]) };
        var most = new[] { new RetainerHolding(1, "甲", true, [new ListableItemStack(5111, false, 8, true)]) };
        Assert.True(RetainerSupplyPolicy.TripAllowed(null, now, shortfall, little));
        Assert.False(RetainerSupplyPolicy.TripAllowed(now.AddMinutes(-3), now, shortfall, little));
        Assert.True(RetainerSupplyPolicy.TripAllowed(now.AddMinutes(-3), now, shortfall, most));
        Assert.True(RetainerSupplyPolicy.TripAllowed(now.AddMinutes(-11), now, shortfall, little));
    }
}
