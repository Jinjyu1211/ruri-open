using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Ruri.Quests.Model;

namespace Ruri.Quests.Logic;

public enum QuestConditionState
{
    NotMet,
    Met,

    /// <summary>The game state is not known.</summary>
    Unknown,
}

public enum QuestSkipReason
{
    InTerritory,
    NotInTerritory,
    InSameTerritory,
    NearPosition,
    NotNearPosition,
    Item,
    Flying,
    Chocobo,
    Diving,
    NotTargetable,
    NotNamePlateIcon,
    AetheryteUnlocked,
    AetheryteLocked,
    QuestsAccepted,
    QuestsCompleted,
    DutiesUnlocked,
    DutiesCompleted,
    CompletionFlags,
    RequiredQuestVariablesNotMet,
    ExtraCondition,
}

/// <param name="Never">The data forbids skipping.</param>
/// <param name="Met">Reasons that hold.</param>
/// <param name="Unknown">Reasons that could not be decided.</param>
public sealed record QuestSkipResult(
    bool Never, IReadOnlyList<QuestSkipReason> Met, IReadOnlyList<QuestSkipReason> Unknown)
{
    public static readonly QuestSkipResult None = new(false, [], []);

    public bool Skip => !Never && Met.Count > 0;
}

/// <summary>
/// Evaluates the three skip condition sets.
/// One reason that holds is enough; inside a reason territories are "any", other lists "all".
/// Members a set does not use according to the spec are ignored.
/// </summary>
public static class QuestSkipEvaluator
{
    private enum Scope
    {
        Step,
        Aetheryte,
        Aethernet,
    }

    /// <summary>stepIf only; <see cref="QuestStepRules.Evaluate"/> also looks at the step's own fields.</summary>
    public static QuestSkipResult Step(QuestStep step, QuestWorld world, IQuestNameResolver names) =>
        Evaluate(step.SkipConditions?.StepIf, Scope.Step, step, world, names);

    /// <summary>aetheryteShortcutIf only; the distance checks belong to the travel code.</summary>
    public static QuestSkipResult AetheryteShortcut(QuestStep step, QuestWorld world, IQuestNameResolver names) =>
        Evaluate(step.SkipConditions?.AetheryteShortcutIf, Scope.Aetheryte, step, world, names);

    /// <summary>aethernetShortcutIf only; the distance checks belong to the travel code.</summary>
    public static QuestSkipResult AethernetShortcut(QuestStep step, QuestWorld world, IQuestNameResolver names) =>
        Evaluate(step.SkipConditions?.AethernetShortcutIf, Scope.Aethernet, step, world, names);

    internal static byte[]? Variables(QuestWorld world) =>
        world.QuestVariables is { Count: QuestVariableCount.Value } variables ? variables.ToArray() : null;

    internal static bool? Unlocked(uint? aetheryte, QuestWorld world) =>
        aetheryte is { } row ? world.UnlockedAetherytes?.Contains(row) : null;

    internal static QuestConditionState Is(bool? value) => value switch
    {
        null => QuestConditionState.Unknown,
        true => QuestConditionState.Met,
        false => QuestConditionState.NotMet,
    };

    private static QuestSkipResult Evaluate(
        QuestSkipCondition? condition, Scope scope, QuestStep step, QuestWorld world, IQuestNameResolver names)
    {
        if (condition is null)
            return QuestSkipResult.None;
        var met = new List<QuestSkipReason>();
        var unknown = new List<QuestSkipReason>();
        var states = Common(condition, world, names);
        if (scope == Scope.Aethernet)
            states = states.Concat(AethernetOnly(condition, step, world, names));
        else
            states = states.Concat(StepOrAetheryte(condition, scope, step, world));
        if (scope == Scope.Step)
            states = states.Concat(StepOnly(condition, step, world));
        foreach (var (reason, state) in states)
        {
            if (state == QuestConditionState.Met)
                met.Add(reason);
            else if (state == QuestConditionState.Unknown)
                unknown.Add(reason);
        }
        return new QuestSkipResult(condition.Never, met, unknown);
    }

    private static IEnumerable<(QuestSkipReason Reason, QuestConditionState State)> Common(
        QuestSkipCondition condition, QuestWorld world, IQuestNameResolver names)
    {
        if (condition.InTerritory.Count > 0)
            yield return (QuestSkipReason.InTerritory, Is(Contains(condition.InTerritory, world.Territory)));
        if (condition.QuestsAccepted.Count > 0)
            yield return (QuestSkipReason.QuestsAccepted, All(condition.QuestsAccepted, world.AcceptedQuests));
        if (condition.QuestsCompleted.Count > 0)
            yield return (QuestSkipReason.QuestsCompleted, All(condition.QuestsCompleted, world.CompletedQuests));
        if (condition.AetheryteUnlocked is { } unlocked)
            yield return (QuestSkipReason.AetheryteUnlocked, Is(Unlocked(names.Aetheryte(unlocked), world)));
        if (condition.AetheryteLocked is { } locked)
            yield return (QuestSkipReason.AetheryteLocked, Is(!Unlocked(names.Aetheryte(locked), world)));
    }

