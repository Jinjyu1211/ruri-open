using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Dailies;
using Ruri.Core.Models;
using Ruri.Planning;
using Xunit;

namespace Ruri.Tests;

public sealed class CraftBatchingTests
{
    private static readonly Dictionary<uint, uint[]> Recipes = new()
    {
        // 100 = 200 (made of 300 + 301 + crystal) + 302 + crystal
        [100] = [200, 302, 5],
        [200] = [300, 301, 6],
    };

    private static HashSet<uint> Materials(uint item, params uint[] inBag)
        => CraftBatching.NewMaterials(Recipes.GetValueOrDefault(item) ?? [], id => Recipes.GetValueOrDefault(id), inBag.ToHashSet());

    [Fact]
    public void NewMaterials_CountsTheMaterialsOfACraftableOneAndSkipsCrystalsAndOwnedStacks()
    {
        Assert.Equal(new uint[] { 300, 301, 302 }, Materials(100).Order().ToArray());
        Assert.Equal(new uint[] { 302 }, Materials(100, 200).ToArray());
        // Everything for the intermediate is there: the intermediate itself still takes a slot.
        Assert.Equal(new uint[] { 200, 302 }, Materials(100, 300, 301).Order().ToArray());
        Assert.Empty(Materials(100, 200, 302));
    }

    [Fact]
    public void ProductSlots_GearAndCollectablesDoNotStack()
    {
        var need = new CraftNeed(1, 1, 8, 3, false, false);
        Assert.Equal(1, CraftBatching.ProductSlots(need));
        Assert.Equal(3, CraftBatching.ProductSlots(need with { Stacks = false }));
        Assert.Equal(3, CraftBatching.ProductSlots(need with { Collectable = true }));
    }

    [Fact]
    public void NextBatch_FillsTheBagAndSharesMaterials()
    {
        var needs = Enumerable.Range(0, 8).Select(i => new CraftNeed((uint)(1000 + i), (uint)i, (uint)(8 + i), 1, true, false)).ToArray();
        HashSet<uint> Own(CraftNeed n) => [n.ItemId * 10, n.ItemId * 10 + 1];
        // 3 slots each (2 materials + product), 3 stay free: 14 slots hold 3 needs.
        Assert.Equal(3, CraftBatching.NextBatch(needs, Own, 14).Count);
        // Shared materials count once: 2 + 8 products + 3 reserved = 13.
        Assert.Equal(8, CraftBatching.NextBatch(needs, _ => new HashSet<uint> { 1, 2 }, 13).Count);
        Assert.Equal(7, CraftBatching.NextBatch(needs, _ => new HashSet<uint> { 1, 2 }, 12).Count);
        // Always one, never more than the limit.
        Assert.Single(CraftBatching.NextBatch(needs, Own, 0));
        Assert.Equal(2, CraftBatching.NextBatch(needs, Own, 140, maxItems: 2).Count);
        Assert.Empty(CraftBatching.NextBatch([], Own, 140));
    }

    [Fact]
    public void NextBatch_SkipsWhatDoesNotFitButKeepsTheRest()
    {
        var small = new CraftNeed(1, 1, 8, 1, false, false);
        var big = new CraftNeed(2, 2, 9, 30, false, true);
        var last = new CraftNeed(3, 3, 10, 1, false, false);
        Assert.Equal(new[] { small, last }, CraftBatching.NextBatch([small, big, last], _ => new HashSet<uint>(), 8));
    }

    [Fact]
    public void CollectableRoom_LeavesSlotsForTheMaterials()
    {
        Assert.Equal(3, CraftBatching.CollectableRoom(8, 4));
        Assert.Equal(0, CraftBatching.CollectableRoom(2, 4));
    }

    [Fact]
    public void IsPurchaseTrouble_SeparatesBuyingFromCrafting()
    {
        Assert.True(CraftBatching.IsPurchaseTrouble("结果不确定：跨服购买状态无法确认"));
        Assert.True(CraftBatching.IsPurchaseTrouble("被拒绝：市场服务器拒绝了查询"));
        Assert.False(CraftBatching.IsPurchaseTrouble("被拒绝：制作前检查未通过（材料未消耗）：品质不够"));
        Assert.False(CraftBatching.IsPurchaseTrouble(null));
    }

    /// <summary>The combined order as the hub writes it: one array, several jobs, the proven material qualities kept.</summary>
    [Fact]
    public void CombinedOrder_ImportsWithJobsAndMaterialQualities()
    {
        const string json = """
            [
              {"Name":"指环","ItemId":43347,"Quantity":1,"HQ":true,"Collectable":false,"QuickSynth":false,"SkipIfEnough":false,
               "AmountMode":"Absolute","RecipeId":6202,"ClassJobId":10,"SourceIntent":"Craft","MaterialQualities":{"44001":false}},
              {"Name":"酿柿子椒","ItemId":43973,"Quantity":3,"HQ":true,"Collectable":false,"QuickSynth":false,"SkipIfEnough":false,
               "AmountMode":"Absolute","RecipeId":5617,"ClassJobId":15,"SourceIntent":"Craft","MaterialSources":{"43984":3}}
            ]
            """;
        var result = new OrderImporter(AmountMode.Absolute).ImportFromJson(json);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(new uint?[] { 10, 15 }, result.Orders.Select(o => o.PreferredClassJobId).ToArray());
        Assert.False(result.Orders[0].MaterialQualityOverrides[44001]);
        Assert.Single(result.Orders[1].MaterialSourceOverrides);
    }
}

public sealed class LevePricingTests
{
    private static readonly LeveNpc Npc = new(1, "a", 132, default);

    private static LeveInfo Leve(uint id, uint job, uint gil, uint item) => new()
    {
        LeveId = id, Name = $"l{id}", JobId = job, Level = 98, Kind = LeveKind.Craft, ExpReward = 1, GilReward = gil, ItemId = item, ItemCount = 1,
        Issuer = Npc, Client = Npc,
    };

    [Fact]
    public void ItemCost_IsTheMaterialsAndOnlyThenTheItemItself()
    {
        Assert.Equal(350, LevePlanner.ItemCost(9000, [(100, 3), (200, 2)], 2));
        Assert.Equal(9000, LevePlanner.ItemCost(9000, [(100, 3), (null, 2)], 1));
        Assert.Null(LevePlanner.ItemCost(null, [(null, 2)], 1));
        Assert.Null(LevePlanner.ItemCost(null, [], 1));
    }

    [Fact]
    public void Plan_SkipsLevesThatPayLessThanTheirItemCosts()
    {
        var levels = new Dictionary<uint, int> { [8] = 100, [9] = 98 };
        var leves = new[] { Leve(1, 8, 2000, 11), Leve(2, 8, 900, 12), Leve(3, 9, 500, 13), Leve(4, 8, 800, 14) };
        var request = new LevePlanRequest { Jobs = new uint[] { 8, 9 }, Hq = true };
        // Only the job at the cap is done for gil, the best-paying first.
        Assert.Equal(new uint[] { 1, 2 }, LevePlanner.WorthPricing(leves, levels, request, 2).Select(l => l.LeveId).ToArray());

        var cost = new Dictionary<uint, double> { [11] = 5000, [12] = 100 };
        double? Cost(LeveInfo l) => l.JobId == 9 ? 0 : cost.TryGetValue(l.ItemId, out var c) ? c : null;
        var picks = LevePlanner.Plan(leves, levels, 100, 0, new HashSet<uint>(), request, Cost);
        Assert.Equal(new uint[] { 3, 2 }, picks.Select(p => p.Leve.LeveId).ToArray());
    }
}
