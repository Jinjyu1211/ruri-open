using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Ruri.Core.Quests;
using Xunit;

namespace Ruri.Tests;

public sealed class AlliedSocietyTests
{
    private static readonly QuestNpcLocation Npc = new(1017171, "机灵的莫古艾克", 400, new Vector3(1, 2, 3));

    private static RepeatableQuest Craft(uint id, string name, int rank = 1, params uint[] jobs)
    {
        var crafts = (jobs.Length == 0 ? new uint[] { 8, 9 } : jobs)
            .Select(job => new QuestCraft(9000 + id, name + "部件", 30000 + id * 10 + job, job, new Dictionary<uint, int> { [8000 + id] = 1 }, true))
            .ToList();
        return new RepeatableQuest(id, name, QuestWorkKind.Craft, Npc, Npc, [], crafts, [], [8000 + id, 9000 + id], rank, 8);
    }

    private static AlliedSociety Society(uint tribe, int maxRank = 8, int order = 0, params RepeatableQuest[] dailies)
        => new(tribe, $"部族{tribe}", AlliedSocietyType.Crafting, 1, "币", maxRank, 100 + tribe, dailies, [], order);

    private static AlliedSocietyState State(uint tribe, int rank, int rep = 0, int cap = 1000, int today = 0, bool unlocked = true, params uint[] open)
        => new(tribe, unlocked, rank, rep, cap, today, open);

    [Fact]
    public void Normalize_StripsBracketsSpacesAndIconGlyphs()
    {
        Assert.Equal("勤于训练", QuestMenuText.Normalize(" 「勤于训练」 "));
        Assert.Equal(string.Empty, QuestMenuText.Normalize(null!));
    }

    [Fact]
    public void FindEntry_PrefersExactMatchThenContains()
    {
        var entries = new[] { "勤于训练之后", "勤于训练", "取消" };
        Assert.Equal(1, QuestMenuText.FindEntry(entries, "勤于训练"));
        Assert.Equal(0, QuestMenuText.FindEntry(new[] { "勤于训练（每日）", "取消" }, "勤于训练"));
        Assert.Equal(-1, QuestMenuText.FindEntry(entries, "不存在"));
        Assert.Equal(-1, QuestMenuText.FindEntry(entries, ""));
    }

    [Fact]
    public void ChooseOffered_TakesTheFirstRunnableInMenuOrder()
    {
        var a = Craft(1, "甲");
        var b = Craft(2, "乙");
        var c = Craft(3, "丙");
        var menu = new[] { "丙", "乙", "甲", "取消" };
        var pick = QuestMenuText.ChooseOffered(menu, new[] { a, b, c }, q => q.QuestId != 3);
        Assert.NotNull(pick);
        Assert.Equal((1, 2u), (pick!.Value.Index, pick.Value.Quest.QuestId));
        Assert.Null(QuestMenuText.ChooseOffered(menu, new[] { c }, q => q.QuestId != 3));
    }

    [Fact]
    public void CraftsFromMaterials_UsesTheScarcestMaterial()
    {
        var craft = new QuestCraft(1, "x", 1, 8, new Dictionary<uint, int> { [10] = 2, [11] = 1 }, false);
        var bag = new Dictionary<uint, int> { [10] = 7, [11] = 5 };
        Assert.Equal(3, QuestMenuText.CraftsFromMaterials(craft, id => bag.GetValueOrDefault(id)));
        Assert.Equal(0, QuestMenuText.CraftsFromMaterials(craft with { MaterialsPerCraft = new Dictionary<uint, int>() }, _ => 9));
    }

