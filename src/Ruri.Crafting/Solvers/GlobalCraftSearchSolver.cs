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
/// Global quality/progress solver inspired by Raphael: best-first branch-and-bound with an
/// optimistic quality bound, a proven progress guard, and Pareto pruning for equivalent effect
/// states. Live execution consumes only the first action and solves again from the observed state.
/// </summary>
public sealed class GlobalCraftSearchSolver : IDynamicCraftSolver
{
    private const string Algorithm = "GlobalParetoSearch";

    private static readonly CraftAction[][] LeadingMacroMoves =
    [
        [
            CraftAction.Reflect,
            CraftAction.BasicTouch,
            CraftAction.RefinedTouch,
            CraftAction.Innovation,
            CraftAction.PrudentTouch,
            CraftAction.BasicTouch,
            CraftAction.StandardTouch,
            CraftAction.AdvancedTouch,
        ],
        [CraftAction.Reflect, CraftAction.BasicTouch, CraftAction.RefinedTouch],
        [CraftAction.BasicTouch, CraftAction.StandardTouch],
        [CraftAction.BasicTouch, CraftAction.StandardTouch, CraftAction.AdvancedTouch],
        [CraftAction.BasicTouch, CraftAction.RefinedTouch],
        [CraftAction.Innovation, CraftAction.BasicTouch, CraftAction.StandardTouch, CraftAction.AdvancedTouch],
        [CraftAction.ImmaculateMend, CraftAction.Veneration, CraftAction.Groundwork,
            CraftAction.Groundwork, CraftAction.Groundwork],
    ];

    private static readonly CraftAction[] QualityFinisher =
    [
        CraftAction.ImmaculateMend,
        CraftAction.Innovation,
        CraftAction.PrudentTouch,
        CraftAction.Innovation,
        CraftAction.BasicTouch,
        CraftAction.StandardTouch,
        CraftAction.AdvancedTouch,
        CraftAction.ByregotsBlessing,
    ];

    private static readonly CraftAction[] QualityAndProgressFinisher =
    [
        .. QualityFinisher,
        CraftAction.TrainedPerfection,
        CraftAction.Veneration,
        CraftAction.Groundwork,
        CraftAction.Groundwork,
        CraftAction.CarefulSynthesis,
    ];

    private static readonly CraftAction[] SemanticPlan =
    [
        CraftAction.Reflect,
        // Quality opener.
        CraftAction.BasicTouch,
        CraftAction.RefinedTouch,
        CraftAction.Innovation,
        CraftAction.PrudentTouch,
        CraftAction.BasicTouch,
        CraftAction.StandardTouch,
        CraftAction.AdvancedTouch,
        // First progress block.
        CraftAction.ImmaculateMend,
        CraftAction.Veneration,
        CraftAction.Groundwork,
        CraftAction.Groundwork,
        CraftAction.Groundwork,
        CraftAction.PrudentSynthesis,
        .. QualityAndProgressFinisher,
    ];

    // SemanticPlanSuffixes[i] == SemanticPlan[i..]; the final entry is empty.
    private static readonly CraftAction[][] SemanticPlanSuffixes = Enumerable
        .Range(0, SemanticPlan.Length + 1)
        .Select(index => SemanticPlan[index..])
        .ToArray();

    private static readonly CraftAction[][] TrailingMacroMoves =
    [
        [CraftAction.Veneration, CraftAction.Groundwork, CraftAction.Groundwork, CraftAction.Groundwork],
        [
            CraftAction.TrainedPerfection,
            CraftAction.Veneration,
            CraftAction.Groundwork,
            CraftAction.Groundwork,
            CraftAction.CarefulSynthesis,
        ],
    ];

    public string Name => Algorithm;

    public bool CanSolve(CraftContext context) => context is not null && !context.Craft.IsExpert;

    public Task<SolverResult> SolveAsync(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken)
        => Task.Run(() => Solve(context, state, options, cancellationToken), cancellationToken);

    public SolverResult Solve(CraftContext context, StepState state, SolverOptions options)
        => Solve(context, state, options, CancellationToken.None);

