using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Quests;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestChainTests
{
    private static Dictionary<uint, QuestRequirement> Sheet(params QuestRequirement[] quests) => quests.ToDictionary(static q => q.QuestId);

    private static QuestRequirement Q(uint id, bool any = false, bool repeatable = false, params uint[] previous)
        => new(id, $"任务{id}", previous, any, 1, repeatable);

    [Fact]
    public void Plan_RunsMissingPreviousQuestsOldestFirst()
    {
        // 70866 needs 70495 and 70595; 70595 needs 70495; 70495 needs 70000 (done).
        var sheet = Sheet(Q(70000), Q(70495, previous: 70000), Q(70595, previous: 70495), Q(70866, previous: [70495, 70595]));
        var done = new HashSet<uint> { 70000 };
        var plan = QuestChainPlanner.Plan(70866, id => sheet.GetValueOrDefault(id), done.Contains);
        Assert.True(plan.Ready);
        Assert.Equal(new uint[] { 70495, 70595, 70866 }, plan.Quests.Select(static q => q.QuestId).ToArray());

        var without = QuestChainPlanner.Plan(70866, id => sheet.GetValueOrDefault(id), done.Contains, includeTarget: false);
        Assert.Equal(new uint[] { 70495, 70595 }, without.Quests.Select(static q => q.QuestId).ToArray());

        done.UnionWith([70495, 70595, 70866]);
        Assert.Empty(QuestChainPlanner.Plan(70866, id => sheet.GetValueOrDefault(id), done.Contains).Quests);
    }

    [Fact]
    public void Plan_AnyOfTakesADoneBranchOrTheShortest()
    {
        var sheet = Sheet(Q(1), Q(2, previous: 1), Q(3, previous: 2), Q(10), Q(20, any: true, previous: [3, 10]));
        var none = new HashSet<uint>();
        Assert.Equal(new uint[] { 10, 20 }, QuestChainPlanner.Plan(20, id => sheet.GetValueOrDefault(id), none.Contains).Quests.Select(static q => q.QuestId));
        var branchDone = new HashSet<uint> { 1, 2, 3 };
        Assert.Equal(new uint[] { 20 }, QuestChainPlanner.Plan(20, id => sheet.GetValueOrDefault(id), branchDone.Contains).Quests.Select(static q => q.QuestId));
    }

    [Fact]
    public void Plan_StopsAtRepeatableUnknownAndTooLongChains()
    {
        // 70303 (新时代新商品) needs the repeatable 70268 done once: ruri's relic flow does that, not the chain.
        var sheet = Sheet(Q(70268, repeatable: true), Q(70303, previous: 70268), Q(70304, repeatable: true, previous: 70303));
        var plan = QuestChainPlanner.Plan(70304, id => sheet.GetValueOrDefault(id), _ => false, includeTarget: false);
        Assert.False(plan.Ready);
        Assert.Contains("可重复", plan.Blocker);
        var after = QuestChainPlanner.Plan(70304, id => sheet.GetValueOrDefault(id), id => id == 70268, includeTarget: false);
        Assert.Equal(new uint[] { 70303 }, after.Quests.Select(static q => q.QuestId));

        Assert.False(QuestChainPlanner.Plan(5, _ => null, _ => false).Ready);

        var longChain = Enumerable.Range(1, 100).Select(i => Q((uint)i, previous: i > 1 ? [(uint)(i - 1)] : [])).ToDictionary(static q => q.QuestId);
        var tooLong = QuestChainPlanner.Plan(100, id => longChain.GetValueOrDefault(id), _ => false);
        Assert.False(tooLong.Ready);
        Assert.Contains("主线", tooLong.Blocker);
    }

    [Fact]
    public void NextRankUp_TakesTheLowestDueStoryQuest()
    {
        var rankUps = new List<(uint, int)> { (67857, 1), (67858, 2), (67859, 3) };
        Assert.Equal(67858u, QuestChainPlanner.NextRankUp(rankUps, 2, id => id == 67857));
        Assert.Equal(0u, QuestChainPlanner.NextRankUp(rankUps, 1, id => id == 67857));
    }
}
