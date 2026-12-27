using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Models;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;

namespace Ruri.Crafting.Execution;

public static class CraftStartingQualityCalculator
{
    public static int Calculate(CraftRecipe recipe, InventorySnapshot inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        return Calculate(recipe, itemId => inventory.GetItemCount(itemId).Hq);
    }

    /// <summary>
    /// Starting quality when <paramref name="availableHq"/> HQ units of each ingredient can be
    /// used (the plan check adds HQ materials the plan itself makes or buys before this craft).
    /// </summary>
    public static int Calculate(CraftRecipe recipe, Func<uint, int> availableHq)
    {
        ArgumentNullException.ThrowIfNull(recipe);
        ArgumentNullException.ThrowIfNull(availableHq);
        if (recipe.CraftQualityMax <= 0 || recipe.MaterialQualityFactor <= 0)
            return 0;

        long weightedTotal = 0;
        long weightedHq = 0;
        foreach (var ingredient in recipe.IngredientQuality)
        {
            if (!ingredient.CanBeHq || ingredient.Quantity <= 0 || ingredient.ItemLevel <= 0)
                continue;

            weightedTotal = checked(weightedTotal + (long)ingredient.ItemLevel * ingredient.Quantity);
            var assignedHq = Math.Clamp(availableHq(ingredient.ItemId), 0, ingredient.Quantity);
            weightedHq = checked(weightedHq + (long)ingredient.ItemLevel * assignedHq);
        }

        if (weightedTotal == 0 || weightedHq == 0)
            return 0;

        var scaledMaximum = checked((long)recipe.CraftQualityMax * recipe.MaterialQualityFactor / 100);
        return checked((int)Math.Clamp(weightedHq * scaledMaximum / weightedTotal, 0, recipe.CraftQualityMax));
    }
}

public sealed record CraftPreflightEvaluation
{
    public bool Success { get; init; }
    public int StartingQuality { get; init; }
    public int ProjectedQuality { get; init; }
    public string Detail { get; init; } = string.Empty;

    public static CraftPreflightEvaluation Ready(
        int startingQuality,
        int projectedQuality,
        string detail)
        => new()
        {
            Success = true,
            StartingQuality = startingQuality,
            ProjectedQuality = projectedQuality,
            Detail = detail,
        };

    public static CraftPreflightEvaluation Rejected(string detail)
        => new() { Detail = detail };
}

public interface ICraftPreflightEvaluator
{
    Task<CraftPreflightEvaluation> EvaluateAsync(
        CraftState craft,
        int startingQuality,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Feasibility-only check used by planning proofs (for example "NQ materials still reach HQ").
    /// It answers the same question as <see cref="EvaluateAsync"/> but with a short budget: the
    /// route itself is not used, so the search does not spend time shortening it, and an unproven
    /// answer only keeps the caller's conservative default. Implementations without a cheaper mode
    /// run the full preflight.
    /// </summary>
    Task<CraftPreflightEvaluation> EvaluateFeasibilityAsync(
        CraftState craft,
        int startingQuality,
        CancellationToken cancellationToken = default)
        => EvaluateAsync(craft, startingQuality, cancellationToken);
}

public sealed class CraftPreflightEvaluator(SolverRouter router) : ICraftPreflightEvaluator
{
    /// <summary>Same ceiling as a dry-run solve: 5 s budget + 3 s recovery, 60 s means wedged.</summary>
    internal static readonly TimeSpan PreflightHardTimeout = CraftingExecutor.DryRunSolveHardTimeout;

    /// <summary>
    /// Budget of <see cref="EvaluateFeasibilityAsync"/>. In the full preflight most of the 5 s
    /// after the first route goes into shortening it (improvement window) and an unprovable state
    /// waits the whole 5 s; a proof never executes its route. 2026-10-18 benchmark (699 ordinary
    /// level-groups x audit/mid stats, HQ from NQ materials): 2.5 s proves every scenario the 5 s
    /// preflight proves and needs about 40 % less time (unprovable ones about half); 1.5 s lost
    /// two hard level-100 groups.
    /// </summary>
    public static readonly TimeSpan FeasibilityTimeBudget = TimeSpan.FromMilliseconds(2500);

    private readonly SolverRouter _router = router ?? throw new ArgumentNullException(nameof(router));

    /// <summary>Solver options of a full preflight (<paramref name="feasibilityOnly"/> false) or of a
    /// feasibility proof. Public so offline benchmarks measure exactly what the plugin runs.</summary>
    public static SolverOptions CreateOptions(CraftState craft, bool feasibilityOnly)
    {
        ArgumentNullException.ThrowIfNull(craft);
        var goal = SolverGoal.FromCraft(craft);
        var options = SolverOptions.ForDryRun() with
        {
            Goal = goal,
            RiskProfile = RiskProfile.Conservative,
            AllowStochastic = false,
            EnableLiveRecovery = goal.Kind == SolverGoalKind.CompleteOnly,
        };
        return feasibilityOnly ? options with { TimeBudget = FeasibilityTimeBudget } : options;
    }

    public Task<CraftPreflightEvaluation> EvaluateAsync(
        CraftState craft,
        int startingQuality,
        CancellationToken cancellationToken = default)
        => EvaluateCoreAsync(craft, startingQuality, feasibilityOnly: false, cancellationToken);

    public Task<CraftPreflightEvaluation> EvaluateFeasibilityAsync(
        CraftState craft,
        int startingQuality,
        CancellationToken cancellationToken = default)
        => EvaluateCoreAsync(craft, startingQuality, feasibilityOnly: true, cancellationToken);

    private async Task<CraftPreflightEvaluation> EvaluateCoreAsync(
        CraftState craft,
        int startingQuality,
        bool feasibilityOnly,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(craft);
        var context = CraftContext.CreateDefault(craft);
        var initial = new CraftSimulator(context).CreateInitial(startingQuality);
        var goal = SolverGoal.FromCraft(craft);
        SolverResult solve;
        try
        {
            // The router's dry-run budget is 5 s (+3 s recovery). The ceiling only protects the
            // order pipeline and the stop button from a search that ignores its own budget;
            // a timeout rejects before any material is consumed (fail closed).
            solve = await _router.SolveAsync(
                    context,
                    initial,
                    CreateOptions(craft, feasibilityOnly),
                    cancellationToken)
                .WaitAsync(PreflightHardTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return CraftPreflightEvaluation.Rejected(
                $"HQ 预检超过 {PreflightHardTimeout.TotalSeconds:0} 秒没算完，没有开始制作。");
        }

        var projectedQuality = Math.Max(
            startingQuality,
            solve.Metrics.MinQuality);
        if (solve.Status != SolverStatus.Solved)
        {
            return CraftPreflightEvaluation.Rejected(
                $"HQ 预检没通过：{SolverFailureText.Describe(solve.Status, solve.Reason ?? solve.Trace.FailureReason)}"
                + $"（初始品质 {startingQuality}，预计 {projectedQuality}/{craft.CraftQualityMax}）");
        }

        if (goal.RequiredQuality > 0 && projectedQuality < goal.RequiredQuality)
        {
            return CraftPreflightEvaluation.Rejected(
                $"HQ 预检：预计品质 {projectedQuality} 达不到要求的 {goal.RequiredQuality}（初始品质 {startingQuality}）。");
        }

        return CraftPreflightEvaluation.Ready(
            startingQuality,
            projectedQuality,
            $"HQ 预检通过：初始品质 {startingQuality}，预计 {projectedQuality}/{craft.CraftQualityMax}，"
            + $"共 {solve.PrimaryPlan.Count} 步（{solve.Trace.Algorithm}）。");
    }
}
