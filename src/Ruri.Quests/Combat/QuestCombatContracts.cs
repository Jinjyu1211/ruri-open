using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Model;

namespace Ruri.Quests.Combat;

public enum QuestCombatUnitKind
{
    Other,

    /// <summary>A normal enemy.</summary>
    Combatant,

    /// <summary>A part of a bigger enemy.</summary>
    Part,
}

/// <summary>A loaded battle npc.</summary>
public sealed record QuestCombatUnit
{
    public required ulong Id { get; init; }

    public required uint BaseId { get; init; }

    public uint NameId { get; init; }

    public QuestCombatUnitKind Kind { get; init; } = QuestCombatUnitKind.Combatant;

    public required Vector3 Position { get; init; }

    public float HitboxRadius { get; init; }

    public bool Dead { get; init; }

    public bool Targetable { get; init; } = true;

    /// <summary>0 = not part of a FATE.</summary>
    public uint FateId { get; init; }

    public bool InCombat { get; init; }

    public bool TargetsPlayer { get; init; }

    /// <summary>On the player's enmity list.</summary>
    public bool HatesPlayer { get; init; }

    public uint NamePlateIconId { get; init; }

    public float HealthPercent { get; init; } = 100;

    public bool Incapacitated { get; init; }

    public IReadOnlyCollection<uint> Statuses { get; init; } = [];
}

/// <summary>What a fight looks like at one moment.</summary>
public sealed record QuestCombatView
{
    public required Vector3 Position { get; init; }

    public float HitboxRadius { get; init; } = 0.5f;

    public uint Territory { get; init; }

    public uint MountId { get; init; }

    /// <summary>Physical or magical ranged, or healer.</summary>
    public bool IsRanged { get; init; }

    public bool InCombat { get; init; }

    public bool Casting { get; init; }

    public bool Dead { get; init; }

    /// <summary>The player stands in a FATE whose level limit is below the player's level and is not synced.</summary>
    public bool NeedsLevelSync { get; init; }

    public ulong? TargetId { get; init; }

    public IReadOnlyList<QuestCombatUnit> Units { get; init; } = [];

    public QuestCombatUnit? Find(ulong? id) => id is { } known ? Units.FirstOrDefault(unit => unit.Id == known) : null;
}

/// <summary>What fights read from and do in the game. Implementations marshal to the game thread.</summary>
public interface IQuestCombatGame
{
    /// <summary>Null while the player is not loaded.</summary>
    Task<QuestCombatView?> ViewAsync(CancellationToken ct);

    Task<bool> SetTargetAsync(ulong? unitId, CancellationToken ct);

    /// <summary>True as well when it cannot be decided.</summary>
    Task<bool> HasLineOfSightAsync(ulong unitId, CancellationToken ct);

    Task<bool> UseItemOnTargetAsync(uint itemId, CancellationToken ct);

    /// <summary>Starts walking and returns at once.</summary>
    /// <param name="findPath">False goes in a straight line.</param>
    Task<bool> StartMoveAsync(Vector3 position, float stopDistance, bool findPath, CancellationToken ct);

    Task<bool> IsMovingAsync(CancellationToken ct);

    Task StopMoveAsync();

    /// <summary>Starts auto-attacking the target.</summary>
    Task<bool> AttackAsync(CancellationToken ct);

    Task<bool> LevelSyncAsync(CancellationToken ct);
}

public enum QuestCombatModuleKind
{
    /// <summary>The first one that is loaded and can play the current job.</summary>
    Automatic,

    /// <summary>No fighting; fights are left to the player.</summary>
    None,
    PromeRotation,
    RotationSolver,
    BossMod,
    WrathCombo,
    AEAssist,
}

/// <summary>A rotation plugin. Ruri chooses the targets; the module only attacks them.</summary>
public interface IQuestCombatModule
{
    QuestCombatModuleKind Kind { get; }

    string Name { get; }

    /// <summary>Loaded and able to play the current job.</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct);

    /// <summary>Null on success, otherwise why not.</summary>
    Task<string?> StartAsync(CancellationToken ct);

    /// <summary>Called while a target is attacked; null while the module still runs, otherwise why it lost control.</summary>
    Task<string?> UpdateAsync(CancellationToken ct);

    /// <summary>Gives back everything <see cref="StartAsync"/> took. Safe to call when not started.</summary>
    Task StopAsync();

    bool CanAttack(QuestCombatUnit unit) => true;
}

