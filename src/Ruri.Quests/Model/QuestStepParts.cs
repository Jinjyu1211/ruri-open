using System.Collections.Generic;
using System.Numerics;

namespace Ruri.Quests.Model;

/// <summary>Aethernet trip by shard names.</summary>
public sealed record QuestAethernetShortcut(string From, string To);

/// <summary>Excel text reference: a text key, a row id, or neither.</summary>
public readonly record struct QuestTextRef(string? Key, uint? RowId)
{
    public bool IsEmpty => Key is null && RowId is null;
}

/// <summary>Answer to one dialogue window.</summary>
public sealed record QuestDialogueChoice
{
    public required QuestDialogueChoiceType Type { get; init; }

    /// <summary>Sheet named for prompt and answer; null when not stated.</summary>
    public string? ExcelSheet { get; init; }

    public QuestTextRef Prompt { get; init; }

    public bool PromptIsRegularExpression { get; init; }

    public QuestTextRef Answer { get; init; }

    public bool AnswerIsRegularExpression { get; init; }

    public bool? Yes { get; init; }

    /// <summary>Data id of the object the choice names.</summary>
    public uint? Target { get; init; }

    public QuestDialogueSpecialCondition? SpecialCondition { get; init; }
}

/// <summary>Text to say, by text key.</summary>
public sealed record QuestChatMessage(string Key);

public sealed record QuestJumpDestination
{
    public required Vector3 Position { get; init; }

    /// <summary>Default: single jump.</summary>
    public QuestJumpType? Type { get; init; }

    /// <summary>Default: 1.</summary>
    public float? StopDistance { get; init; }

    /// <summary>Default: 0.5.</summary>
    public float? DelaySeconds { get; init; }

    public uint? Territory { get; init; }

    public uint? Target { get; init; }
}

public sealed record QuestCombatItemUse(uint ItemId, QuestCombatItemCondition Condition, int? Value);

/// <summary>One enemy of a combat step.</summary>
public sealed record QuestCombatTarget
{
    public required uint Target { get; init; }

    public uint? NameId { get; init; }

    public int? MinimumKillCount { get; init; }

    public uint? RewardItemId { get; init; }

    public int? RewardItemCount { get; init; }

    public uint? ItemId { get; init; }

    public int? ItemUseHealthMaxPercent { get; init; }

    public bool IgnoreQuestMarker { get; init; }

    public IReadOnlyList<QuestVariableFlag?>? CompletionFlags { get; init; }
}

public sealed record QuestDutyOptions
{
    public required uint ContentFinderConditionId { get; init; }

    public bool? Enabled { get; init; }

    public bool LowPriority { get; init; }

    public IReadOnlyList<string> Notes { get; init; } = [];

    public string? TestedAutoDutyVersion { get; init; }

    public string? TestedBossModVersion { get; init; }
}

public sealed record QuestSinglePlayerDutyOptions
{
    public bool? Enabled { get; init; }

    public int? Index { get; init; }

    public uint? Target { get; init; }

    public IReadOnlyList<string> Notes { get; init; } = [];

    public string? TestedBossModVersion { get; init; }
}

/// <summary>Shop row to open ("GilShop" or "SpecialShop").</summary>
public sealed record QuestPurchaseMenu(string ExcelSheet, uint Key);

public sealed record QuestGatherItem
{
    public required uint ItemId { get; init; }

    public required int ItemCount { get; init; }

    public int? Collectability { get; init; }

    public QuestFishingOptions? FishingOptions { get; init; }
}

public sealed record QuestFishingOptions(uint BaitId, QuestHookTypes? NormalHooks, string? Preset);

/// <summary>Bites named under "hookType.normal" in the data.</summary>
public sealed record QuestHookTypes(bool Weak, bool Strong, bool Legendary);
