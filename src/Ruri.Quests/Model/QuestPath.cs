using System.Collections.Generic;
using System.Linq;

namespace Ruri.Quests.Model;

/// <summary>All steps of one quest element.</summary>
public sealed record QuestPath
{
    public required QuestElementId Id { get; init; }

    /// <summary>English quest name from the export (not for display).</summary>
    public required string NameEn { get; init; }

    /// <summary>Expansion and category the path is filed under.</summary>
    public required string Group { get; init; }

    /// <summary>The data marks the whole path as not usable.</summary>
    public bool Disabled { get; init; }

    /// <summary>False on quests marked as not interruptible; null when not stated.</summary>
    public bool? Interruptible { get; init; }

    /// <summary>Sequences in ascending order.</summary>
    public required IReadOnlyList<QuestSequence> Sequences { get; init; }

    public QuestSequence? FindSequence(int sequence) =>
        Sequences.FirstOrDefault(entry => entry.Sequence == sequence);

    /// <summary>Steps of a sequence; empty when the sequence is unknown or has no steps.</summary>
    public IReadOnlyList<QuestStep> StepsOf(int sequence) => FindSequence(sequence)?.Steps ?? [];
}

/// <summary>Steps for one quest sequence (0 = not accepted yet, 255 = ready to hand in).</summary>
/// <param name="HasSteps">False when the data lists the sequence without a step list.</param>
public sealed record QuestSequence(int Sequence, IReadOnlyList<QuestStep> Steps, bool HasSteps);

/// <summary>Position of a step in the library.</summary>
public readonly record struct QuestStepRef(QuestElementId Quest, int Sequence, int Index);
