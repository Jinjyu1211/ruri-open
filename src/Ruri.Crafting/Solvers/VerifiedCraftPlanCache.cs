using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Keeps complete ordinary-recipe routes across preflight/live search budgets. These are
/// candidates, never observed game state: every suffix must replay from the current snapshot.
/// </summary>
internal sealed class VerifiedCraftPlanCache
{
    private const int Capacity = 16;
    private const int MaximumPlanLength = 128;
    private readonly object _gate = new();
    private readonly LinkedList<Entry> _entries = new();

    public void Remember(CraftContext context, StepState initial, SolverOptions options, SolverResult result)
    {
        if (!Eligible(context, options) || result.Status != SolverStatus.Solved
            || result.PolicyTree is not null || result.PrimaryPlan.Count is 0 or > MaximumPlanLength)
            return;
        var simulator = new CraftSimulator(context);
        var actions = result.PrimaryPlan.ToArray(); // Do not retain a caller-mutable plan.
        var steps = new StepState[actions.Length];
        var current = initial;
        for (var index = 0; index < actions.Length; index++)
        {
            steps[index] = current;
            if (!TryAdvance(simulator, current, actions[index], out current)) return;
        }
        var goal = NormalizeGoal(context, options.Goal);
        if (!Completed(simulator, current, goal)) return;
        var entry = new Entry(context, goal, actions, steps, result.Trace.Algorithm);
        lock (_gate)
        {
            // Replace candidates for an identical start state; replayed suffixes are not stored.
            var duplicate = _entries.FirstOrDefault(candidate => SameContext(candidate.Context, context)
                && candidate.Goal == goal && candidate.Steps[0] == initial);
            if (duplicate is not null) _entries.Remove(duplicate);
            _entries.AddFirst(entry);
            while (_entries.Count > Capacity) _entries.RemoveLast();
        }
    }

    public SolverResult? TryReplay(CraftContext context, StepState observed, SolverOptions options, CancellationToken token)
    {
        if (!Eligible(context, options) || StateValidator.ValidateContext(context) is not null
            || StateValidator.ValidateStep(context.Craft, observed) is not null)
            return null;
        var goal = NormalizeGoal(context, options.Goal);
        Entry[] entries;
        lock (_gate)
            entries = _entries.Where(entry => SameContext(entry.Context, context) && entry.Goal == goal).ToArray();
        var timer = Stopwatch.StartNew();
        var simulator = new CraftSimulator(context);
        foreach (var entry in entries)
        {
            for (var offset = 0; offset < entry.Actions.Length; offset++)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Steps[offset].Index != observed.Index
                    || entry.Actions.Length - offset > options.MaxDepth)
                    continue;
                var current = observed;
                var valid = true;
                for (var index = offset; index < entry.Actions.Length; index++)
                {
                    token.ThrowIfCancellationRequested();
                    if (TryAdvance(simulator, current, entry.Actions[index], out current)) continue;
                    valid = false;
                    break;
                }
                if (!valid || !Completed(simulator, current, goal)) continue;
                var plan = entry.Actions.Skip(offset).ToArray();
                var summary = new CraftContextSummary(context.Ruleset.Version.Display,
                    context.Ruleset.Version.Fingerprint, context.Ruleset.AlgorithmVersion,
                    context.Ruleset.PendingValidationFields);
                return new SolverResult
                {
                    Status = SolverStatus.Solved,
                    RecommendedAction = plan[0], PrimaryPlan = plan,
                    CandidatePlans = new[] { (IReadOnlyList<CraftAction>)plan },
                    Metrics = new SolverMetrics
                    {
                        CompletionProbability = 1, ThresholdProbability = 1,
                        HqProbability = current.Quality >= context.Craft.CraftQualityMax ? 1 : 0,
                        ExpectedQuality = current.Quality, MinQuality = current.Quality, MaxQuality = current.Quality,
                        ExpectedSteps = plan.Length, ExpectedRemainingCp = current.RemainingCP,
                        ExpectedRemainingDurability = current.Durability,
                    },
                    Trace = summary.CreateTrace(entry.Algorithm + "+VerifiedContinuation") with
                    { ElapsedMilliseconds = timer.Elapsed.TotalMilliseconds },
                    Validation = summary.CreateValidation(),
                    Reason = "已从当前实测状态重新校验已有完整方案，继续执行；进度和品质目标均满足",
                };
            }
        }
        return null;
    }

    public void Clear()
    {
        lock (_gate)
            _entries.Clear();
    }

    public int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    private static bool Eligible(CraftContext context, SolverOptions options)
        => !context.IsExpert && !options.AllowStochastic && !options.PreferProbabilityAnalysis
           && options.Goal.Kind is SolverGoalKind.MaximizeHqQuality or SolverGoalKind.MeetCollectableThreshold;

    // Enhanced tools/low-level jobs recreate ruleset dictionaries on each snapshot.
    // Match all semantic inputs, not the identity of those immutable dictionary instances.
    private static bool SameContext(CraftContext left, CraftContext right)
        => left.Craft == right.Craft && left.Ruleset.Version == right.Ruleset.Version
           && left.Ruleset.AlgorithmVersion == right.Ruleset.AlgorithmVersion;

    private static SolverGoal NormalizeGoal(CraftContext context, SolverGoal goal)
        => goal.Kind == SolverGoalKind.MaximizeHqQuality && goal.RequiredQuality == int.MaxValue
            ? goal with { QualityThreshold = context.Craft.CraftQualityMax } : goal;

    private static bool TryAdvance(CraftSimulator simulator, StepState current, CraftAction action, out StepState next)
    {
        // TryApplyDeterministic rejects terminal states, illegal and stochastic actions.
        return simulator.TryApplyDeterministic(current, action, out next) && next != current;
    }

    private static bool Completed(CraftSimulator simulator, StepState state, SolverGoal goal)
        => state.Progress >= simulator.Context.Craft.CraftProgress && HeuristicScorer.GoalSatisfied(state, goal);

    private sealed record Entry(CraftContext Context, SolverGoal Goal, CraftAction[] Actions, StepState[] Steps, string Algorithm);
}
