using System.Collections.Generic;
using System.Numerics;

namespace Ruri.Quests.Model;

public sealed record QuestSkipConditions
{
    /// <summary>Skips the whole step.</summary>
    public QuestSkipCondition? StepIf { get; init; }

    /// <summary>Skips the teleport.</summary>
    public QuestSkipCondition? AetheryteShortcutIf { get; init; }

    /// <summary>Skips the aethernet trip.</summary>
    public QuestSkipCondition? AethernetShortcutIf { get; init; }
}

/// <summary>Reasons to skip, as listed in the data; see <see cref="Logic.QuestSkipEvaluator"/>.</summary>
public sealed record QuestSkipCondition
{
    public bool Never { get; init; }

    public IReadOnlyList<uint> InTerritory { get; init; } = [];

    public IReadOnlyList<uint> NotInTerritory { get; init; } = [];

    /// <summary>Obsolete for teleports (ignored).</summary>
    public bool? InSameTerritory { get; init; }

    public QuestNearPosition? NearPosition { get; init; }

    public QuestNearPosition? NotNearPosition { get; init; }

    /// <summary>"item" in the data: the step's item; true = not owned, false = owned.</summary>
    public bool? ItemNotInInventory { get; init; }

    public QuestLockState? Flying { get; init; }

    public QuestLockState? Chocobo { get; init; }

    public bool? Diving { get; init; }

    public bool NotTargetable { get; init; }

    public IReadOnlyList<uint> NotNamePlateIconId { get; init; } = [];

    public string? AetheryteUnlocked { get; init; }

    public string? AetheryteLocked { get; init; }

    /// <summary>Short quest ids.</summary>
    public IReadOnlyList<uint> QuestsAccepted { get; init; } = [];

    /// <summary>Short quest ids.</summary>
    public IReadOnlyList<uint> QuestsCompleted { get; init; } = [];

    /// <summary>ContentFinderCondition ids.</summary>
    public IReadOnlyList<uint> DutiesUnlocked { get; init; } = [];

    /// <summary>ContentFinderCondition ids.</summary>
    public IReadOnlyList<uint> DutiesCompleted { get; init; } = [];

    public IReadOnlyList<QuestVariableFlag?>? CompletionFlags { get; init; }

    public bool RequiredQuestVariablesNotMet { get; init; }

    public QuestExtraCondition? ExtraCondition { get; init; }
}

public sealed record QuestNearPosition(Vector3 Position, uint Territory, float MaximumDistance);
