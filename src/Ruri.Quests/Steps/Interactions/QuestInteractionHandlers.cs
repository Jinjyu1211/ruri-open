using System;
using System.Collections.Generic;
using Ruri.Quests.Combat;
using Ruri.Quests.Dialogue;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;

namespace Ruri.Quests.Steps.Interactions;

/// <summary>What the interaction handlers work with.</summary>
public sealed record QuestInteractionServices
{
    public required IQuestInteractionGame Game { get; init; }

    public required IQuestCombatGame CombatGame { get; init; }

    public required IQuestFight Fight { get; init; }

    public required IQuestDuty Duties { get; init; }

    public required IQuestSoloDuty SoloDuty { get; init; }

    public required IQuestTextSource Texts { get; init; }

    public IQuestNextSink? Next { get; init; }

    public IQuestNotifier? Notifier { get; init; }

    /// <summary>Null = the player always plays the sniping minigame.</summary>
    public IQuestSnipe? Snipe { get; init; }

    public Func<QuestInteractionSettings> Settings { get; init; } = static () => new QuestInteractionSettings();
}

/// <summary>
/// All step handlers of this part, for the quest runner. Waiting for an npc and for the player is part of
/// <see cref="Shared.QuestWaitAtEndHandler"/>.
/// </summary>
public static class QuestInteractionHandlers
{
    public static IReadOnlyList<IQuestStepHandler> Create(QuestInteractionServices services)
    {
        var interaction = new QuestInteraction(services.Game, services.Fight);
        var soloDuty = new SoloDutyState(services.Duties, services.SoloDuty, services.Settings);
        var items = new UseItemStepHandler(interaction, soloDuty);
        var actions = new ActionStepHandler(interaction);
        var emotes = new EmoteStepHandler(interaction, soloDuty);
        return
        [
            new EquipRecommendedStepHandler(true, services.Settings),
            new NotificationStepHandler(soloDuty, services.Notifier, services.Settings, services.Snipe is not null),
            new NextQuestStepHandler(services.Next),
            new AttuneStepHandler(interaction, QuestStepType.AttuneAetherCurrent),
            new AttuneStepHandler(interaction, QuestStepType.AttuneAethernetShard),
            new AttuneStepHandler(interaction, QuestStepType.AttuneAetheryte),
            new AttuneStepHandler(interaction, QuestStepType.RegisterFreeOrFavoredAetheryte),
            new CombatStepHandler(interaction, services.CombatGame, items, actions, emotes),
            new DutyStepHandler(services.Duties, services.Settings),
            new SoloDutyArmStepHandler(soloDuty),
            emotes,
            actions,
            new StatusOffStepHandler(),
            new InteractStepHandler(interaction, services.Settings, soloDuty),
            new PurchaseItemStepHandler(),
            new SnipeStepHandler(interaction, services.Snipe, services.Notifier),
            new JumpStepHandler(),
            new DiveStepHandler(services.Game),
            new SayStepHandler(interaction, services.Texts),
            items,
            new EquipItemStepHandler(services.Game),
            new UnequipItemStepHandler(services.Game),
            new EquipRecommendedStepHandler(false, services.Settings),
            new SoloDutyStepHandler(soloDuty, interaction),
        ];
    }
}
