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
/// Deterministic beam search for rules-complete normal recipes (and the deterministic
/// condition branches of expert recipes, used by the expert policy solver). Every expanded
/// node is scored by a conservative rollout: its own action path plus the memoized shortest
/// reliable finish path, evaluated by the final quality and total steps. This guarantees
/// that a finish-capable plan always exists (the root's finish path is the fallback), keeps
/// quality chains alive exactly as long as they remain finishable, and never lets the greedy
/// StandardSolver result masquerade as the optimum — the baseline is only a seed/fallback and
/// the trace reports whether the beam exceeded it.
/// </summary>
public sealed class DeterministicBeamSearchSolver : IDynamicCraftSolver
{
    private readonly bool retainPartialCandidates;

    public DeterministicBeamSearchSolver() : this(false) { }

    public DeterministicBeamSearchSolver(bool retainPartialCandidates)
        => this.retainPartialCandidates = retainPartialCandidates;

    public string Name => "DeterministicBeamSearch";

    public bool CanSolve(CraftContext context) => !context.Craft.IsExpert;

    public Task<SolverResult> SolveAsync(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken)
        => Task.Run(() => Solve(context, state, options, cancellationToken), cancellationToken);

    public SolverResult Solve(CraftContext context, StepState state, SolverOptions options)
        => Solve(context, state, options, CancellationToken.None);