    public SolverResult Solve(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(options);

        var summary = CreateSummary(context);
        var validationError = StateValidator.ValidateContext(context);
        validationError ??= StateValidator.ValidateStep(context.Craft, state);
        if (validationError != null)
            return SolverResult.Unsupported(validationError, summary, Algorithm);

        var simulator = new CraftSimulator(context);
        var goal = NormalizeGoal(options.Goal, context.Craft);
        var terminal = simulator.GetResult(state);
        if (terminal != CraftResult.InProgress)
            return TerminalResult(context.Craft, state, terminal, goal, summary);

        var feasibility = new ProgressFeasibilitySolver(
            simulator,
            options.TimeBudget,
            cancellationToken);
        if (!feasibility.CanPossiblyFinish(state))
            return SolverResult.Infeasible("Progress is not reachable from this state", summary, Algorithm);

        var qualityBound = new QualityUpperBoundSolver(simulator);
        var optimisticProgressPerStep = OptimisticProgressPerStep(simulator);
        var stopwatch = Stopwatch.StartNew();
        var deadline = stopwatch.Elapsed + options.TimeBudget;
        var queue = new PriorityQueue<SearchNode, SearchPriority>();
        var pareto = new Dictionary<FrontierKey, List<ParetoEntry>>();
        var root = new SearchNode(state, Array.Empty<CraftAction>(), 0);
        AddPareto(root.State, root.Depth, pareto);
        queue.Enqueue(root, SearchPriority.From(
            root.State,
            qualityBound.Estimate(root.State, goal),
            FinishStepLowerBound(root.State, simulator, optimisticProgressPerStep),
            root.Depth,
            options.PreferCompletionMargin,
            feasibility,
            context.Craft,
            goal));

        // Seed branch-and-bound with a simulator-verified finish-capable incumbent. The live
        // observer cannot always expose previous-action history, so semantic suffix recovery
        // may be unavailable and the bounded global search can otherwise expire before its
        // first terminal rollout. The global search still replaces this candidate whenever it
        // finds a better terminal state.
        SearchCandidate? best = CreateIncumbent(
            simulator,
            feasibility,
            state,
            goal,
            cancellationToken);
        var expanded = 0;
        var pruned = 0;
        var dominanceHits = 0;
        var budgetExceeded = false;

        while (queue.TryDequeue(out var node, out var priority))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (HeuristicScorer.IsActionCountPrimary(goal, options.PreferCompletionMargin)
                && best is not null
                && HeuristicScorer.GoalSatisfied(best.FinalState, goal)
                && priority.ActionCountLowerBound > best.Plan.Count)
            {
                // The optimistic progress lower bound already exceeds the incumbent's actual
                // action count. No remaining node can produce a shorter hard-goal plan.
                break;
            }
            if (expanded >= options.MaxExpandedNodes || stopwatch.Elapsed > deadline)
            {
                budgetExceeded = true;
                break;
            }

            expanded++;
            if (ShouldEvaluateFinish(node.State, simulator, goal, optimisticProgressPerStep))
            {
                var finish = feasibility.FindShortestReliableFinish(node.State);
                if (finish.Feasible)
                {
                    var rolloutFinal = finish.FinalState;
                    var rolloutPlan = Append(node.Actions, finish.Path);
                    ConsiderCandidate(
                        ref best,
                        rolloutFinal,
                        rolloutPlan,
                        goal,
                        options.PreferCompletionMargin);
                }
            }

            if (node.Depth >= options.MaxDepth || node.State.Progress >= context.Craft.CraftProgress)
                continue;

            var legal = simulator.GetLegalActions(node.State, includeStochastic: false);
            foreach (var move in OrderMoves(legal, simulator, node.State, goal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (expanded >= options.MaxExpandedNodes || stopwatch.Elapsed > deadline)
                {
                    budgetExceeded = true;
                    break;
                }

                // Deterministic search is the live-safe path. Stochastic actions are handled by
                // the existing expectimax route until a probabilistic global backend is enabled.
                // OrderMoves already replayed the move; the simulator is deterministic.
                var child = move.Child;
                var childActions = Append(node.Actions, move.Actions);
                var childResult = simulator.GetResult(child);
                if (childResult != CraftResult.InProgress)
                {
                    if (IsSuccessful(childResult))
                    {
                        ConsiderCandidate(
                            ref best,
                            child,
                            childActions,
                            goal,
                            options.PreferCompletionMargin);
                        if (!options.PreferCompletionMargin
                            && best is not null
                            && best.FinalState.Quality >= goal.RequiredQuality
                            && HeuristicScorer.GoalSatisfied(best.FinalState, goal))
                        {
                            // Quality-first compatibility mode can stop after the first
                            // target-quality plan because action count is only a tie-breaker.
                            budgetExceeded = false;
                            queue.Clear();
                            break;
                        }
                    }
                    else
                        pruned++;
                    continue;
                }

                if (!feasibility.CanPossiblyFinish(child))
                {
                    pruned++;
                    continue;
                }

                var upperQuality = qualityBound.Estimate(child, goal);
                if (goal.RequiredQuality > 0 && upperQuality < goal.RequiredQuality)
                {
                    pruned++;
                    continue;
                }

                if (!AddPareto(child, childActions.Count, pareto))
                {
                    dominanceHits++;
                    pruned++;
                    continue;
                }

                var childNode = new SearchNode(child, childActions, node.Depth + move.Actions.Count);
                queue.Enqueue(
                    childNode,
                    SearchPriority.From(
                        child,
                        upperQuality,
                        FinishStepLowerBound(child, simulator, optimisticProgressPerStep),
                        childActions.Count,
                        options.PreferCompletionMargin,
                        feasibility,
                        context.Craft,
                        goal));
            }

            if (budgetExceeded)
                break;
        }

        stopwatch.Stop();
        if (best is null)
        {
            var reason = budgetExceeded
                ? "Global search budget exhausted before a finish-capable plan was found"
                : "No finish-capable plan satisfies the requested quality goal";
            return new SolverResult
            {
                Status = budgetExceeded ? SolverStatus.TimedOut : SolverStatus.Infeasible,
                Trace = CreateTrace(summary, expanded, pruned, dominanceHits, stopwatch, budgetExceeded, reason),
                Validation = summary.CreateValidation(),
                Reason = reason,
            };
        }

        var solved = IsSuccessful(simulator.GetResult(best.FinalState))
            && HeuristicScorer.GoalSatisfied(best.FinalState, goal);
        var status = solved
            ? SolverStatus.Solved
            : SolverStatus.Partial;
        var trace = CreateTrace(summary, expanded, pruned, dominanceHits, stopwatch, budgetExceeded,
            solved ? null : "Best finish-capable plan does not prove the requested quality goal");
        return new SolverResult
        {
            Status = status,
            RecommendedAction = best.Plan.Count > 0 ? best.Plan[0] : CraftAction.None,
            PrimaryPlan = best.Plan,
            CandidatePlans = new[] { best.Plan },
            Metrics = new SolverMetrics
            {
                CompletionProbability = IsSuccessful(simulator.GetResult(best.FinalState)) ? 1d : 0d,
                ThresholdProbability = HeuristicScorer.GoalSatisfied(best.FinalState, goal) ? 1d : 0d,
                HqProbability = best.FinalState.Quality >= context.Craft.CraftQualityMax ? 1d : 0d,
                ExpectedQuality = best.FinalState.Quality,
                MinQuality = best.FinalState.Quality,
                MaxQuality = best.FinalState.Quality,
                ExpectedSteps = best.Plan.Count,
                ExpectedRemainingCp = best.FinalState.RemainingCP,
                ExpectedRemainingDurability = best.FinalState.Durability,
            },
            Trace = trace,
            Validation = summary.CreateValidation(),
            Explanation = new SolverExplanation
            {
                ProgressMissing = Math.Max(0, context.Craft.CraftProgress - state.Progress),
                QualityMissing = Math.Max(0, goal.RequiredQuality - state.Quality),
                ReservedCp = best.FinalState.RemainingCP,
                ReservedDurability = best.FinalState.Durability,
                ConservativeFinishPath = "global search",
                Reason = solved
                    ? "Global Pareto plan verified by simulator"
                    : "Best finish-capable prefix returned for live re-planning",
            },
            Reason = solved ? null : trace.TruncationReason ?? "Quality goal not proven",
        };
    }

