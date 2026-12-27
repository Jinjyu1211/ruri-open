using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Ruri.Core.Crafting;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;

namespace Ruri.SolverBench;

internal enum BudgetKind
{
    Live,
    Preflight,

    /// <summary>Feasibility proof (HQ-material planning): CraftPreflightEvaluator.CreateOptions(feasibilityOnly: true).</summary>
    Proof,
}

/// <summary>One single-solve measurement from the scenario's initial state.</summary>
internal sealed record CoverageRecord(
    string Scenario,
    string Profile,
    string Goal,
    int Group,
    uint RecipeId,
    int Level,
    bool Expert,
    string Budget,
    string Status,
    string Algorithm,
    double ElapsedMs,
    int PlanLength,
    int StartQuality,
    int FinalQuality,
    int TargetQuality,
    int QualityMax,
    bool ReplayCompletes,
    bool ReplayMeetsGoal,
    string? Reason);

/// <summary>Monte-Carlo live replay summary for one scenario.</summary>
internal sealed record ReplayRecord(
    string Scenario,
    string Profile,
    string Goal,
    int Group,
    uint RecipeId,
    int Level,
    bool Expert,
    int Episodes,
    bool PreflightOk,
    string PreflightStatus,
    double PreflightMs,
    int Success,
    int CompletedGoalMissed,
    int Aborted,
    int ActionsTotal,
    double DecisionMsMean,
    double DecisionMsP95,
    double DecisionMsMax,
    double MeanFinalQuality,
    int TargetQuality,
    IReadOnlyDictionary<string, int> AbortReasons);

internal static class CoverageRunner
{
    /// <summary>Optional override of the time budget (ms) for diagnostic exact runs; 0 = use the profile budget.</summary>
    public static int TimeBudgetOverrideMs { get; set; }

#if !BASELINE
    /// <summary>Runs only the exact solver (no router fallbacks) to isolate its behaviour.</summary>
    public static CoverageRecord RunExactOnly(Scenario scenario, BudgetKind budget, ExactCraftSearchSolver solver)
    {
        var craft = scenario.Craft;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var initial = simulator.CreateInitial(scenario.StartingQuality);
        var goal = SolverGoal.FromCraft(craft);
        var options = (budget == BudgetKind.Live ? SolverOptions.ForLive() : SolverOptions.ForDryRun()) with
        {
            Goal = goal,
            AllowStochastic = false,
        };
        if (TimeBudgetOverrideMs > 0)
        {
            options = options with
            {
                TimeBudget = TimeSpan.FromMilliseconds(TimeBudgetOverrideMs),
                MaxExpandedNodes = int.MaxValue / ExactCraftSearchSolver.NodeBudgetScale,
            };
        }

        var stopwatch = Stopwatch.StartNew();
        var result = solver.TrySolve(context, initial, options, CancellationToken.None);
        stopwatch.Stop();
        if (result is null)
            return Record(scenario, budget, "NotApplicable", "-", stopwatch.Elapsed.TotalMilliseconds, 0,
                initial.Quality, goal, false, false, null);
        var (completes, meets, final) = Replay(simulator, initial, result.PrimaryPlan, goal, craft);
        return Record(scenario, budget, result.Status.ToString(), result.Trace.Algorithm,
            stopwatch.Elapsed.TotalMilliseconds, result.PrimaryPlan.Count, final, goal, completes, meets,
            (result.Reason ?? result.Trace.FailureReason) + $" | nodes={result.Trace.ExpandedNodes} tt={result.Trace.DominanceHits} trunc={result.Trace.TruncationReason}");
    }

#endif

