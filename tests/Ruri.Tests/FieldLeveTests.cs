using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Ruri.Core.Dailies;
using Xunit;

namespace Ruri.Tests;

/// <summary>Field leves: journal states, nodes, search, slots. Texts are the CN client's (2026-11).</summary>
public sealed class FieldLeveRuleTests
{
    private static readonly DateTime Now = new(2026, 11, 24, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(1, LeveProgress.Open)]
    [InlineData(3, LeveProgress.Failed)]
    [InlineData(255, LeveProgress.Completed)]
    [InlineData(0, LeveProgress.Unknown)]
    [InlineData(7, LeveProgress.Unknown)]
    public void Progress_FollowsTheSequence(int sequence, LeveProgress expected)
    {
        Assert.Equal(expected, FieldLeves.ProgressOf([(10, 1), (20, sequence)], 20));
        Assert.Equal(LeveProgress.Gone, FieldLeves.ProgressOf([(10, sequence)], 20));
    }

    [Fact]
    public void NextNode_LeavesANodeAloneOnlyForAWhile()
    {
        var visible = new[] { (1u, new Vector3(10, 0, 0)), (2u, new Vector3(3, 0, 0)), (3u, new Vector3(50, 0, 0)) };
        Assert.Equal(2u, FieldLeves.NextNode(visible, [], Vector3.Zero, Now)!.Value.NodeId);

        // Just gathered: the next one. Back after a moment (45 items from four nodes): gathered again.
        var rest = new[] { (new Vector3(3.5f, 0, 0), Now.AddSeconds(6)) };
        Assert.Equal(1u, FieldLeves.NextNode(visible, rest, Vector3.Zero, Now)!.Value.NodeId);
        Assert.Equal(2u, FieldLeves.NextNode(visible, rest, Vector3.Zero, Now.AddSeconds(7))!.Value.NodeId);

        Assert.Null(FieldLeves.NextNode(visible, visible.Select(v => (v.Item2, Now.AddSeconds(1))), Vector3.Zero, Now));
        Assert.Null(FieldLeves.NextNode([], [], Vector3.Zero, Now));
    }

    [Fact]
    public void Search_MarkedPlacesComeFirstThenTheRings()
    {
        var start = new Vector3(100, 5, 100);
        var markers = new[] { new Vector3(400, 0, 100), new Vector3(150, 0, 100) };
        Assert.Equal(markers[1], FieldLeves.NextSearchPoint(markers, start, [], start));
        Assert.Equal(markers[0], FieldLeves.NextSearchPoint(markers, start, [new Vector3(160, 99, 100)], start));
        var rings = LevePlanner.ExplorePoints(start);
        var looked = markers.ToList();
        Assert.Equal(rings[0], FieldLeves.NextSearchPoint(markers, start, looked, start));
        looked.AddRange(rings);
        Assert.Null(FieldLeves.NextSearchPoint(markers, start, looked, start));
        Assert.Equal(rings[0], FieldLeves.NextSearchPoint([], start, [], start));
    }

    [Fact]
    public void Slot_TakesTheLeveItemElseTheSurest()
    {
        LeveGatherSlot[] slots = [new(0, 100), new(2003531, 75), new(2003532, 100), new(2003533, 10)];
        Assert.Equal(3, FieldLeves.PickSlot(slots, 2003533));
        Assert.Equal(2, FieldLeves.PickSlot(slots, 0));
        Assert.Equal(2, FieldLeves.PickSlot(slots, 999));
        Assert.Equal(-1, FieldLeves.PickSlot([new(0, 100), new(0, -1)], 2003533));
        Assert.Equal(0, FieldLeves.PickSlot([new(5, -1)], 0));
    }