/// <summary>Picks the rotation plugin for a fight.</summary>
public sealed class QuestCombatModuleSelector
{
    /// <summary>Order of the automatic choice.</summary>
    public static readonly IReadOnlyList<QuestCombatModuleKind> Preference =
    [
        QuestCombatModuleKind.PromeRotation,
        QuestCombatModuleKind.RotationSolver,
        QuestCombatModuleKind.BossMod,
        QuestCombatModuleKind.WrathCombo,
        QuestCombatModuleKind.AEAssist,
    ];

    private readonly IReadOnlyList<IQuestCombatModule> _modules;
    private readonly Func<QuestCombatModuleKind> _setting;

    public QuestCombatModuleSelector(IEnumerable<IQuestCombatModule> modules, Func<QuestCombatModuleKind>? setting = null)
    {
        _modules = modules.OrderBy(static module => Rank(module.Kind)).ToArray();
        _setting = setting ?? (static () => QuestCombatModuleKind.Automatic);
    }

    /// <summary>The module, or why there is none.</summary>
    public async Task<(IQuestCombatModule? Module, string Why)> SelectAsync(CancellationToken ct)
    {
        var setting = _setting();
        if (setting is QuestCombatModuleKind.None)
            return (null, "设置里没有选战斗插件，请自己打");
        foreach (var module in _modules)
        {
            if (setting is not QuestCombatModuleKind.Automatic && module.Kind != setting)
                continue;
            if (await module.IsAvailableAsync(ct).ConfigureAwait(false))
                return (module, string.Empty);
            if (setting is not QuestCombatModuleKind.Automatic)
                return (null, $"{module.Name} 没有加载，或没有当前职业的循环，请自己打");
        }

        return (null, "没有可用的战斗插件（PromeRotation、RotationSolver、BossMod、WrathCombo、AEAssist），请自己打");
    }

    private static int Rank(QuestCombatModuleKind kind)
    {
        for (var index = 0; index < Preference.Count; index++)
        {
            if (Preference[index] == kind)
                return index;
        }

        return Preference.Count;
    }
}

/// <summary>What one fight is about.</summary>
public sealed record QuestCombatData
{
    public QuestElementId? Quest { get; init; }

    public byte Sequence { get; init; }

    /// <summary>Null = the player was attacked in between; ends with the fight.</summary>
    public QuestEnemySpawnType? Spawn { get; init; }

    public IReadOnlyList<uint> KillEnemyDataIds { get; init; } = [];

    public IReadOnlyList<QuestCombatTarget> Targets { get; init; } = [];

    public QuestCombatItemUse? ItemUse { get; init; }

    public IReadOnlyList<QuestVariableFlag?>? CompletionFlags { get; init; }

    public bool IsLastStep { get; init; }

    /// <summary>Only ends the fight that is going on.</summary>
    public bool EndsWithCombat => Spawn is null or QuestEnemySpawnType.FinishCombatIfAny;

    public bool HasCompletionFlags =>
        Quest is { Kind: QuestElementKind.Quest }
        && CompletionFlags is { Count: QuestVariableCount.Value } flags && flags.Any(static flag => flag is not null);

    /// <summary>The unit is one of the quest's enemies, whatever its state.</summary>
    public bool IsObjective(QuestCombatUnit unit) =>
        KillEnemyDataIds.Contains(unit.BaseId)
        || Targets.Any(target => target.Target == unit.BaseId && (target.NameId is not { } name || name == unit.NameId));
}

/// <summary>Limits of a fight; every fight ends by one of them.</summary>
public sealed record QuestCombatLimits
{
    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(250);

    public TimeSpan Total { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Wait for enemies to show up.</summary>
    public TimeSpan NoEnemy { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The same for FATE enemies, whose FATE may have to start first.</summary>
    public TimeSpan NoFateEnemy { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>After the fights of the last step: how long without an enemy means it is over.</summary>
    public TimeSpan LastStepIdle { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>A target in range that loses no health.</summary>
    public TimeSpan NoDamage { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>Wait for a kill to be counted while the body is still there.</summary>
    public TimeSpan KillCount { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>One walk to a target.</summary>
    public TimeSpan Approach { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>A target in reach is not attacked by the plugin: ruri starts the auto-attack.</summary>
    public TimeSpan Pull { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan DistanceCheck { get; init; } = TimeSpan.FromSeconds(10);
}
