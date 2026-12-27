using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Core.Timing;

namespace Ruri.Crafting.Solvers;

/// <summary>Expected outcome of playing optimally from a state (lexicographically comparable).</summary>
public readonly record struct ExpectimaxValue(
    double CompletionProbability,
    double ThresholdProbability,
    double HqProbability,
    double ExpectedQuality,
    int MinQuality,
    double ExpectedSteps,
    bool WorstCaseCompletes)
{
    public bool IsExact { get; init; } = true;

    public static ExpectimaxValue Failure(int quality) => new(0d, 0d, 0d, quality, quality, 0d, false);

    public static ExpectimaxValue TerminalSuccess(StepState state, SolverGoal goal, int maxQuality)
    {
        var threshold = goal.RequiredQuality == int.MaxValue ? maxQuality : goal.RequiredQuality;
        return new ExpectimaxValue(
            1d,
            threshold <= 0 || state.Quality >= threshold ? 1d : 0d,
            state.Quality >= maxQuality ? 1d : 0d,
            state.Quality,
            state.Quality,
            0d,
            true);
    }
}

/// <summary>
/// Budget-controlled expectimax over decision nodes (player chooses an action) and chance
/// nodes (success/failure × condition, from <see cref="CraftSimulator.EnumerateOutcomes"/>).
/// Values are memoized by (state key, remaining depth, goal, risk profile); tiny probability
/// branches are truncated with their mass and bound reported in the trace. Conservative play
/// orders worst-case completion first, so random actions are only chosen when a fallback
/// finish path survives every outcome.
/// </summary>
public sealed class StochasticExpectimaxSolver : IDynamicCraftSolver
{
    public string Name => "StochasticExpectimax";

    public bool CanSolve(CraftContext context) => context.CanModel;

    public Task<SolverResult> SolveAsync(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken)
        => Task.Run(() => Solve(context, state, options, cancellationToken), cancellationToken);

    public SolverResult Solve(CraftContext context, StepState state, SolverOptions options)
        => Solve(context, state, options, CancellationToken.None);