    [Fact]
    public void Aetheryte_NearestByTheMap()
    {
        // 1188: marker coordinates of a 1.0 map are centred on 1024.
        Assert.Equal(541f, AetheryteChoice.MarkerToWorld(1565, 100, 0));
        Assert.Equal(-12f, AetheryteChoice.MarkerToWorld(1024, 200, 12));
        (uint, Vector2?)[] list = [(202, new Vector2(-170, -479)), (203, new Vector2(541, 204)), (204, null)];
        Assert.Equal(203u, AetheryteChoice.Nearest(list, new Vector3(583, 152, 180)));
        Assert.Equal(202u, AetheryteChoice.Nearest(list, new Vector3(-600, 70, -465)));
        Assert.Equal(204u, AetheryteChoice.Nearest([(204, null), (9, null)], Vector3.Zero));
        Assert.Equal(0u, AetheryteChoice.Nearest([], Vector3.Zero));
    }
}

/// <summary>Confirmations, menus and journal buttons: only known ones are answered.</summary>
public sealed class LeveTextTests
{
    private const string OffLevel = "以非推荐等级完成任务，理符的经验值报酬会减少。\n仍然要领取吗？";
    private const string StartAway = "返回点没有设在夏劳尼荒野。\n任务中返回会导致任务失败。\n要开始理符任务吗？";
    private const string Retry = "要重新挑战理符任务吗？\n消耗1次受理限额即可再次挑战。";
    private const string Abort = "中止会导致当前执行的任务失败。\n要中止当前任务吗？";
    private const string Back = "要回到图莱尤拉的理符发行人身边吗？";
    private const string Camp = "要回到目标地点附近的集落吗？";
    private const string Hq = "确定要交易优质道具吗？";
    private const string Set = "确定要递交套装列表中保存的装备吗？";
    private const string EndEarly = "确定要结束任务，取消继续交货吗？";

    [Fact]
    public void Prompts_EachStageConfirmsOnlyItsOwn()
    {
        Assert.True(LevePrompts.IsYes(LeveStage.Accept, OffLevel));
        Assert.True(LevePrompts.IsYes(LeveStage.Start, StartAway));
        Assert.True(LevePrompts.IsYes(LeveStage.Return, Back));
        Assert.True(LevePrompts.IsYes(LeveStage.HandInHq, Hq));
        Assert.True(LevePrompts.IsYes(LeveStage.AcceptLarge, "确定要消耗10次受理限额来接受吗？"));

        Assert.False(LevePrompts.IsYes(LeveStage.Accept, "确定要消耗10次受理限额来接受吗？"));
        Assert.False(LevePrompts.IsYes(LeveStage.HandIn, Hq));
        Assert.False(LevePrompts.IsYes(LeveStage.Return, Camp));
        Assert.False(LevePrompts.IsYes(LeveStage.Start, OffLevel));
        Assert.False(LevePrompts.IsYes(LeveStage.Accept, StartAway));
    }

    [Theory]
    [InlineData(Retry)]
    [InlineData(Abort)]
    [InlineData(Set)]
    [InlineData(EndEarly)]
    [InlineData("确定要放弃某个理符吗？")]
    [InlineData("确定要传送吗？")]
    [InlineData("确定要领取吗？\n有道具会超过持有上限，无法全部获得。")]
    [InlineData("")]
    [InlineData(null)]
    public void Prompts_TheseNeverGetAYes(string? text)
    {
        foreach (var stage in Enum.GetValues<LeveStage>().Where(static s => s != LeveStage.Abandon))
            Assert.False(LevePrompts.IsYes(stage, text));
    }

    [Fact]
    public void Abandon_OnlyTheQuestionAboutThatLeve()
    {
        Assert.True(LevePrompts.IsAbandonOf("确定要放弃\n指定采集：燃石就拜托你了吗？", "指定采集：燃石就拜托你了"));
        Assert.False(LevePrompts.IsAbandonOf("确定要放弃指定采集：别的理符吗？", "指定采集：燃石就拜托你了"));
        Assert.False(LevePrompts.IsAbandonOf("要开始指定采集：燃石就拜托你了吗？", "指定采集：燃石就拜托你了"));
        Assert.False(LevePrompts.IsAbandonOf("确定要放弃吗？", string.Empty));
    }

