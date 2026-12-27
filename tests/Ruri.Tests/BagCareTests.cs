using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Inventory;
using Xunit;

namespace Ruri.Tests;

public sealed class BagCareTests
{
    private static BagCareItem Gear(uint id, int ilvl = 50, bool hq = false, int materia = 0, bool set = false, bool worn = false,
        bool unique = false, bool armoire = false, bool crest = false, bool collectable = false, uint job = 8)
        => new()
        {
            ItemId = id, Name = $"装备{id}", Container = 0, Slot = (int)id, Hq = hq, MateriaCount = materia, InGearset = set, Equipped = worn,
            UniqueOrUntradable = unique, ArmoireItem = armoire, Crest = crest, Collectable = collectable, Desynthable = true, DesynthJob = job,
            ItemLevel = ilvl,
        };

    [Fact]
    public void Reduction_OnlyCollectablesThatCanBeReduced_AndMarksKeptOnes()
    {
        var bag = new[]
        {
            new BagCareItem { ItemId = 1, Name = "a", Container = 0, Slot = 0, Collectable = true, Reducible = true },
            new BagCareItem { ItemId = 2, Name = "b", Container = 0, Slot = 1, Collectable = false, Reducible = true },
            new BagCareItem { ItemId = 3, Name = "c", Container = 0, Slot = 2, Collectable = true, Reducible = false },
            new BagCareItem { ItemId = 4, Name = "d", Container = 0, Slot = 3, Collectable = true, Reducible = true },
        };
        var picks = BagCarePolicy.Reduction(bag, new HashSet<uint> { 4 }, new HashSet<uint> { 1, 4 }, new HashSet<BagKey>());
        Assert.Equal(new[] { (1u, (string?)null), (4u, "订单要交") }, picks.Select(p => (p.Item.ItemId, p.Skip)).ToArray());
    }

    [Fact]
    public void Reduction_TakesOnlyTaskGainsOrNamedItems()
    {
        var bag = new[]
        {
            new BagCareItem { ItemId = 1, Name = "原来就有", Container = 0, Slot = 0, Collectable = true, Reducible = true },
            new BagCareItem { ItemId = 2, Name = "新得到", Container = 0, Slot = 1, Collectable = true, Reducible = true },
            new BagCareItem { ItemId = 3, Name = "点名", Container = 0, Slot = 2, Collectable = true, Reducible = true },
        };
        var picks = BagCarePolicy.Reduction(bag, new HashSet<uint>(), new HashSet<uint> { 3 }, new HashSet<BagKey> { new(2, false, true), new(1, false, false) });
        Assert.Equal(new[] { BagCarePolicy.OwnedBefore, null, null }, picks.Select(static p => p.Skip).ToArray());
    }

    [Fact]
    public void Desynthesis_LevelCapNeverTakesWhatWasOwnedBefore()
    {
        var items = new[] { Gear(1, ilvl: 40), Gear(2, ilvl: 40) };
        var picks = BagCarePolicy.Desynthesis(items, new DesynthRules { MaxItemLevel = 50, Gained = new HashSet<BagKey> { new(2, false, false) } }, _ => 90);
        Assert.Equal(BagCarePolicy.OwnedBefore, picks.Single(static p => p.Item.ItemId == 1).Skip);
        Assert.Null(picks.Single(static p => p.Item.ItemId == 2).Skip);
    }

    [Fact]
    public void Desynthesis_DefaultsToNothingWithoutWhitelistOrLevelCap()
    {
        Assert.Empty(BagCarePolicy.Desynthesis([Gear(1)], new DesynthRules(), _ => 100));
    }

    [Fact]
    public void Desynthesis_ProtectsEverythingRisky()
    {
        var items = new[]
        {
            Gear(1), Gear(2, hq: true), Gear(3, materia: 1), Gear(4, set: true), Gear(5, worn: true), Gear(6, unique: true),
            Gear(7, armoire: true), Gear(8, crest: true), Gear(9, collectable: true), Gear(10, job: 0), Gear(11, ilvl: 300), Gear(12),
        };
        var rules = new DesynthRules { Whitelist = items.Select(static i => i.ItemId).ToArray(), KeepItems = [12] };
        var picks = BagCarePolicy.Desynthesis(items, rules, job => job == 8 ? 100 : 0);
        var skip = picks.ToDictionary(static p => p.Item.ItemId, static p => p.Skip);
        Assert.Null(skip[1]);
        Assert.Equal("HQ", skip[2]);
        Assert.Equal("镶了魔晶石", skip[3]);
        Assert.Equal("在套装里", skip[4]);
        Assert.Equal("正穿着", skip[5]);
        Assert.StartsWith("独特", skip[6]);
        Assert.Equal("能放进收藏柜", skip[7]);
        Assert.Equal("有部队徽章", skip[8]);
        Assert.Equal("收藏品", skip[9]);
        Assert.Equal("不知道用哪个职业分解", skip[10]);
        Assert.StartsWith("分解等级 100", skip[11]);
        Assert.Equal("在保留名单里", skip[12]);
        Assert.Equal(1u, picks[0].Item.ItemId);
    }

    [Fact]
    public void Desynthesis_LevelCapTakesNqGearOnly()
    {
        var items = new[] { Gear(1, ilvl: 40), Gear(2, ilvl: 60), Gear(3, ilvl: 30, hq: true) };
        var picks = BagCarePolicy.Desynthesis(items, new DesynthRules { MaxItemLevel = 50, AllowHq = true }, _ => 90);
        Assert.Equal(new uint[] { 1 }, picks.Select(p => p.Item.ItemId).ToArray());
        Assert.Equal(BagCarePolicy.OwnedBefore, picks[0].Skip);
        // No level gap limit and a job that cannot desynthesize yet.
        var gapless = BagCarePolicy.Desynthesis([Gear(1, ilvl: 500)], new DesynthRules { Whitelist = [1], MaxLevelGap = -1 }, _ => 1);
        Assert.Null(Assert.Single(gapless).Skip);
        Assert.Equal("这个职业还不能分解", BagCarePolicy.Desynthesis([Gear(1)], new DesynthRules { Whitelist = [1] }, _ => 0)[0].Skip);
    }
}
