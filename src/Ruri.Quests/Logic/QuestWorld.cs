using System.Collections.Generic;
using System.Numerics;

namespace Ruri.Quests.Logic;

/// <summary>
/// Observed game state the conditions are evaluated against. Null means "not known" and never
/// makes a step skip.
/// </summary>
public sealed record QuestWorld
{
    public uint? Territory { get; init; }

    public Vector3? Position { get; init; }

    /// <summary>The six variables of the step's quest; null when it is not in progress.</summary>
    public IReadOnlyList<byte>? QuestVariables { get; init; }

    /// <summary>Owned items by id; an item that is absent is unknown, so captured items need an entry even at 0.</summary>
    public IReadOnlyDictionary<uint, QuestItemStock>? Items { get; init; }

    /// <summary>
    /// Territories with all aether currents. The caller applies a "never fly" setting and the
    /// special mount 198 of quest 3304.
    /// </summary>
    public IReadOnlySet<uint>? FlyingTerritories { get; init; }

    /// <summary>Aetheryte rows (shards included) the player is attuned to.</summary>
    public IReadOnlySet<uint>? UnlockedAetherytes { get; init; }

    public IReadOnlySet<uint>? UnlockedAetherCurrents { get; init; }

    public IReadOnlySet<uint>? UnlockedTaxiStands { get; init; }

    /// <summary>Whether another aetheryte can be registered as free or favored.</summary>
    public bool? CanRegisterAetheryte { get; init; }

    /// <summary>Short quest ids.</summary>
    public IReadOnlySet<uint>? AcceptedQuests { get; init; }

    /// <summary>Short quest ids.</summary>
    public IReadOnlySet<uint>? CompletedQuests { get; init; }

    /// <summary>ContentFinderCondition ids.</summary>
    public IReadOnlySet<uint>? UnlockedDuties { get; init; }

    /// <summary>ContentFinderCondition ids.</summary>
    public IReadOnlySet<uint>? CompletedDuties { get; init; }

    /// <summary>The company chocobo (mount 1).</summary>
    public bool? ChocoboUnlocked { get; init; }

    public bool? IsDiving { get; init; }

    public bool? IsNewGamePlus { get; init; }

    /// <summary>ClassJob row of the player.</summary>
    public uint? CurrentClassJob { get; init; }

    /// <summary>ClassJob row the quest was accepted with (0 = none recorded).</summary>
    public uint? AcceptedClassJob { get; init; }

    /// <summary>Complete object table by data id: an object that is absent does not exist.</summary>
    public IReadOnlyDictionary<uint, QuestObjectState>? Objects { get; init; }
}

/// <param name="Total">All owned, high quality and collectables included.</param>
/// <param name="HighQuality">Owned in high quality.</param>
public readonly record struct QuestItemStock(int Total, int HighQuality = 0);

public readonly record struct QuestObjectState(bool Targetable, uint NamePlateIconId);

/// <summary>User settings that make steps skip.</summary>
public sealed record QuestSkipOptions
{
    public static readonly QuestSkipOptions None = new();

    public bool SkipAetherCurrents { get; init; }

    public bool SkipHardModePrimals { get; init; }
}