    private static IEnumerable<SearchMove> OrderMoves(
        IReadOnlyList<CraftAction> actions,
        CraftSimulator simulator,
        StepState state,
        SolverGoal goal)
    {
        var qualityNeeded = goal.RequiredQuality > state.Quality;
        var craft = simulator.Context.Craft;
        var moves = new List<SearchMove>();

        // Raphael searches semantically meaningful action combos instead of every intermediate
        // combo state. The simulator still replays each atomic action, so legality and resource
        // effects remain identical to live execution.
        foreach (var move in LeadingMacroMoves)
            AddMove(move);
        AddMove(QualityFinisher);
        AddMove(QualityAndProgressFinisher);
        // Keep the high-value phase model resumable. Live execution intentionally re-solves
        // after every observed action, so a macro must be valid from the middle of its opener,
        // not only from the craft root.
        if (state.Index == 1 && state.PreviousAction == CraftAction.None)
            AddMove(SemanticPlan);

        // Live execution re-solves from the observed state after every action. Several phase
        // actions repeat (BasicTouch, ImmaculateMend, Innovation, Groundwork), so retain every
        // matching suffix and let complete simulator replay select the valid occurrence.
        for (var index = 0; index < SemanticPlan.Length; index++)
        {
            if (SemanticPlan[index] == state.PreviousAction)
                AddMove(SemanticPlanSuffixes[index + 1]);
        }
        // A tight-durability phase often has one affordable synthesis left before the repair
        // and quality finisher. Treat it as a semantic bridge: spending that last durability
        // can create enough progress margin for the final Veneration/Trained Perfection block,
        // while a repair-first branch would strand CP or leave progress short. The move is
        // generated from currently legal progress actions, so this remains recipe/stat agnostic.
        if (qualityNeeded && state.Durability <= 20 && state.Progress > 0)
        {
            foreach (var bridge in actions.Where(IsProgressAction).OrderBy(ActionOrder))
                AddMove(Prepend(bridge, QualityAndProgressFinisher));
        }
        foreach (var move in TrailingMacroMoves)
            AddMove(move);
        foreach (var action in actions)
            AddMove([action]);

        return moves
            .OrderByDescending(move =>
            {
                var action = move.Actions[0];
                if (simulator.Context.Ruleset.TryGet(action, out var definition))
                {
                    var comboBonus = move.Actions.Count > 1 ? 2 : 0;
                    var strategicBonus = action switch
                    {
                        CraftAction.Reflect => 5,
                        CraftAction.ImmaculateMend => 4,
                        CraftAction.TrainedPerfection => 3,
                        CraftAction.RefinedTouch => 3,
                        _ => 0,
                    };
                    if (qualityNeeded && definition.IsQuality) return 3 + comboBonus + strategicBonus;
                    if (!qualityNeeded && definition.IsProgress) return 3 + comboBonus + strategicBonus;
                    if (definition.IsQuality || definition.IsProgress) return 2 + comboBonus + strategicBonus;
                }
                return 1;
            })
            .ThenBy(move => ActionOrder(move.Actions[0]))
            .ThenByDescending(move => move.Actions.Count);

        void AddMove(IReadOnlyList<CraftAction> move)
        {
            if (move.Count == 0)
                return;
            if (!IsMoveAllowed(move[0]))
                return;
            if (!TryApplyMove(simulator, state, move, out var child))
                return;
            moves.Add(new SearchMove(move, child));
        }

        bool IsMoveAllowed(CraftAction first)
        {
            // Reflect is an overkill opener on tiny synthetic recipes where one Reflect already
            // clamps quality to the entire target. Prefer a normal quality setup there; the
            // high-quality production recipes keep the stronger Reflect phase.
            if (first == CraftAction.Reflect && craft.CraftQualityMax <= 1000)
                return false;
            if (first is CraftAction.FinalAppraisal
                && (state.HasFinalAppraisal || state.Progress < craft.CraftProgress * 0.8d))
                return false;
            if (first is CraftAction.RemoveFinalAppraisal && !state.HasFinalAppraisal)
                return false;
            // Immaculate Mend costs 112 CP and restores durability to maximum. Below 40 points
            // restored it is less CP-efficient than Master's Mend (88 CP for 30 durability),
            // and at near-full durability it is the exact live failure mode that strands HQ
            // crafts. A later Immaculate Mend inside a replayed semantic move remains legal
            // because its durability gain is evaluated at that later simulated state.
            return first != CraftAction.ImmaculateMend
                || craft.CraftDurability - state.Durability >= 40;
        }
    }

