using System;
using System.Collections.Generic;
using System.Diagnostics;
using Ruri.Core.Crafting;
using Ruri.Core.Models;
using Ruri.Crafting.Solvers;

namespace Ruri.Crafting.Execution;

/// <summary>
/// Mutable recorder for one live synthesis. Captures the craft setup, every confirmed action
/// with the observed state before and after it, and the solver decision text, so the
/// diagnostics page can reconstruct and replay the exact craft.
/// </summary>
internal sealed class CraftOutcomeTrace
{
    /// <summary>Bounded to avoid a pathological craft blowing up the persisted JSON.</summary>
    public const int MaxRecordedSteps = 120;

    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public CraftOutcomeSetup? Setup { get; private set; }
    public List<CraftOutcomeStep> Steps { get; } = [];

    public double ElapsedSeconds => _clock.Elapsed.TotalSeconds;

    public void CaptureSetup(CraftState craft, StepState initial, string kernel, string ruleset)
    {
        if (Setup is not null)
            return;
        Setup = new CraftOutcomeSetup
        {
            Kernel = kernel,
            Ruleset = ruleset,
            CrafterLevel = craft.StatLevel,
            Craftsmanship = craft.StatCraftsmanship,
            Control = craft.StatControl,
            CP = craft.StatCP,
            Specialist = craft.Specialist,
            ManipulationUnlocked = craft.UnlockedManipulation,
            EnhancedGood = craft.HasEnhancedGoodCondition,
            CraftLevel = craft.CraftLevel,
            CraftDurability = craft.CraftDurability,
            CraftProgress = craft.CraftProgress,
            CraftQualityMax = craft.CraftQualityMax,
            CraftProgressDivider = craft.CraftProgressDivider,
            CraftProgressModifier = craft.CraftProgressModifier,
            CraftQualityDivider = craft.CraftQualityDivider,
            CraftQualityModifier = craft.CraftQualityModifier,
            CanHq = craft.CanHq,
            IsExpert = craft.IsExpert,
            IsCollectable = craft.IsCollectable,
            ConditionFlags = craft.ConditionFlags,
            RequiredQuality = craft.RequiredQuality,
            InitialQuality = craft.InitialQuality,
            LiveQualityTarget = craft.LiveQualityTarget,
            InitialState = FromStepState(initial),
        };
    }

    public void BeginStep(StepState before, CraftAction action, string decision)
    {
        if (Steps.Count >= MaxRecordedSteps)
            return;
        Steps.Add(new CraftOutcomeStep
        {
            Index = Steps.Count + 1,
            StepNumber = before.Index,
            Action = action,
            ActionName = SirenCraftCraftSolver.ActionChineseName(action),
            Decision = decision ?? string.Empty,
            ElapsedSeconds = _clock.Elapsed.TotalSeconds,
            MacroWait = SirenCraftCraftSolver.MacroWait(action),
            Before = FromStepState(before),
        });
    }

    /// <summary>Fills in the post-action state once the observer confirms the advance.</summary>
    public void CompleteStep(StepState after)
    {
        if (Steps.Count == 0 || Steps[^1].After is not null)
            return;
        Steps[^1] = Steps[^1] with { After = FromStepState(after) };
    }

    public static CraftOutcomeStepState FromStepState(StepState s) => new()
    {
        Index = s.Index,
        Condition = s.Condition,
        Progress = s.Progress,
        Quality = s.Quality,
        Durability = s.Durability,
        RemainingCP = s.RemainingCP,
        InnerQuietStacks = s.InnerQuietStacks,
        WasteNotSteps = s.WasteNotSteps,
        ManipulationSteps = s.ManipulationSteps,
        VenerationSteps = s.VenerationSteps,
        InnovationSteps = s.InnovationSteps,
        GreatStridesSteps = s.GreatStridesSteps,
        FinalAppraisalSteps = s.FinalAppraisalSteps,
        MuscleMemorySteps = s.MuscleMemorySteps,
        SteadyHandSteps = s.SteadyHandSteps,
        SteadyHandLeft = s.SteadyHandLeft,
        MaterialMiracleLeft = s.MaterialMiracleLeft,
        MaterialMiracleMs = s.MaterialMiracleMs,
        ExpedienceSteps = s.ExpedienceSteps,
        CarefulObservationLeft = s.CarefulObservationLeft,
        HasHeartAndSoul = s.HasHeartAndSoul,
        HeartAndSoulAvailable = s.HeartAndSoulAvailable,
        HasTrainedPerfection = s.HasTrainedPerfection,
        TrainedPerfectionAvailable = s.TrainedPerfectionAvailable,
        QuickInnovationAvailable = s.QuickInnovationAvailable,
        PreviousAction = s.PreviousAction,
    };
}
