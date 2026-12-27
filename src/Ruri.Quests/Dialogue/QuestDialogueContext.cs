using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;

namespace Ruri.Quests.Dialogue;

/// <summary>What the player lets ruri answer.</summary>
public sealed record QuestDialogueOptions
{
    /// <summary>Click through talk windows.</summary>
    public bool AdvanceTalk { get; init; } = true;

    /// <summary>Skip cutscenes (and the talk inside them).</summary>
    public bool SkipCutscenes { get; init; } = true;

    /// <summary>Pick the answers of quest dialogues; off = the player picks them.</summary>
    public bool AnswerDialogue { get; init; } = true;

    /// <summary>Hand in high quality items when the window offers no normal quality.</summary>
    public bool AllowHighQuality { get; init; } = true;

    /// <summary>Confirm the start of solo quest battles.</summary>
    public bool StartSoloDuties { get; init; } = true;

    /// <summary>Difficulty for solo quest battles (2 = very easy); null = what the window starts with.</summary>
    public int? SoloDutyDifficulty { get; init; }

    /// <summary>Answer of the "use a free teleport ticket" prompt.</summary>
    public bool UseAetheryteTickets { get; init; }

    /// <summary>Close help and tutorial windows and the credits.</summary>
    public bool CloseHelpWindows { get; init; } = true;

    /// <summary>Name for the company chocobo; null = the player types it.</summary>
    public string? ChocoboName { get; init; }
}

/// <summary>Quest and step whose windows are answered.</summary>
public sealed record QuestDialogueContext
{
    public required QuestElementId Quest { get; init; }

    public int Sequence { get; init; }

    public int StepIndex { get; init; }

    public QuestStep? Step { get; init; }

    /// <summary>All steps of the sequence.</summary>
    public IReadOnlyList<QuestStep> SequenceSteps { get; init; } = [];

    /// <summary>Choices of other quests the step may run into (the first talk of a quest about to be accepted).</summary>
    public IReadOnlyList<(QuestElementId Quest, QuestDialogueChoice Choice)> ExtraChoices { get; init; } = [];

    /// <summary>Further quests that may be picked in an NPC's list and accepted.</summary>
    public IReadOnlyList<QuestElementId> OtherQuests { get; init; } = [];

    /// <summary>Territory the step leads to, when the steps do not state it.</summary>
    public uint? TravelTerritory { get; init; }

    /// <summary>Aetheryte row of a registration step.</summary>
    public uint? AetheryteId { get; init; }

    public QuestDialogueOptions Options { get; init; } = new();

    /// <summary>Distinguishes steps, for counters that live as long as a step.</summary>
    public (QuestElementId Quest, int Sequence, int StepIndex) Key => (Quest, Sequence, StepIndex);

    /// <summary>Quests that may be picked in lists, accepted and handed in, in order of preference.</summary>
    public IEnumerable<QuestElementId> Quests
    {
        get
        {
            yield return Quest;
            if (Step?.PickUpQuestId is { } pickUp && QuestElementId.FromQuestRow(pickUp) is { } accepted)
                yield return accepted;
            if (Step?.NextQuestId is { } next && QuestElementId.FromQuestRow(next) is { } following)
                yield return following;
            foreach (var quest in OtherQuests)
                yield return quest;
        }
    }

    /// <summary>Territory the step travels to: its own target, else the one of the step before.</summary>
    public uint? Destination
    {
        get
        {
            if (TravelTerritory is { } known)
                return known;
            if (Step?.TargetTerritory is { } own)
                return own;
            // All steps done (or no step): the last one; otherwise the one before.
            var previous = Step is null || StepIndex >= SequenceSteps.Count ? SequenceSteps.Count - 1 : StepIndex - 1;
            return previous >= 0 ? SequenceSteps[previous].TargetTerritory : null;
        }
    }

    /// <summary>The step names a high quality item.</summary>
    public bool NeedsHighQuality => Step?.ItemQuality == QuestItemQuality.HighQuality;