    /// <summary>Cancellable sync solve; checks the token per action evaluation.</summary>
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
            cancellationToken, allowStochastic: options.AllowStochastic);
        var goal = NormalizeGoal(options.Goal, context.Craft);
        var stopwatch = Stopwatch.StartNew();
        var expanded = 0;
        var truncatedMass = 0d;

        var initialResult = simulator.GetResult(state);
        if (initialResult != CraftResult.InProgress)
        {
            var physicallyDone = initialResult is CraftResult.SucceededMaxQuality
                or CraftResult.SucceededSomeQuality
                or CraftResult.SucceededNoQualityReq
                or CraftResult.SucceededMetQualityReq;
            // Physical completion alone is not a solved order: an HQ/collectable goal that is
            // missed on a physically finished craft is an infeasible order outcome.
            var goalSatisfied = physicallyDone && HeuristicScorer.GoalSatisfied(state, goal);
            var failureReason = !physicallyDone
                ? $"Craft is already {initialResult}"
                : $"Craft is physically complete but does not meet the quality goal "
                    + $"(quality {state.Quality} < required {goal.RequiredQuality})";
            stopwatch.Stop();
            return new SolverResult
            {
                Status = goalSatisfied ? SolverStatus.Solved : SolverStatus.Infeasible,
                Metrics = goalSatisfied
                    ? new SolverMetrics
                    {
                        CompletionProbability = 1d,
                        ThresholdProbability = 1d,
                        HqProbability = state.Quality >= context.Craft.CraftQualityMax ? 1d : 0d,
                        ExpectedQuality = state.Quality,
                        MinQuality = state.Quality,
                        MaxQuality = state.Quality,
                    }
                    : new SolverMetrics(),
                Trace = summary.CreateTrace(Name, goalSatisfied ? null : failureReason),
                Validation = summary.CreateValidation(),
                Reason = goalSatisfied ? null : failureReason,
            };
        }

        if (!feasibility.CanPossiblyFinish(state))
            return SolverResult.Infeasible("Progress is not reachable from this state", summary, Name);

        if (state.Quality >= goal.RequiredQuality && options.MonteCarloRounds == 0)
        {
            var finish = feasibility.FindShortestReliableFinish(state);
            if (finish.Feasible && finish.Path.Count > 0)
            {
                var proof = ExactPlanVerifier.Verify(context, state, finish.Path, goal,
                    Math.Min(options.MaxExpandedNodes, 25_000), stopwatch,
                    options.TimeBudget * 0.2, cancellationToken);
                if (proof.Metrics is not null)
                    return new SolverResult
                    {
                        Status = SolverStatus.Solved, RecommendedAction = finish.Path[0],
                        PrimaryPlan = finish.Path, Metrics = proof.Metrics,
                        Trace = summary.CreateTrace(Name + "+ExactFinish") with
                        { ExpandedNodes = proof.ExpandedNodes, ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds },
                        Validation = summary.CreateValidation(),
                        Reason = "Quality already satisfied; finish verified over all outcomes, not an optimality proof",
                    };
            }
        }

        var memo = new Dictionary<MemoKey, MemoEntry>();
        var maxDepth = Math.Min(options.MaxDepth, 60);
        var remainingTime = options.TimeBudget - stopwatch.Elapsed;
        var deadlineUtc = MonotonicClock.UtcNow + (remainingTime > TimeSpan.Zero ? remainingTime : TimeSpan.Zero);

        if (cancellationToken.IsCancellationRequested)
        {
            return new SolverResult
            {
                Status = SolverStatus.Cancelled,
                Trace = summary.CreateTrace(Name, "Cancelled"),
                Validation = summary.CreateValidation(),
                Reason = "Cancelled",
            };
        }

        // Complete shallow root passes before deepening. Each action receives a share
        // of the remaining budget, so the first action cannot starve its siblings.
        var bestAction = CraftAction.None;
        var bestValue = ExpectimaxValue.Failure(state.Quality);
        var bestDepth = 1;
        var searchedDepth = 0;
        var rootActions = SearchActions(simulator, state, goal, options).ToArray();
        for (var depth = 1; depth <= maxDepth; depth++)
        {
            if (expanded >= options.MaxExpandedNodes || MonotonicClock.UtcNow >= deadlineUtc) break;
            searchedDepth = depth;
            var passAction = CraftAction.None;
            var passValue = ExpectimaxValue.Failure(state.Quality);
            for (var index = 0; index < rootActions.Length; index++)
            {
                if (expanded >= options.MaxExpandedNodes || MonotonicClock.UtcNow >= deadlineUtc) break;
                var siblings = rootActions.Length - index;
                var branchOptions = options with
                {
                    MaxExpandedNodes = expanded + Math.Max(1, (options.MaxExpandedNodes - expanded) / siblings),
                };
                var now = MonotonicClock.UtcNow;
                var branchDeadline = now + TimeSpan.FromTicks(Math.Max(1, (deadlineUtc - now).Ticks / siblings));
                var actionValue = EvaluateAction(simulator, feasibility, state, rootActions[index],
                    goal, branchOptions, depth, branchDeadline, memo, cancellationToken,
                    ref expanded, ref truncatedMass);
                if (actionValue.HasValue && (passAction == CraftAction.None
                    || CompareValues(actionValue.Value, passValue, goal, options) > 0))
                {
                    passValue = actionValue.Value;
                    passAction = rootActions[index];
                }
            }
            if (passAction != CraftAction.None && (!Guaranteed(bestValue, goal)
                || CompareValues(passValue, bestValue, goal, options) > 0))
            {
                bestValue = passValue;
                bestAction = passAction;
                bestDepth = depth;
            }
            // This is a verified feasible policy, not a global optimality claim.
            if (Guaranteed(bestValue, goal)) break;
        }

        var plan = BuildPrimaryPlan(simulator, state, goal, options, bestDepth, bestAction, memo);

        // Honest statuses: "no action improves the outcome" is only a proven Infeasible when
        // the bounded search was not cut short by node/time/probability budgets.
        stopwatch.Stop();
        var budgetLimited = expanded >= options.MaxExpandedNodes
            || MonotonicClock.UtcNow >= deadlineUtc
            || truncatedMass > 1e-9 || !bestValue.IsExact;
        var status = bestAction == CraftAction.None
            ? SolverStatus.TimedOut
            : Guaranteed(bestValue, goal) ? SolverStatus.Solved : SolverStatus.Partial;

        var metrics = new SolverMetrics
        {
            CompletionProbability = Math.Clamp(bestValue.CompletionProbability, 0d, 1d),
            ThresholdProbability = Math.Clamp(bestValue.ThresholdProbability, 0d, 1d),
            HqProbability = Math.Clamp(bestValue.HqProbability, 0d, 1d),
            ExpectedQuality = bestValue.ExpectedQuality,
            MinQuality = bestValue.MinQuality,
            MaxQuality = context.Craft.CraftQualityMax,
            ExpectedSteps = bestValue.ExpectedSteps,
        };

        var trace = new SolverTrace
        {
            Algorithm = Name,
            ExpandedNodes = expanded,
            RulesetFingerprint = summary.Fingerprint,
            RuleVersion = summary.RuleVersion,
            AlgorithmVersion = summary.AlgorithmVersion,
            ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
            TruncatedProbability = truncatedMass,
            TruncatedBound = truncatedMass,
            TruncationReason = status == SolverStatus.Solved ? null
                : $"Search depth {searchedDepth}/{maxDepth}; exact value={bestValue.IsExact}; budget limited={budgetLimited}",
            FailureReason = status switch
            {
                SolverStatus.Infeasible => "No action improves the outcome (proven within budget)",
                SolverStatus.TimedOut => "Bounded search found no improving action before the budget expired",
                SolverStatus.Partial => bestValue.IsExact
                    ? "Evaluated policy does not guarantee the requested goal; other policies may exist"
                    : "Search incomplete; probability metrics include heuristic leaf estimates, not verified success rates",
                _ => null,
            },
        };

        var result = new SolverResult
        {
            Status = status,
            RecommendedAction = bestAction,
            PrimaryPlan = plan,
            Metrics = metrics,
            Trace = trace,
            Validation = summary.CreateValidation(),
            Reason = status switch
            {
                SolverStatus.Infeasible => "No action improves the outcome (proven within budget)",
                SolverStatus.TimedOut => budgetLimited
                    ? "Search budget (nodes/time/probability mass) expired before a goal-satisfying plan was proven"
                    : "Bounded search found no improving action",
                SolverStatus.Partial => trace.FailureReason,
                _ => null,
            },
            Explanation = bestAction == CraftAction.None
                ? null
                : new SolverExplanation
                {
                    ProgressMissing = Math.Max(0, context.Craft.CraftProgress - state.Progress),
                    QualityMissing = goal.RequiredQuality > 0 && goal.RequiredQuality != int.MaxValue
                        ? Math.Max(0, goal.RequiredQuality - state.Quality)
                        : 0,
                    ReservedDurability = state.Durability,
                    ReservedCp = state.RemainingCP,
                    ConservativeFinishPath = feasibility.FindShortestReliableFinish(state).Feasible
                        ? "exists"
                        : "not proven",
                    Reason = $"Completion probability {bestValue.CompletionProbability:0.###}",
                },
        };

        if (options.MonteCarloRounds > 0 && bestAction != CraftAction.None)
        {
            result = result with
            {
                MonteCarlo = new MonteCarloEvaluator(context, options.Seed)
                    .Evaluate(
                        state,
                        maxDepth: Math.Max(plan.Count, 8),
                        policy: MakePolicy(
                            simulator,
                            goal,
                            options,
                            memo,
                            bestDepth,
                            deadlineUtc,
                            cancellationToken),
                        rounds: options.MonteCarloRounds,
                        goal,
                        expected: metrics),
            };
        }

        return result;
    }

    private Func<StepState, CraftAction?> MakePolicy(
        CraftSimulator simulator,
        SolverGoal goal,
        SolverOptions options,
        Dictionary<MemoKey, MemoEntry> memo,
        int maxDepth,
        DateTime deadlineUtc,
        CancellationToken cancellationToken)
    {
        var expanded = 0;
        var truncatedMass = 0d;
        var remainingBudget = deadlineUtc - MonotonicClock.UtcNow;
        var feasibility = new ProgressFeasibilitySolver(
            simulator,
            remainingBudget > TimeSpan.Zero ? remainingBudget : TimeSpan.Zero,
            cancellationToken, allowStochastic: options.AllowStochastic);
        return current =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var best = ExpectimaxValue.Failure(current.Quality);
            var bestAction = CraftAction.None;
            foreach (var action in simulator.GetLegalActions(current, includeStochastic: options.AllowStochastic))
            {
                var value = EvaluateAction(
                    simulator,
                    feasibility,
                    current,
                    action,
                    goal,
                    options,
                    maxDepth,
                    deadlineUtc,
                    memo,
                    cancellationToken,
                    ref expanded,
                    ref truncatedMass);
                if (value.HasValue && CompareValues(value.Value, best, goal, options) > 0)
                {
                    best = value.Value;
                    bestAction = action;
                }
            }

            return bestAction == CraftAction.None ? null : bestAction;
        };
    }

    private ExpectimaxValue? EvaluateAction(
        CraftSimulator simulator,
        ProgressFeasibilitySolver feasibility,
        StepState state,
        CraftAction action,
        SolverGoal goal,
        SolverOptions options,
        int maxDepth,
        DateTime deadlineUtc,
        Dictionary<MemoKey, MemoEntry> memo,
        CancellationToken cancellationToken,
        ref int expanded,
        ref double truncatedMass)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var outcomes = simulator.EnumerateOutcomes(state, action, recordEffects: false);
        var kept = new List<(TransitionOutcome Outcome, ExpectimaxValue Value)>();
        var prunedMass = 0d;
        foreach (var outcome in outcomes)
        {
            if (outcome.Status is TransitionStatus.Unsupported or TransitionStatus.UnknownRules)
                return null;
            if (outcome.Probability < options.ProbabilityCutoff)
            {
                prunedMass += outcome.Probability;
                continue;
            }

            var value = EvaluateState(
                simulator,
                feasibility,
                outcome.State,
                goal,
                options,
                maxDepth - 1,
                deadlineUtc,
                memo,
                cancellationToken,
                ref expanded,
                ref truncatedMass);
            kept.Add((outcome, value));
        }

        if (kept.Count == 0)
            return ExpectimaxValue.Failure(state.Quality);

        truncatedMass += prunedMass;
        var expected = Combine(kept);
        return expected with
        {
            ExpectedSteps = expected.ExpectedSteps + 1d,
        };
    }

    private static ExpectimaxValue Combine(List<(TransitionOutcome Outcome, ExpectimaxValue Value)> kept)
    {
        var completion = 0d;
        var threshold = 0d;
        var hq = 0d;
        var expectedQuality = 0d;
        var minQuality = int.MaxValue;
        var steps = 0d;
        var worstCaseCompletes = true;
        var totalProbability = 0d;
        foreach (var (outcome, value) in kept)
        {
            var probability = outcome.Probability;
            totalProbability += probability;
            completion += probability * value.CompletionProbability;
            threshold += probability * value.ThresholdProbability;
            hq += probability * value.HqProbability;
            expectedQuality += probability * value.ExpectedQuality;
            minQuality = Math.Min(minQuality, value.MinQuality);
            steps += probability * value.ExpectedSteps;
            if (!value.WorstCaseCompletes)
                worstCaseCompletes = false;
        }

        if (totalProbability <= 0d)
            return ExpectimaxValue.Failure(0);

        var scale = 1d / totalProbability;
        return new ExpectimaxValue(
            completion * scale,
            threshold * scale,
            hq * scale,
            expectedQuality * scale,
            minQuality,
            steps * scale,
            worstCaseCompletes)
        {
            IsExact = Math.Abs(totalProbability - 1d) <= 1e-12 && kept.All(entry => entry.Value.IsExact),
        };
    }

    private ExpectimaxValue EvaluateState(
        CraftSimulator simulator,
        ProgressFeasibilitySolver feasibility,
        StepState state,
        SolverGoal goal,
        SolverOptions options,
        int depth,
        DateTime deadlineUtc,
        Dictionary<MemoKey, MemoEntry> memo,
        CancellationToken cancellationToken,
        ref int expanded,
        ref double truncatedMass)
    {
        var result = simulator.GetResult(state);
        if (result != CraftResult.InProgress)
        {
            var success = result is CraftResult.SucceededMaxQuality
                or CraftResult.SucceededSomeQuality
                or CraftResult.SucceededNoQualityReq
                or CraftResult.SucceededMetQualityReq;
            return success
                ? ExpectimaxValue.TerminalSuccess(state, goal, simulator.Context.Craft.CraftQualityMax)
                : ExpectimaxValue.Failure(state.Quality);
        }

        if (depth <= 0)
        {
            return LeafValue(feasibility, state, goal);
        }

        var key = new MemoKey(CraftStateKey.From(state), depth, (int)goal.Kind, (int)options.RiskProfile);
        if (memo.TryGetValue(key, out var cached))
            return cached.Value;

        expanded++;
        if (expanded > options.MaxExpandedNodes || MonotonicClock.UtcNow > deadlineUtc)
        {
            // Budget exhausted: evaluate this state as a leaf instead of expanding further.
            return LeafValue(feasibility, state, goal);
        }

        var best = ExpectimaxValue.Failure(state.Quality);
        var bestAction = CraftAction.None;
        foreach (var action in SearchActions(simulator, state, goal, options))
        {
            var actionValue = EvaluateAction(
                simulator,
                feasibility,
                state,
                action,
                goal,
                options,
                depth,
                deadlineUtc,
                memo,
                cancellationToken,
                ref expanded,
                ref truncatedMass);
            if (actionValue.HasValue
                && CompareValues(actionValue.Value, best, goal, options) > 0)
            {
                best = actionValue.Value;
                bestAction = action;
            }
            if (Guaranteed(best, goal)) break;
        }

        if (expanded <= options.MaxExpandedNodes && MonotonicClock.UtcNow <= deadlineUtc)
            memo[key] = new MemoEntry(best, bestAction);
        return best;
    }

    private static ExpectimaxValue LeafValue(ProgressFeasibilitySolver feasibility, StepState state, SolverGoal goal)
    {
        // Bounded mid-point heuristic: the state may still be finishable, but no guarantee is
        // proven at the leaf. This is documented as a heuristic, never as game truth.
        var canFinish = feasibility.CanPossiblyFinish(state);
        var completion = canFinish ? 0.5d : 0d;
        var threshold = canFinish && (goal.RequiredQuality <= 0
            || goal.RequiredQuality == int.MaxValue
            || feasibility.CanPossiblyReachQuality(state, goal.RequiredQuality))
            ? 0.5d
            : 0d;
        return new ExpectimaxValue(
            completion,
            threshold,
            0d,
            state.Quality,
            state.Quality,
            1d,
            false) { IsExact = false };
    }

    private static int CompareValues(
        ExpectimaxValue left,
        ExpectimaxValue right,
        SolverGoal goal,
        SolverOptions options)
    {
        var leftGuaranteed = Guaranteed(left, goal);
        var rightGuaranteed = Guaranteed(right, goal);
        if (leftGuaranteed != rightGuaranteed) return leftGuaranteed ? 1 : -1;
        switch (options.RiskProfile)
        {
            case RiskProfile.Conservative:
            {
                // For a hard quality order, a guaranteed low-quality finish is not
                // success. Keep a potentially goal-satisfying branch in contention.
                if (goal.RequiredQuality > 0)
                {
                    var goalComparison = left.ThresholdProbability.CompareTo(right.ThresholdProbability);
                    if (goalComparison != 0) return goalComparison;
                }
                var comparison = left.WorstCaseCompletes.CompareTo(right.WorstCaseCompletes);
                if (comparison != 0)
                    return comparison;
                comparison = left.CompletionProbability.CompareTo(right.CompletionProbability);
                if (comparison != 0)
                    return comparison;
                comparison = CompareGoalProbabilities(left, right, goal);
                if (comparison != 0)
                    return comparison;
                comparison = CompareActionCount(left, right, goal, options);
                if (comparison != 0)
                    return comparison;
                return CompareQuality(left, right, goal);
            }
            case RiskProfile.Aggressive:
            {
                var leftAboveFloor = left.CompletionProbability >= options.AggressiveCompletionFloor;
                var rightAboveFloor = right.CompletionProbability >= options.AggressiveCompletionFloor;
                if (leftAboveFloor != rightAboveFloor)
                    return leftAboveFloor ? 1 : -1;
                if (!leftAboveFloor)
                {
                    var comparison = left.CompletionProbability.CompareTo(right.CompletionProbability);
                    if (comparison != 0)
                        return comparison;
                }

                var goalComparison = CompareGoalProbabilities(left, right, goal);
                if (goalComparison != 0)
                    return goalComparison;
                var stepComparison = CompareActionCount(left, right, goal, options);
                if (stepComparison != 0)
                    return stepComparison;
                var qualityComparison = CompareQuality(left, right, goal);
                if (qualityComparison != 0)
                    return qualityComparison;
                return left.CompletionProbability.CompareTo(right.CompletionProbability);
            }
            default:
            {
                var comparison = left.CompletionProbability.CompareTo(right.CompletionProbability);
                if (comparison != 0)
                    return comparison;
                comparison = CompareGoalProbabilities(left, right, goal);
                if (comparison != 0)
                    return comparison;
                comparison = CompareActionCount(left, right, goal, options);
                if (comparison != 0)
                    return comparison;
                return CompareQuality(left, right, goal);
            }
        }
    }

    private static int CompareGoalProbabilities(
        ExpectimaxValue left,
        ExpectimaxValue right,
        SolverGoal goal)
    {
        if (goal.Kind is SolverGoalKind.MeetCollectableThreshold or SolverGoalKind.MaximizeHqQuality)
        {
            var thresholdComparison = left.ThresholdProbability.CompareTo(right.ThresholdProbability);
            if (thresholdComparison != 0)
                return thresholdComparison;
        }

        return goal.Kind == SolverGoalKind.MaximizeHqQuality
            ? left.HqProbability.CompareTo(right.HqProbability)
            : 0;
    }

    private static int CompareActionCount(
        ExpectimaxValue left,
        ExpectimaxValue right,
        SolverGoal goal,
        SolverOptions options)
        => HeuristicScorer.IsActionCountPrimary(goal, options.PreferCompletionMargin)
            ? right.ExpectedSteps.CompareTo(left.ExpectedSteps)
            : 0;

    private static int CompareQuality(ExpectimaxValue left, ExpectimaxValue right, SolverGoal goal)
    {
        if (goal.Kind is SolverGoalKind.MeetCollectableThreshold or SolverGoalKind.MaximizeHqQuality)
        {
            var thresholdComparison = left.ThresholdProbability.CompareTo(right.ThresholdProbability);
            if (thresholdComparison != 0)
                return thresholdComparison;
        }

        if (goal.Kind == SolverGoalKind.MaximizeHqQuality)
        {
            var hqComparison = left.HqProbability.CompareTo(right.HqProbability);
            if (hqComparison != 0)
                return hqComparison;
        }

        var qualityComparison = left.ExpectedQuality.CompareTo(right.ExpectedQuality);
        if (qualityComparison != 0)
            return qualityComparison;

        var minQualityComparison = left.MinQuality.CompareTo(right.MinQuality);
        if (minQualityComparison != 0)
            return minQualityComparison;

        return right.ExpectedSteps.CompareTo(left.ExpectedSteps);
    }

    private static bool Guaranteed(ExpectimaxValue value, SolverGoal goal)
        => value.IsExact && value.WorstCaseCompletes
            && value.CompletionProbability >= 1d - 1e-9
            && value.MinQuality >= goal.RequiredQuality;

    private static IEnumerable<CraftAction> SearchActions(CraftSimulator simulator,
        StepState state, SolverGoal goal, SolverOptions options)
        => simulator.GetLegalActions(state, includeStochastic: options.AllowStochastic)
            .Where(action => goal.RequiredQuality > 0 || action is not
                (CraftAction.Innovation or CraftAction.GreatStrides)
                && simulator.Context.Ruleset.Actions[action] is var definition
                && (!definition.IsQuality || definition.IsProgress));

    private IReadOnlyList<CraftAction> BuildPrimaryPlan(
        CraftSimulator simulator,
        StepState state,
        SolverGoal goal,
        SolverOptions options,
        int maxDepth,
        CraftAction rootAction,
        Dictionary<MemoKey, MemoEntry> memo)
    {
        var plan = new List<CraftAction>();
        var current = state;
        var chosen = rootAction;
        for (var index = 0; index < maxDepth; index++)
        {
            if (simulator.GetResult(current) != CraftResult.InProgress)
                break;

            if (chosen == CraftAction.None || !simulator.CanUseAction(current, chosen))
                break;

            plan.Add(chosen);
            var outcomes = simulator.EnumerateOutcomes(current, chosen);
            var mostLikely = outcomes
                .Where(outcome => outcome.Status == TransitionStatus.Applied)
                .OrderByDescending(outcome => outcome.Probability)
                .FirstOrDefault();
            if (mostLikely == null)
                break;
            current = mostLikely.State;
            var key = new MemoKey(CraftStateKey.From(current), maxDepth - index - 1,
                (int)goal.Kind, (int)options.RiskProfile);
            chosen = memo.TryGetValue(key, out var entry) ? entry.Action : CraftAction.None;
        }

        return plan;
    }

    private static SolverGoal NormalizeGoal(SolverGoal goal, CraftState craft)
    {
        if (goal.Kind == SolverGoalKind.MaximizeHqQuality
            && (goal.QualityThreshold is null || goal.QualityThreshold.Value == int.MaxValue))
        {
            return goal with { QualityThreshold = craft.CraftQualityMax };
        }

        return goal;
    }

    private static CraftContextSummary CreateSummary(CraftContext context)
        => new(
            context.Ruleset.Version.Display,
            context.Ruleset.Version.Fingerprint,
            context.Ruleset.AlgorithmVersion,
            context.Ruleset.PendingValidationFields);

    private readonly record struct MemoKey(CraftStateKey State, int Depth, int GoalKind, int RiskProfile);
    private readonly record struct MemoEntry(ExpectimaxValue Value, CraftAction Action);
}
