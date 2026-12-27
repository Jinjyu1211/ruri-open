using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Inventory;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

public sealed class RetainerOrganizerTests
{
    private const uint Ore = 5111;
    private const uint Log = 5380;
    private const uint Crystal = 2;
    private const uint Food = 4650;
    private const uint Ring = 9000;

    private static RetainerItemFacts? Facts(uint id) => id switch
    {
        Ore => new RetainerItemFacts(Ore, "铁矿", 48, false, false, false, false, false, false),
        Log => new RetainerItemFacts(Log, "白蜡原木", 50, false, false, false, false, false, false),
        Crystal => new RetainerItemFacts(Crystal, "火之碎晶", 59, false, false, true, false, false, false),
        Food => new RetainerItemFacts(Food, "料理", 46, false, false, false, true, false, false),
        Ring => new RetainerItemFacts(Ring, "戒指", 41, false, false, false, false, false, false),
        _ => null,
    };

    private static BagStack Stack(uint id, int slot, int quantity, bool hq = false, bool collectable = false, int container = 0)
        => new(id, container, slot, quantity, hq, collectable);

    [Fact]
    public void Entrust_KeepsAtLeastTheKeepCount_WholeStacksOnly()
    {
        var bag = new[] { Stack(Ore, 0, 999), Stack(Ore, 1, 10), Stack(Ore, 2, 5) };
        var plan = RetainerEntrustPlanner.Plan(bag, [new RetainerEntrustRule(Ore, 0, 12)], new RetainerEntrustProtection(), Facts, 100);

        // Smallest first: 5 then 10 would leave 999 ≥ 12; 999 would leave 0 < 12.
        Assert.Equal(new[] { 2, 1 }, plan.Moves.Select(static m => m.Stack.Slot).ToArray());
    }

    [Fact]
    public void Entrust_ItemRuleBeatsCategoryRule()
    {
        var bag = new[] { Stack(Ore, 0, 50) };
        var rules = new[] { new RetainerEntrustRule(0, 48, 0), new RetainerEntrustRule(Ore, 0, 100) };
        var plan = RetainerEntrustPlanner.Plan(bag, rules, new RetainerEntrustProtection(), Facts, 100);
        Assert.Empty(plan.Moves);
    }

    [Fact]
    public void Entrust_ProtectsGearsetOrderMaterialsConsumablesAndUnknown()
    {
        var bag = new[] { Stack(Ore, 0, 10), Stack(Ring, 1, 1), Stack(Food, 2, 5), Stack(7777, 3, 1), Stack(Log, 4, 3) };
        var rules = new[]
        {
            new RetainerEntrustRule(Ore, 0, 0), new RetainerEntrustRule(Ring, 0, 0), new RetainerEntrustRule(Food, 0, 0),
            new RetainerEntrustRule(7777, 0, 0), new RetainerEntrustRule(Log, 0, 0),
        };
        var protection = new RetainerEntrustProtection
        {
            GearsetItems = new HashSet<uint> { Ring },
            OrderMaterials = new HashSet<uint> { Ore },
        };
        var plan = RetainerEntrustPlanner.Plan(bag, rules, protection, Facts, 100);

        Assert.Equal(new[] { Log }, plan.Moves.Select(static m => m.Stack.ItemId).ToArray());
        Assert.Contains(plan.Skipped, s => s.Contains("套装"));
        Assert.Contains(plan.Skipped, s => s.Contains("订单"));
        Assert.Contains(plan.Skipped, s => s.Contains("食物"));
    }

    [Fact]
    public void Entrust_NeverMovesCollectables()
    {
        var bag = new[] { Stack(Ore, 0, 1, collectable: true), Stack(Ore, 1, 4) };
        var plan = RetainerEntrustPlanner.Plan(bag, [new RetainerEntrustRule(Ore, 0, 0)], new RetainerEntrustProtection(), Facts, 100);
        Assert.Single(plan.Moves);
        Assert.Equal(1, plan.Moves[0].Stack.Slot);
    }

    [Fact]
    public void Entrust_StopsWhenRetainerIsFull_CrystalsNeedNoSlot()
    {
        var bag = new[] { Stack(Ore, 0, 1), Stack(Ore, 1, 2), Stack(Crystal, 0, 500, container: 2001) };
        var rules = new[] { new RetainerEntrustRule(Ore, 0, 0), new RetainerEntrustRule(0, 59, 0) };
        var plan = RetainerEntrustPlanner.Plan(bag, rules, new RetainerEntrustProtection(), Facts, 1);

        Assert.Equal(2, plan.Moves.Count);
        Assert.Contains(plan.Moves, m => m.Stack.ItemId == Crystal);
        Assert.Contains(plan.Skipped, s => s.Contains("空格"));
    }

    [Fact]
    public void Entrust_NoRules_NoMoves()
        => Assert.Empty(RetainerEntrustPlanner.Plan([Stack(Ore, 0, 1)], [], new RetainerEntrustProtection(), Facts, 10).Moves);

