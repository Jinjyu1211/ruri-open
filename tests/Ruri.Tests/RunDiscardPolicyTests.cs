using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

/// <summary>Only what a run itself brought in may be discarded; anything owned before stays.</summary>
public sealed class RunDiscardPolicyTests
{
    private const int Bag = 0;
    private const int Worn = 1000;
    private const int Armoury = 3500;

    private static readonly IReadOnlySet<uint> None = new HashSet<uint>();

    private static BagStack S(uint item, int container, int slot, int quantity = 1, bool hq = false, bool collectable = false)
        => new(item, container, slot, quantity, hq, collectable);

    private static IReadOnlySet<uint> Ids(params uint[] ids) => ids.ToHashSet();

    private static (uint, int)[] Slots(IEnumerable<BagStack> stacks)
        => stacks.Select(s => (s.ItemId, s.Slot)).OrderBy(x => x.ItemId).ThenBy(x => x.Slot).ToArray();

    [Fact]
    public void Gather_KeepsPreRunStockKeepListGearsetsAndUngatheredItems()
    {
        var before = new BagSnapshot([S(500, Bag, 0, 30)]);
        var now = new[]
        {
            S(500, Bag, 0, 30), S(500, Bag, 1, 5), S(501, Bag, 2, 12), S(502, Bag, 3, 3), S(503, Bag, 4, 9), S(504, Bag, 5),
            S(505, Worn, 0),
        };
        var discards = GatherDiscardPolicy.Select(now, before, Ids(500, 501, 502, 504, 505), Ids(504), Ids(502), s => s.Container != Worn);
        Assert.Equal([(500u, 1), (501u, 2)], Slots(discards));
    }

    [Fact]
    public void Gather_KeepsARunItemThatMergedIntoAnOldStack()
    {
        var before = new BagSnapshot([S(500, Bag, 0, 3)]);
        Assert.Empty(RunDiscardPolicy.Select([S(500, Bag, 0, 8)], before, Ids(500), None));
    }

    [Fact]
    public void PreOwnedHqSurvivesWhenTheRunBringsInNq()
    {
        // One HQ piece owned; the run made one NQ copy, the HQ one is the first in slot order.
        var before = new BagSnapshot([S(3, Armoury, 0, hq: true)]);
        var now = new[] { S(3, Armoury, 0, hq: true), S(3, Armoury, 1) };
        Assert.Equal([(3u, 1)], Slots(RunDiscardPolicy.Select(now, before, Ids(3), None)));

        // The player's NQ copy is used up as a material: the HQ one must not count as surplus.
        before = new BagSnapshot([S(3, Armoury, 0, hq: true), S(3, Armoury, 1)]);
        now = [S(3, Armoury, 0, hq: true), S(3, Armoury, 2, hq: false)];
        Assert.Empty(RunDiscardPolicy.Select(now, before, Ids(3), None));
    }

    [Fact]
    public void PreOwnedCollectableSurvives()
    {
        var before = new BagSnapshot([S(7, Bag, 0, collectable: true)]);
        var now = new[] { S(7, Bag, 0, collectable: true), S(7, Bag, 1, 4) };
        Assert.Equal([(7u, 1)], Slots(RunDiscardPolicy.Select(now, before, Ids(7), None)));
    }

    [Fact]
    public void AMovedPreOwnedPieceBlocksTheWholeItem()
    {
        // The melded piece moved from slot 0 to slot 4 (worn, then put back); slot 0 is empty or
        // holds the run's copy: nothing tells which is which, so both stay.
        var before = new BagSnapshot([S(3, Armoury, 0)]);
        Assert.Empty(RunDiscardPolicy.Select([S(3, Armoury, 4), S(3, Armoury, 5)], before, Ids(3), None));
        Assert.Empty(RunDiscardPolicy.Select([S(3, Armoury, 0), S(3, Armoury, 4)], new BagSnapshot([S(3, Worn, 2)]), Ids(3), None));
    }

