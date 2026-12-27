using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;

namespace Ruri.Crafting.Solvers;

/// <summary>A short, bounded finish proposal, accepted only after every reachable outcome is checked.</summary>
internal static class ReliableFinishSolver
{
    public static SolverResult? TrySolve(CraftContext context, StepState state, SolverOptions options,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var goal = options.Goal.Kind == SolverGoalKind.MaximizeHqQuality
            && options.Goal.RequiredQuality == int.MaxValue
                ? options.Goal with { QualityThreshold = context.Craft.CraftQualityMax } : options.Goal;
        if (goal.Kind == SolverGoalKind.MaximizeExpectedQuality || state.Quality < goal.RequiredQuality
            || options.MaxDepth <= 0 || options.MaxExpandedNodes <= 0 || options.TimeBudget <= TimeSpan.Zero
            || StateValidator.ValidateContext(context) is not null
            || StateValidator.ValidateStep(context.Craft, state) is not null)
            return null;
        var simulator = new CraftSimulator(context);
        if (simulator.GetResult(state) != CraftResult.InProgress) return null;
        var clock = Stopwatch.StartNew();
        // Work is bounded by node limits (finish search expansions, 25k verification nodes);
        // the wall-clock budget is only a ceiling. A tight 150 ms ceiling made the outcome depend
        // on machine load (the same state could be finished or rejected), so the ceiling is the
        // request budget while the node limits keep the normal cost at a few milliseconds.
        var budget = options.TimeBudget;
        var finish = new ProgressFeasibilitySolver(simulator, budget, token)
            .FindShortestReliableFinish(state);
        if (!finish.Feasible || finish.Path.Count == 0 || finish.Path.Count > options.MaxDepth) return null;
        var proof = ExactPlanVerifier.Verify(context, state, finish.Path, goal,
            Math.Min(25_000, options.MaxExpandedNodes), clock, budget, token);
        if (proof.Metrics is not { } metrics) return null;
        var plan = finish.Path.ToArray();
        var summary = new CraftContextSummary(context.Ruleset.Version.Display,
            context.Ruleset.Version.Fingerprint, context.Ruleset.AlgorithmVersion,
            context.Ruleset.PendingValidationFields);
        return new SolverResult
        {
            Status = SolverStatus.Solved, RecommendedAction = plan[0], PrimaryPlan = plan,
            CandidatePlans = new[] { (IReadOnlyList<CraftAction>)plan }, Metrics = metrics,
            Trace = summary.CreateTrace("ReliableFinish+ExactOutcomeVerification") with
            { ExpandedNodes = proof.ExpandedNodes, ElapsedMilliseconds = clock.Elapsed.TotalMilliseconds },
            Validation = summary.CreateValidation(),
            Reason = "传统算法已验证完整收尾路线，保持当前品质目标",
        };
    }
}
