using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Expert-recipe solver: builds a dynamic condition policy tree instead of a fixed macro.
/// Every node solves its state with the deterministic beam search, then branches over the
/// modeled condition transitions. When the real snapshot is not in the tree the router
/// re-solves; the tree is advisory. An unmodeled expert ruleset returns Unsupported with a
/// structured reason — it never falls through to the normal solver.
/// </summary>
public sealed class ExpertPolicySolver : IDynamicCraftSolver
{
    public string Name => "ExpertPolicy";

    public bool CanSolve(CraftContext context)
        => context.Craft.IsExpert && context.Ruleset.IsExpertConditionModeled;

    public Task<SolverResult> SolveAsync(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken)
        => Task.Run(() => Solve(context, state, options, cancellationToken), cancellationToken);

    public SolverResult Solve(CraftContext context, StepState state, SolverOptions options)
        => Solve(context, state, options, CancellationToken.None);

    /// <summary>Cancellable sync solve; checks the token per tree node.</summary>
    public SolverResult Solve(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken)
    {
        var summary = new CraftContextSummary(
            context.Ruleset.Version.Display,
            context.Ruleset.Version.Fingerprint,
            context.Ruleset.AlgorithmVersion,
            context.Ruleset.PendingValidationFields);

        var validationError = StateValidator.ValidateContext(context);
        validationError ??= StateValidator.ValidateStep(context.Craft, state);
        if (validationError != null)
            return SolverResult.Unsupported(validationError, summary, Name);

        if (!context.Ruleset.IsExpertConditionModeled)
        {
            return SolverResult.Unsupported(
                "Expert condition transition matrix is not modeled in ruleset "
                + $"{context.Ruleset.Version.Display}; refusing to substitute the normal solver",
                summary,
                Name);
        }

        var simulator = new CraftSimulator(context);
        var stopwatch = Stopwatch.StartNew();
        var expandedNodes = 0;
        var truncated = false;
        var truncationReason = (string?)null;
        var beam = new DeterministicBeamSearchSolver();
        var policyLookup = new Dictionary<CraftStateKey, CraftAction>();
        var nodeOptions = new SolverOptions
        {
            Goal = options.Goal,
            RiskProfile = options.RiskProfile,
            BeamWidth = Math.Max(6, Math.Min(options.BeamWidth, 14)),
            MaxDepth = Math.Min(options.MaxDepth, 24),
            MaxExpandedNodes = Math.Min(options.MaxExpandedNodes, 3000),
            // The node budget is the binding per-node limit; the wall-clock ceiling only guards
            // against runaway nodes (a flat 80 ms made trees load-dependent). Short UI budgets
            // keep the previous 80 ms ceiling.
            TimeBudget = TimeSpan.FromMilliseconds(Math.Min(options.TimeBudget.TotalMilliseconds,
                Math.Max(80, options.TimeBudget.TotalMilliseconds / 4))),
            AllowStochastic = false,
            PreferCompletionMargin = options.PreferCompletionMargin,
        };

        var initialResult = simulator.GetResult(state);
        if (initialResult != CraftResult.InProgress)
        {
            var physicallyDone = initialResult is CraftResult.SucceededMaxQuality
                or CraftResult.SucceededSomeQuality
                or CraftResult.SucceededNoQualityReq
                or CraftResult.SucceededMetQualityReq;
            // Physical completion alone is not a solved order: an HQ/collectable goal that is
            // missed on a physically finished craft is an infeasible order outcome.
            var goalSatisfied = physicallyDone && HeuristicScorer.GoalSatisfied(state, options.Goal);
            var failureReason = !physicallyDone
                ? $"Craft is already {initialResult}"
                : $"Craft is physically complete but does not meet the quality goal "
                    + $"(quality {state.Quality} < required {options.Goal.RequiredQuality})";
            stopwatch.Stop();
            return new SolverResult
            {
                Status = goalSatisfied ? SolverStatus.Solved : SolverStatus.Infeasible,
                Trace = summary.CreateTrace(Name, goalSatisfied ? null : failureReason),
                Validation = summary.CreateValidation(),
                Reason = goalSatisfied ? null : failureReason,
            };
        }

        var rootSummary = Summarize(state);
        var rootSolve = beam.Solve(context, state, nodeOptions, cancellationToken);
        expandedNodes += rootSolve.Trace.ExpandedNodes;
        if (rootSolve.RecommendedAction == CraftAction.None)
        {
            stopwatch.Stop();
            return new SolverResult
            {
                Status = rootSolve.Status is SolverStatus.TimedOut or SolverStatus.Partial
                    ? SolverStatus.Partial
                    : rootSolve.Status,
                Trace = new SolverTrace
                {
                    Algorithm = Name,
                    ExpandedNodes = expandedNodes,
                    ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
                    RulesetFingerprint = summary.Fingerprint,
                    RuleVersion = summary.RuleVersion,
                    AlgorithmVersion = summary.AlgorithmVersion,
                    FailureReason = rootSolve.Reason
                        ?? $"Expert root solve returned {rootSolve.Status}",
                },
                Validation = summary.CreateValidation(),
                Reason = rootSolve.Reason ?? $"Expert root solve returned {rootSolve.Status}",
            };
        }

        var maxDepth = options.ExpertTreeMaxDepth;
        var maxNodes = options.ExpertTreeMaxNodes;
        var treeNodes = 1; // the root node itself
        var children = new List<PolicyNode>();
        foreach (var outcome in simulator.EnumerateOutcomes(state, rootSolve.RecommendedAction))
        {
            if (outcome.Status != TransitionStatus.Applied)
                continue;
            if (treeNodes >= maxNodes || stopwatch.Elapsed > options.TimeBudget)
            {
                truncated = true;
                truncationReason = "Expert policy tree node budget exceeded";
                break;
            }

            var child = BuildNode(
                simulator,
                beam,
                nodeOptions,
                options.TimeBudget,
                outcome.State,
                outcome.Probability,
                depth: 1,
                maxDepth,
                maxNodes,
                summary,
                policyLookup,
                stopwatch,
                cancellationToken,
                ref expandedNodes,
                ref treeNodes,
                ref truncated,
                ref truncationReason);
            children.Add(child);
        }

        stopwatch.Stop();

        var tree = new PolicyTree(
            rootSummary,
            children,
            TotalNodes: treeNodes,
            truncated,
            truncationReason);

        var result = new SolverResult
        {
            // A Solved tree must sit on a Solved root: a truncated/partial root solve can only
            // produce a Partial policy, never a verified Solved answer.
            Status = truncated || rootSolve.Status != SolverStatus.Solved
                ? SolverStatus.Partial
                : SolverStatus.Solved,
            RecommendedAction = rootSolve.RecommendedAction,
            PrimaryPlan = rootSolve.PrimaryPlan,
            PolicyTree = tree,
            Metrics = rootSolve.Metrics,
            Trace = new SolverTrace
            {
                Algorithm = Name,
                ExpandedNodes = expandedNodes,
                ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
                RulesetFingerprint = summary.Fingerprint,
                RuleVersion = summary.RuleVersion,
                AlgorithmVersion = summary.AlgorithmVersion,
                TruncationReason = truncationReason,
            },
            Validation = summary.CreateValidation(),
            Explanation = rootSolve.Explanation,
            Reason = truncated ? "Policy tree truncated by budget; root recommendation is still valid" : null,
        };

        if (options.MonteCarloRounds > 0 && policyLookup.Count > 0)
        {
            result = result with
            {
                MonteCarlo = new MonteCarloEvaluator(context, options.Seed)
                    .Evaluate(
                        state,
                        maxDepth: Math.Max(rootSolve.PrimaryPlan.Count, 8),
                        policy: current => policyLookup.TryGetValue(CraftStateKey.From(current), out var action)
                            ? action
                            : null,
                        rounds: options.MonteCarloRounds,
                        options.Goal,
                        expected: rootSolve.Metrics),
            };
        }

        return result;
    }

