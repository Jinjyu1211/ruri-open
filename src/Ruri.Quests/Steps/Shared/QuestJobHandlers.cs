using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Shared;

/// <summary>Changes to the class a step names and waits until the player has it.</summary>
public sealed class QuestSwitchClassHandler : IQuestStepHandler
{
    public int Order => QuestStepOrder.SwitchClass;

    public bool Handles(QuestStepContext context) => context.Step.Type == QuestStepType.SwitchClass;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step.TargetClass is not { } name)
            return QuestStepResult.Failed("数据没有写要换成哪个职业");
        if (await QuestJobs.ResolveAsync(context, name, ct).ConfigureAwait(false) is { } job)
            return await QuestJobs.EnsureAsync(context, job, ct).ConfigureAwait(false) is { } why
                ? await QuestJobs.RefusedAsync(context, why, ct).ConfigureAwait(false)
                : QuestStepResult.Done;
        return name switch
        {
            // Without a recorded class the quest does not depend on one.
            "QuestStartJob" => QuestStepResult.Done,
            "ConfiguredCombatJob" => QuestStepResult.NeedsPlayer("没有设置做任务用的战斗职业"),
            "ConfiguredCraftingJob" => QuestStepResult.NeedsPlayer("没有设置做任务用的制作职业"),
            "ConfiguredGatheringJob" => QuestStepResult.NeedsPlayer("没有设置做任务用的采集职业"),
            _ => QuestStepResult.Failed($"认不出职业 {name}"),
        };
    }
}

/// <summary>Changes to a class that can accept the quest.</summary>
public sealed class QuestAcceptJobHandler : IQuestStepHandler
{
    public int Order => QuestStepOrder.AcceptJob;

    // A quest bound to a class refuses its talks and fights on another one as well (2026-11-24, quest 318).
    public bool Handles(QuestStepContext context) => context.Step.Type == QuestStepType.AcceptQuest
        || (context.Sequence != 0 && context.Step is
        {
            Type: QuestStepType.Interact or QuestStepType.CompleteQuest or QuestStepType.SinglePlayerDuty or QuestStepType.Combat,
            TargetClass: null, RequiredCurrentJob.Count: 0,
        });

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        var quest = context.Step.PickUpQuestId is { } other ? QuestElementId.FromQuestRow(other) : context.Quest;
        if (quest is not { } id
            || await context.Game.AcceptJobsAsync(id, ct).ConfigureAwait(false) is not { } allowed)
            return QuestStepResult.Done;
        if (allowed.Count == 0)
            return QuestStepResult.NeedsPlayer("没有能接这个任务的职业套装");
        var current = (await context.Game.JobAsync(ct).ConfigureAwait(false)).ClassJob;
        if (QuestJobs.ChooseForAccept(allowed, current, context.Options) is not { } job)
            return QuestStepResult.Done;
        return await QuestJobs.EnsureAsync(context, job, ct).ConfigureAwait(false) is { } why
            ? await QuestJobs.RefusedAsync(context, why, ct).ConfigureAwait(false)
            : QuestStepResult.Done;
    }
}

/// <summary>Saves the worn gear as a new gear set, or over the current one.</summary>
public sealed class QuestGearsetHandler : IQuestStepHandler
{
    private static readonly TimeSpan CalmLimit = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SaveTime = TimeSpan.FromSeconds(5);

    public int Order => QuestStepOrder.Gearset;

    public bool Handles(QuestStepContext context) =>
        context.Step.Type is QuestStepType.CreateGearset or QuestStepType.UpdateGearset;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        var create = context.Step.Type == QuestStepType.CreateGearset;
        // The quest's weapon is not there (any more): another class's set must not be written over (2026-11-24, quest 3250).
        if (context.Step.TargetClass is null && await QuestJobs.IsOtherClassAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        if (!await QuestStepWaits.FreeOfAsync(context, QuestStepWaits.Busy | QuestPlayerState.InCombat, CalmLimit, ct).ConfigureAwait(false))
            return QuestStepResult.Retry("在战斗或忙碌中，存不了套装");
        // Only the gear set of the worn class may be written over.
        if (!create && context.Step.TargetClass is { } name
            && await QuestJobs.ResolveAsync(context, name, ct).ConfigureAwait(false) is { } job
            && await QuestJobs.EnsureAsync(context, job, ct).ConfigureAwait(false) is { } why)
            return QuestStepResult.Failed(why);
        if (!await context.Game.SaveGearsetAsync(create, ct).ConfigureAwait(false))
            return QuestStepResult.Failed(create ? "没能新建套装（套装位可能满了）" : "没能更新套装");
        await context.Delay(SaveTime, ct).ConfigureAwait(false);
        return QuestStepResult.Done;
    }
}