    private static bool TryApplyMove(
        CraftSimulator simulator,
        StepState state,
        IReadOnlyList<CraftAction> actions,
        out StepState result)
    {
        var current = state;
        foreach (var action in actions)
        {
            if (!simulator.TryApplyDeterministic(current, action, out var next) || next == current)
            {
                result = state;
                return false;
            }

            current = next;
            if (simulator.GetResult(current) != CraftResult.InProgress && action != actions[^1])
            {
                result = state;
                return false;
            }
        }

        result = current;
        return true;
    }

    private static bool ShouldEvaluateFinish(StepState state, CraftSimulator simulator, SolverGoal goal, int optimisticPerStep)
    {
        if (state.Progress >= simulator.Context.Craft.CraftProgress)
            return true;
        if (goal.RequiredQuality > 0
            && state.Quality >= goal.RequiredQuality
            && state.Progress >= simulator.Context.Craft.CraftProgress * 0.5d)
            return true;

        if (state.Durability <= 10)
            return true;

        return simulator.Context.Craft.CraftProgress - state.Progress <= optimisticPerStep * 2;
    }

    private static int FinishStepLowerBound(StepState state, CraftSimulator simulator, int optimisticGain)
    {
        var remaining = Math.Max(0, simulator.Context.Craft.CraftProgress - state.Progress);
        if (remaining == 0)
            return 0;

        return (remaining + optimisticGain - 1) / optimisticGain;
    }

