using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;

namespace Ruri.Quests.Combat;

/// <summary>Pure decisions of a fight.</summary>
public static class QuestCombatTargeting
{
    /// <summary>Beyond this nameplates (and so quest markers) are not shown.</summary>
    public const float NamePlateDistance = 50f;

    /// <summary>Beyond this nothing can be targeted.</summary>
    public const float TargetDistance = 55f;

    public const float MeleeRange = 2.9f;
    public const float RangedRange = 20f;
    private const float WalkStraightDistance = 5f;
    private const float StopMargin = 0.25f;

    /// <summary>Icons of npcs that start and end FATEs.</summary>
    private static readonly uint[] FateNpcIcons = [60093, 60732];

    /// <summary>Null = must not be attacked, 0 = hostile but not asked for.</summary>
    /// <param name="done">Indices of <see cref="QuestCombatData.Targets"/> that are finished.</param>
    public static int? Priority(QuestCombatUnit unit, QuestCombatData data, QuestCombatView view, IReadOnlySet<int> done, Func<QuestCombatUnit, bool>? canAttack = null)
    {
        if (BasePriority(unit, data, view, done, canAttack) is not { } priority)
            return null;
        if (unit.InCombat)
        {
            if (unit.TargetsPlayer)
                priority += 150;
            else if (unit.HatesPlayer)
                priority += 125;
        }

        return priority;
    }

    /// <summary>Nearest unit that is asked for or attacks the player; the priority decides between equally near ones.</summary>
    public static QuestCombatUnit? Next(QuestCombatData data, QuestCombatView view, IReadOnlySet<int> done, Func<QuestCombatUnit, bool>? canAttack = null) =>
        view.Units
            .Select(unit => (Unit: unit, Priority: Priority(unit, data, view, done, canAttack)))
            .Where(static entry => entry.Priority is > 0)
            .OrderBy(entry => Vector3.Distance(entry.Unit.Position, view.Position))
            .ThenByDescending(static entry => entry.Priority)
            .Select(static entry => entry.Unit)
            .FirstOrDefault();

    /// <summary>Where to stop on the way to the unit, or null when it can be attacked from here.</summary>
    public static (float StopDistance, bool FindPath)? Approach(QuestCombatUnit unit, QuestCombatView view, bool lineOfSight)
    {
        var radius = view.HitboxRadius + unit.HitboxRadius;
        var distance = Vector3.Distance(unit.Position, view.Position);
        var range = view.IsRanged ? RangedRange : MeleeRange;
        var tooFar = distance - radius >= range;
        if (!tooFar && lineOfSight)
            return null;
        var findPath = distance - radius > WalkStraightDistance;
        if (!tooFar)
        {
            range = Math.Min(range, distance) / 2;
            findPath = true;
        }

        return (Math.Max(range + radius - StopMargin, 0.5f), findPath);
    }

    /// <summary>Adds the targets whose reward items are owned or whose flags are set.</summary>
    public static void MarkDone(QuestCombatData data, ReadOnlySpan<byte> variables, IReadOnlyDictionary<uint, int> owned, ISet<int> done)
    {
        for (var index = 0; index < data.Targets.Count; index++)
        {
            var target = data.Targets[index];
            if (target is { RewardItemId: { } item, RewardItemCount: { } count } && owned.TryGetValue(item, out var have) && have >= count)
                done.Add(index);
            else if (QuestVariableFlags.Matches(variables, target.CompletionFlags))
                done.Add(index);
        }
    }

    public static bool ItemConditionMet(QuestCombatItemUse use, QuestCombatUnit unit) => use.Condition switch
    {
        QuestCombatItemCondition.Incapacitated => unit.Incapacitated,
        QuestCombatItemCondition.HealthPercent => use.Value is { } value && unit.HealthPercent < value,
        QuestCombatItemCondition.MissingStatus => use.Value is { } status && !unit.Statuses.Contains((uint)status),
        _ => false,
    };

    private static int? BasePriority(QuestCombatUnit unit, QuestCombatData data, QuestCombatView view, IReadOnlySet<int> done, Func<QuestCombatUnit, bool>? canAttack)
    {
        if (canAttack is not null && !canAttack(unit))
            return null;
        if (unit.Dead || !unit.Targetable)
            return null;
        var fates = data.Spawn is QuestEnemySpawnType.FateEnemies;
        if (unit.FateId != 0 && !unit.TargetsPlayer && !fates)
            return null;
        var needsMarker = NeedsMarker(unit, data, view);
        if (data.Targets.Count > 0)
        {
            for (var index = 0; index < data.Targets.Count; index++)
            {
                var target = data.Targets[index];
                if (done.Contains(index) || (needsMarker && !target.IgnoreQuestMarker && unit.NamePlateIconId == 0))
                    continue;
                if (target.Target == unit.BaseId && (target.NameId is not { } name || name == unit.NameId))
                    return 100;
            }
        }
        else if ((!needsMarker || unit.NamePlateIconId != 0 || fates) && data.KillEnemyDataIds.Contains(unit.BaseId))
        {
            return 90;
        }

        if (unit.Kind is QuestCombatUnitKind.Other || FateNpcIcons.Contains(unit.NamePlateIconId))
            return null;
        return 0;
    }

    private static bool NeedsMarker(QuestCombatUnit unit, QuestCombatData data, QuestCombatView view) => data.Spawn switch
    {
        null or QuestEnemySpawnType.FinishCombatIfAny => false,
        QuestEnemySpawnType.OverworldEnemies => Vector3.Distance(unit.Position, view.Position) < NamePlateDistance,
        _ => true,
    };
}