    [Fact]
    public void ASlotThatHeldTheItemBeforeIsNeverPicked()
    {
        // Slot 0 held 2 NQ, now holds a HQ stack of the same item.
        var before = new BagSnapshot([S(9, Bag, 0, 2)]);
        Assert.Empty(RunDiscardPolicy.Select([S(9, Bag, 0, 2, hq: true)], before, Ids(9), None));
    }

    private static CraftingLogEntry R(uint item, params uint[] ingredients)
        => new() { RecipeId = item, ItemId = item, ClassJobId = 8, Ingredients = ingredients };

    [Fact]
    public void Materials_FollowsSubMaterialsAndStopsOnCycles()
    {
        var all = new[] { R(1, 10, 11), R(10, 20), R(20, 10, 30) }.ToLookup(static r => r.ItemId);
        Assert.Equal(new uint[] { 10, 11, 20, 30 }, CraftingLogDiscardPolicy.Materials([R(1, 10, 11)], all).OrderBy(id => id).ToArray());
    }

    [Fact]
    public void CraftingLog_KeepsOpenRecipesMaterialsAndForeignItems()
    {
        // 1 product done; 2 its leftover; 3 material of an open recipe; 4 sub-material of it;
        // 5 gear set; 6 keep list; 7 withdrawn from a retainer; 8 not of any recipe of the run.
        var done = R(1, 2, 7);
        var open = R(9, 3, 5, 6);
        var sub = R(3, 4);
        var all = new[] { done, open, sub }.ToLookup(static r => r.ItemId);
        var now = new[]
        {
            S(1, Armoury, 0), S(2, Bag, 0, 3), S(3, Bag, 1), S(4, Bag, 2), S(5, Armoury, 1), S(6, Bag, 3), S(7, Bag, 4), S(8, Bag, 5),
        };
        IReadOnlyList<BagStack> Select(IEnumerable<CraftingLogEntry> stillOpen)
            => CraftingLogDiscardPolicy.Select(now, new BagSnapshot([]), [done, open], stillOpen, all, Ids(5), Ids(6), id => id == 7);

        Assert.Equal([(1u, 0), (2u, 0)], Slots(Select([open])));
        // Run over: leftovers of the open recipe go too, the protected ones still stay.
        Assert.Equal([(1u, 0), (2u, 0), (3u, 1), (4u, 2)], Slots(Select([])));
    }

    [Fact]
    public void CraftingLog_KeepsPreRunStockAndWornGear()
    {
        var recipe = R(1, 2);
        var all = new[] { recipe }.ToLookup(static r => r.ItemId);
        var before = new BagSnapshot([S(1, Armoury, 0, hq: true), S(2, Bag, 0, 5)]);
        var now = new[] { S(1, Armoury, 0, hq: true), S(1, Armoury, 1), S(1, Worn, 0), S(2, Bag, 0, 5), S(2, Bag, 1, 2) };
        var discards = CraftingLogDiscardPolicy.Select(now, before, [recipe], [], all, None, None, null, s => s.Container != Worn);
        Assert.Equal([(1u, 1), (2u, 1)], Slots(discards));
    }

    [Fact]
    public void LowCollectables_OnlyNewCopiesGo()
    {
        var old = S(7, Bag, 0, collectable: true);
        // A good pre-owned copy in slot 1 (not low) and a low one in slot 0.
        var before = new BagSnapshot([old, S(7, Bag, 1, collectable: true)]);
        var now = new[] { old, S(7, Bag, 5, collectable: true) };
        Assert.Equal([(7u, 5)], Slots(LowCollectableDiscardPolicy.Select(now, [old], before)));
        // The old low copy moved: nothing goes.
        Assert.Empty(LowCollectableDiscardPolicy.Select([S(7, Bag, 3, collectable: true), S(7, Bag, 5, collectable: true)], [old], before));
        // A slot that held the item at the start is never picked.
        Assert.Empty(LowCollectableDiscardPolicy.Select([S(7, Bag, 1, collectable: true)], [], before));
    }
}