    /// <summary>Cancellable sync solve; checks the token per expansion batch.</summary>
    public SolverResult Solve(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken)
    {
        var validationError = StateValidator.ValidateContext(context);
        validationError ??= StateValidator.ValidateStep(context.Craft, state);
        if (validationError != null)
            return SolverResult.Unsupported(validationError, CreateSummary(context), Name);

        var summary = CreateSummary(context);
        var simulator = new CraftSimulator(context);
        var feasibility = new ProgressFeasibilitySolver(
            simulator,
            options.TimeBudget,
            cancellationToken);
        var goal = NormalizeGoal(options.Goal, context.Craft);
        var stopwatch = Stopwatch.StartNew();

        var initialResult = simulator.GetResult(state);
        if (initialResult != CraftResult.InProgress)
        {
            return TerminalResult(context.Craft, initialResult, state, Array.Empty<CraftAction>(), summary, stopwatch, goal);
        }

        var requiredQuality = goal.RequiredQuality;
        if (requiredQuality > 0 && requiredQuality != int.MaxValue
            && !feasibility.CanPossiblyReachQuality(state, requiredQuality))
        {
            return SolverResult.Infeasible(
                $"Quality requirement {requiredQuality} is unreachable from quality {state.Quality}",
                summary,
                Name);
        }

        if (!feasibility.CanPossiblyFinish(state))
            return SolverResult.Infeasible("Progress is not reachable from this state", summary, Name);

        // The root's conservative finish path is the guaranteed fallback plan.
        var rootFinish = feasibility.FindShortestReliableFinish(state);
        if (!rootFinish.Feasible)
        {
            // Only a physically proven dead end may be Infeasible; bounded-search exhaustion
            // (width/depth/expansion limits) is a budget outcome, never a proof.
            var reason = rootFinish.Reason ?? "No reliable finish path";
            return rootFinish.Proven
                ? SolverResult.Infeasible(reason, summary, Name)
                : new SolverResult
                {
                    Status = SolverStatus.TimedOut,
                    Trace = summary.CreateTrace(Name, reason),
                    Validation = summary.CreateValidation(),
                    Reason = reason,
                };
        }

        var baseline = RunBaseline(context, simulator, state, goal);
        var expanded = 0;
        var pruned = 0;
        var dominanceHits = 0;
        var budgetExceeded = false;
        var deadline = stopwatch.Elapsed + options.TimeBudget;

        var root = new SearchNode { State = state, Depth = 0, Action = CraftAction.None };
        var beam = new List<SearchNode> { root };
        var transposition = new Dictionary<CraftStateKey, SearchNode>();
        var completed = new List<(StepState Final, SearchNode Node)>();
        (StepState Final, SearchNode Node)? partial = null;
        void RememberPartial(StepState final, SearchNode node)
        {
            if (!retainPartialCandidates || node.Depth > options.MaxDepth) return;
            if (partial is null || HeuristicScorer.CompareTerminal(final, node.Depth,
                partial.Value.Final, partial.Value.Node.Depth, goal, options.PreferCompletionMargin) > 0)
                partial = (final, node);
        }

        // Rollout cache: state key -> final state and actual action count of its conservative
        // finish path. The simulator step index cannot be used here because no-step skills still
        // count as executed actions.
        var rolloutCache = new Dictionary<CraftStateKey, (StepState Final, int Steps)>();
        (StepState Final, int Steps)? Rollout(StepState nodeState)
        {
            var key = CraftStateKey.From(nodeState);
            if (rolloutCache.TryGetValue(key, out var cached))
                return cached;

            var finish = feasibility.FindShortestReliableFinish(nodeState);
            if (!finish.Feasible)
                return null;
            var result = (finish.FinalState, finish.Path.Count);
            rolloutCache[key] = result;
            return result;
        }

        for (var depth = 0; depth < options.MaxDepth && beam.Count > 0; depth++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (expanded >= options.MaxExpandedNodes)
            {
                budgetExceeded = true;
                break;
            }

            if (stopwatch.Elapsed > deadline)
            {
                budgetExceeded = true;
                break;
            }

            var next = new List<SearchNode>();
            foreach (var node in beam)
            {
                if (expanded >= options.MaxExpandedNodes)
                    break;
                if (stopwatch.Elapsed > deadline)
                    break;

                foreach (var action in simulator.GetLegalActions(node.State, includeStochastic: false))
                {
                    if (expanded >= options.MaxExpandedNodes)
                        break;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (stopwatch.Elapsed > deadline)
                        break;

                    expanded++;
                    simulator.TryApplyDeterministic(node.State, action, out var childState);
                    var result = simulator.GetResult(childState);
                    if (result != CraftResult.InProgress)
                    {
                        if (IsSuccessful(result) && HeuristicScorer.GoalSatisfied(childState, goal))
                        {
                            completed.Add((childState, new SearchNode
                            {
                                State = childState,
                                Parent = node,
                                Action = action,
                                Depth = depth + 1,
                            }));
                        }
                        else
                        {
                            if (IsSuccessful(result))
                                RememberPartial(childState, new SearchNode
                                {
                                    State = childState, Parent = node, Action = action, Depth = depth + 1,
                                });
                            pruned++;
                        }

                        continue;
                    }

                    if (!feasibility.CanPossiblyFinish(childState))
                    {
                        pruned++;
                        continue;
                    }

                    if (requiredQuality > 0 && requiredQuality != int.MaxValue
                        && !feasibility.CanPossiblyReachQuality(childState, requiredQuality))
                    {
                        pruned++;
                        continue;
                    }

                    var child = new SearchNode
                    {
                        State = childState,
                        Parent = node,
                        Action = action,
                        Depth = depth + 1,
                    };

                    var key = CraftStateKey.From(childState);
                    if (transposition.TryGetValue(key, out var existing))
                    {
                        // Only keep the earlier (fewer-steps) occurrence of a state; rollout
                        // values are deterministic per state, so an earlier node dominates.
                        dominanceHits++;
                        continue;
                    }

                    transposition[key] = child;
                    next.Add(child);
                }
            }

            if (next.Count == 0)
                break;

            // Rollout pre-filter: evaluate the top quality-leaning candidates AND the top
            // progress-leaning candidates (deduplicated). A quality-first window alone would
            // select only doomed quality chains by the time they have spent their durability,
            // starving the finishable progress branches of rollout scores.
            var qualityWindow = next
                .OrderByDescending(candidate => candidate.State.Quality)
                .ThenByDescending(candidate => candidate.State.Progress)
                .ThenByDescending(candidate => candidate.State.RemainingCP)
                .Take(options.BeamWidth * 2);
            var progressWindow = next
                .OrderByDescending(candidate => candidate.State.Progress)
                .ThenByDescending(candidate => candidate.State.Durability)
                .ThenByDescending(candidate => candidate.State.RemainingCP)
                .Take(options.BeamWidth * 2);
            var rolloutCandidates = qualityWindow
                .Concat(progressWindow)
                .DistinctBy(candidate => CraftStateKey.From(candidate.State))
                .Take(options.BeamWidth * 3)
                .ToList();

            var scored = new List<(SearchNode Node, StepState RolloutFinal, int RolloutSteps)>();
            foreach (var candidate in rolloutCandidates)
            {
                var rollout = Rollout(candidate.State);
                if (rollout is null)
                {
                    pruned++;
                    continue;
                }

                scored.Add((candidate, rollout.Value.Final, candidate.Depth + rollout.Value.Steps));
                var rolloutGoalMet = HeuristicScorer.GoalSatisfied(rollout.Value.Final, goal);
                if (rolloutGoalMet || retainPartialCandidates && (partial is null
                    || HeuristicScorer.CompareTerminal(rollout.Value.Final, candidate.Depth + rollout.Value.Steps,
                        partial.Value.Final, partial.Value.Node.Depth, goal, options.PreferCompletionMargin) > 0))
                {
                    // A verified suffix is already a complete candidate. Preserve it even
                    // when the main beam cannot reach that terminal before its budget ends.
                    var finish = feasibility.FindShortestReliableFinish(candidate.State);
                    var terminalNode = candidate;
                    foreach (var finishAction in finish.Path)
                        terminalNode = new SearchNode
                        {
                            Parent = terminalNode, Action = finishAction,
                            Depth = terminalNode.Depth + 1,
                            State = NextState(simulator, terminalNode.State, finishAction),
                        };
                    if (rolloutGoalMet) completed.Add((rollout.Value.Final, terminalNode));
                    else RememberPartial(rollout.Value.Final, terminalNode);
                }
            }

            if (scored.Count == 0)
                break;

            scored.Sort((left, right) =>
            {
                var leftThreshold = HeuristicScorer.ThresholdMet(left.RolloutFinal.Quality, goal);
                var rightThreshold = HeuristicScorer.ThresholdMet(right.RolloutFinal.Quality, goal);
                var comparison = rightThreshold.CompareTo(leftThreshold);
                if (comparison != 0)
                    return comparison;

                if (HeuristicScorer.IsActionCountPrimary(goal, options.PreferCompletionMargin)
                    && leftThreshold
                    && rightThreshold)
                {
                    comparison = left.RolloutSteps.CompareTo(right.RolloutSteps);
                }
                else
                {
                    comparison = right.RolloutFinal.Quality.CompareTo(left.RolloutFinal.Quality);
                }
                if (comparison != 0)
                    return comparison;
                comparison = left.RolloutSteps.CompareTo(right.RolloutSteps);
                if (comparison != 0)
                    return comparison;
                comparison = right.Node.State.Quality.CompareTo(left.Node.State.Quality);
                if (comparison != 0)
                    return comparison;
                comparison = right.Node.State.Progress.CompareTo(left.Node.State.Progress);
                if (comparison != 0)
                    return comparison;
                comparison = right.Node.State.RemainingCP.CompareTo(left.Node.State.RemainingCP);
                if (comparison != 0)
                    return comparison;
                comparison = right.Node.State.Durability.CompareTo(left.Node.State.Durability);
                if (comparison != 0)
                    return comparison;
                return (int)left.Node.Action - (int)right.Node.Action;
            });

            var beamNext = scored.Take(options.BeamWidth).Select(entry => entry.Node).ToList();

            // Champions: guarantee the best-progress and best-quality branches survive even
            // when the rollout ranking is crowded.
            if (beamNext.Count > 0)
            {
                var progressChampion = next
                    .OrderByDescending(candidate => candidate.State.Progress)
                    .ThenByDescending(candidate => candidate.State.Durability)
                    .ThenByDescending(candidate => candidate.State.RemainingCP)
                    .First();
                if (!beamNext.Contains(progressChampion))
                    beamNext[^1] = progressChampion;

                var qualityChampion = next
                    .OrderByDescending(candidate => candidate.State.Quality)
                    .ThenByDescending(candidate => candidate.State.Progress)
                    .ThenByDescending(candidate => candidate.State.RemainingCP)
                    .First();
                if (!beamNext.Contains(qualityChampion) && beamNext.Count > 1)
                    beamNext[^2] = qualityChampion;
            }

            beam = beamNext;
        }

        stopwatch.Stop();
        var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;

        Comparison<(StepState Final, SearchNode Node)> terminalCompare =
            options.PreferCompletionMargin
                ? (left, right) =>
                {
                    // Live execution: the craft must finish reliably — prefer fewer steps, then
                    // the largest durability/CP margin; quality is only a tiebreak.
                    var comparison = right.Node.Depth.CompareTo(left.Node.Depth);
                    if (comparison != 0)
                        return comparison;
                    comparison = left.Final.Durability.CompareTo(right.Final.Durability);
                    if (comparison != 0)
                        return comparison;
                    comparison = left.Final.RemainingCP.CompareTo(right.Final.RemainingCP);
                    if (comparison != 0)
                        return comparison;
                    return HeuristicScorer.CompareTerminal(
                        left.Final,
                        left.Node.Depth,
                        right.Final,
                        right.Node.Depth,
                        goal,
                        options.PreferCompletionMargin);
                }
                : (left, right) => HeuristicScorer.CompareTerminal(
                    left.Final,
                    left.Node.Depth,
                    right.Final,
                    right.Node.Depth,
                    goal,
                    options.PreferCompletionMargin);

        var bestCompleted = completed
            .OrderByDescending(entry => entry, Comparer<(StepState Final, SearchNode Node)>.Create(terminalCompare))
            .FirstOrDefault();

        if (bestCompleted.Node != null)
        {
            var plan = bestCompleted.Node.PathFromRoot();
            var candidates = completed
                .OrderByDescending(entry => entry, Comparer<(StepState Final, SearchNode Node)>.Create(terminalCompare))
                .Select(entry => entry.Node.PathFromRoot())
                .DistinctBy(path => string.Join(",", path.Select(action => (int)action)))
                .Take(3)
                .ToList();
            var exceededSeed = !baseline.Completed
                || bestCompleted.Final.Quality > baseline.FinalState.Quality;
            return new SolverResult
            {
                Status = SolverStatus.Solved,
                RecommendedAction = plan.Count > 0 ? plan[0] : CraftAction.None,
                PrimaryPlan = plan,
                CandidatePlans = candidates,
                Metrics = MetricsFromFinal(simulator.Context.Craft, bestCompleted.Final, plan.Count, goal),
                Trace = new SolverTrace
                {
                    Algorithm = Name,
                    ExpandedNodes = expanded,
                    PrunedNodes = pruned,
                    DominanceHits = dominanceHits,
                    ElapsedMilliseconds = elapsedMs,
                    RulesetFingerprint = summary.Fingerprint,
                    RuleVersion = summary.RuleVersion,
                    AlgorithmVersion = summary.AlgorithmVersion,
                    ExceededSeed = exceededSeed,
                    TruncationReason = budgetExceeded
                        ? "Search budget exhausted; the reported plan is complete but may not be optimal"
                        : null,
                },
                Validation = summary.CreateValidation(),
                Explanation = CreateExplanation(simulator, feasibility, state, plan, goal),
            };
        }

        if (retainPartialCandidates && partial is { } candidatePartial)
        {
            var plan = candidatePartial.Node.PathFromRoot();
            var reason = "Complete nominal candidate misses the quality goal; retained only as a teacher search seed";
            return new SolverResult
            {
                Status = SolverStatus.Partial, RecommendedAction = plan[0], PrimaryPlan = plan,
                CandidatePlans = new[] { plan }, Metrics = MetricsFromFinal(context.Craft, candidatePartial.Final, plan.Count, goal),
                Validation = summary.CreateValidation(), Reason = reason,
                Trace = summary.CreateTrace(Name, reason) with
                {
                    ExpandedNodes = expanded, PrunedNodes = pruned, DominanceHits = dominanceHits,
                    ElapsedMilliseconds = elapsedMs, TruncationReason = reason,
                },
            };
        }

        // No node completed on its own, but every surviving node has a conservative finish
        // path. Report the best rollout (own path + finish path) as the primary plan.
        var bestRollout = BestRolloutPlan(simulator, feasibility, state, goal, expanded, pruned, dominanceHits, elapsedMs, summary, baseline, budgetExceeded);
        return bestRollout;
    }