    /// <summary>Optimistic single-step progress gain; constant for one solve.</summary>
    private static int OptimisticProgressPerStep(CraftSimulator simulator)
    {
        var maxPotency = simulator.Context.Ruleset.Actions.Values
            .Where(definition => definition.IsProgress)
            .Select(definition => definition.ProgressPotencyAtLevel(simulator.Context.Craft.StatLevel))
            .DefaultIfEmpty(1)
            .Max();
        var divider = Math.Max(1, simulator.Context.Craft.CraftProgressDivider);
        var baseProgress = simulator.Context.Craft.StatCraftsmanship
            * simulator.Context.Ruleset.Formulas.StatScaleFactor / (double)divider
            + simulator.Context.Ruleset.Formulas.ProgressBaseAddend;
        if (simulator.Context.Craft.StatLevel <= simulator.Context.Craft.CraftLevel)
            baseProgress *= (simulator.Context.Craft.CraftProgressModifier > 0
                ? simulator.Context.Craft.CraftProgressModifier
                : 100) / 100d;
        return Math.Max(1, (int)Math.Ceiling(
            baseProgress * maxPotency * 2.5d / simulator.Context.Ruleset.Formulas.PotencyDivisor));
    }

    private static int ActionOrder(CraftAction action) => action switch
    {
        CraftAction.InnerQuiet => 0,
        CraftAction.Reflect => 0,
        CraftAction.MuscleMemory => 1,
        CraftAction.Innovation => 2,
        CraftAction.GreatStrides => 3,
        CraftAction.BasicTouch => 4,
        CraftAction.StandardTouch => 5,
        CraftAction.AdvancedTouch => 6,
        CraftAction.PrudentTouch => 7,
        CraftAction.ByregotsBlessing => 8,
        CraftAction.CarefulSynthesis => 20,
        CraftAction.PrudentSynthesis => 21,
        CraftAction.Groundwork => 22,
        CraftAction.Groundwork2 => 23,
        CraftAction.BasicSynthesis => 24,
        _ => (int)action,
    };