    public static QuestDialogueContext FromStep(QuestStepContext step, QuestDialogueOptions options)
    {
        ArgumentNullException.ThrowIfNull(step);
        ArgumentNullException.ThrowIfNull(options);
        return new QuestDialogueContext
        {
            Quest = step.Quest,
            Sequence = step.Sequence,
            StepIndex = step.StepIndex,
            Step = step.Step,
            SequenceSteps = step.SequenceSteps,
            AetheryteId = step.Step.Aetheryte is { } name ? step.Names.Aetheryte(name) : null,
            Options = options with
            {
                SkipCutscenes = step.Options.SkipCutscenes,
                UseAetheryteTickets = step.Options.UseAetheryteTickets,
                ChocoboName = step.Options.ChocoboName,
            },
        };
    }

    /// <summary>Choices of the first sequence of a path, for <see cref="ExtraChoices"/>.</summary>
    public static IReadOnlyList<(QuestElementId Quest, QuestDialogueChoice Choice)> FirstTalk(QuestPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.StepsOf(0).SelectMany(static step => step.DialogueChoices).Select(choice => (path.Id, choice)).ToArray();
    }
}

/// <summary>Whether an aetheryte can be registered as a favourite or a free destination.</summary>
public enum QuestAetheryteSlot
{
    None,
    FreeWithToken,
    Favourite,
}

/// <summary>Game state the answers depend on, read together with the window.</summary>
public sealed record QuestWindowState
{
    /// <summary>Base id of the player's target; 0 = none.</summary>
    public uint TargetBaseId { get; init; }

    /// <summary>The duty action buttons are shown; null = not readable.</summary>
    public bool? DutyActions { get; init; }

    public bool InCutscene { get; init; }

    public bool InSoloDuty { get; init; }

    /// <summary>The residential ward list is open.</summary>
    public bool HousingBlocksOpen { get; init; }

    /// <summary>Ruri has ordered something in a shop and waits for it.</summary>
    public bool PurchasePending { get; init; }

    /// <summary>What ruri has ordered in the grand company's shop; null = nothing.</summary>
    public QuestExchangeOrder? ExchangeOrder { get; init; }

    /// <summary>Chocobo name ruri has just typed; null = none.</summary>
    public string? TypedName { get; init; }

    /// <summary>Ruri has pressed "accept" for a quest of the step and waits for it.</summary>
    public bool AcceptPending { get; init; }

    /// <summary>Ruri has put a high quality item into the hand-in window.</summary>
    public bool HighQualityOffered { get; init; }

    /// <summary>Ruri has used Return within the last seconds.</summary>
    public bool ReturnRequested { get; init; }

    public QuestAetheryteSlot AetheryteSlot { get; init; }
}

public enum QuestListKind
{
    SelectString,
    SelectIconString,
    CutSceneSelectString,
}

/// <summary>An open list window.</summary>
/// <param name="Prompt">Question above the list; null or empty = none.</param>
/// <param name="Title">Title of an icon list (allied society quest lists have one).</param>
public sealed record QuestListWindow(QuestListKind Kind, string? Prompt, IReadOnlyList<string> Entries, string? Title = null);

public enum QuestAnswerKind
{
    /// <summary>Not answered: nothing allowed matches.</summary>
    Refuse,

    /// <summary>Entry <see cref="QuestAnswer.Index"/> of a list, or 0 = yes / 1 = no.</summary>
    Press,

    /// <summary>Start the solo battle; <see cref="QuestAnswer.Index"/> is the difficulty (0 = normal).</summary>
    StartSoloDuty,
}

/// <param name="Why">Plain Chinese: what was answered, or why not.</param>
public readonly record struct QuestAnswer(QuestAnswerKind Kind, int Index, string Why)
{
    public static QuestAnswer Refuse(string why) => new(QuestAnswerKind.Refuse, -1, why);

    public static QuestAnswer Press(int index, string why) => new(QuestAnswerKind.Press, index, why);
}
