using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Ruri.Core.Firmament;
using Ruri.Core.Progression;
using Ruri.Gathering.Data;
using Ruri.Gathering.Runtime;
using Xunit;

namespace Ruri.Tests;

public sealed class TradeDiademLogTests
{
    private static readonly ClassQuestBook FullBook = ClassQuestBook.LoadEmbedded();

    // ---------------------------------------------------------------- trade quests

    private static readonly Dictionary<uint, uint[]> Recipes = new()
    {
        // 金属制的香炉 from the material the NPC hands out; 黄金外壳零件 from an ingot that can be bought.
        [27237] = [27236, 8],
        [35588] = [27714, 8],
        [1] = [2],
        [2] = [3],
        [3] = [1],
    };

    private static ItemSources Sources(uint id) => id switch
    {
        27236 or 1 or 2 or 3 => new ItemSources(true, false, false),
        8 => new ItemSources(false, true, false),
        26756 => new ItemSources(true, true, false),
        _ => new ItemSources(false, false, false),
    };

    [Fact]
    public void QuestItems_WithAQuestMaterialAreNotMadeBeforeAccepting()
    {
        IReadOnlyList<uint>? Ingredients(uint id) => Recipes.GetValueOrDefault(id);
        Assert.False(QuestItemPreparation.CanMakeNow(27237, Ingredients, Sources));
        Assert.True(QuestItemPreparation.CanMakeNow(35588, Ingredients, Sources));
        Assert.False(QuestItemPreparation.CanMakeNow(99, Ingredients, Sources));
        // A ring of untradable recipes ends.
        Assert.False(QuestItemPreparation.CanMakeNow(1, Ingredients, Sources));
        // Quest nodes open with the quest; ordinary ones are always there.
        Assert.False(QuestItemPreparation.CanGatherNow(26756, Sources));
        Assert.True(QuestItemPreparation.CanGatherNow(8, Sources));
    }

    [Fact]
    public void QuestItems_FromTheCurrentSequenceOn()
    {
        var quest = new ClassQuest
        {
            QuestId = 1, ClassJobId = 8, Level = 80, TurnIns = [new ClassQuestTurnIn(10, 1, true), new ClassQuestTurnIn(12, 3, false)],
        };
        QuestCraftStep[] crafts = [new(2, 10, 1), new(255, 11, 6)];
        var fresh = QuestItemPreparation.Wanted(quest, crafts, 0);
        Assert.Equal([10u, 11u, 12u], fresh.Select(static w => w.ItemId).Order());
        Assert.True(fresh.Single(static w => w.ItemId == 10).Hq);
        // Sequence 3: item 10 was handed over in sequence 2.
        var later = QuestItemPreparation.Wanted(quest, crafts, 3);
        Assert.DoesNotContain(later, static w => w.ItemId == 10);
        Assert.Equal(6, later.Single(static w => w.ItemId == 11).Count);
        Assert.Equal(3, later.Single(static w => w.ItemId == 12).Count);
    }

    [Fact]
    public void Upcoming_FollowsTheChainAndWaitsForOtherJobs()
    {
        var none = new HashSet<uint>();
        uint[] Ids(int level, uint[] done, params uint[] skipped)
            => QuestItemPreparation.Upcoming(FullBook, 8, level, done.ToHashSet(), skipped.ToHashSet()).Select(static q => q.QuestId).ToArray();
        Assert.Empty(QuestItemPreparation.Upcoming(FullBook, 8, 100, none, none));
        // 水晶都 opens with main scenario quest 68839.
        Assert.Equal([69191u, 68766u, 68767u, 68768u], Ids(100, [68839]));
        Assert.Equal([69191u, 68766u, 68767u], Ids(79, [68839]));
        // A skipped quest ends its line.
        Assert.Equal([69191u], Ids(100, [68839], 68766));
        // 联系在一起的情感 (70010) needs the lines of other jobs too.
        var studium = Ids(100, [69916]);
        Assert.Contains(69681u, studium);
        Assert.DoesNotContain(70010u, studium);
    }