    private static bool IsProgressAction(CraftAction action) => action is
        CraftAction.BasicSynthesis or CraftAction.CarefulSynthesis or CraftAction.Groundwork
        or CraftAction.Groundwork2 or CraftAction.PrudentSynthesis or CraftAction.FocusedSynthesis
        or CraftAction.IntensiveSynthesis or CraftAction.DelicateSynthesis or CraftAction.MuscleMemory;

    private static bool AddPareto(
        StepState candidate,
        int actionCount,
        Dictionary<FrontierKey, List<ParetoEntry>> pareto)
    {
        var key = FrontierKey.From(candidate);
        if (!pareto.TryGetValue(key, out var states))
        {
            pareto[key] = [new ParetoEntry(candidate, actionCount)];
            return true;
        }

        if (states.Any(existing => StateDominance.Dominates(
                existing.State,
                existing.ActionCount,
                candidate,
                actionCount)))
            return false;

        states.RemoveAll(existing => StateDominance.Dominates(
            candidate,
            actionCount,
            existing.State,
            existing.ActionCount));
        states.Add(new ParetoEntry(candidate, actionCount));
        return true;
    }

    private static void ConsiderCandidate(
        ref SearchCandidate? best,
        StepState final,
        IReadOnlyList<CraftAction> plan,
        SolverGoal goal,
        bool preferActionCount)
    {
        if (plan.Count == 0)
            return;
        var candidate = new SearchCandidate(final, plan);
        if (best is null || HeuristicScorer.CompareTerminal(
                final,
                plan.Count,
                best.FinalState,
                best.Plan.Count,
                goal,
                preferActionCount) > 0)
            best = candidate;
    }

    private static SearchCandidate? CreateIncumbent(
        CraftSimulator simulator,
        ProgressFeasibilitySolver feasibility,
        StepState state,
        SolverGoal goal,
        CancellationToken cancellationToken)
    {
        var heuristic = HeuristicHqPlanner.TryPlan(
            simulator.Context,
            state,
            goal,
            cancellationToken: cancellationToken);
        if (heuristic is not { Actions.Count: > 0 })
            return null;

        var actions = heuristic.Actions;
        var final = heuristic.FinalState;
        if (simulator.GetResult(final) == CraftResult.InProgress)
        {
            var finish = feasibility.FindShortestReliableFinish(final);
            if (!finish.Feasible)
                return null;
            actions = Append(actions, finish.Path);
            final = finish.FinalState;
        }

        return IsSuccessful(simulator.GetResult(final))
            ? new SearchCandidate(final, actions)
            : null;
    }

    private static IReadOnlyList<CraftAction> Append(
        IReadOnlyList<CraftAction> prefix,
        IReadOnlyList<CraftAction> suffix)
    {
        var result = new CraftAction[prefix.Count + suffix.Count];
        for (var index = 0; index < prefix.Count; index++)
            result[index] = prefix[index];
        for (var index = 0; index < suffix.Count; index++)
            result[prefix.Count + index] = suffix[index];
        return result;
    }

    private static CraftAction[] Prepend(CraftAction first, CraftAction[] rest)
    {
        var result = new CraftAction[rest.Length + 1];
        result[0] = first;
        rest.CopyTo(result, 1);
        return result;
    }

    private sealed record SearchMove(IReadOnlyList<CraftAction> Actions, StepState Child);

    private readonly record struct ParetoEntry(StepState State, int ActionCount);

    private static SolverGoal NormalizeGoal(SolverGoal goal, CraftState craft)
        => goal.Kind == SolverGoalKind.MaximizeHqQuality
            && (goal.QualityThreshold is null || goal.QualityThreshold.Value == int.MaxValue)
            ? goal with { QualityThreshold = craft.CraftQualityMax }
            : goal;