    private SolverResult BestRolloutPlan(
        CraftSimulator simulator,
        ProgressFeasibilitySolver feasibility,
        StepState state,
        SolverGoal goal,
        int expanded,
        int pruned,
        int dominanceHits,
        double elapsedMs,
        CraftContextSummary summary,
        BaselineResult baseline,
        bool budgetExceeded)
    {
        // The root's own finish path is the guaranteed plan.
        var finish = feasibility.FindShortestReliableFinish(state);
        if (!finish.Feasible)
        {
            // Only a physically proven dead end may be Infeasible; bounded-search exhaustion
            // is a budget outcome, never a proof.
            var reason = finish.Reason ?? "No reliable finish path";
            return finish.Proven
                ? SolverResult.Infeasible(reason, summary, Name)
                : new SolverResult
                {
                    Status = SolverStatus.TimedOut,
                    Trace = summary.CreateTrace(Name, reason),
                    Validation = summary.CreateValidation(),
                    Reason = reason,
                };
        }

        var final = finish.FinalState;
        var plan = finish.Path;

        // The conservative finish path is progress-only. For a goal with a quality
        // requirement (HQ / collectable threshold) it is NOT an acceptable plan — returning it
        // would let a low-quality fast completion beat the hard goal. But this is also NOT a
        // proof of infeasibility: the beam simply found no goal-satisfying plan within its
        // search budget/limits, and the optimistic quality bound still allows a
        // quality-reachable outcome. Honest status: TimedOut with the exact limitation.
        if (goal.RequiredQuality > 0 && !HeuristicScorer.GoalSatisfied(final, goal))
        {
            var reason = (budgetExceeded
                    ? "Search budget exhausted before a goal-satisfying plan was found"
                    : "Beam search limits reached without a goal-satisfying plan")
                + $"; the conservative progress-only finish would end at quality {final.Quality} "
                + $"(required {goal.RequiredQuality}; optimistic max quality "
                + $"{feasibility.OptimisticQualityMax(state)})";
            return new SolverResult
            {
                Status = SolverStatus.TimedOut,
                Trace = summary.CreateTrace(Name, reason),
                Validation = summary.CreateValidation(),
                Reason = reason,
            };
        }

        var exceededSeed = !baseline.Completed || final.Quality > baseline.FinalState.Quality;
        return new SolverResult
        {
            Status = budgetExceeded ? SolverStatus.Partial : SolverStatus.Solved,
            RecommendedAction = plan.Count > 0 ? plan[0] : CraftAction.None,
            PrimaryPlan = plan,
            CandidatePlans = [plan],
            Metrics = MetricsFromFinal(simulator.Context.Craft, final, plan.Count, goal),
            Trace = new SolverTrace
            {
                Algorithm = Name,
                ExpandedNodes = expanded,
                PrunedNodes = pruned,
                DominanceHits = dominanceHits,
                ElapsedMilliseconds = elapsedMs,
                RulesetFingerprint = summary.Fingerprint,
                RuleVersion = summary.RuleVersion,
                AlgorithmVersion = summary.AlgorithmVersion,
                ExceededSeed = exceededSeed,
                TruncationReason = budgetExceeded
                    ? "Search budget exhausted before a self-completing plan was found; using the conservative finish path"
                    : "No self-completing plan found; using the conservative finish path",
            },
            Validation = summary.CreateValidation(),
            Reason = budgetExceeded
                ? "Search budget exhausted; the conservative finish path is attached"
                : null,
            Explanation = CreateExplanation(simulator, feasibility, state, plan, goal),
        };
    }

