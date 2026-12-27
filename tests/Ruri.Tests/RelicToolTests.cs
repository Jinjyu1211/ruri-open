using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Execution;
using Ruri.Core.Relic;
using Ruri.Quests;
using Ruri.Quests.Model;
using Xunit;

namespace Ruri.Tests;

public sealed class RelicToolTests
{
    private static RelicTokenSource Chair => new(38756, "面向收藏家的座椅", 3866631, 0, [540, 900, 0], [1, 3, 0], 35401, 38715, false, null);

    private static readonly RelicJobStage[] CrpStages =
    [
        new(RelicLine.Splendorous, 1, 8, 38715, "卓越手锯", 38726, "改良型卓越手锯", 70267, [new RelicToken(38772, "第一次加工部件", 60, Chair)]),
        new(RelicLine.Splendorous, 2, 8, 38726, "改良型卓越手锯", 38737, "水晶手锯", 70268, [new RelicToken(38780, "第二次加工部件", 90, Chair)]),
        new(RelicLine.Splendorous, 3, 8, 38737, "水晶手锯", 39732, "乔菈水晶手锯", 70304, [new RelicToken(39789, "第三次加工部件", 90, Chair)]),
    ];

    [Fact]
    public void HqTokensCountOnlyHqCopies()
    {
        // 2026-11-29: 20 NQ 改良用的硅化木宝珠 held, the 天钢 step 2 shop wants HQ.
        var token = new RelicToken(29645, "宝珠", 20, null, Hq: true);
        var held = new Dictionary<uint, int> { [29645] = 20, [29645 + RelicToken.HqOffset] = 3 };
        var progress = new RelicJobProgress(8, null, false, false, held);
        Assert.Equal(17, progress.Missing(token));
        Assert.Equal(0, progress.Missing(token with { Hq = false }));
    }

    [Fact]
    public void Tiers_IgnoreRewardsWithoutAThreshold()
    {
        // 白金海马: two thresholds but three reward values in the sheet.
        var fish = new RelicTokenSource(38792, "白金海马", 3866631, 10, [47, 110, 0], [1, 2, 3]);
        Assert.Equal(110, fish.TopThreshold);
        Assert.Equal(2, fish.TopReward);
        Assert.Equal(0, fish.RewardFor(46));
        Assert.Equal(1, fish.RewardFor(47));
        Assert.Equal(2, fish.RewardFor(500));
        Assert.Equal(3, Chair.TopReward);
        Assert.Equal(540, Chair.LowThreshold);
        // Plain crafted token (天钢 first steps): one per craft.
        Assert.Equal(1, new RelicTokenSource(29645, "x", 0, -1, [], [1]).RewardFor(0));
    }

    [Fact]
    public void Progress_FindsTheNextStageFromOwnedTools()
    {
        var owned = new HashSet<uint> { 38715, 38726 };
        var p = RelicToolPlanner.Progress(8, CrpStages, owned.Contains, id => id == 38780 ? 12 : 0);
        Assert.False(p.Finished);
        Assert.False(p.HasNoTool);
        Assert.Equal(2, p.Next!.Step);
        Assert.Equal(78, p.Missing(p.Next.Tokens[0]));

        var none = RelicToolPlanner.Progress(8, CrpStages, _ => false, _ => 0);
        Assert.True(none.HasNoTool);
        Assert.Equal(1, none.Next!.Step);

        var done = RelicToolPlanner.Progress(8, CrpStages, id => id == 39732, _ => 0);
        Assert.True(done.Finished);
        Assert.Null(done.Next);

        Assert.True(RelicToolPlanner.Progress(9, CrpStages, _ => true, _ => 0).HasNoTool);
    }

    [Fact]
    public void CollectablesNeeded_AssumesTheBestTier()
    {
        var token = new RelicToken(38772, "部件", 60, Chair);
        Assert.Equal(20, RelicToolPlanner.CollectablesNeeded(token, 0));
        Assert.Equal(1, RelicToolPlanner.CollectablesNeeded(token, 58));
        Assert.Equal(0, RelicToolPlanner.CollectablesNeeded(token, 61));
        // Hidden items are gathered one for one.
        Assert.Equal(15, RelicToolPlanner.CollectablesNeeded(new RelicToken(38791, "碎晶", 60, null), 45));
        Assert.True(new RelicToken(38791, "碎晶", 60, null).GatheredDirectly);
        Assert.Equal(500, RelicToolPlanner.ScripCost(20, 25));
    }

