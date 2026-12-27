using System;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Standard crafting solver for non-expert recipes.
/// Strategy: improve quality while reserving durability for a finishing progress action,
/// then complete progress. This is an offline baseline solver, not an expert-recipe solver.
/// Pattern reference: Artisan CraftingLogic/Solvers/StandardSolver.cs (BSD-3-Clause, pattern only).
/// </summary>
public sealed class StandardSolver : ICraftSolver
{
    public string Name => "Standard";

    public bool CanSolve(CraftState craft) => !craft.IsExpert;

    public SolverRecommendation Solve(CraftState craft, StepState step)
    {
        var result = Simulator.GetResult(craft, step);
        if (result != CraftResult.InProgress)
            return new SolverRecommendation { Action = CraftAction.None, Comment = $"Craft {result}" };

        // If CP is low, try Tricks of the Trade on Good+ conditions
        if (step.Condition is CraftCondition.Good or CraftCondition.Excellent
            or CraftCondition.Centered or CraftCondition.Sturdy
            or CraftCondition.Pliant or CraftCondition.Malleable
            or CraftCondition.Primed or CraftCondition.GoodOmen
            or CraftCondition.Robust)
        {
            if (step.RemainingCP < craft.StatCP / 2)
            {
                if (Simulator.CanUseAction(craft, step, CraftAction.TricksOfTheTrade))
                    return new SolverRecommendation { Action = CraftAction.TricksOfTheTrade, Comment = "Low CP, recovering" };
            }
        }

        var qualityTarget = craft.RequireHq
            ? craft.CraftQualityMax
            : craft.RequiredQuality > 0
                ? Math.Min(craft.RequiredQuality, craft.CraftQualityMax)
                : 0;
        var qualityPending = step.Quality < qualityTarget;
        var basicFinish = Simulator.CanUseAction(craft, step, CraftAction.BasicSynthesis)
            && Simulator.SimulateAction(craft, step, CraftAction.BasicSynthesis).Progress >= craft.CraftProgress;

        if (step.Durability <= 10)
        {
            if (Simulator.CanUseAction(craft, step, CraftAction.MastersMend))
            {
                var repaired = Simulator.SimulateAction(craft, step, CraftAction.MastersMend);

                // A finishing synthesis is not useful while mandatory quality is still
                // missing. Repair only if it creates room for another quality action.
                if (qualityPending && Simulator.CanUseAction(craft, repaired, CraftAction.BasicTouch))
                {
                    return new SolverRecommendation
                    {
                        Action = CraftAction.MastersMend,
                        Comment = $"Restore durability for quality: {step.Quality}/{qualityTarget}"
                    };
                }

                if (!qualityPending && !basicFinish)
                {
                    return new SolverRecommendation
                    {
                        Action = CraftAction.MastersMend,
                        Comment = $"Durability critical: {step.Durability}"
                    };
                }
            }
        }

        // Improve quality first, but always reserve one 10-durability progress action.
        if (qualityPending && step.Durability > 10)
        {
            if (step.RemainingCP >= 18 && Simulator.CanUseAction(craft, step, CraftAction.BasicTouch))
            {
                return new SolverRecommendation
                {
                    Action = CraftAction.BasicTouch,
                    Comment = $"Quality: {step.Quality}/{qualityTarget}"
                };
            }

            // Probabilistic actions are deliberately excluded from deterministic dry-runs.
        }

        if (qualityPending)
        {
            return new SolverRecommendation
            {
                Action = CraftAction.None,
                Comment = $"Required quality is unreachable: {step.Quality}/{qualityTarget}"
            };
        }

        // Finish progress only after all mandatory quality work is complete.
        if (step.Progress < craft.CraftProgress)
        {
            if (step.RemainingCP >= 7 && Simulator.CanUseAction(craft, step, CraftAction.CarefulSynthesis))
            {
                return new SolverRecommendation
                {
                    Action = CraftAction.CarefulSynthesis,
                    Comment = $"Progress: {step.Progress}/{craft.CraftProgress}"
                };
            }

            if (Simulator.CanUseAction(craft, step, CraftAction.BasicSynthesis))
            {
                return new SolverRecommendation
                {
                    Action = CraftAction.BasicSynthesis,
                    Comment = $"Progress (basic): {step.Progress}/{craft.CraftProgress}"
                };
            }
        }

        // No useful action
        return new SolverRecommendation { Action = CraftAction.None, Comment = "No available action" };
    }
}
