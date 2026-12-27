using System.Linq;
using Ruri.Core.Dailies;
using Ruri.Core.Firmament;
using Ruri.Core.Progression;
using Xunit;

namespace Ruri.Tests;

public sealed class HandInGuardTests
{
    [Fact]
    public void Firmament_LevelRun_HandsInOnlyItsOwnCopies()
    {
        // 6 owned before, 4 wanted: all 4 are made and only 4 go.
        Assert.Equal(4, FirmamentHandIn.ToCraft(4, ready: 6, mine: 0, countRun: false));
        var mine = FirmamentHandIn.MineAfterCraft(0, 6, 10);
        Assert.Equal(4, mine);
        Assert.Equal(4, FirmamentHandIn.Limit(4, 10, mine, countRun: false));
        // The craft broke after 1; nothing made at all.
        Assert.Equal(1, FirmamentHandIn.Limit(4, 7, FirmamentHandIn.MineAfterCraft(0, 6, 7), countRun: false));
        Assert.Equal(0, FirmamentHandIn.Limit(4, 6, FirmamentHandIn.MineAfterCraft(0, 6, 6), countRun: false));
        // Copies made but not handed in last round are not made again.
        Assert.Equal(1, FirmamentHandIn.ToCraft(4, ready: 9, mine: 3, countRun: false));
    }

    [Fact]
    public void Firmament_CountRun_UsesExistingCopiesUpToTheCount()
    {
        Assert.Equal(6, FirmamentHandIn.ToCraft(10, ready: 4, mine: 0, countRun: true));
        Assert.Equal(10, FirmamentHandIn.Limit(10, 10, 6, countRun: true));
        Assert.Equal(0, FirmamentHandIn.ToCraft(10, ready: 20, mine: 0, countRun: true));
        Assert.Equal(10, FirmamentHandIn.Limit(10, 20, 0, countRun: true));
        // A craft that stopped early: what is there.
        Assert.Equal(5, FirmamentHandIn.Limit(10, 5, 1, countRun: true));
        Assert.Equal(0, FirmamentHandIn.MineAfterCraft(0, 5, 3));
        Assert.Equal(2, FirmamentHandIn.MineAfterCraft(3, 5, 2));
    }

    [Fact]
    public void Firmament_LowestThreshold_IgnoresZeros()
    {
        FirmamentSupplyEntry Entry(params int[] thresholds) => new(8, 1, "x", 1, 20, 39, false, thresholds, [], 0);
        Assert.Equal(100, FirmamentHandIn.LowestThreshold(Entry(0, 300, 100)));
        Assert.Equal(1, FirmamentHandIn.LowestThreshold(Entry()));
    }

    [Fact]
    public void Firmament_Gained_ListsItemsOwnedMoreThanBefore()
    {
        BagStack S(uint id, int count, int slot = 0, bool hq = false) => new(id, 0, slot, count, hq, false);
        Assert.Equal(new uint[] { 2, 3 }, FirmamentHandIn.Gained(
            [S(1, 5), S(2, 5), S(4, 2)],
            [S(1, 3), S(1, 2, 1, hq: true), S(2, 6), S(3, 1), S(4, 1)]).Order());
    }

    [Fact]
    public void Gc_FindRow_MatchesContainerSlotAndItem()
    {
        GcWindowRow[] rows = [new(3500, 4, 46649), new(3500, 5, 44731), new(0, 5, 44731), new(0, 0, 0), new(0, 0, 0)];
        Assert.Equal(1, GcDelivery.FindRow(rows, 3500, 5, 44731));
        Assert.Equal(2, GcDelivery.FindRow(rows, 0, 5, 1_044_731));
        Assert.Equal(-1, GcDelivery.FindRow(rows, 3500, 4, 44731));
        Assert.Equal(-1, GcDelivery.FindRow(rows, 0, 0, 0));
        // Two rows that claim the same slot: not trusted.
        Assert.Equal(-1, GcDelivery.FindRow([new(0, 5, 7), new(0, 5, 7)], 0, 5, 7));
    }

    [Fact]
    public void Gc_SendProblem_ChecksItemQualityAndMateria()
    {
        Assert.Null(GcDelivery.SendProblem(7, 7, false, 0, false, false));
        Assert.Equal("格子里的东西变了", GcDelivery.SendProblem(7, 8, false, 0, true, true));
        Assert.Equal("格子里的东西变了", GcDelivery.SendProblem(7, 0, false, 0, true, true));
        Assert.Equal("是优质品", GcDelivery.SendProblem(7, 7, true, 0, false, true));
        Assert.Equal("镶了魔晶石", GcDelivery.SendProblem(7, 7, false, 1, true, false));
        Assert.Null(GcDelivery.SendProblem(7, 7, true, 2, true, true));
    }

    [Fact]
    public void Gc_RefuseWords_CoverHqAndMateriaUnlessExpected()
    {
        bool Refused(string text, bool hq, bool materia)
            => GcDelivery.RefuseWords(hq, materia).Any(w => text.Contains(w, System.StringComparison.Ordinal));
        Assert.True(Refused("确定要交易优质道具吗？", false, false));
        Assert.True(Refused("确定要交出 HQ 物品吗？", false, false));
        Assert.True(Refused("确定要交出木棍吗？", false, true));
        Assert.True(Refused("这件装备镶嵌有魔晶石，确定要交纳吗？", false, false));
        Assert.True(Refused("军票将超过上限", true, true));
        Assert.False(Refused("确定要交易优质道具吗？", true, false));
        Assert.True(Refused("镶有魔晶石的优质道具", true, false));
        Assert.False(Refused("确定要交纳吗？", false, false));
        Assert.True(GcDelivery.HqMadeByRun(true, 0));
        Assert.False(GcDelivery.HqMadeByRun(true, 1));
        Assert.False(GcDelivery.HqMadeByRun(false, 0));
    }
}
