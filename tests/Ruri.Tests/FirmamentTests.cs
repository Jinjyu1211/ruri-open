using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Firmament;
using Ruri.Gathering.Data;
using Xunit;

namespace Ruri.Tests;

public sealed class FirmamentTests
{
    private static FirmamentSupplyEntry Entry(uint item, int level, int max, bool special, int scrips, int exp)
        => new(8, item, $"交纳品{item}", 34400 + item % 100, level, max, special, [100, 200, 300],
            [new FirmamentReward(scrips / 2, exp / 2, 0), new FirmamentReward(scrips - 1, exp - 1, 0), new FirmamentReward(scrips, exp, 0)], 0);

    private static readonly FirmamentSupplyEntry[] Crp =
    [
        Entry(31913, 20, 39, false, 5, 67771),
        Entry(31921, 40, 59, false, 9, 359521),
        Entry(31929, 60, 69, false, 15, 464875),
        Entry(31937, 70, 79, false, 22, 755426),
        Entry(31945, 80, 255, false, 63, 1000),
        Entry(31953, 80, 255, true, 80, 1000),
    ];

    [Fact]
    public void EntryFor_PicksTheBandAndSpecialOnRequest()
    {
        Assert.Equal(31929u, FirmamentPlanner.EntryFor(Crp, 8, 65, special: false)!.ItemId);
        Assert.Equal(31937u, FirmamentPlanner.EntryFor(Crp, 8, 79, special: true)!.ItemId);
        Assert.Equal(31945u, FirmamentPlanner.EntryFor(Crp, 8, 100, special: false)!.ItemId);
        Assert.Equal(31953u, FirmamentPlanner.EntryFor(Crp, 8, 100, special: true)!.ItemId);
        Assert.Null(FirmamentPlanner.EntryFor(Crp, 8, 19, special: false));
        Assert.Null(FirmamentPlanner.EntryFor(Crp, 9, 50, special: false));
    }

    [Fact]
    public void Plan_CapsByScripsAndBag()
    {
        var ladder = Crp[3];
        Assert.Equal(3, FirmamentPlanner.SuppliesForExp(ladder, 2_000_000));
        Assert.Equal(0, FirmamentPlanner.SuppliesForExp(ladder, 0));

        var plan = FirmamentPlanner.Plan(ladder, 10, 0, scrips: 0, freeSlots: 40)!;
        Assert.Equal(10, plan.Quantity);
        // 9900 scrips: only 4 more of 22 fit under 10000.
        Assert.Equal(4, FirmamentPlanner.Plan(ladder, 10, 0, 9900, 40)!.Quantity);
        // 8 free slots: 5 (three stay free).
        Assert.Equal(5, FirmamentPlanner.Plan(ladder, 10, 0, 0, 8)!.Quantity);
        Assert.Equal(0, FirmamentPlanner.Plan(ladder, 0, 0, 0, 40)!.Quantity);
        Assert.Null(FirmamentPlanner.Plan(null, 1, 0, 0, 40));
    }

    [Fact]
    public void Plan_KeepsSlotsForTheMaterialsAndCountsHeldCopies()
    {
        // 2026-11-23: 8 free slots, 4 new materials, 5 planned: the bag was full before the fifth.
        Assert.Equal(3, FirmamentPlanner.Plan(Crp[4], 8, 0, 0, 8, newMaterials: 4)!.Quantity);
        // Copies made together with other jobs hold their slots already.
        Assert.Equal(5, FirmamentPlanner.Plan(Crp[4], 5, 0, 0, 2, newMaterials: 0, held: 5)!.Quantity);
        Assert.Equal(0, FirmamentPlanner.Plan(Crp[4], 5, 0, 0, 2, newMaterials: 4)!.Quantity);
    }

    [Fact]
    public void Inspections_UseBatchesOfTheRequiredAmount()
    {
        var table = new[]
        {
            new FirmamentInspection(32030, "最高级金矿", 31986, "最高级金矿（检）", 5, 3, 13),
            new FirmamentInspection(32882, "嘎牙子", 32908, "嘎牙子（检）", 1, 2, 0),
            new FirmamentInspection(32031, "最高级岩盐", 31987, "最高级岩盐（检）", 5, 3, 13),
        };
        var bag = new Dictionary<uint, int> { [32030] = 23, [32882] = 2, [32031] = 4 };
        var todo = FirmamentPlanner.Inspections(table, id => bag.GetValueOrDefault(id));
        Assert.Equal(new[] { (32030u, 4), (32882u, 2) }, todo.Select(t => (t.Inspection.RawItemId, t.Times)).ToArray());
        Assert.Equal(50, FirmamentPlanner.RawNeeded(table[0], 10));
    }

    [Fact]
    public void DiademChains_DecodeRoutesAndFollowTheIndex()
    {
        Assert.True(DiademChains.TryDecode(33644, out var route, out var chain, out var index));
        Assert.Equal((0, 0, 0), (route, chain, index));
        Assert.True(DiademChains.TryDecode(33644 + 48 + 8 * 2 + 5, out route, out chain, out index));
        Assert.Equal((1, 2, 5), (route, chain, index));
        Assert.True(DiademChains.TryDecode(DiademChains.LastPoint, out route, out chain, out index));
        Assert.Equal((3, 5, 7), (route, chain, index));
        Assert.False(DiademChains.TryDecode(33643, out _, out _, out _));
        Assert.False(DiademChains.TryDecode(33836, out _, out _, out _));

        var expected = new Dictionary<int, int>();
        // Unknown route: every point may be up.
        Assert.True(DiademChains.MayBeVisible(expected, 33644 + 3));
        // Gathered index 7 of route 0 chain 4 → route 0 shows index 0 next, in every chain.
        DiademChains.Record(expected, 33644 + 8 * 4 + 7);
        Assert.True(DiademChains.MayBeVisible(expected, 33644 + 8 * 1));
        Assert.False(DiademChains.MayBeVisible(expected, 33644 + 8 * 1 + 1));
        // Other routes and other nodes are not affected.
        Assert.True(DiademChains.MayBeVisible(expected, 33644 + 48 + 3));
        Assert.True(DiademChains.MayBeVisible(expected, 30000));
        // Seeing a node up fixes the index.
        DiademChains.Observe(expected, 33644 + 8 * 2 + 3);
        Assert.True(DiademChains.MayBeVisible(expected, 33644 + 3));
    }
}