    [Fact]
    public void Planner_AtTarget_WaitsForOtherJobsLinesAndSaysWhatIsLeft()
    {
        var settings = new DohDolLevelingSettings { TargetLevel = 100, GearCheckEveryLevels = 0 };
        DohDolJobState State(IEnumerable<uint> completed, params uint[] skipped) => new()
        {
            ClassJobId = 9, Level = 100, CompletedQuests = completed.ToHashSet(), SkippedQuests = skipped.ToHashSet(), LastGearCheckLevel = 1,
        };
        var all = FullBook.ForJob(9).Select(static q => q.QuestId).ToArray();
        var outside = FullBook.ForJob(9).SelectMany(static q => q.PreviousQuestIds).Where(id => !FullBook.Contains(id)).ToArray();

        var done = DohDolLevelingPlanner.Next(FullBook, settings, State(all));
        Assert.Equal(DohDolStepKind.Done, done.Kind);
        Assert.Contains("都已经做完了", done.Reason, StringComparison.Ordinal);

        // Only 联系在一起的情感 is left and the other jobs' lines are not done: not tried, and said.
        var blocked = DohDolLevelingPlanner.Next(FullBook, settings, State(all.Except([70010u]).Concat(outside)));
        Assert.Equal(DohDolStepKind.Done, blocked.Kind);
        Assert.Contains("前置任务还没做完", blocked.Reason, StringComparison.Ordinal);

        var last = FullBook.ForJob(9).Single(static q => q.QuestId == 70510);
        var failed = DohDolLevelingPlanner.Next(FullBook, settings, State(all.Except([70510u]).Concat(outside), 70510));
        Assert.Equal(DohDolStepKind.Done, failed.Kind);
        Assert.Contains($"没做成 「{last.Name}」", failed.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void TradeQuests_HaveAPreviousQuest()
    {
        // 照亮水晶都的光芒 opens after 暗影之逆焰 (69190) and the last quest of every department; the Quest sheet does not say so.
        Assert.Equal([69190u, 68765u, 68768u, 68771u, 68774u, 68777u], FullBook.Get(68778)!.PreviousQuestIds);
        Assert.All(FullBook.All.Where(static q => q.IsTrade), static q => Assert.NotEmpty(q.PreviousQuestIds));
    }

    // ---------------------------------------------------------------- 云冠群岛

    private static FirmamentInspection Raw(uint id) => new(id, $"原料{id}", id + 100, $"第四期{id}（检）", 5, 3, 13);

    [Fact]
    public void TopTier_LeavesOutWeatherMaterialsAndHigherLevels()
    {
        DiademMaterial[] all = [new(Raw(1), 10, false), new(Raw(2), 80, false), new(Raw(3), 80, false), new(Raw(4), 80, true)];
        Assert.Equal([2u, 3u], FirmamentPlanner.TopTier(all, 100).Select(static i => i.RawItemId));
        Assert.Equal([1u], FirmamentPlanner.TopTier(all, 79).Select(static i => i.RawItemId));
        Assert.Empty(FirmamentPlanner.TopTier(all, 5));
    }

    [Fact]
    public void Inspection_FillsStartsAndWalksTheTabs()
    {
        var none = new HashSet<int>();
        Assert.Equal((FirmamentInspectionAction.AutoSelect, 0), FirmamentInspectionPlan.Next(new(0, 0, true, false), none));
        Assert.Equal((FirmamentInspectionAction.Start, 0), FirmamentInspectionPlan.Next(new(0, 2, true, true), none));
        // Nothing for this job: the next tab that was not tried.
        Assert.Equal((FirmamentInspectionAction.NextTab, 1), FirmamentInspectionPlan.Next(new(0, 0, false, false), new HashSet<int> { 0 }));
        Assert.Equal((FirmamentInspectionAction.NextTab, 2), FirmamentInspectionPlan.Next(new(1, 0, false, false), new HashSet<int> { 0, 1 }));
        // A tab whose auto select does nothing is not pressed again.
        Assert.Equal((FirmamentInspectionAction.Done, 2), FirmamentInspectionPlan.Next(new(2, 0, true, false), new HashSet<int> { 0, 1, 2 }));
    }

    private static NodeInfo Node(uint id, GatherJob job, NodeKind kind, uint territory, params uint[] points) => new()
    {
        BaseId = id,
        Job = job,
        Level = 1,
        Kind = kind,
        Uptime = HourMask.AllDay,
        PlaceName = "云冠群岛",
        PointIds = points,
        Center = Vector2.Zero,
        Radius = 10,
        Territory = new TerritoryInfo
        {
            Id = territory, Name = "云冠群岛", MapId = 1, SizeFactor = 1, MapOffsetX = 0, MapOffsetY = 0, AetherCurrentSet = 0, WeatherRateId = 0,
        },
    };

    private static GatherItemInfo Item(uint id, params NodeInfo[] nodes)
    {
        var item = new GatherItemInfo
        {
            ItemId = id, GatheringItemId = id, Name = $"原料{id}", Level = 80, Hidden = false, Collectable = false, Crystal = false, TreasureMap = false,
        };
        item.Nodes.AddRange(nodes);
        return item;
    }

    [Fact]
    public void Alternatives_JoinTheRegularDiademNodesOfOneJob()
    {
        var main = Item(1, Node(786, GatherJob.Miner, NodeKind.Regular, 939, 33644, 33649));
        var same = Item(2, Node(787, GatherJob.Miner, NodeKind.Regular, 939, 33645));
        var weather = Item(3, Node(798, GatherJob.Miner, NodeKind.Clouded, 939, 33836));
        var botany = Item(4, Node(792, GatherJob.Botanist, NodeKind.Regular, 939, 33740));
        var merged = GatherAlternatives.Merge(main, [same, weather, botany], out var used)!;
        Assert.Equal([33644u, 33649u, 33645u], merged.Nodes.Single().PointIds);
        Assert.Equal([1u, 2u], used.Order());
        // Outside the Diadem there is nothing to join.
        Assert.Null(GatherAlternatives.Merge(Item(9, Node(1, GatherJob.Miner, NodeKind.Regular, 134, 5)), [same], out var alone));
        Assert.Equal([9u], alone);
    }

    private static GatheringSlot Slot(int index, uint item, sbyte chance)
        => new(index, item, chance, 0, 0, false, false, false, false);

    [Fact]
    public void Alternatives_TakeTheSurestSlotAndKeepToOneKind()
    {
        var wanted = new HashSet<uint> { 1, 2 };
        Assert.Equal(2u, GatherAlternatives.Pick([Slot(0, 1, 100), Slot(1, 2, 100), Slot(2, 7, 100)], wanted, static id => id == 2 ? 3 : 0).ItemId);
        Assert.Equal(1u, GatherAlternatives.Pick([Slot(0, 1, 100), Slot(1, 2, 80)], wanted, static id => id == 2 ? 3 : 0).ItemId);
        Assert.Equal(0u, GatherAlternatives.Pick([Slot(0, 1, 0), Slot(2, 7, 100)], wanted, static _ => 0).ItemId);
    }

    // ---------------------------------------------------------------- 采集笔记

    [Fact]
    public void GatheringLog_SaysWhyNothingIsLeftToDo()
    {
        GatheringLogEntry E(uint id, int level, bool folklore = false) => new()
        {
            GatheringItemId = id, ItemId = id, ClassJobId = 16, Level = level, NeedsFolklore = folklore,
        };
        Assert.Contains("已经全部完成（10/10）", GatheringLogPlanner.NothingToDoText("采矿工", 10, 10, new GatheringLogPlan([], [])), StringComparison.Ordinal);
        var plan = GatheringLogPlanner.Plan([E(1, 90), E(2, 95), E(3, 50, folklore: true)], 16, 80);
        var text = GatheringLogPlanner.NothingToDoText("采矿工", 7, 10, plan);
        Assert.Contains("等级不够 2 条", text, StringComparison.Ordinal);
        Assert.Contains("需要传承录 1 条", text, StringComparison.Ordinal);
    }
}
