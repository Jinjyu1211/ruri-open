using System;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Pure decision logic for starting a live craft session. Kept free of Dalamud and
/// FFXIVClientStructs dependencies so the offline test project can compile and
/// exercise it directly (linked into the test project via Compile Include).
/// </summary>
internal static class CraftSessionStartPolicy
{
    /// <summary>Maximum fill-button click attempts before accepting the game's own material selection.</summary>
    public const int MaxFillAttempts = 3;

    /// <summary>Settle delay after updating the ingredient mix before reading it back.</summary>
    public static readonly TimeSpan FillSettleDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Dalamud keeps Crafting set while the player is sitting in the between-craft recipe
    /// state. PreparingToCraft distinguishes that restartable state from an active synthesis.
    /// </summary>
    public static bool IsActiveCraftSession(bool crafting, bool preparingToCraft)
        => crafting && !preparingToCraft;

    /// <summary>
    /// A completed craft enters PreparingToCraft before the next recipe panel is guaranteed to
    /// exist. Selecting the recipe through the agent is required in both fresh and between-craft
    /// sessions; otherwise a hidden RecipeNote can never recover and the repeat stops after one
    /// craft.
    /// </summary>
    public static bool ShouldOpenRecipeAgent(bool preparingToCraft) => true;

    public static bool? ResolveLimitedActionAvailability(
        bool canExecuteAction,
        bool mappingResolved,
        bool actionManagerAvailable,
        uint actionStatus)
        => canExecuteAction && mappingResolved && actionManagerAvailable
            ? actionStatus == 0
            : null;

    /// <summary>
    /// Snapshot of the recipe-note state used while waiting for a requested recipe to be
    /// selected. <see cref="ActiveCraftRecipeId"/> is retained for diagnostics only: it
    /// describes the active/previous craft and is not authoritative for the current UI
    /// selection.
    /// </summary>
    public readonly record struct RecipeActivationState(
        bool AddonVisible,
        bool AddonReady,
        bool RecipeListReady,
        uint? SelectedRecipeId,
        uint ActiveCraftRecipeId)
    {
        public bool Matches(uint requestedRecipeId)
            => AddonVisible
               && AddonReady
               && RecipeListReady
               && SelectedRecipeId == requestedRecipeId;
    }

    /// <summary>
    /// Totals the assigned ingredient counts for one quality across all ingredient
    /// slots (the game's RecipeNote module stores per-slot NQ and HQ amounts as six
    /// byte entries each).
    /// </summary>
    public static uint SumAssigned(ReadOnlySpan<byte> amounts)
    {
        uint sum = 0;
        foreach (var amount in amounts)
            sum += amount;
        return sum;
    }

    /// <summary>
    /// The HQ fill is considered applied when the total assigned HQ count is greater
    /// than zero. A zero total is ambiguous (no HQ stock vs a missed click) and is
    /// handled by the caller's bounded retry policy.
    /// </summary>
    public static bool IsHqFillApplied(uint hqSum) => hqSum > 0;

    /// <summary>
    /// Returns the RecipeNote callback index for one material slot. The client uses the
    /// ingredient index for NQ and the same index plus 0x10000 for HQ.
    /// </summary>
    public static int GetMaterialCallbackIndex(int ingredientIndex, bool hq)
    {
        if ((uint)ingredientIndex >= 6u)
            throw new ArgumentOutOfRangeException(nameof(ingredientIndex));

        return hq ? ingredientIndex + 0x10000 : ingredientIndex;
    }

    /// <summary>
    /// Resolves one recipe slot into concrete NQ/HQ assignments. The preferred quality is used
    /// first and the other quality fills the remainder, matching the game's fill-all behavior.
    /// </summary>
    public static bool TryResolveMaterialAssignment(
        bool preferHq,
        ushort availableNq,
        ushort availableHq,
        byte required,
        out (byte Nq, byte Hq) assignment)
    {
        assignment = default;
        if (availableNq + availableHq < required)
            return false;

        var nq = preferHq
            ? Math.Min(availableNq, Math.Max(0, required - availableHq))
            : Math.Min(availableNq, required);
        var hq = required - nq;
        if (hq > availableHq)
        {
            hq = Math.Min(availableHq, required);
            nq = required - hq;
        }

        assignment = ((byte)nq, (byte)hq);
        return true;
    }

    /// <summary>
    /// Resolves the target quality mix and reports whether the recipe note's current mix must
    /// be replaced. A full prefill of the wrong quality is replaceable; it is not a material
    /// shortage. The caller applies the returned target as one complete assignment.
    /// </summary>
    public static bool TryResolveMaterialAssignment(
        bool preferHq,
        ushort availableNq,
        ushort availableHq,
        byte required,
        byte assignedNq,
        byte assignedHq,
        out (byte Nq, byte Hq) assignment,
        out bool requiresReplacement)
    {
        requiresReplacement = false;
        if (!TryResolveMaterialAssignment(
                preferHq,
                availableNq,
                availableHq,
                required,
                out assignment))
            return false;

        requiresReplacement = assignedNq != assignment.Nq || assignedHq != assignment.Hq;
        return true;
    }

    /// <summary>A gearset candidate observed in the game's gearset module.</summary>
    public readonly record struct GearsetCandidate(int Id, byte ClassJob, bool MainHandMissing);

    /// <summary>
    /// Picks the first gearset that matches the target crafting job and has its main hand
    /// equipped. Returns null when no candidate qualifies. A gearset whose main hand is
    /// missing is skipped because equipping it would prompt an in-game confirmation dialog.
    /// </summary>
    public static int? SelectGearsetForJob(uint classJobId, ReadOnlySpan<GearsetCandidate> candidates)
    {
        foreach (var candidate in candidates)
        {
            if ((uint)candidate.ClassJob != classJobId)
                continue;
            if (candidate.MainHandMissing)
                continue;
            return candidate.Id;
        }

        return null;
    }
}