    private PolicyNode BuildNode(
        CraftSimulator simulator,
        DeterministicBeamSearchSolver beam,
        SolverOptions nodeOptions,
        TimeSpan totalTimeBudget,
        StepState state,
        double probability,
        int depth,
        int maxDepth,
        int maxNodes,
        CraftContextSummary summary,
        Dictionary<CraftStateKey, CraftAction> policyLookup,
        Stopwatch stopwatch,
        CancellationToken cancellationToken,
        ref int expandedNodes,
        ref int treeNodes,
        ref bool truncated,
        ref string? truncationReason)
    {
        if (depth > maxDepth)
        {
            // Depth-exceeded terminal markers are not policy nodes and do not consume the
            // node budget.
            return new PolicyNode
            {
                State = Summarize(state),
                Condition = state.Condition,
                RecommendedAction = CraftAction.None,
                FallbackAction = CraftAction.None,
                Probability = probability,
                ActionReason = "Tree depth exceeded",
            };
        }

        treeNodes++;
        if (treeNodes > maxNodes)
        {
            truncated = true;
            truncationReason ??= "Expert policy tree node budget exceeded";
            return new PolicyNode
            {
                State = Summarize(state),
                Condition = state.Condition,
                RecommendedAction = CraftAction.None,
                FallbackAction = CraftAction.None,
                Probability = probability,
                ActionReason = "Tree node budget exceeded",
            };
        }

        var solve = beam.Solve(simulator.Context, state, nodeOptions, cancellationToken);
        expandedNodes += solve.Trace.ExpandedNodes;
        var action = solve.RecommendedAction;
        if (action != CraftAction.None)
            policyLookup[CraftStateKey.From(state)] = action;

        var children = new List<PolicyNode>();
        if (action != CraftAction.None)
        {
            foreach (var outcome in simulator.EnumerateOutcomes(state, action))
            {
                if (outcome.Status != TransitionStatus.Applied)
                    continue;
                if (treeNodes >= maxNodes || stopwatch.Elapsed > totalTimeBudget)
                {
                    truncated = true;
                    truncationReason ??= "Expert policy tree node budget exceeded";
                    break;
                }

                children.Add(BuildNode(
                    simulator,
                    beam,
                    nodeOptions,
                    totalTimeBudget,
                    outcome.State,
                    outcome.Probability,
                    depth + 1,
                    maxDepth,
                    maxNodes,
                    summary,
                    policyLookup,
                    stopwatch,
                    cancellationToken,
                    ref expandedNodes,
                    ref treeNodes,
                    ref truncated,
                    ref truncationReason));
            }
        }

        return new PolicyNode
        {
            State = Summarize(state),
            Condition = state.Condition,
            RecommendedAction = action,
            ActionReason = action == CraftAction.None
                ? solve.Reason ?? "No safe action"
                : $"Beam solve ({solve.Metrics.CompletionProbability:0.###} completion)",
            FallbackAction = action == CraftAction.None ? CraftAction.None : action,
            Probability = probability,
            Metrics = solve.Metrics,
            Children = children,
            LegalActionCount = simulator.GetLegalActions(state, includeStochastic: false).Count,
        };
    }

    private static CraftStateKeySummary Summarize(StepState state) => new(
        state.Index,
        state.Durability,
        state.Progress,
        state.Quality,
        state.RemainingCP,
        state.Condition);
}