    public static CoverageRecord Run(Scenario scenario, BudgetKind budget)
    {
        var craft = scenario.Craft;
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var initial = simulator.CreateInitial(scenario.StartingQuality);
        var goal = SolverGoal.FromCraft(craft);
        var options = budget == BudgetKind.Live
            ? SolverOptions.ForLive() with { Goal = goal, AllowStochastic = craft.IsExpert }
            : SolverOptions.ForDryRun() with
            {
                Goal = goal,
                RiskProfile = RiskProfile.Conservative,
                AllowStochastic = false,
                EnableLiveRecovery = goal.Kind == SolverGoalKind.CompleteOnly,
            };
#if !BASELINE
        if (budget == BudgetKind.Proof)
        {
            options = CraftPreflightEvaluator.CreateOptions(craft, feasibilityOnly: true);
            if (TimeBudgetOverrideMs > 0)
                options = options with { TimeBudget = TimeSpan.FromMilliseconds(TimeBudgetOverrideMs) };
        }
#endif

        var router = new SolverRouter();
        var stopwatch = Stopwatch.StartNew();
        SolverResult result;
        try
        {
            result = router.Solve(context, initial, options);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return Record(scenario, budget, "Exception", "-", stopwatch.Elapsed.TotalMilliseconds, 0,
                initial.Quality, goal, false, false, $"{ex.GetType().Name}: {ex.Message}");
        }

        stopwatch.Stop();
        var (completes, meets, final) = Replay(simulator, initial, result.PrimaryPlan, goal, craft);
        return Record(scenario, budget, result.Status.ToString(), result.Trace.Algorithm,
            stopwatch.Elapsed.TotalMilliseconds, result.PrimaryPlan.Count, final, goal, completes, meets,
            result.Reason ?? result.Trace.FailureReason);
    }

    private static CoverageRecord Record(Scenario scenario, BudgetKind budget, string status, string algorithm,
        double elapsed, int planLength, int finalQuality, SolverGoal goal, bool completes, bool meets, string? reason)
        => new(scenario.Id, scenario.Profile.Name, scenario.Goal.ToString(), scenario.Group.Index,
            scenario.Craft.RecipeId, scenario.Craft.CraftLevel, scenario.Craft.IsExpert, budget.ToString(), status,
            algorithm, Math.Round(elapsed, 2), planLength, scenario.StartingQuality, finalQuality,
            TargetOf(goal, scenario.Craft), scenario.Craft.CraftQualityMax, completes, meets, Truncate(reason));

    internal static int TargetOf(SolverGoal goal, CraftState craft)
        => goal.Kind == SolverGoalKind.MaximizeHqQuality ? craft.CraftQualityMax : goal.RequiredQuality;

    internal static string? Truncate(string? text)
        => text is null ? null : text.Length <= 240 ? text : text[..240];

    /// <summary>Deterministic replay of the plan through the reference simulator.</summary>
    internal static (bool Completes, bool MeetsGoal, int FinalQuality) Replay(
        CraftSimulator simulator, StepState state, IReadOnlyList<CraftAction> plan, SolverGoal goal, CraftState craft)
    {
        var current = state;
        foreach (var action in plan)
        {
            if (simulator.GetResult(current) != CraftResult.InProgress || !simulator.CanUseAction(current, action))
                return (false, false, current.Quality);
            if (simulator.Context.Ruleset.TryGet(action, out var definition) && definition.IsStochastic)
                return (false, false, current.Quality);
            current = simulator.SimulateDeterministic(current, action).State;
        }

        var completes = current.Progress >= craft.CraftProgress;
        var normalized = goal.Kind == SolverGoalKind.MaximizeHqQuality && goal.RequiredQuality == int.MaxValue
            ? goal with { QualityThreshold = craft.CraftQualityMax }
            : goal;
        return (completes, completes && HeuristicScorer.GoalSatisfied(current, normalized), current.Quality);
    }
}

/// <summary>
/// Emulates <c>NativeCraftStepExecutor</c> + <c>CraftingExecutor.ExecuteLiveAsync</c> decision
/// logic against sampled game conditions: preflight once (shared router, like the plugin), then
/// re-solve every observed state with <see cref="SolverOptions.ForLive"/>; only Solved plans are
/// executed, the verified-finish fallback is applied when quality is already met, otherwise the
/// craft is aborted (fail closed). Conditions/success rolls are sampled from the ruleset model.
/// </summary>
internal static class LiveReplayRunner
{
    private const int MaxSteps = 100;

