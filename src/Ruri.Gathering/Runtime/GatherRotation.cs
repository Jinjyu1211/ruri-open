using System;
using System.Collections.Generic;
using Ruri.Core.Models;

namespace Ruri.Gathering.Runtime;

/// <summary>One item slot of the gathering window.</summary>
public readonly record struct GatheringSlot(
    int Index,
    uint ItemId,
    sbyte Chance,
    sbyte YieldBonus,
    sbyte BoonChance,
    bool HasBonus,
    bool NeedsPerception,
    bool Hidden,
    bool Collectable);

public sealed record GatheringSnapshot(IReadOnlyList<GatheringSlot> Slots, int IntegrityRemaining, int IntegrityMax)
{
    public bool Untouched => IntegrityRemaining == IntegrityMax;
}

public sealed record CollectableSnapshot(
    uint ItemId,
    int Collectability,
    int MaxCollectability,
    int Integrity,
    int MaxIntegrity,
    int ScourGain,
    int BrazenMin,
    int BrazenMax,
    int MeticulousGain,
    int LowThreshold,
    int MidThreshold,
    int HighThreshold);

/// <summary>Gathering skills by role; the controller maps them to the job's action ids.</summary>
public enum GatherSkill
{
    None,
    KingsYield2,
    KingsYield1,
    BountifulYield2,
    SolidReason,
    WiseToTheWorld,
    TwelvesBounty,
    GivingLand,
    Luck,
    Collect,
    Scour,
    Brazen,
    Meticulous,
    Scrutiny,
}

/// <summary>What the controller knows about skills and the player when deciding.</summary>
public sealed record SkillState(
    int Gp,
    int Level,
    Func<GatherSkill, bool> Ready,
    Func<GatherSkill, int> Cost,
    Func<GatherSkill, int> RequiredLevel,
    bool HasYieldBuff,
    bool HasBountifulBuff,
    bool HasScrutiny,
    bool HasCollectorsStandard,
    bool HasCollectorsHighStandard)
{
    public bool Can(GatherSkill skill)
        => Level >= RequiredLevel(skill) && Gp >= Cost(skill) && Ready(skill);
}

/// <summary>
/// Skill choice for gathering. Pure and allocation-free per call so it can run every tick;
/// decisions only depend on the snapshot, so a re-read after each action is always consistent.
/// </summary>
public static class GatherRotation
{
    /// <summary>
    /// Skill to use before gathering <paramref name="slot"/> once, or None to gather now.
    /// <paramref name="stillNeeded"/> is how many more items the order wants.
    /// </summary>
    public static GatherSkill BeforeGather(
        GatheringSnapshot window,
        GatheringSlot slot,
        int stillNeeded,
        bool isCrystal,
        SkillState skills,
        RotationSettings settings,
        bool solidReasonUsed)
    {
        var spendable = skills.Gp - settings.GpReserve;
        bool Affordable(GatherSkill s) => skills.Can(s) && skills.Cost(s) <= spendable;

        if (skills.Ready(GatherSkill.WiseToTheWorld) && window.IntegrityRemaining < window.IntegrityMax
         && skills.Level >= skills.RequiredLevel(GatherSkill.WiseToTheWorld))
            return GatherSkill.WiseToTheWorld;

        // Collectables are one item per hit and need their GP for the masterpiece rotation.
        if (slot.Collectable)
            return GatherSkill.None;

        // Yield skills only pay off when more than one hit's worth is still needed.
        var hits = Math.Max(1, window.IntegrityRemaining);
        if (settings.UseYieldSkills && window.Untouched && !skills.HasYieldBuff && stillNeeded > hits)
        {
            if (Affordable(GatherSkill.KingsYield2))
                return GatherSkill.KingsYield2;
            if (Affordable(GatherSkill.KingsYield1))
                return GatherSkill.KingsYield1;
        }

        if (isCrystal && settings.UseCrystalSkills && window.Untouched)
        {
            if (Affordable(GatherSkill.GivingLand))
                return GatherSkill.GivingLand;
            if (Affordable(GatherSkill.TwelvesBounty))
                return GatherSkill.TwelvesBounty;
        }

        if (settings.UseSolidReason && !solidReasonUsed && window.IntegrityRemaining <= window.IntegrityMax - 1
         && window.IntegrityRemaining > 0 && stillNeeded > window.IntegrityRemaining && Affordable(GatherSkill.SolidReason))
            return GatherSkill.SolidReason;

        if (settings.UseBountiful && !skills.HasBountifulBuff && !isCrystal && stillNeeded > 1
         && Affordable(GatherSkill.BountifulYield2))
            return GatherSkill.BountifulYield2;

        return GatherSkill.None;
    }

    /// <summary>
    /// Next action in a collectable window. <paramref name="floor"/> is the order's minimum
    /// collectability (0 = none); the item is never submitted below it while integrity allows
    /// improving it.
    /// </summary>
    public static GatherSkill Collectable(CollectableSnapshot state, SkillState skills, RotationSettings settings, int floor)
    {
        var (target, minimum) = CollectableScores(state, floor);
        var current = state.Collectability;

        if (current >= target)
            return GatherSkill.Collect;
        if (state.Integrity <= 1 && current >= minimum)
            return GatherSkill.Collect;
        if (skills.Ready(GatherSkill.WiseToTheWorld) && state.Integrity < state.MaxIntegrity)
            return GatherSkill.WiseToTheWorld;
        if (state.Integrity <= 0)
            return GatherSkill.Collect;

        if (current + state.MeticulousGain >= target && skills.Can(GatherSkill.Meticulous))
            return GatherSkill.Meticulous;
        if (skills.HasCollectorsHighStandard && skills.Can(GatherSkill.Brazen))
            return GatherSkill.Brazen;
        if (settings.UseScrutiny && !skills.HasScrutiny && state.Integrity > 1 && skills.Can(GatherSkill.Scrutiny)
         && current + state.MeticulousGain < target)
            return GatherSkill.Scrutiny;
        if (current + state.ScourGain >= target && skills.Can(GatherSkill.Scour))
            return GatherSkill.Scour;
        if (skills.Can(GatherSkill.Meticulous))
            return GatherSkill.Meticulous;
        if (skills.HasCollectorsStandard && skills.Can(GatherSkill.Brazen))
            return GatherSkill.Brazen;
        if (skills.Can(GatherSkill.Scour))
            return GatherSkill.Scour;
        return GatherSkill.Collect;
    }

    /// <summary>Target = best visible reward tier; minimum = lowest tier; both raised to the floor.</summary>
    public static (int Target, int Minimum) CollectableScores(CollectableSnapshot state, int floor)
    {
        var target = state.HighThreshold > 0 ? state.HighThreshold
            : state.MidThreshold > 0 ? state.MidThreshold
            : state.LowThreshold;
        var minimum = state.LowThreshold > 0 ? state.LowThreshold
            : state.MidThreshold > 0 ? state.MidThreshold
            : target;
        if (target <= 0)
            target = state.MaxCollectability;
        if (minimum <= 0)
            minimum = 1;

        target  = Math.Max(target, floor);
        minimum = Math.Max(minimum, floor);
        if (state.MaxCollectability > 0)
        {
            target  = Math.Min(target, state.MaxCollectability);
            minimum = Math.Min(minimum, target);
        }

        return (target, minimum);
    }
}
