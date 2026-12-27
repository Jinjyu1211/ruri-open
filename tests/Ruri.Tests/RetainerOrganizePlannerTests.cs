using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Inventory;
using Ruri.Core.Models;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

public sealed class RetainerOrganizePlannerTests
{
    private const uint Ore = 5111;
    private const uint Log = 5380;
    private const uint Food = 4650;
    private const uint Sword = 1601;

    private static RetainerItemFacts? Facts(uint id) => id switch
    {
        Ore => new RetainerItemFacts(Ore, "铁矿", 48, false, false, false, false, false, false) { StackSize = 999 },
        Log => new RetainerItemFacts(Log, "白蜡原木", 50, false, false, false, false, false, false) { StackSize = 999 },
        Food => new RetainerItemFacts(Food, "料理", 46, false, false, false, true, false, false) { StackSize = 99 },
        Sword => new RetainerItemFacts(Sword, "剑", 2, false, false, false, false, false, false),
        _ => null,
    };

    private static BagStack Stack(uint id, int slot, int quantity, bool hq = false, bool collectable = false)
        => new(id, 0, slot, quantity, hq, collectable);

    private static RetainerSeat Seat(ulong id, int free = 100, bool available = true) => new(id, $"雇员{id}", available, free);

    private static RetainerHolding Holds(ulong id, params (uint Item, bool Hq, int Quantity)[] items)
        => new(id, $"雇员{id}", true, items.Select(static i => new ListableItemStack(i.Item, i.Hq, i.Quantity, true)).ToArray());

    private static RetainerOrganizePlan Plan(
        BagStack[] bag, RetainerOrganizeSettings settings, RetainerSeat[] seats, RetainerHolding[] holdings, RetainerEntrustProtection? protection = null)
        => RetainerOrganizePlanner.Plan(bag, settings, protection ?? new RetainerEntrustProtection(), Facts, seats, holdings);

    [Fact]
    public void MergeGoesToTheRetainerThatHoldsTheItem_OthersStayClosed()
    {
        var plan = Plan([Stack(Ore, 0, 10), Stack(Log, 1, 5)], new RetainerOrganizeSettings(), [Seat(1), Seat(2), Seat(3)],
            [Holds(1), Holds(2, (Ore, false, 50)), Holds(3, (Sword, false, 1))]);
        var visit = Assert.Single(plan.Visits);
        Assert.Equal(2ul, visit.RetainerId);
        Assert.Equal(new[] { 0 }, visit.Entrust.Select(static m => m.Stack.Slot).ToArray());
    }

    [Fact]
    public void MergeKeepsProtectedItemsQualitiesCollectablesAndGearInTheBag()
    {
        var bag = new[] { Stack(Ore, 0, 10), Stack(Food, 1, 3), Stack(Log, 2, 5, hq: true), Stack(Sword, 3, 1), Stack(Log, 4, 1, collectable: true) };
        var plan = Plan(bag, new RetainerOrganizeSettings(), [Seat(1)],
            [Holds(1, (Ore, false, 1), (Food, false, 1), (Log, false, 1), (Sword, false, 1))],
            new RetainerEntrustProtection { OrderMaterials = new HashSet<uint> { Ore } });
        Assert.Empty(plan.Visits);
        Assert.Contains(plan.Skipped, static s => s.Contains("订单"));
        Assert.Contains(plan.Skipped, static s => s.Contains("食物"));
    }

    [Fact]
    public void RuleItemsJoinARetainerThatIsOpenedAnyway()
    {
        var settings = new RetainerOrganizeSettings { EntrustRules = [new RetainerEntrustRule(Log, 0, 0)] };
        var plan = Plan([Stack(Ore, 0, 10), Stack(Log, 1, 5)],
            new RetainerOrganizeSettings { EntrustRules = [new RetainerEntrustRule(Ore, 0, 0), new RetainerEntrustRule(Log, 0, 0)] },
            [Seat(1), Seat(2)], [Holds(2, (Ore, false, 50))]);
        var visit = Assert.Single(plan.Visits);
        Assert.Equal((2ul, 2), (visit.RetainerId, visit.Entrust.Count));
        // Full retainers are passed over, and nothing is planned when everyone is full.
        Assert.Equal(2ul, Plan([Stack(Log, 1, 5)], settings, [Seat(1, free: 0), Seat(2)], []).Visits.Single().RetainerId);
        Assert.Empty(Plan([Stack(Log, 1, 5)], settings, [Seat(1, free: 0), Seat(2, available: false)], []).Visits);
    }

    [Fact]
    public void RuleDecidesAloneAboutItsItem()
    {
        var settings = new RetainerOrganizeSettings { EntrustRules = [new RetainerEntrustRule(Ore, 0, 100)] };
        Assert.Empty(Plan([Stack(Ore, 0, 10)], settings, [Seat(1)], [Holds(1, (Ore, false, 50))]).Visits);
    }

    [Fact]
    public void TopUpsAreNeverPutAwayAgain()
    {
        var settings = new RetainerOrganizeSettings
        {
            EntrustRules = [new RetainerEntrustRule(Ore, 0, 0)],
            WithdrawTargets = [new RetainerWithdrawTarget(Ore, false, 20), new RetainerWithdrawTarget(Log, false, 5)],
        };
        var plan = Plan([Stack(Ore, 0, 10), Stack(Log, 1, 5)], settings, [Seat(1)], [Holds(1, (Ore, false, 50), (Log, false, 9))]);
        var visit = Assert.Single(plan.Visits);
        Assert.Empty(visit.Entrust);
        Assert.Equal((Ore, 10), (visit.Withdraw.Single().ItemId, visit.Withdraw.Single().Quantity));
    }

    [Fact]
    public void PuttingAwayComesBeforeTakingOut()
    {
        var settings = new RetainerOrganizeSettings
        {
            EntrustRules = [new RetainerEntrustRule(Ore, 0, 0)],
            WithdrawTargets = [new RetainerWithdrawTarget(Log, false, 5)],
        };
        var plan = Plan([Stack(Ore, 0, 10)], settings, [Seat(1), Seat(2)], [Holds(1, (Log, false, 9)), Holds(2, (Ore, false, 9))]);
        Assert.Equal(new ulong[] { 2, 1 }, plan.Visits.Select(static v => v.RetainerId).ToArray());
    }

    [Fact]
    public void Fits_StartedStacksOrAFreeSlot()
    {
        var held = new[] { Stack(Ore, 0, 990) };
        Assert.True(RetainerOrganizePlanner.Fits(Stack(Ore, 0, 9), 999, false, held, 0));
        Assert.False(RetainerOrganizePlanner.Fits(Stack(Ore, 0, 10), 999, false, held, 0));
        Assert.True(RetainerOrganizePlanner.Fits(Stack(Ore, 0, 10), 999, false, held, 1));
        Assert.False(RetainerOrganizePlanner.Fits(Stack(Ore, 0, 5, hq: true), 999, false, held, 0));
        Assert.False(RetainerOrganizePlanner.Fits(Stack(2, 0, 100), 9999, true, [Stack(2, 0, 9950)], 10));
    }
}