    [Fact]
    public void Withdraw_PrefersTheRetainerCoveringMost()
    {
        var holdings = new[]
        {
            new RetainerHolding(1, "甲", true, [new ListableItemStack(Ore, false, 5, true)]),
            new RetainerHolding(2, "乙", true, [new ListableItemStack(Ore, false, 20, true), new ListableItemStack(Log, false, 3, true)]),
        };
        var plan = RetainerWithdrawPlanner.Plan([new RetainerMaterialNeed(Ore, false, 10), new RetainerMaterialNeed(Log, false, 3)], holdings);

        Assert.Equal(new ulong[] { 2 }, plan.Retainers.ToArray());
        Assert.Empty(plan.Shortfall);
    }

    [Fact]
    public void Withdraw_SplitsAcrossRetainersAndReportsShortfall()
    {
        var holdings = new[]
        {
            new RetainerHolding(1, "甲", true, [new ListableItemStack(Ore, false, 4, true)]),
            new RetainerHolding(2, "乙", true, [new ListableItemStack(Ore, false, 3, true)]),
            new RetainerHolding(3, "丙", false, [new ListableItemStack(Ore, false, 99, true)]),
        };
        var plan = RetainerWithdrawPlanner.Plan([new RetainerMaterialNeed(Ore, false, 10)], holdings);

        Assert.Equal(new ulong[] { 1, 2 }, plan.Retainers.ToArray());
        Assert.Equal(3, plan.Shortfall.Single().Quantity);
    }

    [Fact]
    public void Withdraw_HqOnlyNeedsIgnoreNq_NqNeedsTakeNqFirst()
    {
        var holdings = new[]
        {
            new RetainerHolding(1, "甲", true, [new ListableItemStack(Ore, false, 5, true), new ListableItemStack(Ore, true, 5, true)]),
        };
        var hq = RetainerWithdrawPlanner.Plan([new RetainerMaterialNeed(Ore, true, 6)], holdings);
        Assert.Equal(5, hq.Assignments.Single().Quantity);
        Assert.True(hq.Assignments.Single().Hq);
        Assert.Equal(1, hq.Shortfall.Single().Quantity);

        var nq = RetainerWithdrawPlanner.Plan([new RetainerMaterialNeed(Ore, false, 7)], holdings);
        Assert.Equal(5, nq.Assignments.Single(a => !a.Hq).Quantity);
        Assert.Equal(2, nq.Assignments.Single(a => a.Hq).Quantity);
    }

    [Fact]
    public void PickStacks_SmallestCoveringStackElseLargestFirst()
    {
        var live = new[] { Stack(Ore, 0, 3), Stack(Ore, 1, 50), Stack(Ore, 2, 20), Stack(Ore, 3, 99, hq: true), Stack(Ore, 4, 99, collectable: true) };
        Assert.Equal(new[] { 2 }, RetainerWithdrawPlanner.PickStacks(live, Ore, false, 15).Select(static s => s.Slot).ToArray());
        Assert.Equal(new[] { 1, 2 }, RetainerWithdrawPlanner.PickStacks(live, Ore, false, 60).Select(static s => s.Slot).ToArray());
        Assert.Empty(RetainerWithdrawPlanner.PickStacks(live, Log, false, 1));
    }

    [Fact]
    public void Shortfall_CountsHqTowardsNqNeeds()
    {
        var needs = new[] { new RetainerMaterialNeed(Ore, false, 10), new RetainerMaterialNeed(Log, true, 2) };
        var shortfall = RetainerWithdrawPlanner.Shortfall(needs, (id, hq) => (id, hq) switch
        {
            (Ore, false) => 4,
            (Ore, true) => 3,
            (Log, false) => 9,
            _ => 0,
        });
        Assert.Equal(3, shortfall.Single(n => n.ItemId == Ore).Quantity);
        Assert.Equal(2, shortfall.Single(n => n.ItemId == Log).Quantity);
    }

    [Fact]
    public void OrderMaterials_FollowRecipeTree()
    {
        var recipes = new FakeRecipes(new Dictionary<uint, (uint, int)[]>
        {
            [100] = [(Ore, 2), (200, 1)],
            [200] = [(Log, 3)],
        });
        var set = OrderMaterialCollector.Collect([100], recipes);
        Assert.Equal(new uint[] { 100, Ore, 200, Log }.OrderBy(static i => i), set.OrderBy(static i => i));
    }

    private sealed class FakeRecipes(Dictionary<uint, (uint ItemId, int Quantity)[]> map) : IRecipeProvider
    {
        public CraftRecipe? FindRecipe(uint itemId)
            => map.TryGetValue(itemId, out var ingredients) ? new CraftRecipe { RecipeId = itemId, ItemResultId = itemId, Ingredients = ingredients } : null;

        public CraftRecipe? GetRecipe(uint recipeId) => FindRecipe(recipeId);

        public bool HasRecipe(uint itemId) => map.ContainsKey(itemId);
    }
}