    [Fact]
    public void TokensNeeded_FollowsTheResearchTable()
    {
        Assert.Equal(new[] { 60, 90, 90, 90, 60, 60 }, Enumerable.Range(1, 6).Select(s => RelicToolPlanner.TokensNeeded(RelicLine.Splendorous, s, 8, false)).ToArray());
        Assert.Equal(new[] { 90, 105, 60 }, new[] { 3, 4, 5 }.Select(s => RelicToolPlanner.TokensNeeded(RelicLine.Skysteel, s, 8, false)).ToArray());
        Assert.Equal(new[] { 180, 210, 210, 210, 220, 220 }, Enumerable.Range(1, 6).Select(s => RelicToolPlanner.TokensNeeded(RelicLine.Splendorous, s, 16, true)).ToArray());
        Assert.Equal(new[] { 60, 80, 80, 80, 170, 170 }, Enumerable.Range(1, 6).Select(s => RelicToolPlanner.TokensNeeded(RelicLine.Splendorous, s, 18, false)).ToArray());
        Assert.Equal(new[] { 50, 60, 250 }, new[] { 3, 4, 5 }.Select(s => RelicToolPlanner.TokensNeeded(RelicLine.Skysteel, s, 17, false)).ToArray());
        Assert.Equal(new[] { 180, 200, 25 }, new[] { 3, 4, 5 }.Select(s => RelicToolPlanner.TokensNeeded(RelicLine.Skysteel, s, 16, true)).ToArray());
        Assert.Equal("莫雯卓越工具", RelicToolPlanner.LineName(RelicLine.Splendorous));
    }

    [Fact]
    public void QuestText_GivesTheCountOfEveryToken()
    {
        // 70267 (count before the item, colours around it) and 70339 (count after it), CN client 2026.11.
        const string before = "卸下<if([lnum4==8],<sheet(Item,38715,0)>,)>放入兵装库或背包<br><if([lnum4==8],收集<colortype(571)><edgecolortype(572)>60个"
            + "<edgecolortype(0)><colortype(0)><sheet(Item,38772,0)>,<if([lnum4==16],收集<colortype(571)><edgecolortype(572)>180个<edgecolortype(0)>"
            + "<colortype(0)><sheet(Item,38801,0)>,)>)><br><if([lnum4==16],180个<sheet(Item,38791,0)><br>,)>交给乔菈·佐";
        Assert.Equal(new Dictionary<uint, int> { [38772] = 60, [38801] = 180, [38791] = 180 }, RelicQuestText.Counts(before));

        const string after = "卸下<sheet(Item,39743,0)>放入兵装库或背包<br><if([lnum4==8],收集<sheet(Item,41270,0)><colortype(571)><edgecolortype(572)>60个"
            + "<edgecolortype(0)><colortype(0)>,<if([lnum4==18],收集<sheet(Item,41303,0)><colortype(571)><edgecolortype(572)>170个<edgecolortype(0)><colortype(0)>,)>)>";
        Assert.Equal(new Dictionary<uint, int> { [41270] = 60, [41303] = 170 }, RelicQuestText.Counts(after));
        Assert.Empty(RelicQuestText.Counts(null));
        Assert.Empty(RelicQuestText.Counts("和盖雷诺尔特对话"));
    }

    [Fact]
    public void HandInRows_CountTheOfferedRowsInNaturalOrder()
    {
        string[] order = ["六", "五", "四", "三", "面向收藏家的马林巴琴", "面向收藏家的座椅"];
        // Two rows shown (later stages are locked), the held one drawn first: seen live, selected by 1.
        Assert.Equal([1, 0], RelicHandInRows.Candidates(["面向收藏家的座椅 ", "面向收藏家的马林巴琴"], "面向收藏家的座椅", order));
        Assert.Equal([1, 0], RelicHandInRows.Candidates(["面向收藏家的马林巴琴", "面向收藏家的座椅"], "面向收藏家的座椅", order));
        Assert.Equal([1, 0], RelicHandInRows.Candidates(["a", "b"], "b", null));
        // 2026-11-29 辉煌: the guessed rows were wrong; every row is tried after them.
        Assert.Equal([0, 1, 2], RelicHandInRows.Candidates(["一", "三", "二"], "一", null));
        // Not listed, or the window was not read: nothing may be pressed.
        Assert.Empty(RelicHandInRows.Candidates(["a", "b"], "c", ["a", "b", "c"]));
        Assert.Empty(RelicHandInRows.Candidates([], "c", ["c"]));
        // 木材 is not 板材.
        Assert.Equal([1, 0], RelicHandInRows.Candidates(["改良用雪松板材", "改良用雪松木材"], "改良用雪松木材", null));
    }