    [Fact]
    public void CraftJobs_NeedsARecipeForEveryQuestItem()
    {
        var quest = Craft(1, "甲", 1, 8, 9, 10);
        // A second quest item only CRP can make.
        var extra = new QuestCraft(7777, "另一个", 1, 8, new Dictionary<uint, int>(), false);
        quest = quest with { Crafts = quest.Crafts.Append(extra).ToList() };
        Assert.Equal(new uint[] { 8 }, quest.CraftJobs());
        Assert.Equal(2, quest.CraftsFor(8).Count);
        Assert.Single(quest.CraftsFor(9));
        // Allowed jobs restrict the list.
        var restricted = Craft(2, "乙", 1, 8, 9) with { AllowedJobs = [9] };
        Assert.Equal(new uint[] { 9 }, restricted.CraftJobs());
    }

    [Fact]
    public void NextReset_Is1500Utc()
    {
        var before = new DateTimeOffset(2026, 11, 23, 14, 59, 0, TimeSpan.Zero);
        Assert.Equal(new DateTimeOffset(2026, 11, 23, 15, 0, 0, TimeSpan.Zero), AlliedSocietyRules.NextReset(before));
        var after = new DateTimeOffset(2026, 11, 23, 23, 30, 0, TimeSpan.FromHours(8)); // 15:30 UTC
        Assert.Equal(new DateTimeOffset(2026, 11, 24, 15, 0, 0, TimeSpan.Zero), AlliedSocietyRules.NextReset(after));
    }

    [Fact]
    public void Plan_SpreadsTheAllowanceThreePerSocietyGainingFirst()
    {
        var societies = new[] { Society(5, 7, 0), Society(8, 8, 1), Society(14, 8, 2), Society(17, 8, 3), Society(20, 8, 4) };
        var states = new Dictionary<uint, AlliedSocietyState>
        {
            [5] = State(5, 7),                    // maxed: currency only
            [8] = State(8, 4, today: 1),           // one done today
            [14] = State(14, 2),
            [17] = State(17, 5, rep: 1000, cap: 1000), // capped until the rank-up story
            [20] = State(20, 0, unlocked: false),
        };
        var plan = AlliedSocietyRules.Plan(12, societies, states);
        Assert.Equal(new[] { (14u, 3), (8u, 2), (17u, 3), (5u, 3) }, plan.Select(v => (v.Society.TribeId, v.Quests)).ToArray());
        Assert.Equal(11, plan.Sum(v => v.Quests));

        // Only 4 left: the gaining societies take them.
        var short4 = AlliedSocietyRules.Plan(4, societies, states);
        Assert.Equal(new[] { (14u, 3), (8u, 1) }, short4.Select(v => (v.Society.TribeId, v.Quests)).ToArray());
    }

    [Fact]
    public void Plan_HonoursPriorityExclusionsAndOpenQuests()
    {
        var societies = new[] { Society(5, 7, 0), Society(8, 8, 1), Society(14, 8, 2) };
        var states = new Dictionary<uint, AlliedSocietyState>
        {
            [5] = State(5, 7),
            [8] = State(8, 3, today: 3, open: 67830), // all three accepted, one still open
            [14] = State(14, 2),
        };
        var plan = AlliedSocietyRules.Plan(0, societies, states, priority: [5], excluded: new HashSet<uint> { 14 });
        // No allowance left, but the open quest still gets finished.
        var visit = Assert.Single(plan);
        Assert.Equal((8u, 1), (visit.Society.TribeId, visit.Quests));
        Assert.Equal(new uint[] { 67830 }, visit.OpenQuestIds);

        var withAllowance = AlliedSocietyRules.Plan(6, societies, states, priority: [5], excluded: new HashSet<uint> { 14 });
        Assert.Equal(new[] { 5u, 8u }, withAllowance.Select(v => v.Society.TribeId).ToArray());

        var runnableOnly = AlliedSocietyRules.Plan(12, societies, states, runnable: s => s.TribeId == 14);
        Assert.Equal(new[] { 14u }, runnableOnly.Select(v => v.Society.TribeId).ToArray());
    }