    public static ReplayRecord Run(Scenario scenario, int episodes, int seed)
    {
        var craft = scenario.Craft;
        var goal = SolverGoal.FromCraft(craft);
        var router = new SolverRouter();
        var preflightClock = Stopwatch.StartNew();
        var preflight = new CraftPreflightEvaluator(router)
            .EvaluateAsync(craft, scenario.StartingQuality, CancellationToken.None)
            .GetAwaiter().GetResult();
        preflightClock.Stop();
        var target = CoverageRunner.TargetOf(goal, craft);
        var abortReasons = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!preflight.Success)
        {
            return new ReplayRecord(scenario.Id, scenario.Profile.Name, scenario.Goal.ToString(), scenario.Group.Index,
                craft.RecipeId, craft.CraftLevel, craft.IsExpert, episodes, false,
                CoverageRunner.Truncate(preflight.Detail) ?? "rejected", Math.Round(preflightClock.Elapsed.TotalMilliseconds, 1),
                0, 0, 0, 0, 0, 0, 0, 0, target, abortReasons);
        }

        var decisionTimes = new List<double>();
        var success = 0;
        var completedMissed = 0;
        var aborted = 0;
        var actionsTotal = 0;
        long qualitySum = 0;
        for (var episode = 0; episode < episodes; episode++)
        {
            var random = new Random(unchecked(seed * 1_000_003 + episode * 7919 + (int)craft.RecipeId));
            var outcome = RunEpisode(router, craft, scenario.StartingQuality, goal, random, decisionTimes, out var final,
                out var actions, out var reason);
            actionsTotal += actions;
            qualitySum += final.Quality;
            switch (outcome)
            {
                case EpisodeOutcome.Success: success++; break;
                case EpisodeOutcome.CompletedGoalMissed: completedMissed++; break;
                default:
                    aborted++;
                    abortReasons[reason] = abortReasons.GetValueOrDefault(reason) + 1;
                    break;
            }
        }