    [Fact]
    public void IssuerMenu_OrdinaryAndLargeRowsAreNotMixedUp()
    {
        string[] menu = ["大规模 采集任务（所需受理限额:10个）", "大规模 制作任务（所需受理限额:10个）", "佣兵任务", "采集任务", "制作任务", "领取报酬", "取消"];
        Assert.Equal(3, LeveMenus.IssuerRow(menu, crafting: false, large: false));
        Assert.Equal(4, LeveMenus.IssuerRow(menu, crafting: true, large: false));
        Assert.Equal(0, LeveMenus.IssuerRow(menu, crafting: false, large: true));
        Assert.Equal(1, LeveMenus.IssuerRow(menu, crafting: true, large: true));
        Assert.Equal(-1, LeveMenus.IssuerRow(["大规模 制作任务（所需受理限额:10个）", "取消"], crafting: true, large: false));
        Assert.Equal(5, LeveMenus.Row(menu, LeveMenus.Reward));
        Assert.Equal(-1, LeveMenus.Row(["佣兵任务", "取消"], LeveMenus.Reward));
    }

    [Fact]
    public void ReceiverMenu_GoesOnOrDecidesLaterButNeverEndsTheLeve()
    {
        string[] menu = ["继续交货", "结束任务", "稍后决定"];
        Assert.Equal(0, LeveMenus.ContinueRow(menu, enoughForNext: true));
        Assert.Equal(2, LeveMenus.ContinueRow(menu, enoughForNext: false));
        Assert.Equal(-1, LeveMenus.ContinueRow(["某个理符", "取消"], enoughForNext: true));
    }

    [Fact]
    public void JournalButtons_OnlyWhenTheyShowThisLeveAndSayIt()
    {
        var detail = new LeveDetail(1797, 2, "指定采集：燃石就拜托你了", "开始", true, "放弃", true);
        Assert.True(detail.CanStart(1797, "指定采集：燃石就拜托你了"));
        Assert.True(detail.CanGiveUp(1797, "指定采集：燃石就拜托你了"));
        Assert.False(detail.CanStart(1797, "另一个理符"));
        Assert.False((detail with { StartLabel = "重新挑战" }).CanStart(1797, "指定采集：燃石就拜托你了"));
        Assert.False((detail with { StartLabel = "中止" }).CanStart(1797, "指定采集：燃石就拜托你了"));
        Assert.False((detail with { StartEnabled = false }).CanStart(1797, "指定采集：燃石就拜托你了"));
        Assert.False((detail with { GiveUpLabel = "中止" }).CanGiveUp(1797, "指定采集：燃石就拜托你了"));

        // No title readable: the journal's selection decides.
        var untitled = detail with { Title = string.Empty };
        Assert.True(untitled.CanStart(1797, "指定采集：燃石就拜托你了"));
        Assert.False(untitled.CanStart(1796, "指定采集：燃石就拜托你了"));
        Assert.False((untitled with { SelectedType = 1 }).CanStart(1797, "指定采集：燃石就拜托你了"));
    }

    [Fact]
    public void Ledger_OnlyLevesRuriAcceptedOnThisCharacterAndStillInTheJournal()
    {
        var ledger = new LeveLedger(["某人@宇宙和音|1797", "坏行", "别人@红玉海|5", "|7"]);
        Assert.True(ledger.Contains("某人@宇宙和音", 1797));
        Assert.False(ledger.Contains("别人@红玉海", 1797));
        Assert.False(ledger.Contains(null, 1797));
        Assert.True(ledger.Add("某人@宇宙和音", 1796));
        Assert.False(ledger.Add("某人@宇宙和音", 1796));
        Assert.False(ledger.Add(string.Empty, 1));
        Assert.True(ledger.Keep("某人@宇宙和音", [1796]));
        Assert.Equal(["别人@红玉海|5", "某人@宇宙和音|1796"], ledger.Lines);
        Assert.False(ledger.Keep(null, []));
        Assert.Equal(2, new LeveLedger(ledger.Lines).Lines.Count);
    }

