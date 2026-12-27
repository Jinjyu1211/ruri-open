using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;

namespace Ruri.Quests.Steps.Shared;

/// <summary>The shared step handlers, ready for the runner.</summary>
public static class QuestSharedSteps
{
    /// <param name="all">All handlers of the runner; a gather step runs its travel steps through them.</param>
    /// <param name="fightOff">Ends a fight that keeps a step from going on; null = only retry.</param>
    public static IReadOnlyList<IQuestStepHandler> Create(
        QuestPathLibrary library,
        Func<IReadOnlyList<IQuestStepHandler>> all,
        Func<QuestStepContext, CancellationToken, Task<QuestStepResult>>? fightOff = null)
    {
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(all);
        var rewards = new QuestRewardHandler();
        return
        [
            new QuestAlliedMountHandler(library.Get),
            new QuestGatheringWindowHandler(),
            new QuestCleanUpHandler(),
            new QuestSkipCheckHandler(),
            rewards,
            Guarded(new QuestSwitchClassHandler()),
            Guarded(new QuestAcceptJobHandler()),
            Guarded(new QuestGearsetHandler()),
            Guarded(new QuestAetheryteShortcutHandler()),
            new QuestGatherHandler(
                id => library.TryGetGatheringPoint(id, out var point) ? point : null,
                library.GatheringPointsWithQuestItem,
                all),
            Guarded(new QuestAethernetHandler()),
            new QuestStartDelayHandler(),
            Guarded(new QuestMoveHandler()),
            new QuestCraftHandler(),
            new QuestFishHandler(),
            Guarded(new QuestWaitAtEndHandler(rewards)),
        ];

        IQuestStepHandler Guarded(IQuestStepHandler inner) => fightOff is null ? inner : new QuestFightOffHandler(inner, fightOff);
    }
}

/// <summary>Ends the fight that cut a part off before the step is done again.</summary>
internal sealed class QuestFightOffHandler(
    IQuestStepHandler inner, Func<QuestStepContext, CancellationToken, Task<QuestStepResult>> fightOff) : IQuestStepHandler
{
    public int Order => inner.Order;

    public bool Handles(QuestStepContext context) => inner.Handles(context);

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        var result = await inner.RunAsync(context, ct).ConfigureAwait(false);
        if (result.Outcome != QuestStepOutcome.Retry)
            return result;
        var state = await context.Game.StateAsync(ct).ConfigureAwait(false);
        if (!state.HasFlag(QuestPlayerState.InCombat)
            || (state & (QuestPlayerState.InFlight | QuestPlayerState.InDuty | QuestPlayerState.Dead)) != 0)
            return result;
        await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false);
        var fought = await fightOff(context, ct).ConfigureAwait(false);
        return fought.Outcome is QuestStepOutcome.NeedsPlayer or QuestStepOutcome.Failed ? fought : result;
    }
}
