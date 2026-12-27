using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Quests;
using Ruri.Ui.Host;

namespace Ruri.UiPreview.Fakes;

/// <summary>Quest page data for screenshots.</summary>
internal sealed class FakeQuestBoard : IQuestBoard
{
    private static readonly QuestListing[] Quests =
    [
        new(70001, "暖阳初照", 91, "战斗精英 魔法导师", "黄金的遗产 主线任务"),
        new(70002, "暖阳下的约定", 92, "战斗精英 魔法导师", "黄金的遗产 主线任务"),
        new(70003, "追寻暖阳的旅人与一个特别长的任务名字", 95, "任意职业", "支线任务 图莱尤拉"),
        new(70004, "暖阳工坊的委托", 80, "能工巧匠", "交易职业任务"),
        new(70005, "暖阳祭的准备", 1, "任意职业", "季节活动"),
        new(70006, "园丁的心事", 60, "园艺工", "职业任务 园艺工"),
    ];

    public QuestSearchIndex? Index { get; } = new(Quests);
    public string? IndexError => null;
    public QuestRunList RunList { get; } = new();
    public QuestProgressView? Progress { get; private set; }
    public string LastMessage { get; private set; } = string.Empty;

    public void Seed(bool running)
    {
        RunList.Add(Quests.Take(4).Select(static quest => (quest.QuestId, quest.Name)).ToArray());
        if (!running)
            return;
        var verdicts = new Dictionary<uint, QuestRunVerdict>
        {
            [70001] = new(QuestRunState.Done, "完成"),
            [70002] = new(QuestRunState.NeedsPlayer, "第 3 步第 2 项：这一步是单人任务战斗，没有可用的战斗插件"),
        };
        _ = RunList.RunAsync(
            (entry, _) => verdicts.TryGetValue(entry.QuestId, out var verdict) ? Task.FromResult(verdict) : new TaskCompletionSource<QuestRunVerdict>().Task,
            goOn: true, CancellationToken.None);
        Progress = new("追寻暖阳的旅人与一个特别长的任务名字", 2, 3, 5, "对话或调查");
        LastMessage = "前往图莱尤拉 帕克提·图里";
    }

    public Task<IReadOnlyDictionary<uint, QuestCondition>> ReadConditionsAsync(IReadOnlyList<uint> quests, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyDictionary<uint, QuestCondition>>(new Dictionary<uint, QuestCondition>
        {
            [70001] = new(QuestPlayState.Completed, "已经完成"),
            [70002] = new(QuestPlayState.Accepted, null, 3),
            [70003] = new(QuestPlayState.Blocked, "要先完成前置任务「暖阳下的约定」"),
            [70004] = new(QuestPlayState.Available),
        });

    public Task<IReadOnlyList<(QuestListing Quest, byte Sequence)>> ReadJournalAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<(QuestListing, byte)>>([(Quests[1], 3), (Quests[5], byte.MaxValue)]);

    public Task<QuestChainPlan> PlanChainAsync(uint quest, CancellationToken cancellationToken)
        => Task.FromResult(new QuestChainPlan([], null));

    public Task<string> RunAsync(CancellationToken cancellationToken, uint? only = null) => throw new NotSupportedException();
}