    [Fact]
    public void Exchange_CountsTheRawItemsStillMissing()
    {
        var swap = new RelicTokenExchange(31127, "改良用黑碧玺", 10, 1770303, 1032900);
        Assert.Equal(500, swap.RawMissing(50, 0));
        Assert.Equal(37, swap.RawMissing(5, 13));
        Assert.Equal(0, swap.RawMissing(5, 60));
        Assert.Equal(0, swap.RawMissing(0, 0));
        Assert.False(new RelicToken(30335, "零件", 50, null, swap).GatheredDirectly);
    }

    [Fact]
    public void MaterialTotals_MultiplyAndMayLeaveCrystalsOut()
    {
        (uint, int)[] ingredients = [(38748, 1), (36193, 2), (10, 4), (0, 3)];
        Assert.Equal(new Dictionary<uint, int> { [38748] = 20, [36193] = 40, [10] = 80 }, RelicToolPlanner.MaterialTotals(ingredients, 20));
        Assert.Equal(new Dictionary<uint, int> { [38748] = 20, [36193] = 40 }, RelicToolPlanner.MaterialTotals(ingredients, 20, crystals: false));
        Assert.Empty(RelicToolPlanner.MaterialTotals(ingredients, 0));
    }

    [Fact]
    public void QuestPaths_LoadIntoTheEngineNextToItsOwn()
    {
        var assembly = typeof(QuestPathLibrary).Assembly;
        using var quests = assembly.GetManifestResourceStream("Ruri.Quests.Data.quest-steps.json.gz")!;
        using var points = assembly.GetManifestResourceStream("Ruri.Quests.Data.gathering-points.json.gz")!;
        using var gathering = new System.IO.Compression.GZipStream(points, System.IO.Compression.CompressionMode.Decompress);
        using var merged = RelicQuestPaths.Merge(quests);
        var library = QuestPathLibrary.Load(merged, gathering);
        var own = QuestPathLibrary.Load();

        Assert.Equal(own.Quests.Count + RelicQuestPaths.QuestIds.Count(id => own.Get(QuestElementId.FromQuestRow(id)!.Value) is null), library.Quests.Count);
        foreach (var id in RelicQuestPaths.QuestIds)
        {
            var path = library.Get(QuestElementId.FromQuestRow(id)!.Value);
            Assert.NotNull(path);
            Assert.Equal(QuestStepType.AcceptQuest, path!.StepsOf(0).Single().Type);
            Assert.Equal(QuestStepType.CompleteQuest, path.StepsOf(255).Single().Type);
            Assert.All(path.Sequences.SelectMany(static s => s.Steps), step => Assert.NotNull(step.Position));
        }

        // "再考虑一下" is the first answer: the second one is named.
        var upgrade = library.Get(QuestElementId.FromQuestRow(70267)!.Value)!.StepsOf(0).Single();
        Assert.Equal("TEXT_AKTKCT102_04731_A1_000_002", upgrade.DialogueChoices.Single().Answer.Key);
        // The engine's own quests stay as they were.
        Assert.Equal(own.Get(QuestElementId.FromQuestRow(69139)!.Value)!.StepsOf(0).Single().Target, library.Get(QuestElementId.FromQuestRow(69139)!.Value)!.StepsOf(0).Single().Target);
    }

    [Fact]
    public void RelicRunsCraftWhereTheyAre()
    {
        foreach (var line in System.Enum.GetValues<RelicLine>())
            Assert.Contains(RelicToolPlanner.LineName(line), CraftInPlace.Runs);
    }

    [Fact]
    public void ChainPlan_WorksBackFromTheFinalMaterials()
    {
        // 辉煌: part1 uses 1 first material, parts 2/3 use 2; best tier gives 2 of the next material.
        var perCraft = new[] { 1, 2, 2 };
        var reward = new[] { 2, 2, 2 };
        var (crafts, buy) = RelicToolPlanner.ChainPlan(60, [0, 0, 0, 0], perCraft, reward);
        Assert.Equal(new[] { 30, 30, 30 }, crafts);
        Assert.Equal(30, buy);

        // Halfway: 20 final, 10 third materials held.
        (crafts, buy) = RelicToolPlanner.ChainPlan(60, [0, 0, 10, 20], perCraft, reward);
        Assert.Equal(20, crafts[2]);   // 40 more final → 20 crafts
        Assert.Equal(15, crafts[1]);   // 40 third materials needed, 10 held → 30 → 15 crafts
        Assert.Equal(15, crafts[0]);   // 30 second materials → 15 crafts
        Assert.Equal(15, buy);

        (crafts, buy) = RelicToolPlanner.ChainPlan(60, [0, 0, 0, 60], perCraft, reward);
        Assert.Equal(new[] { 0, 0, 0 }, crafts);
        Assert.Equal(0, buy);
    }
}
