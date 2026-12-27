using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Models;
using Ruri.Core.Quests;
using Ruri.Quests.Model;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestPageTests
{
    private static readonly QuestSearchIndex Index = new(
    [
        new(65536 + 681, "加入大国防联军", 20, "战斗精英 魔法导师", "主线任务"),
        new(65536 + 500, "暖阳下的约定", 50, "任意职业", "支线任务"),
        new(65536 + 501, "暖阳", 60, "任意职业", "支线任务"),
        new(65536 + 502, "追寻 暖阳", 10, "任意职业", "支线任务"),
        new(65536 + 503, "园丁的心事", 60, "园艺工", "职业任务 暖阳"),
        new(65536 + 504, "第681次ABC", 1, "任意职业", string.Empty),
    ]);

    private static uint[] Ids(string query, int limit = 10) => Index.Search(query, limit).Select(static quest => quest.ShortId).ToArray();

    [Fact]
    public void Search_RanksWholeNameThenStartThenPartThenGenre()
    {
        Assert.Equal(new uint[] { 501, 500, 502, 503 }, Ids("暖阳"));
        Assert.Equal(new uint[] { 501, 500 }, Ids("暖阳", 2));
    }

    [Fact]
    public void Search_TakesShortIdAndSheetRowFirst()
    {
        Assert.Equal(new uint[] { 681, 504 }, Ids("681"));
        Assert.Equal(new uint[] { 681 }, Ids("66217"));
        Assert.Equal(new uint[] { 681, 504 }, Ids("６８１"));
        Assert.Same(Index.Get(681), Index.Get(66217));
        Assert.Null(Index.Get(9999));
    }

    [Fact]
    public void Search_IgnoresCaseAndSpacesAndNeedsAllWords()
    {
        Assert.Equal(new uint[] { 504 }, Ids("abc"));
        Assert.Equal(new uint[] { 502 }, Ids("追寻暖阳"));
        Assert.Equal(new uint[] { 503 }, Ids("职业任务　园丁"));
        Assert.Empty(Ids("暖阳 没有"));
        Assert.Empty(Ids("  "));
        Assert.Empty(Index.Search(null, 10));
    }

    [Fact]
    public void Condition_AcceptedWinsAndARepeatableOneIsAvailableAgain()
    {
        Assert.Equal(QuestPlayState.Accepted, QuestCondition.Of(true, 3, true, "已经接了").State);
        Assert.Equal(QuestPlayState.Available, QuestCondition.Of(false, 0, true, null).State);
        Assert.Equal(QuestPlayState.Completed, QuestCondition.Of(false, 0, true, "已经完成").State);
        var blocked = QuestCondition.Of(false, 0, false, "等级不够，要 90 级");
        Assert.Equal(("现在不能接", "等级不够，要 90 级"), (blocked.Label, blocked.Reason));
    }

    private static uint[] Order(QuestRunList list) => list.Entries.Select(static entry => entry.QuestId).ToArray();

    private static (uint, string)[] Quests(params uint[] ids) => ids.Select(static id => (id, $"任务{id}")).ToArray();

    [Fact]
    public void List_AddsChainsInOrderWithoutDoubles()
    {
        var list = new QuestRunList();
        list.Add(Quests(9));
        list.Add(Quests(5));
        // 9 is in already: its prerequisites go in front of it, 5 keeps its place.
        list.Add(Quests(1, 2, 9));
        Assert.Equal(new uint[] { 1, 2, 9, 5 }, Order(list));
        // 5 comes before 2 in this chain, so it moves forward; 1 stays before 2.
        list.Add(Quests(5, 2));
        Assert.Equal(new uint[] { 1, 5, 2, 9 }, Order(list));
        list.Add(Quests(2, 9));
        Assert.Equal(new uint[] { 1, 5, 2, 9 }, Order(list));
    }

    [Fact]
    public void List_MovesAndRemoves()
    {
        var list = new QuestRunList();
        list.Add(Quests(1, 2, 3));
        list.Move(3, -1);
        Assert.Equal(new uint[] { 1, 3, 2 }, Order(list));
        list.Move(1, -1);
        list.Move(2, 5);
        Assert.Equal(new uint[] { 1, 3, 2 }, Order(list));
        list.Remove(3);
        list.AddFirst(2, "任务2");
        Assert.Equal(new uint[] { 2, 1 }, Order(list));
        var version = list.Version;
        list.Clear();
        Assert.Empty(list.Entries);
        Assert.NotEqual(version, list.Version);
    }

    private static Task<QuestRunVerdict> Done() => Task.FromResult(new QuestRunVerdict(QuestRunState.Done, "完成"));

    [Fact]
    public async Task Run_StopsAtTheFirstThatIsNotDone()
    {
        var list = new QuestRunList();
        list.Add(Quests(1, 2, 3));
        var result = await list.RunAsync(
            (entry, _) => entry.QuestId == 2 ? Task.FromResult(new QuestRunVerdict(QuestRunState.NeedsPlayer, "单人任务战斗")) : Done(),
            goOn: false, CancellationToken.None);
        Assert.Equal(["完成", "需要你来：单人任务战斗", "等着做"], list.Entries.Select(static entry => entry.Result));
        Assert.Contains("「任务2」需要你来：单人任务战斗", result);
        Assert.Equal(new uint[] { 2, 3 }, list.Unfinished);

        // Started again, the open ones are tried once more.
        var ran = new List<uint>();
        await list.RunAsync(
            (entry, _) =>
            {
                ran.Add(entry.QuestId);
                return Done();
            },
            goOn: false, CancellationToken.None);
        Assert.Equal(new uint[] { 2, 3 }, ran);
        list.RemoveDone();
        Assert.Empty(list.Entries);
    }

    [Fact]
    public async Task Run_GoesOnAfterAFailureWhenAsked()
    {
        var list = new QuestRunList();
        list.Add(Quests(1, 2));
        await list.RunAsync((entry, _) => entry.QuestId == 1 ? throw new InvalidOperationException("角色没有登录") : Done(), goOn: true, CancellationToken.None);
        Assert.Equal(["失败：角色没有登录", "完成"], list.Entries.Select(static entry => entry.Result));
    }

    [Fact]
    public async Task Run_OnlyRunsOneAndKeepsTheRest()
    {
        var list = new QuestRunList();
        list.Add(Quests(1, 2));
        Assert.Equal("「任务2」完成", await list.RunAsync((_, _) => Done(), goOn: true, CancellationToken.None, only: 2));
        Assert.Equal([QuestRunState.Waiting, QuestRunState.Done], list.Entries.Select(static entry => entry.State));
        Assert.Equal("没有要做的任务。", await new QuestRunList().RunAsync((_, _) => Done(), true, CancellationToken.None));
    }

    [Fact]
    public async Task Run_StoppedQuestWaitsAgainAndTheListMayBeEditedMeanwhile()
    {
        var list = new QuestRunList();
        list.Add(Quests(1, 2));
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => list.RunAsync(
            (entry, ct) =>
            {
                if (entry.QuestId == 1)
                {
                    // The quest being run stays.
                    list.Remove(1);
                    list.Move(1, 1);
                    list.Clear();
                    list.Add(Quests(7));
                    return Done();
                }

                stop.Cancel();
                ct.ThrowIfCancellationRequested();
                return Done();
            },
            goOn: false, stop.Token));
        Assert.Equal([(1u, QuestRunState.Done), (7u, QuestRunState.Waiting)], list.Entries.Select(static entry => (entry.QuestId, entry.State)));
    }

    private static QuestRequirement Requirement(uint id) => new(id, $"任务{id}", [], false, 1, false);

    [Fact]
    public void GrandCompany_ChainTakesTheChosenJoinQuest()
    {
        const uint target = 65536 + 900;
        var plan = new QuestChainPlan([Requirement(65536 + 10), Requirement(65536 + 680), Requirement(target)], null);
        Assert.Contains("大国防联军", QuestGrandCompany.Choose(plan, 0, target, Requirement).Blocker);
        Assert.Contains("大国防联军", QuestGrandCompany.Choose(plan, 9, target, Requirement).Blocker);
        // GrandCompany rows: 1 黑涡团 (quest 681), 2 双蛇党 (680), 3 恒辉队 (682).
        foreach (var (company, quest) in new[] { ((byte)1, 681u), ((byte)2, 680u), ((byte)3, 682u) })
        {
            var chosen = QuestGrandCompany.Choose(plan, company, target, Requirement);
            Assert.True(chosen.Ready);
            Assert.Equal([65536u + 10, 65536 + quest, target], chosen.Quests.Select(static q => q.QuestId));
        }

        // Asked for by itself: taken as it is.
        var own = new QuestChainPlan([Requirement(65536 + 682)], null);
        Assert.Same(own, QuestGrandCompany.Choose(own, 0, 65536 + 682, Requirement));
    }

    [Fact]
    public void Settings_UnusableOnesGoBackToTheirDefaults()
    {
        var configuration = new PluginConfiguration
        {
            QuestCombatJob = 8,
            QuestCraftingJob = 16,
            QuestGatheringJob = 18,
            QuestCombatPlugin = (QuestCombatPlugin)99,
            QuestSoloDutyPlugin = (QuestSoloDutyPlugin)99,
            QuestGrandCompany = 4,
            QuestListIds = null!,
        };
        Assert.True(PluginConfigurationMigration.Apply(configuration));
        Assert.Equal((0u, 0u, 0u), (configuration.QuestCombatJob, configuration.QuestCraftingJob, configuration.QuestGatheringJob));
        Assert.Equal(QuestSoloDutyPlugin.Automatic, configuration.QuestSoloDutyPlugin);
        Assert.Equal((QuestCombatPlugin.Automatic, (byte)0), (configuration.QuestCombatPlugin, configuration.QuestGrandCompany));
        Assert.Empty(configuration.QuestListIds);
        Assert.False(PluginConfigurationMigration.Apply(configuration));

        configuration = new PluginConfiguration { QuestCombatJob = 19, QuestCraftingJob = 15, QuestGatheringJob = 17, QuestGrandCompany = 3 };
        Assert.False(PluginConfigurationMigration.Apply(configuration));
        Assert.True(configuration.QuestSkipCutscenes);
        Assert.False(configuration.QuestNeverFly);
    }

    [Fact]
    public void StepTexts_EveryStepTypeHasItsOwnText()
    {
        var types = Enum.GetValues<QuestStepType>().Where(static type => type != QuestStepType.None).ToArray();
        Assert.Equal(types.Length, types.Select(static type => QuestStepTexts.Of(type)).Distinct().Count());
        Assert.DoesNotContain("准备", types.Select(static type => QuestStepTexts.Of(type)));
        Assert.Equal("准备", QuestStepTexts.Of(null));
    }
}
