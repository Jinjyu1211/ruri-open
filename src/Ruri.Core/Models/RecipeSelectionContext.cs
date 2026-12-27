using System;
using System.Collections.Generic;

namespace Ruri.Core.Models;

/// <summary>
/// Limits automatic recipe selection to the active crafting job and any explicitly allowed
/// alternatives. An empty context preserves legacy unrestricted selection.
/// </summary>
public sealed record RecipeSelectionContext
{
    private static readonly uint[] AllCraftingClassJobs = [8, 9, 10, 11, 12, 13, 14, 15];

    public static RecipeSelectionContext Unrestricted { get; } = new();

    /// <summary>The crafting class/job currently represented by the execution profile.</summary>
    public uint CurrentClassJobId { get; init; }

    /// <summary>Additional crafting class/jobs that automatic selection may use.</summary>
    public IReadOnlyCollection<uint> AllowedClassJobIds { get; init; } = Array.Empty<uint>();

    public bool HasClassJobRestriction
        => CurrentClassJobId != 0 || AllowedClassJobIds.Count != 0;

    public static RecipeSelectionContext ForCurrentClassJob(uint classJobId)
        // Only crafting jobs own recipes. Combat, gathering, fishing, and unknown
        // jobs must not filter the recipe catalog before the live executor gets a
        // chance to switch to the selected recipe's crafting gearset.
        => classJobId is < 8 or > 15
            ? Unrestricted
            : new RecipeSelectionContext { CurrentClassJobId = classJobId };

    /// <summary>
    /// Allows dependency planning across every crafting job while preferring the currently
    /// equipped crafting job. Live execution switches gearsets before each craft step.
    /// </summary>
    public static RecipeSelectionContext ForAutomaticJobSwitch(uint currentClassJobId)
        => currentClassJobId is >= 8 and <= 15
            ? new RecipeSelectionContext
            {
                CurrentClassJobId = currentClassJobId,
                AllowedClassJobIds = AllCraftingClassJobs,
            }
            : Unrestricted;

    /// <summary>
    /// Returns whether a recipe owner is compatible with this context. Unknown recipe owners
    /// fail closed when a class/job restriction is active.
    /// </summary>
    public bool Allows(uint classJobId)
        => GetPreferenceRank(classJobId) != int.MaxValue;

    /// <summary>
    /// Ranks an automatic recipe candidate. The current job always precedes explicitly allowed
    /// fallback jobs; candidates within the same rank are ordered by the planner.
    /// </summary>
    public int GetPreferenceRank(uint classJobId)
    {
        if (!HasClassJobRestriction)
            return 0;

        if (classJobId == 0)
            return int.MaxValue;

        if (CurrentClassJobId != 0 && classJobId == CurrentClassJobId)
            return 0;

        foreach (var allowedClassJobId in AllowedClassJobIds)
        {
            if (classJobId == allowedClassJobId)
                return CurrentClassJobId == 0 ? 0 : 1;
        }

        return int.MaxValue;
    }
}