    [Fact]
    public void Command_OptionsGoOnTopOfTheSettings()
    {
        var settings = new LevePlanRequest { Jobs = [8, 18], MaxSpend = 3000 };
        LevePlanRequest Apply(string command) => LeveCommand.Apply(settings, command.Split(' '));
        Assert.Equal(settings, Apply("leve"));
        Assert.Equal(3, Apply("leve run 3").MaxAccepted);
        Assert.Equal(0, LeveCommand.Limit("leve run free".Split(' ')));
        Assert.Equal(0, Apply("leve run 2 free").MaxSpend);
        Assert.Equal(500, Apply("leve spend=500").MaxSpend);
        Assert.Equal(90, Apply("leve reserve=90").ReserveAllowances);
        Assert.True(Apply("leve large").AllowLarge);
        var miner = Apply("leve run 1 jobs=16");
        Assert.Equal(new uint[] { 16 }, miner.Jobs);
        Assert.True(miner.IncludeField);
        Assert.False(Apply("leve jobs=18").IncludeField);
        Assert.Equal(settings.Jobs, Apply("leve jobs=1,x").Jobs);
    }
}

/// <summary>What a leve costs, and that plans keep to the limit.</summary>
public sealed class LeveSpendingTests
{
    private static readonly LeveNpc Issuer = LevePlanner.Issuers.First(i => i.NpcId == 1048390);
    private static readonly Dictionary<uint, int> Maxed = new() { [8] = 100, [16] = 100, [18] = 100 };

    private static LeveInfo L(uint id, uint job = 8, uint gil = 5000, int repeats = 0, int count = 1, int cost = 1)
        => new()
        {
            LeveId = id, Name = $"理符{id}", JobId = job, Level = 98, GilReward = gil, ExpReward = 1000,
            Kind = job switch { 16 => LeveKind.FieldGather, 18 => LeveKind.Fish, _ => LeveKind.Craft },
            ItemId = job == 16 ? 0 : 100 + id, ItemCount = count, Repeats = repeats, AllowanceCost = cost, Issuer = Issuer, Client = Issuer,
            Rule = FieldLeveRule.Search, NodeIds = [1], Start = new LeveNpc(0, "荒野", 1190, default),
        };

    private static Dictionary<uint, LeveRecipe> Recipes(params (uint Leve, int Yield, (uint, int)[] Materials)[] list)
        => list.ToDictionary(static r => 100 + r.Leve, static r => new LeveRecipe(r.Yield, r.Materials));

    [Fact]
    public void Estimate_CountsOnlyWhatTheBagLacks()
    {
        var spending = new LeveSpending(Recipes((1, 3, [(50, 2), (51, 1)])), new Dictionary<uint, int> { [50] = 10, [51] = 400 },
            new Dictionary<uint, int> { [50] = 3, [101] = 1 });
        // 3 × 3 = 9 wanted, 1 owned: 3 crafts of 3 → 6 of 50 (3 owned) and 3 of 51.
        var spend = spending.Estimate(L(1, repeats: 2, count: 3));
        Assert.True(spend.Known);
        Assert.Equal((3 * 10) + (3 * 400), spend.Gil);
        Assert.Equal([new LeveMaterialNeed(50, 3, 10), new LeveMaterialNeed(51, 3, 400)], spend.Missing);
    }

    [Fact]
    public void Take_UsesTheBagUpForTheNextLeve()
    {
        var spending = new LeveSpending(Recipes((1, 1, [(50, 5)]), (2, 1, [(50, 5)])), new Dictionary<uint, int> { [50] = 10 },
            new Dictionary<uint, int> { [50] = 6 });
        Assert.Equal(0, spending.Estimate(L(2)).Gil);
        Assert.Equal(0, spending.Take(L(1)).Gil);
        Assert.Equal(40, spending.Estimate(L(2)).Gil);
    }