    private static SolverResult TerminalResult(
        CraftState craft,
        StepState state,
        CraftResult result,
        SolverGoal goal,
        CraftContextSummary summary)
    {
        var success = IsSuccessful(result) && HeuristicScorer.GoalSatisfied(state, goal);
        return new SolverResult
        {
            Status = success ? SolverStatus.Solved : SolverStatus.Infeasible,
            RecommendedAction = CraftAction.None,
            PrimaryPlan = Array.Empty<CraftAction>(),
            Metrics = new SolverMetrics
            {
                CompletionProbability = IsSuccessful(result) ? 1d : 0d,
                ThresholdProbability = HeuristicScorer.GoalSatisfied(state, goal) ? 1d : 0d,
                ExpectedQuality = state.Quality,
                MinQuality = state.Quality,
                MaxQuality = state.Quality,
            },
            Trace = summary.CreateTrace(Algorithm, success ? null : $"Terminal state: {result}"),
            Validation = summary.CreateValidation(),
            Reason = success ? null : $"Terminal state: {result}",
        };
    }

    private static bool IsSuccessful(CraftResult result) => result is
        CraftResult.SucceededMaxQuality
        or CraftResult.SucceededSomeQuality
        or CraftResult.SucceededNoQualityReq
        or CraftResult.SucceededMetQualityReq;

    private static CraftContextSummary CreateSummary(CraftContext context)
        => new(
            context.Ruleset.Version.Display,
            context.Ruleset.Version.Fingerprint,
            context.Ruleset.AlgorithmVersion,
            context.Ruleset.PendingValidationFields);

    private static SolverTrace CreateTrace(
        CraftContextSummary summary,
        int expanded,
        int pruned,
        int dominanceHits,
        Stopwatch stopwatch,
        bool budgetExceeded,
        string? reason)
        => new()
        {
            Algorithm = Algorithm,
            ExpandedNodes = expanded,
            PrunedNodes = pruned,
            DominanceHits = dominanceHits,
            ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
            RulesetFingerprint = summary.Fingerprint,
            RuleVersion = summary.RuleVersion,
            AlgorithmVersion = summary.AlgorithmVersion,
            TruncationReason = budgetExceeded ? "Global search budget exhausted" : null,
            FailureReason = reason,
        };

    private sealed record SearchNode(StepState State, IReadOnlyList<CraftAction> Actions, int Depth);

    private sealed record SearchCandidate(StepState FinalState, IReadOnlyList<CraftAction> Plan);

    private readonly record struct FrontierKey(
        int Index,
        CraftCondition Condition,
        CraftAction PreviousAction,
        int CarefulObservationLeft,
        bool HeartAndSoulAvailable,
        bool HasHeartAndSoul,
        bool TrainedPerfectionAvailable,
        bool HasTrainedPerfection,
        bool QuickInnovationAvailable,
        int ExpedienceSteps,
        int WasteNotSteps,
        int ManipulationSteps,
        int InnerQuietStacks,
        int VenerationSteps,
        int InnovationSteps,
        int GreatStridesSteps,
        int FinalAppraisalSteps,
        int MuscleMemorySteps)
    {
        public static FrontierKey From(StepState state) => new(
            state.Index,
            state.Condition,
            state.PreviousAction,
            state.CarefulObservationLeft,
            state.HeartAndSoulAvailable,
            state.HasHeartAndSoul,
            state.TrainedPerfectionAvailable,
            state.HasTrainedPerfection,
            state.QuickInnovationAvailable,
            state.ExpedienceSteps,
            state.WasteNotSteps,
            state.ManipulationSteps,
            state.InnerQuietStacks,
            state.VenerationSteps,
            state.InnovationSteps,
            state.GreatStridesSteps,
            state.FinalAppraisalSteps,
            state.MuscleMemorySteps);
    }