    [Fact]
    public void Plan_FollowsTheOffersAndGivesTheRestToNewOnes()
    {
        var societies = new[] { Society(8, 8, 0), Society(14, 8, 1), Society(16, 8, 2) };
        var states = new Dictionary<uint, AlliedSocietyState>
        {
            [8] = State(8, 4, today: 3),
            [14] = State(14, 3, today: 2, open: [69438, 69443]),
            [16] = State(16, 4, today: 2),
        };
        // 8 went up a rank after its three; 16 has one left that ruri can do.
        var offered = new Dictionary<uint, int> { [8] = 5, [14] = 0, [16] = 1 };
        (uint, int, int)[] Plan(int allowance) => AlliedSocietyRules.Plan(allowance, societies, states, offered: offered)
            .Select(v => (v.Society.TribeId, v.Quests, v.OpenQuestIds.Count)).ToArray();

        Assert.Equal([(14u, 2, 2), (8u, 5, 0), (16u, 1, 0)], Plan(7));
        // The second helping comes after everybody's first.
        Assert.Equal([(14u, 2, 2), (8u, 4, 0), (16u, 1, 0)], Plan(5));
        Assert.Equal([(14u, 2, 2), (8u, 3, 0)], Plan(3));
        Assert.Equal([(14u, 2, 2)], Plan(0));
    }

    [Fact]
    public void IsCapped_OnlyBelowTheHighestRank()
    {
        Assert.True(AlliedSocietyRules.IsCapped(State(8, 3, rep: 500, cap: 500), 8));
        Assert.False(AlliedSocietyRules.IsCapped(State(8, 8, rep: 500, cap: 500), 8));
        Assert.Equal("血誓", AlliedSocietyRules.RankName(8));
    }
}

public sealed class AlliedQuestRunnableTests
{
    private static readonly QuestNpcLocation Npc = new(1032643, "柯呫卢利", 817, new Vector3(1, 2, 3));

    private static RepeatableQuest Quest(QuestWorkKind kind) => new(69342, "收集挖掘道具的素材", kind, Npc, Npc, [16, 17, 18], [], [29517, 29543, 29569], [], 3, 13);

    [Fact]
    public void GatherQuests_RunAsMinerOrBotanistWithQuestNodes()
    {
        var quest = Quest(QuestWorkKind.Gather) with
        {
            GatherItemByJob = new Dictionary<uint, uint> { [16] = 29517, [17] = 29543, [18] = 29569 },
            GatherPointsByJob = new Dictionary<uint, IReadOnlyList<uint>> { [16] = [33000, 33001], [17] = [33015], [18] = [] },
        };
        Assert.Equal(new uint[] { 16, 17 }, AlliedSocietyRules.JobsFor(quest));
        Assert.True(AlliedSocietyRules.CanRun(quest));
        Assert.False(AlliedSocietyRules.CanRun(quest with { HasCombat = true }));
        Assert.False(AlliedSocietyRules.CanRun(quest with { Issuer = Npc with { TerritoryId = 0 } }));
        // Without quest nodes nothing can be gathered.
        Assert.Empty(AlliedSocietyRules.JobsFor(quest with { GatherPointsByJob = new Dictionary<uint, IReadOnlyList<uint>>() }));
        Assert.Empty(AlliedSocietyRules.JobsFor(Quest(QuestWorkKind.Unsupported)));
    }

    [Fact]
    public void MixedQuests_PreferTheCraftingVariant()
    {
        var craft = new QuestCraft(22725, "交易品部件", 1, 8, new Dictionary<uint, int> { [22699] = 1 }, true);
        var quest = Quest(QuestWorkKind.Mixed) with
        {
            AllowedJobs = [],
            Crafts = [craft],
            GatherItemByJob = new Dictionary<uint, uint> { [16] = 22621 },
            GatherPointsByJob = new Dictionary<uint, IReadOnlyList<uint>> { [16] = [32338] },
        };
        Assert.Equal(new uint[] { 8 }, AlliedSocietyRules.JobsFor(quest));
        // Object steps no longer block a quest.
        Assert.True(AlliedSocietyRules.CanRun(quest with { HasObjects = true, ObjectIds = [2007217] }));
    }
}
