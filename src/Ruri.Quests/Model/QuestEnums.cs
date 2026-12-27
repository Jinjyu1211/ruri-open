namespace Ruri.Quests.Model;

// Member names are the values used in the data file; the few that cannot be identifiers are
// mapped in QuestDataReader.

public enum QuestStepType
{
    None,
    Interact,
    AcceptQuest,
    CompleteQuest,
    WalkTo,
    Combat,
    UseItem,
    Craft,
    Action,
    SinglePlayerDuty,
    Gather,
    Duty,
    Emote,
    Jump,
    AttuneAethernetShard,
    AttuneAetheryte,
    AttuneAetherCurrent,
    EquipItem,
    WaitForNpcAtPosition,
    PurchaseItem,
    SwitchClass,
    UnlockTaxiStand,
    Say,
    EquipRecommended,
    UpdateGearset,
    Instruction,
    CreateGearset,
    Snipe,
    Fish,
    WaitForManualProgress,
    Dive,
    RegisterFreeOrFavoredAetheryte,
    StatusOff,
    UnequipItem,
    CleanUpOtherQuests,
}

public enum QuestEnemySpawnType
{
    AfterInteraction,
    AutoOnEnterArea,
    OverworldEnemies,
    AfterItemUse,
    FinishCombatIfAny,
    FateEnemies,
    AfterEmote,
    AfterAction,
}

public enum QuestDialogueChoiceType
{
    List,
    YesNo,
}

public enum QuestDialogueSpecialCondition
{
    NoDutyActions,
}

public enum QuestJumpType
{
    SingleJump,
    RepeatedJumps,
}

public enum QuestCombatItemCondition
{
    Incapacitated,

    /// <summary>"Health%" in the data.</summary>
    HealthPercent,

    MissingStatus,
}

public enum QuestItemQuality
{
    /// <summary>"HQ" in the data.</summary>
    HighQuality,
}

/// <summary>Unlock state a condition asks for (flying, chocobo).</summary>
public enum QuestLockState
{
    Unlocked,
    Locked,
}

/// <summary>Named conditions, see <see cref="Logic.QuestExtraConditions"/>.</summary>
public enum QuestExtraCondition
{
    NewGamePlus,
    NotNewGamePlus,
    DockStorehouse,
    WakingSandsSolar,
    WakingSandsMainArea,
    RisingStonesSolar,
    RoguesGuild,
    NotRoguesGuild,
    CostaDelSol,
}

public enum QuestFlagMode
{
    /// <summary>Every bit of the pattern is set in the variable (default).</summary>
    Bits,

    /// <summary>The given nibbles are equal to the pattern.</summary>
    Exact,
}