    private static SolverMetrics MetricsFromFinal(CraftState craft, StepState final, int steps, SolverGoal goal)
        => new()
        {
            CompletionProbability = 1d,
            ThresholdProbability = HeuristicScorer.ThresholdMet(final.Quality, goal) ? 1d : 0d,
            HqProbability = final.Quality >= craft.CraftQualityMax ? 1d : 0d,
            ExpectedQuality = final.Quality,
            MinQuality = final.Quality,
            MaxQuality = final.Quality,
            ExpectedSteps = steps,
            ExpectedRemainingCp = final.RemainingCP,
            ExpectedRemainingDurability = final.Durability,
        };

    private static SolverGoal NormalizeGoal(SolverGoal goal, CraftState craft)
    {
        if (goal.Kind == SolverGoalKind.MaximizeHqQuality
            && (goal.QualityThreshold is null || goal.QualityThreshold.Value == int.MaxValue))
        {
            return goal with { QualityThreshold = craft.CraftQualityMax };
        }

        return goal;
    }

    private static SolverExplanation? CreateExplanation(
        CraftSimulator simulator,
        ProgressFeasibilitySolver feasibility,
        StepState state,
        IReadOnlyList<CraftAction> plan,
        SolverGoal goal)
    {
        if (plan.Count == 0)
            return null;

        var finish = feasibility.FindShortestReliableFinish(state);
        var requiredQuality = goal.RequiredQuality;
        return new SolverExplanation
        {
            ProgressMissing = Math.Max(0, simulator.Context.Craft.CraftProgress - state.Progress),
            QualityMissing = requiredQuality > 0 && requiredQuality != int.MaxValue
                ? Math.Max(0, requiredQuality - state.Quality)
                : 0,
            ReservedDurability = state.Durability,
            ReservedCp = state.RemainingCP,
            ConservativeFinishPath = finish.Feasible
                ? string.Join(" → ", finish.Path.Select(action => action.ToString()))
                : "No conservative finish path proven",
            Reason = $"First action {plan[0]} ({simulator.Context.Ruleset.Actions[plan[0]].Name})",
        };
    }