    [Fact]
    public void UnknownPricesAndRecipesAreNotKnown()
    {
        var spending = new LeveSpending(Recipes((1, 1, [(50, 1)])), new Dictionary<uint, int>(), new Dictionary<uint, int>());
        Assert.False(spending.Estimate(L(1)).Known);
        Assert.False(spending.Estimate(L(2)).Known);
        Assert.Equal(LeveSpend.Free, spending.Estimate(L(3, job: 18)));
        Assert.Equal(LeveSpend.Free, spending.Estimate(L(4, job: 16)));
    }

    [Fact]
    public void Plan_KeepsToTheLimitAndFreeOnlyTakesWhatCostsNothing()
    {
        var leves = new[] { L(1), L(2), L(3), L(4, job: 18, gil: 2660), L(5, job: 16, gil: 2440) };
        var recipes = Recipes((1, 1, [(50, 1)]), (2, 1, [(51, 1)]), (3, 1, [(52, 1)]));
        var prices = new Dictionary<uint, int> { [50] = 2000, [51] = 9000 };
        var request = new LevePlanRequest { Jobs = [8, 16, 18], IncludeField = true, Hq = true };
        uint[] Plan(LevePlanRequest r, Dictionary<uint, int>? bag = null)
            => LevePlanner.Plan(leves, Maxed, 100, 0, new HashSet<uint>(), r, null, new LeveSpending(recipes, prices, bag ?? []))
                .Select(static p => p.Leve.LeveId).ToArray();

        Assert.Equal([1, 2, 3, 4, 5], Plan(request));
        Assert.Equal([1, 4, 5], Plan(request with { MaxSpend = 3000 }));
        Assert.Equal([4, 5], Plan(request with { MaxSpend = 0 }));
        Assert.Equal([3, 4, 5], Plan(request with { MaxSpend = 0 }, new Dictionary<uint, int> { [52] = 1 }));

        // No spending looked at (no data): with a limit nothing that has to be made.
        Assert.Equal([4, 5], LevePlanner.Plan(leves, Maxed, 100, 0, new HashSet<uint>(), request with { MaxSpend = 3000 })
            .Select(static p => p.Leve.LeveId).ToArray());
    }

    [Fact]
    public void Plan_LevelingMayCostAnUnknownSumButNotWhenFree()
    {
        var leves = new[] { L(1) };
        var levels = new Dictionary<uint, int> { [8] = 98 };
        var request = new LevePlanRequest { Jobs = [8] };
        LeveSpending Spending() => new(Recipes((1, 1, [(50, 1)])), new Dictionary<uint, int>(), new Dictionary<uint, int>());
        Assert.Single(LevePlanner.Plan(leves, levels, 100, 0, new HashSet<uint>(), request with { MaxSpend = 3000 }, null, Spending()));
        Assert.Empty(LevePlanner.Plan(leves, levels, 100, 0, new HashSet<uint>(), request with { MaxSpend = 0 }, null, Spending()));
    }

    [Fact]
    public void Plan_FieldLevesPayGilAtTheCap_AndLargeOnesAreOffUnlessAsked()
    {
        var request = new LevePlanRequest { Jobs = [8, 16], IncludeField = true, MaxSpend = 0 };
        var field = LevePlanner.Plan([L(5, job: 16, gil: 2440)], Maxed, 100, 0, new HashSet<uint>(), request);
        Assert.Equal(2440, Assert.Single(field).Pay);
        Assert.True(field[0].ForGil);

        var large = L(7, gil: 90000, cost: 10);
        Assert.False(LevePlanner.IsPlayable(large, Maxed, new HashSet<uint>(), request));
        Assert.True(LevePlanner.IsPlayable(large, Maxed, new HashSet<uint>(), request with { AllowLarge = true }));
        Assert.Empty(LevePlanner.WorthPricing([large], Maxed, request, 10));
        Assert.Single(LevePlanner.WorthPricing([large], Maxed, request with { AllowLarge = true }, 10));
    }
}
