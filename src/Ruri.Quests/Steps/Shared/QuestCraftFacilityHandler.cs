using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Shared;

/// <summary>
/// Some quest recipes can only be made under a status an npc gives for a while ("制作设施"). When it is
/// missing, the npc that was talked to last is visited again; it gives the status (and lost
/// materials) back. Seen 2026-11-24 with quest 1487.
/// </summary>
public sealed class QuestCraftFacilityHandler(
    QuestPathLibrary library, Func<IReadOnlyList<IQuestStepHandler>> all, Func<uint, uint> requiredStatus) : IQuestStepHandler
{
    private static readonly TimeSpan StatusLimit = TimeSpan.FromSeconds(30);

    public int Order => QuestStepOrder.Craft - 5;

    public bool Handles(QuestStepContext context) => context.Step.Type == QuestStepType.Craft;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (context.Step.ItemId is not { } item || requiredStatus(item) is not (> 0 and var status)
            || await context.Game.HasStatusAsync(status, ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        if ((await context.Game.ItemStockAsync(item, ct).ConfigureAwait(false)).Total >= (context.Step.ItemCount ?? 1))
            return QuestStepResult.Done;
        if (FindGiver(context) is not { } giver)
            return QuestStepResult.NeedsPlayer("这个配方要先和制作设施的管理员对话，数据里找不到是谁");

        context.Report("制作设施的状态没了，再去找管理员");
        // The npc only needs a talk; the parts of that step that wait for the quest to move on do not apply.
        var talk = context with
        {
            Step = giver with { CompletionFlags = null, RequiredQuestVariables = null, SkipConditions = null, TargetTerritory = null },
        };
        context.Windows.SetStep(talk);
        try
        {
            foreach (var handler in all())
            {
                if (handler.Order is QuestStepOrder.SkipCheck or QuestStepOrder.WaitAtEnd || !handler.Handles(talk))
                    continue;
                var result = await handler.RunAsync(talk, ct).ConfigureAwait(false);
                if (result.Outcome is QuestStepOutcome.Failed or QuestStepOutcome.NeedsPlayer or QuestStepOutcome.Retry)
                    return result;
            }

            return await QuestStepWaits.UntilAsync(
                    context, token => context.Game.HasStatusAsync(status, token), StatusLimit, ct).ConfigureAwait(false)
                ? QuestStepResult.Done
                : QuestStepResult.Failed("和管理员对话后没有得到制作设施的状态");
        }
        finally
        {
            context.Windows.SetStep(context);
        }
    }

    /// <summary>The last npc or object dealt with before this step.</summary>
    private QuestStep? FindGiver(QuestStepContext context)
    {
        static bool IsTalk(QuestStep step) => step is { Type: QuestStepType.Interact, Target: not null, Position: not null };
        if (context.SequenceSteps.Take(context.StepIndex).LastOrDefault(IsTalk) is { } before)
            return before;
        var path = library.Get(context.Quest);
        for (var sequence = context.Sequence - 1; path is not null && sequence >= 0; sequence--)
        {
            if (path.StepsOf(sequence).LastOrDefault(IsTalk) is { } step)
                return step;
        }

        return null;
    }
}