    private static bool IsSuccessful(CraftResult result) => result is
        CraftResult.SucceededMaxQuality
        or CraftResult.SucceededSomeQuality
        or CraftResult.SucceededNoQualityReq
        or CraftResult.SucceededMetQualityReq;

    private static SolverResult TerminalResult(
        CraftState craft,
        CraftResult result,
        StepState state,
        IReadOnlyList<CraftAction> plan,
        CraftContextSummary summary,
        Stopwatch stopwatch,
        SolverGoal goal)
    {
        stopwatch.Stop();
        // Physical completion is not enough: a plan only counts as Solved when the goal is
        // satisfied. A physically finished craft that misses the HQ/collectable threshold is
        // an infeasible order outcome, not a solved one.
        var physicallyDone = IsSuccessful(result);
        var goalSatisfied = HeuristicScorer.GoalSatisfied(state, goal);
        var success = physicallyDone && goalSatisfied;
        var failureReason = !physicallyDone
            ? $"Craft is already {result}"
            : $"Craft is physically complete but does not meet the quality goal "
                + $"(quality {state.Quality} < required {goal.RequiredQuality})";
        return new SolverResult
        {
            Status = success ? SolverStatus.Solved : SolverStatus.Infeasible,
            RecommendedAction = CraftAction.None,
            PrimaryPlan = plan,
            Metrics = success ? MetricsFromFinal(craft, state, plan.Count, goal) : new SolverMetrics(),
            Trace = new SolverTrace
            {
                Algorithm = "DeterministicBeamSearch",
                ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
                RulesetFingerprint = summary.Fingerprint,
                RuleVersion = summary.RuleVersion,
                AlgorithmVersion = summary.AlgorithmVersion,
                FailureReason = success ? null : failureReason,
            },
            Validation = summary.CreateValidation(),
            Reason = success ? null : failureReason,
        };
    }

