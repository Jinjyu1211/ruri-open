using System.Collections.Generic;
using System.Numerics;

namespace Ruri.Quests.Model;

/// <summary>One step of a quest sequence, field for field as in the data.</summary>
public sealed record QuestStep
{
    public required QuestStepType Type { get; init; }

    public required uint Territory { get; init; }

    /// <summary>Data id of the object or npc.</summary>
    public uint? Target { get; init; }

    public Vector3? Position { get; init; }

    public uint? TargetTerritory { get; init; }

    public float? StopDistance { get; init; }

    /// <summary>Default: 0.5.</summary>
    public float? NpcWaitDistance { get; init; }

    public float? DelaySecondsAtStart { get; init; }

    public bool? Fly { get; init; }

    public bool Land { get; init; }

    public bool? Mount { get; init; }

    public bool? Sprint { get; init; }

    public bool? DisableNavmesh { get; init; }

    public bool? RestartNavigationIfCancelled { get; init; }

    public bool IgnoreDistanceToObject { get; init; }

    public bool Disabled { get; init; }

    /// <summary>Aetheryte name, see <see cref="IQuestNameResolver"/>.</summary>
    public string? AetheryteShortcut { get; init; }

    public QuestAethernetShortcut? AethernetShortcut { get; init; }

    /// <summary>Aetheryte to attune or register.</summary>
    public string? Aetheryte { get; init; }

    /// <summary>Aethernet shard to attune.</summary>
    public string? AethernetShard { get; init; }

    public uint? AetherCurrentId { get; init; }

    public uint? TaxiStandId { get; init; }

    public uint? ItemId { get; init; }

    public int? ItemCount { get; init; }

    public QuestItemQuality? ItemQuality { get; init; }

    public bool AllowHighQuality { get; init; }

    public bool GroundTarget { get; init; }

    public string? Action { get; init; }

    public string? Emote { get; init; }

    public string? Status { get; init; }

    public QuestChatMessage? ChatMessage { get; init; }

    public QuestEnemySpawnType? EnemySpawnType { get; init; }

    public IReadOnlyList<uint> KillEnemyDataIds { get; init; } = [];

    public IReadOnlyList<QuestCombatTarget> ComplexCombatData { get; init; } = [];

    public QuestCombatItemUse? CombatItemUse { get; init; }

    public float? CombatDelaySecondsAtStart { get; init; }

    public QuestJumpDestination? JumpDestination { get; init; }

    public QuestDutyOptions? DutyOptions { get; init; }

    public QuestSinglePlayerDutyOptions? SinglePlayerDutyOptions { get; init; }

    public QuestPurchaseMenu? PurchaseMenu { get; init; }

    public IReadOnlyList<QuestDialogueChoice> DialogueChoices { get; init; } = [];

    public IReadOnlyList<int> PointMenuChoices { get; init; } = [];

    /// <summary>Quest (short id) accepted by this step instead of the path's own quest.</summary>
    public uint? PickUpQuestId { get; init; }

    public uint? PickUpItemId { get; init; }

    /// <summary>Short id of the quest named as the next one.</summary>
    public uint? NextQuestId { get; init; }

    public IReadOnlyList<QuestGatherItem> ItemsToGather { get; init; } = [];

    /// <summary>Key of a <see cref="QuestGatheringPoint"/>.</summary>
    public uint? GatheringPoint { get; init; }

    /// <summary>Class name or a placeholder such as "ConfiguredCombatJob".</summary>
    public string? TargetClass { get; init; }

    /// <summary>Classes (or "DoH") the quest had to be accepted with.</summary>
    public IReadOnlyList<string> RequiredQuestAcceptedJob { get; init; } = [];

    /// <summary>Classes (or "DoW"/"DoM") one of which has to be active.</summary>
    public IReadOnlyList<string> RequiredCurrentJob { get; init; } = [];

    /// <summary>Six entries, or null when the step has no completion pattern.</summary>
    public IReadOnlyList<QuestVariableFlag?>? CompletionFlags { get; init; }

    /// <summary>Six entries of accepted values, or null when the step has no requirement.</summary>
    public IReadOnlyList<IReadOnlyList<QuestVariableValue>?>? RequiredQuestVariables { get; init; }

    public QuestSkipConditions? SkipConditions { get; init; }
}
