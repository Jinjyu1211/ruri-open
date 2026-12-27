using System;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;

namespace Ruri.Crafting.Simulation;

/// <summary>
/// Structural validation for solver inputs: craft stats, recipe parameters and step state
/// bounds. Validation failures are returned as structured reasons; solvers fail closed on
/// them instead of guessing.
/// </summary>
public static class StateValidator
{
    public static string? ValidateCraft(CraftState craft)
    {
        if (craft == null)
            return "Craft state is null";
        if (craft.CraftDurability <= 0)
            return $"Recipe durability {craft.CraftDurability} is not positive";
        if (craft.CraftProgress <= 0)
            return $"Recipe progress {craft.CraftProgress} is not positive";
        if (craft.CraftQualityMax < 0)
            return $"Recipe max quality {craft.CraftQualityMax} is negative";
        if (craft.StatCP < 0)
            return $"Player CP {craft.StatCP} is negative";
        if (craft.StatCraftsmanship < 0)
            return $"Player craftsmanship {craft.StatCraftsmanship} is negative";
        if (craft.StatControl < 0)
            return $"Player control {craft.StatControl} is negative";
        if (craft.StatLevel <= 0)
            return $"Player level {craft.StatLevel} is not positive";
        if (craft.CraftProgressDivider <= 0 || craft.CraftQualityDivider <= 0)
            return "Recipe dividers must be positive";
        if (craft.RequiredQuality < 0)
            return $"Required quality {craft.RequiredQuality} is negative";
        if (craft.RequireHq && !craft.CanHq)
            return "HQ was requested for a recipe that cannot produce HQ";
        return null;
    }

    public static string? ValidateStep(CraftState craft, StepState step)
    {
        if (step == null)
            return "Step state is null";
        if (step.Index < 1)
            return $"Step index {step.Index} is invalid";
        if (step.Durability is < 0 or > int.MaxValue)
            return $"Durability {step.Durability} is invalid";
        if (step.Durability > craft.CraftDurability)
            return $"Durability {step.Durability} exceeds recipe max {craft.CraftDurability}";
        if (step.Progress < 0 || step.Progress > craft.CraftProgress)
            return $"Progress {step.Progress} is outside 0..{craft.CraftProgress}";
        if (step.Quality < 0 || step.Quality > craft.CraftQualityMax)
            return $"Quality {step.Quality} is outside 0..{craft.CraftQualityMax}";
        if (step.RemainingCP < 0 || step.RemainingCP > craft.StatCP)
            return $"CP {step.RemainingCP} is outside 0..{craft.StatCP}";
        if (step.InnerQuietStacks is < 0 or > 10)
            return $"Inner Quiet stacks {step.InnerQuietStacks} are invalid";
        if (!Enum.IsDefined(step.Condition))
            return $"Unknown craft condition value {(int)step.Condition}";
        if (!Enum.IsDefined(step.PreviousAction))
            return $"Unknown previous action value {(int)step.PreviousAction}";
        if (step.WasteNotSteps < 0 || step.ManipulationSteps < 0
            || step.VenerationSteps < 0 || step.InnovationSteps < 0
            || step.GreatStridesSteps < 0 || step.FinalAppraisalSteps < 0
            || step.MuscleMemorySteps < 0 || step.CarefulObservationLeft < 0)
        {
            return "A buff duration or limited-use counter is negative";
        }
        if (step.ExpedienceSteps is < 0 or > 1)
            return $"Expedience duration {step.ExpedienceSteps} is invalid";

        return null;
    }

    public static string? ValidateContext(CraftContext context)
    {
        var craftError = ValidateCraft(context.Craft);
        if (craftError != null)
            return craftError;
        if (context.Ruleset == null)
            return "Ruleset is null";
        if (!context.Ruleset.CanModel(context.Craft.IsExpert))
        {
            return context.Craft.IsExpert
                ? $"Ruleset {context.Ruleset.Version.Display} has no modeled expert condition transitions"
                : $"Ruleset {context.Ruleset.Version.Display} cannot model this recipe";
        }

        return null;
    }
}