    private static BaselineResult RunBaseline(
        CraftContext context,
        CraftSimulator simulator,
        StepState state,
        SolverGoal goal)
    {
        var standard = new StandardSolver();
        var step = state;
        var plan = new List<CraftAction>();
        for (var index = 0; index < 100; index++)
        {
            var result = simulator.GetResult(step);
            if (result != CraftResult.InProgress)
                return new BaselineResult(IsSuccessful(result), step, plan);
            if (!standard.CanSolve(context.Craft))
                break;

            var recommendation = standard.Solve(context.Craft, step);
            if (!recommendation.IsValid)
                break;
            if (!simulator.CanUseAction(step, recommendation.Action))
                break;

            var definition = context.Ruleset.Actions[recommendation.Action];
            if (definition.IsStochastic)
                break;

            plan.Add(recommendation.Action);
            step = simulator.SimulateDeterministic(step, recommendation.Action).State;
        }

        return new BaselineResult(false, step, plan);
    }

    private static StepState NextState(CraftSimulator simulator, StepState state, CraftAction action)
    {
        simulator.TryApplyDeterministic(state, action, out var next);
        return next;
    }

    private sealed record BaselineResult(bool Completed, StepState FinalState, IReadOnlyList<CraftAction> Plan);

    private static CraftContextSummary CreateSummary(CraftContext context)
        => new(
            context.Ruleset.Version.Display,
            context.Ruleset.Version.Fingerprint,
            context.Ruleset.AlgorithmVersion,
            context.Ruleset.PendingValidationFields);
}