        decisionTimes.Sort();
        return new ReplayRecord(scenario.Id, scenario.Profile.Name, scenario.Goal.ToString(), scenario.Group.Index,
            craft.RecipeId, craft.CraftLevel, craft.IsExpert, episodes, true, "Solved",
            Math.Round(preflightClock.Elapsed.TotalMilliseconds, 1), success, completedMissed, aborted, actionsTotal,
            Math.Round(decisionTimes.Count == 0 ? 0 : decisionTimes.Average(), 2),
            Math.Round(Percentile(decisionTimes, 0.95), 2),
            Math.Round(decisionTimes.Count == 0 ? 0 : decisionTimes[^1], 2),
            Math.Round(episodes == 0 ? 0 : qualitySum / (double)episodes, 1), target, abortReasons);
    }

    internal enum EpisodeOutcome
    {
        Success,
        CompletedGoalMissed,
        Aborted,
    }

    internal static EpisodeOutcome RunEpisode(SolverRouter router, CraftState craft, int startingQuality, SolverGoal goal,
        Random random, List<double> decisionTimes, out StepState final, out int actions, out string reason)
    {
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var state = simulator.CreateInitial(startingQuality);
        actions = 0;
        reason = string.Empty;
        while (true)
        {
            var physical = simulator.GetResult(state);
            if (physical != CraftResult.InProgress)
            {
                final = state;
                if (state.Progress < craft.CraftProgress)
                {
                    reason = "durability-failure";
                    return EpisodeOutcome.Aborted;
                }

                return state.Quality >= Normalize(goal, craft).RequiredQuality
                    ? EpisodeOutcome.Success
                    : EpisodeOutcome.CompletedGoalMissed;
            }

            if (actions >= MaxSteps)
            {
                final = state;
                reason = "max-steps";
                return EpisodeOutcome.Aborted;
            }

            var liveContext = CraftContext.CreateDefault(craft);
            var liveOptions = SolverOptions.ForLive() with { Goal = goal, AllowStochastic = craft.IsExpert };
            var clock = Stopwatch.StartNew();
            var solve = router.Solve(liveContext, state, liveOptions);
            CraftAction action;
            if (!LiveSolverDecision.CanExecute(solve, goal))
            {
                CraftAction? fallback = null;
                var qualityGoalMet = goal.RequiredQuality == 0 || state.Quality >= goal.RequiredQuality;
                if (qualityGoalMet && solve.Status is SolverStatus.Partial or SolverStatus.TimedOut)
                    fallback = ReliableFinish(liveContext, state, liveOptions);
                clock.Stop();
                decisionTimes.Add(clock.Elapsed.TotalMilliseconds);
                if (fallback is not { } recovered)
                {
                    final = state;
                    reason = $"solver-{solve.Status}";
                    return EpisodeOutcome.Aborted;
                }

                action = recovered;
            }
            else
            {
                clock.Stop();
                decisionTimes.Add(clock.Elapsed.TotalMilliseconds);
                action = solve.RecommendedAction;
            }

            if (!simulator.CanUseAction(state, action))
            {
                final = state;
                reason = "unusable-action";
                return EpisodeOutcome.Aborted;
            }

            if (goal.RequiredQuality > 0 && !FinishStillPossible(simulator, state))
            {
                final = state;
                reason = "finish-diagnostic";
                return EpisodeOutcome.Aborted;
            }

            var deterministic = simulator.SimulateDeterministic(state, action).State;
            if (!(simulator.Context.Ruleset.TryGet(action, out var definition) && definition.IsStochastic)
                && simulator.GetResult(deterministic) == CraftResult.FailedDurability)
            {
                final = state;
                reason = "terminal-diagnostic";
                return EpisodeOutcome.Aborted;
            }

            var outcomes = simulator.EnumerateOutcomes(state, action)
                .Where(outcome => outcome.Status is TransitionStatus.Applied or TransitionStatus.Failed)
                .ToList();
            if (outcomes.Count == 0)
            {
                final = state;
                reason = "unmodeled-transition";
                return EpisodeOutcome.Aborted;
            }

            var roll = random.NextDouble();
            var cumulative = 0d;
            var selected = outcomes[^1];
            foreach (var outcome in outcomes)
            {
                cumulative += outcome.Probability;
                if (roll <= cumulative)
                {
                    selected = outcome;
                    break;
                }
            }

            state = selected.State;
            actions++;
        }
    }

    private static SolverGoal Normalize(SolverGoal goal, CraftState craft)
        => goal.Kind == SolverGoalKind.MaximizeHqQuality && goal.RequiredQuality == int.MaxValue
            ? goal with { QualityThreshold = craft.CraftQualityMax }
            : goal;

    /// <summary>Public-API mirror of the internal ReliableFinishSolver used by the live executor.</summary>
    private static CraftAction? ReliableFinish(CraftContext context, StepState state, SolverOptions options)
    {
        var goal = Normalize(options.Goal, context.Craft);
        if (goal.Kind == SolverGoalKind.MaximizeExpectedQuality || state.Quality < goal.RequiredQuality)
            return null;
        var simulator = new CraftSimulator(context);
        if (simulator.GetResult(state) != CraftResult.InProgress)
            return null;
        var clock = Stopwatch.StartNew();
        var budget = TimeSpan.FromMilliseconds(Math.Min(150, options.TimeBudget.TotalMilliseconds));
        var finish = new ProgressFeasibilitySolver(simulator, budget / 2).FindShortestReliableFinish(state);
        if (!finish.Feasible || finish.Path.Count == 0 || finish.Path.Count > options.MaxDepth)
            return null;
        var proof = ExactPlanVerifier.Verify(context, state, finish.Path, goal,
            Math.Min(25_000, options.MaxExpandedNodes), clock, budget, CancellationToken.None);
        return proof.Metrics is null ? null : finish.Path[0];
    }

    /// <summary>Mirror of CraftingExecutor.ValidateFinishStillPossible (75 ms diagnostic budget).</summary>
    private static bool FinishStillPossible(CraftSimulator simulator, StepState state)
    {
        if (state.Progress >= simulator.Context.Craft.CraftProgress || state.Durability <= 0)
            return true;
        var finish = new ProgressFeasibilitySolver(simulator, TimeSpan.FromMilliseconds(75))
            .FindShortestReliableFinish(state);
        return finish.Feasible || !finish.Proven;
    }

    private static double Percentile(List<double> sorted, double q)
        => sorted.Count == 0 ? 0 : sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1)];
}
