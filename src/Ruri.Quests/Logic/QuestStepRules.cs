using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Quests.Model;

namespace Ruri.Quests.Logic;

/// <summary>What to do with a step.</summary>
public enum QuestStepVerdict
{
    Run,

    /// <summary>The data marks the step as disabled.</summary>
    Disabled,

    /// <summary>The quest variables do not have the values the step is for.</summary>
    VariablesDoNotApply,

    /// <summary>The quest was accepted with a class the step is not for.</summary>
    AcceptedJobDoesNotApply,

    /// <summary>The current class is not one the step is for.</summary>
    CurrentJobDoesNotApply,

    /// <summary>The quest variables already have the step's completion flags.</summary>
    AlreadyCompleted,

    /// <summary>What the step unlocks or accepts is already unlocked or accepted.</summary>
    AlreadyUnlocked,

    /// <summary>A skip condition holds.</summary>
    SkipCondition,

    /// <summary>The user's settings skip it.</summary>
    Settings,
}

/// <summary>Pure step decisions.</summary>
public static class QuestStepRules
{
    /// <summary>The hard mode primal quests of A Realm Reborn (short ids).</summary>
    private static readonly uint[] HardModePrimals = [1048, 1157, 1158];

    /// <summary>The variables have the step's completion flags; false without a pattern.</summary>
    public static bool IsCompletedByFlags(QuestStep step, ReadOnlySpan<byte> variables) =>
        QuestVariableFlags.Matches(variables, step.CompletionFlags);

    /// <summary>The variables have values the step is for; true without a requirement.</summary>
    public static bool MeetsRequiredVariables(QuestStep step, ReadOnlySpan<byte> variables) =>
        QuestVariableFlags.MeetsRequirement(variables, step.RequiredQuestVariables);

    /// <summary>
    /// Enemies that are neither done by their completion flags nor by owning their reward item
    ///.
    /// </summary>
    public static IReadOnlyList<QuestCombatTarget> RemainingCombatTargets(
        QuestStep step, ReadOnlySpan<byte> variables, IReadOnlyDictionary<uint, QuestItemStock>? items = null)
    {
        var remaining = new List<QuestCombatTarget>();
        foreach (var target in step.ComplexCombatData)
        {
            var rewarded = target is { RewardItemId: { } item, RewardItemCount: { } count }
                && items is not null && items.TryGetValue(item, out var stock) && stock.Total >= count;
            if (!rewarded && !QuestVariableFlags.Matches(variables, target.CompletionFlags))
                remaining.Add(target);
        }
        return remaining;
    }

    /// <summary>
    /// Whether the class is one of the named ones; met without names, unknown without a class
    /// (0 included) or when a name has no rows.
    /// </summary>
    public static QuestConditionState MatchesJob(
        IReadOnlyList<string> jobNames, uint? classJob, IQuestNameResolver names)
    {
        if (jobNames.Count == 0)
            return QuestConditionState.Met;
        if (classJob is null or 0)
            return QuestConditionState.Unknown;
        var unresolved = false;
        foreach (var rows in jobNames.Select(names.ClassJobs))
        {
            if (rows.Contains(classJob.Value))
                return QuestConditionState.Met;
            unresolved |= rows.Count == 0;
        }
        return unresolved ? QuestConditionState.Unknown : QuestConditionState.NotMet;
    }

    /// <summary>
    /// Decides whether a step has to be run. Everything unknown means run. "never" switches all
    /// checks off except the disabled mark.
    /// </summary>
    public static QuestStepVerdict Evaluate(
        QuestStep step, QuestWorld world, IQuestNameResolver names, QuestSkipOptions? options = null)
    {
        options ??= QuestSkipOptions.None;
        if (step.Disabled)
            return QuestStepVerdict.Disabled;
        var skip = QuestSkipEvaluator.Step(step, world, names);
        if (skip.Never)
            return QuestStepVerdict.Run;
        if (QuestSkipEvaluator.Variables(world) is { } variables)
        {
            if (IsCompletedByFlags(step, variables))
                return QuestStepVerdict.AlreadyCompleted;
            if (!MeetsRequiredVariables(step, variables))
                return QuestStepVerdict.VariablesDoNotApply;
        }
        if (MatchesJob(step.RequiredQuestAcceptedJob, world.AcceptedClassJob, names) == QuestConditionState.NotMet)
            return QuestStepVerdict.AcceptedJobDoesNotApply;
        if (MatchesJob(step.RequiredCurrentJob, world.CurrentClassJob, names) == QuestConditionState.NotMet)
            return QuestStepVerdict.CurrentJobDoesNotApply;
        if (IsAlreadyUnlocked(step, world, names))
            return QuestStepVerdict.AlreadyUnlocked;
        if (options.SkipAetherCurrents && step.Type == QuestStepType.AttuneAetherCurrent)
            return QuestStepVerdict.Settings;
        if (options.SkipAetherCurrents && step.PickUpQuestId is { } current && AetherCurrentQuests.Contains(current))
            return QuestStepVerdict.Settings;
        if (options.SkipHardModePrimals && step.PickUpQuestId is { } quest && HardModePrimals.Contains(quest))
            return QuestStepVerdict.Settings;
        return skip.Skip ? QuestStepVerdict.SkipCondition : QuestStepVerdict.Run;
    }

    private static bool IsAlreadyUnlocked(QuestStep step, QuestWorld world, IQuestNameResolver names)
    {
        if (step.PickUpQuestId is { } quest
            && (world.AcceptedQuests?.Contains(quest) == true || world.CompletedQuests?.Contains(quest) == true))
            return true;
        // With flight unlocked there the quest gives nothing the path needs.
        if (step.PickUpQuestId is { } extra && AetherCurrentQuests.Contains(extra) && world.FlyingTerritories?.Contains(step.Territory) == true)
            return true;
        if (step.TaxiStandId is { } stand && world.UnlockedTaxiStands?.Contains(stand) == true)
            return true;
        return step.Type switch
        {
            QuestStepType.AttuneAetheryte when step.Aetheryte is { } name =>
                QuestSkipEvaluator.Unlocked(names.Aetheryte(name), world) == true,
            QuestStepType.AttuneAethernetShard when step.AethernetShard is { } name =>
                QuestSkipEvaluator.Unlocked(names.AethernetShard(name), world) == true,
            QuestStepType.RegisterFreeOrFavoredAetheryte => world.CanRegisterAetheryte == false,
            QuestStepType.AttuneAetherCurrent when step.AetherCurrentId is { } current =>
                world.UnlockedAetherCurrents?.Contains(current) == true,
            _ => false,
        };
    }
}