    private readonly record struct SearchPriority(
        int ActionCountLowerBound,
        long CurrentBalanced,
        long BalancedUpperBound,
        int QualityUpperBound,
        int ProgressUpperBound,
        int CurrentQuality,
        int CurrentProgress,
        int FinishSteps,
        int Depth,
        int RemainingCp,
        int RemainingDurability) : IComparable<SearchPriority>
    {
        public static SearchPriority From(
            StepState state,
            int qualityUpperBound,
            int finishSteps,
            int actionCount,
            bool preferActionCount,
            ProgressFeasibilitySolver feasibility,
            CraftState craft,
            SolverGoal goal)
        {
            var qualityTarget = goal.RequiredQuality > 0
                ? goal.RequiredQuality
                : Math.Max(1, craft.CraftQualityMax);
            var qualityFraction = Math.Clamp(qualityUpperBound / (double)qualityTarget, 0d, 1d);
            var progressUpperBound = feasibility.OptimisticProgressMax(state);
            var progressFraction = Math.Clamp(progressUpperBound / (double)Math.Max(1, craft.CraftProgress), 0d, 1d);
            var bottleneck = Math.Min(qualityFraction, progressFraction);
            var currentQualityFraction = Math.Clamp(state.Quality / (double)qualityTarget, 0d, 1d);
            var currentProgressFraction = Math.Clamp(state.Progress / (double)Math.Max(1, craft.CraftProgress), 0d, 1d);
            // Most reliable rotations have an opener/ramp phase before they spend durability
            // on progress, but they must switch to progress as soon as the quality ramp is
            // mature. The middle band keeps a mature quality opener ahead of a progress-first
            // branch that has not earned its quality yet; once both resources are moving, the
            // bottleneck (quality or progress) wins.
            var justCompletedProgressBlock = currentProgressFraction > 0.25d
                && currentQualityFraction < 0.95d
                && IsProgressAction(state.PreviousAction);
            var currentBottleneck = justCompletedProgressBlock
                ? currentQualityFraction
                : currentQualityFraction < 0.65d
                    ? currentQualityFraction
                    : currentProgressFraction < 0.7d
                        ? 0.65d + currentProgressFraction * 0.65d
                        : Math.Min(currentQualityFraction, currentProgressFraction);
            var currentBalanced = (long)Math.Clamp(
                currentBottleneck * 1_000_000_000_000d
                    + (currentQualityFraction + currentProgressFraction) * 10_000_000_000d
                    + state.RemainingCP * 1_000d
                    + state.Durability,
                0d,
                long.MaxValue);
            var balanced = (long)Math.Clamp(
                bottleneck * 1_000_000_000_000d
                    + (qualityFraction + progressFraction) * 10_000_000_000d
                    + state.RemainingCP * 1_000d
                    + state.Durability,
                0d,
                long.MaxValue);
            return new(
                HeuristicScorer.IsActionCountPrimary(goal, preferActionCount)
                    ? actionCount + finishSteps
                    : 0,
                currentBalanced,
                balanced,
                qualityUpperBound,
                progressUpperBound,
                state.Quality,
                state.Progress,
                finishSteps,
                actionCount,
                state.RemainingCP,
                state.Durability);
        }

        public int CompareTo(SearchPriority other)
        {
            var comparison = ActionCountLowerBound.CompareTo(other.ActionCountLowerBound);
            if (comparison != 0)
                return comparison;
            comparison = other.CurrentBalanced.CompareTo(CurrentBalanced);
            if (comparison != 0) return comparison;
            comparison = other.BalancedUpperBound.CompareTo(BalancedUpperBound);
            if (comparison != 0) return comparison;
            comparison = other.QualityUpperBound.CompareTo(QualityUpperBound);
            if (comparison != 0) return comparison;
            comparison = other.ProgressUpperBound.CompareTo(ProgressUpperBound);
            if (comparison != 0) return comparison;
            comparison = other.CurrentQuality.CompareTo(CurrentQuality);
            if (comparison != 0) return comparison;
            comparison = other.CurrentProgress.CompareTo(CurrentProgress);
            if (comparison != 0) return comparison;
            comparison = FinishSteps.CompareTo(other.FinishSteps);
            if (comparison != 0) return comparison;
            comparison = Depth.CompareTo(other.Depth);
            if (comparison != 0) return comparison;
            comparison = other.RemainingCp.CompareTo(RemainingCp);
            if (comparison != 0) return comparison;
            return other.RemainingDurability.CompareTo(RemainingDurability);
        }
    }
}
