using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Shared;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>
/// Starts the sniping minigame with it armed to succeed (cn-forks.md CN-5). Off, not available or without effect: the
/// end of the step waits for the player, as for any step done by hand.
/// </summary>
internal sealed class SnipeStepHandler(QuestInteraction interaction, IQuestSnipe? snipe, IQuestNotifier? notifier) : IQuestStepHandler
{
    private static readonly TimeSpan EffectLimit = TimeSpan.FromSeconds(20);

    public int Order => QuestInteractionOrder.Snipe;

    public bool Handles(QuestStepContext context) =>
        snipe is not null && context.Options.AutoSnipe && context.Step is { Type: QuestStepType.Snipe, Target: not null };

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        if (await IsDoneAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Done;
        if (context.Step.Target is not { } target || await snipe!.ArmAsync(ct).ConfigureAwait(false) is not { } armed)
            return LeaveToPlayer(context);
        using (armed)
        {
            var result = await interaction.RunAsync(
                context, new QuestInteractRequest(target) { SkipMarker = InteractStepHandler.SkipsMarker(context), StepIf = context.Step.SkipConditions?.StepIf }, ct)
                .ConfigureAwait(false);
            if (result.Outcome is QuestStepOutcome.Retry)
                return result;
            if (result.Outcome is QuestStepOutcome.Done
                && await QuestStepWaits.UntilAsync(context, token => IsDoneAsync(context, token), EffectLimit, ct).ConfigureAwait(false))
                return QuestStepResult.Done;
        }

        return LeaveToPlayer(context);
    }

    private static async Task<bool> IsDoneAsync(QuestStepContext context, CancellationToken ct) =>
        await QuestStepWaits.HasMovedOnAsync(context, ct).ConfigureAwait(false) || await QuestStepWaits.FlagsMatchAsync(context, ct).ConfigureAwait(false);

    private QuestStepResult LeaveToPlayer(QuestStepContext context)
    {
        notifier?.NeedsPlayer($"「{context.QuestName}」：狙击没能自动完成，请手动完成");
        return QuestStepResult.Done;
    }
}