    private static IEnumerable<(QuestSkipReason Reason, QuestConditionState State)> StepOrAetheryte(
        QuestSkipCondition condition, Scope scope, QuestStep step, QuestWorld world)
    {
        if (condition.NearPosition is { } near)
            yield return (QuestSkipReason.NearPosition, Near(near, world, true));
        if (condition.NotNearPosition is { } far)
            yield return (QuestSkipReason.NotNearPosition, Near(far, world, false));
        if (condition.ExtraCondition is { } extra)
            yield return (QuestSkipReason.ExtraCondition, QuestExtraConditions.Evaluate(extra, world));
        if (condition.ItemNotInInventory is { } notOwned && step.ItemId is { } item)
            yield return (QuestSkipReason.Item, Item(item, notOwned, scope, step, world));
        if (scope == Scope.Aetheryte && condition.RequiredQuestVariablesNotMet)
            yield return (QuestSkipReason.RequiredQuestVariablesNotMet, Variables(world) is { } variables
                ? Is(!QuestVariableFlags.MeetsRequirement(variables, step.RequiredQuestVariables))
                : QuestConditionState.Unknown);
    }

    private static IEnumerable<(QuestSkipReason Reason, QuestConditionState State)> StepOnly(
        QuestSkipCondition condition, QuestStep step, QuestWorld world)
    {
        if (condition.NotInTerritory.Count > 0)
            yield return (QuestSkipReason.NotInTerritory, Is(!Contains(condition.NotInTerritory, world.Territory)));
        if (condition.Flying is { } flying)
            yield return (QuestSkipReason.Flying, Lock(flying, world.FlyingTerritories?.Contains(step.Territory)));
        if (condition.Chocobo is { } chocobo)
            yield return (QuestSkipReason.Chocobo, Lock(chocobo, world.ChocoboUnlocked));
        if (condition.Diving is { } diving)
            yield return (QuestSkipReason.Diving, world.IsDiving is { } current ? Is(current == diving) : QuestConditionState.Unknown);
        if (condition.NotTargetable && step.Target is { } target)
            yield return (QuestSkipReason.NotTargetable, NotTargetable(target, step, world));
        if (condition.NotNamePlateIconId.Count > 0 && step.Target is { } marked)
            yield return (QuestSkipReason.NotNamePlateIcon, world.Objects is not { } objects
                ? QuestConditionState.Unknown
                : Is(objects.TryGetValue(marked, out var seen) && !condition.NotNamePlateIconId.Contains(seen.NamePlateIconId)));
        if (condition.DutiesUnlocked.Count > 0)
            yield return (QuestSkipReason.DutiesUnlocked, All(condition.DutiesUnlocked, world.UnlockedDuties));
        if (condition.DutiesCompleted.Count > 0)
            yield return (QuestSkipReason.DutiesCompleted, All(condition.DutiesCompleted, world.CompletedDuties));
        if (condition.CompletionFlags is { } flags)
            yield return (QuestSkipReason.CompletionFlags, Variables(world) is { } variables
                ? Is(QuestVariableFlags.Matches(variables, flags))
                : QuestConditionState.Unknown);
    }

    private static IEnumerable<(QuestSkipReason Reason, QuestConditionState State)> AethernetOnly(
        QuestSkipCondition condition, QuestStep step, QuestWorld world, IQuestNameResolver names)
    {
        if (condition.InSameTerritory == true && step.AethernetShortcut is { } shortcut)
            yield return (QuestSkipReason.InSameTerritory,
                world.Territory is { } current && names.AethernetTerritory(shortcut.To) is { } destination
                    ? Is(current == destination)
                    : QuestConditionState.Unknown);
    }

    private static bool? Contains(IReadOnlyList<uint> list, uint? value) =>
        value is { } known ? list.Contains(known) : null;

    private static QuestConditionState Lock(QuestLockState wanted, bool? unlocked) =>
        unlocked is { } known ? Is(known == (wanted == QuestLockState.Unlocked)) : QuestConditionState.Unknown;

    private static QuestConditionState All(IReadOnlyList<uint> ids, IReadOnlySet<uint>? known) =>
        known is null ? QuestConditionState.Unknown : Is(ids.All(known.Contains));

    /// <summary>Both forms need the player to be in the named territory.</summary>
    private static QuestConditionState Near(QuestNearPosition near, QuestWorld world, bool wantNear)
    {
        if (world.Territory is not { } territory)
            return QuestConditionState.Unknown;
        if (territory != near.Territory)
            return QuestConditionState.NotMet;
        if (world.Position is not { } position)
            return QuestConditionState.Unknown;
        var distance = Vector3.Distance(position, near.Position);
        return Is(wantNear ? distance <= near.MaximumDistance : distance >= near.MaximumDistance);
    }

    /// <summary>
    /// Steps: counts the wanted quality, and "owned" needs itemCount (never holds without it).
    /// Teleports: any amount of any quality (Q-SS-6).
    /// </summary>
    private static QuestConditionState Item(uint item, bool notOwned, Scope scope, QuestStep step, QuestWorld world)
    {
        if (world.Items is not { } items || !items.TryGetValue(item, out var stock))
            return QuestConditionState.Unknown;
        if (scope == Scope.Aetheryte)
            return Is(stock.Total > 0 != notOwned);
        var owned = step.ItemQuality == QuestItemQuality.HighQuality ? stock.HighQuality : stock.Total;
        return Is(notOwned ? owned <= 0 : owned > 0 && step.ItemCount is { } count && owned >= count);
    }

    /// <summary>The object is there but not targetable, or it is missing although its place is near.</summary>
    private static QuestConditionState NotTargetable(uint target, QuestStep step, QuestWorld world)
    {
        if (world.Objects is not { } objects)
            return QuestConditionState.Unknown;
        if (objects.TryGetValue(target, out var state))
            return Is(!state.Targetable);
        return world.Position is { } position
            ? Is(Vector3.Distance(position, step.Position ?? Vector3.Zero) < 100)
            : QuestConditionState.Unknown;
    }
}
