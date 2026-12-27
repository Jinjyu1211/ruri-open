using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Combat;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Shared;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>Makes the enemies of a step appear and fights them.</summary>
internal sealed class CombatStepHandler(
    QuestInteraction interaction, IQuestCombatGame combatGame, UseItemStepHandler items, ActionStepHandler actions, EmoteStepHandler emotes) : IQuestStepHandler
{
    /// <summary>Mounts whose own actions do the fighting.</summary>
    private const uint MagitekArmour = 128;
    private const uint FightingMount = 147;

    /// <summary>The fight itself waits for the enemies; this only keeps it from looking too early.</summary>
    private static readonly TimeSpan SpawnTime = TimeSpan.FromSeconds(0.5);

    public int Order => QuestInteractionOrder.Combat;

    public bool Handles(QuestStepContext context) => context.Step.Type is QuestStepType.Combat;

    public async Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
    {
        var step = context.Step;
        if (step.EnemySpawnType is not { } spawn)
            return QuestStepResult.Failed("数据没有写敌人怎么出现");
        // Enemies are not woken when nobody fights them.
        if (await interaction.Fight.WhyNotAsync(ct).ConfigureAwait(false) is { } why)
            return QuestStepResult.NeedsPlayer(why);
        var mount = await combatGame.ViewAsync(ct).ConfigureAwait(false) is { } view ? view.MountId : 0;
        if (mount is not (MagitekArmour or FightingMount) && !await QuestStepWaits.DismountAsync(context, ct).ConfigureAwait(false))
            return QuestStepResult.Retry("没能下坐骑");
        if (step.CombatDelaySecondsAtStart is { } delay)
            await context.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);

        var woken = await WakeAsync(context, spawn, ct).ConfigureAwait(false);
        // A missing object: the enemies may be there already.
        if (woken.Outcome is not (QuestStepOutcome.Done or QuestStepOutcome.Skipped))
            return woken;
        return await interaction.Fight.FightStepAsync(context, ct).ConfigureAwait(false);
    }

    private async Task<QuestStepResult> WakeAsync(QuestStepContext context, QuestEnemySpawnType spawn, CancellationToken ct)
    {
        var step = context.Step;
        // A step that is done again in the middle of its fight goes straight on with it.
        if ((await context.Game.StateAsync(ct).ConfigureAwait(false)).HasFlag(QuestPlayerState.InCombat))
            return QuestStepResult.Done;
        QuestStepResult result;
        switch (spawn)
        {
            case QuestEnemySpawnType.AfterInteraction:
                if (step.Target is not { } target)
                    return QuestStepResult.Failed("数据没有写要和什么交互");
                result = await interaction.RunAsync(
                    context, new QuestInteractRequest(target) { SkipMarker = true, StartsFight = true }, ct).ConfigureAwait(false);
                break;
            case QuestEnemySpawnType.AfterItemUse:
                result = await items.RunAsync(context, true, ct).ConfigureAwait(false);
                break;
            case QuestEnemySpawnType.AfterAction:
                result = await actions.RunAsync(context, true, ct).ConfigureAwait(false);
                break;
            case QuestEnemySpawnType.AfterEmote:
                result = await emotes.RunAsync(context, true, ct).ConfigureAwait(false);
                break;
            case QuestEnemySpawnType.AutoOnEnterArea when step.CombatDelaySecondsAtStart is null:
                result = QuestStepResult.Done;
                break;
            default:
                return QuestStepResult.Done;
        }

        if (result.Outcome is QuestStepOutcome.Done)
            await context.Delay(SpawnTime, ct).ConfigureAwait(false);
        return result;
    }
}
