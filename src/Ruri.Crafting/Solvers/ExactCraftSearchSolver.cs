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
/// Exact search for deterministic plans on the nominal condition path (ruri-solver-3).
/// Objective (lexicographic): complete progress and reach the quality target, then use the
/// fewest actions. A portfolio of widening beams finds a first plan; a depth-first
/// branch-and-bound then shortens it. Pruning uses only admissible relaxations
/// (<see cref="CraftBoundTables"/>) and a Pareto transposition table of proven failures, so when
/// the search finishes within budget the plan is the shortest one that exists; when the budget
/// expires the best plan found so far is returned (still replay-verified) and flagged as not
/// proven minimal.
///
/// Ordinary recipes: Solved (verified plan), Infeasible (only from the resource relaxation: no
/// plan can afford the target), TimedOut (budget/plan-length limits without a plan).
/// Expert recipes: a plan is accepted only when <see cref="ExpertPlanRobustness"/> proves it for
/// every modeled condition sequence; never Infeasible. Specialist crafts, unknown conditions and
/// soft-quality objectives return null from <see cref="TrySolve"/> so the router keeps its
/// reference solvers for them.
/// </summary>
public sealed class ExactCraftSearchSolver : IDynamicCraftSolver
{
    public const string AlgorithmName = "ExactBranchAndBound";

    /// <summary>Compiled expansions are far cheaper than reference-simulator expansions; the
    /// options' node budget is scaled by this factor so it still bounds comparable work.</summary>
    public const int NodeBudgetScale = 32;

    /// <summary>Plans are never longer than the live executor's action limit.</summary>
    public const int MaxPlanLength = 100;

    /// <summary>
    /// After the first plan the search keeps improving it only for a short wall-clock window
    /// (latency bound for live decisions). That window makes node counts depend on machine load;
    /// disabling it leaves the node budget and the hard deadline as the only limits, so the same
    /// input and node budget give the same result (used by determinism tests).
    /// </summary>
    internal bool UseImprovementWindow { get; init; } = true;

    private const int ModelCacheCapacity = 4;
    // Bound tables are ~8 MB for a large level-100 recipe and rebuild in tens of milliseconds;
    // keep only the two most recent contexts resident inside the game process.
    private const int TableCacheCapacity = 2;

    private readonly object _gate = new();
    private readonly LinkedList<CompiledEntry> _compiled = new();
    private readonly LinkedList<TableEntry> _tables = new();

    public string Name => AlgorithmName;

    public bool CanSolve(CraftContext context)
        => context is not null && CompiledCraftModel.WhyUnsupported(context) is null;

    public SolverResult Solve(CraftContext context, StepState state, SolverOptions options)
        => Solve(context, state, options, CancellationToken.None);

    public SolverResult Solve(CraftContext context, StepState state, SolverOptions options, CancellationToken cancellationToken)
        => TrySolve(context, state, options, cancellationToken)
           ?? SolverResult.Unsupported("Exact search does not model this recipe/state; use the reference solvers",
               Summary(context), AlgorithmName);

    public Task<SolverResult> SolveAsync(CraftContext context, StepState state, SolverOptions options,
        CancellationToken cancellationToken)
        => Task.Run(() => Solve(context, state, options, cancellationToken), cancellationToken);

    /// <summary>
    /// Runs the exact search, or returns null when the input is outside the compiled model
    /// (specialist, unsupported condition/ruleset, stochastic or soft-quality request).
    /// </summary>
    public SolverResult? TrySolve(CraftContext context, StepState state, SolverOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        if (options.Goal.Kind == SolverGoalKind.MaximizeExpectedQuality || options.AllowStochastic
            || options.PreferProbabilityAnalysis)
            return null;
        if (CompiledCraftModel.WhyUnsupported(context) is not null)
            return null;

        var clock = Stopwatch.StartNew();
        var summary = Summary(context);
        var craft = context.Craft;
        var goal = NormalizeGoal(options.Goal, craft);
        var target = goal.Kind switch
        {
            SolverGoalKind.MaximizeHqQuality or SolverGoalKind.MeetCollectableThreshold
                => Math.Clamp(goal.RequiredQuality, 0, craft.CraftQualityMax),
            _ => 0,
        };
        if (goal.RequiredQuality > craft.CraftQualityMax)
        {
            return SolverResult.Infeasible(
                $"Required quality {goal.RequiredQuality} exceeds the recipe maximum {craft.CraftQualityMax}",
                summary, AlgorithmName);
        }

        var model = GetModel(context);
        if (model.WhyUnsupported(state) is not null)
            return null;

        var reference = new CraftSimulator(context);
        var physical = reference.GetResult(state);
        if (physical != CraftResult.InProgress)
            return TerminalResult(state, physical, goal, summary);

        // Expert recipes: the suffix of a previously proven plan is re-proven from the OBSERVED
        // state (a fresh, history-independent proof) before any new search is started.
        if (craft.IsExpert && TryContinueExpert(model, state, target) is { } continued)
            return BuildContinuation(context, state, continued, goal, summary, clock);

        var maxLength = Math.Clamp(options.MaxDepth, 1, MaxPlanLength);
        var tables = GetTables(model);
        var root = model.Pack(state);
        var deadline = options.TimeBudget <= TimeSpan.Zero
            ? 0L
            : Stopwatch.GetTimestamp() + (long)(options.TimeBudget.TotalSeconds * Stopwatch.Frequency) - clock.ElapsedTicks;
        var nodeBudget = (long)Math.Max(0, options.MaxExpandedNodes) * NodeBudgetScale;
        var table = RentTransposition(model, target);
        // Expert recipes: a nominal plan is only accepted when it is proven for every modeled
        // expert condition sequence (ExpertPlanRobustness); otherwise the search continues.
        var expert = craft.IsExpert;
        Func<int[], bool>? accept = expert
            ? candidate => ExpertPlanRobustness.WhyNotRobust(model, state, candidate, target) is null
            : null;
        var run = new SearchRun(model, tables, target, table, deadline, nodeBudget, maxLength, cancellationToken, accept)
        {
            UseImprovementWindow = UseImprovementWindow,
        };
        try
        {
            if (nodeBudget > 0 && deadline > 0)
                run.Search(root);
            else
                run.MarkAborted("zero search budget");
        }
        finally
        {
            ReturnTransposition(model, target, table);
        }

        cancellationToken.ThrowIfCancellationRequested();
        clock.Stop();
        if (run.BestPlan is { } plan)
        {
            var actions = plan.Select(index => model.ActionAt(index)).ToArray();
            var solved = BuildSolved(context, state, actions, goal, summary, run, clock, expert);
            if (expert && solved.Status == SolverStatus.Solved)
                RememberExpert(model, target, state.Index, actions);
            return solved;
        }

        // No plan. A proof of infeasibility only comes from the depth-independent resource
        // relaxation; an exhausted length-limited search is reported as a budget outcome.
        // (Expert models exclude actions and assume the nominal path, so they never prove
        // infeasibility; the expert policy route keeps those recipes.)
        if (!expert && RootResourceProof(model, tables, root, target, depth: 0))
        {
            var ub = RootUpperBound(model, tables, root, depth: 0);
            var reason = ub < 0
                ? $"Progress is not reachable from this state: even the admissible CP/durability relaxation cannot "
                    + $"complete the remaining {craft.CraftProgress - state.Progress} progress "
                    + $"(durability {state.Durability}, CP {state.RemainingCP})"
                : $"Quality target {target} is not reachable: admissible upper bound {Math.Max(ub, state.Quality)} "
                    + "under the nominal condition path (durability priced at its cheapest CP rate)";
            return SolverResult.Infeasible(reason, summary, AlgorithmName) with
            {
                NominalQualityUpperBound = ub < 0 ? null : Math.Max(ub, state.Quality),
                Trace = Trace(summary, run, clock, reason),
            };
        }

        var failure = expert
            ? $"No plan robust to every modeled expert condition was found ({run.RejectedPlans} nominal plans rejected{(run.Aborted ? "; budget exhausted" : string.Empty)})"
            : run.Aborted
            ? $"Exact search budget exhausted ({run.AbortReason}) before a plan reaching quality {target} was found"
            : $"No plan of at most {maxLength} actions reaches quality {target} and completes progress";
        return new SolverResult
        {
            Status = SolverStatus.TimedOut,
            Trace = Trace(summary, run, clock, failure),
            Validation = summary.CreateValidation(),
            Reason = failure,
        };
    }

    private static SolverResult BuildSolved(CraftContext context, StepState state, CraftAction[] plan, SolverGoal goal,
        CraftContextSummary summary, SearchRun run, Stopwatch clock, bool expert = false)
    {
        // Independent replay through the reference simulator (the router verifies again).
        var simulator = new CraftSimulator(context);
        var current = state;
        foreach (var action in plan)
        {
            if (!simulator.CanUseAction(current, action))
            {
                var reason = $"Compiled plan rejected by the reference simulator at {action} (step {current.Index})";
                return new SolverResult
                {
                    Status = SolverStatus.TimedOut,
                    Trace = Trace(summary, run, clock, reason),
                    Validation = summary.CreateValidation(),
                    Reason = reason,
                };
            }

            current = simulator.SimulateDeterministic(current, action).State;
        }

        var completes = current.Progress >= context.Craft.CraftProgress;
        if (!completes || !HeuristicScorer.GoalSatisfied(current, goal))
        {
            var reason = $"Compiled plan replay ends at progress {current.Progress}/{context.Craft.CraftProgress}, quality {current.Quality}";
            return new SolverResult
            {
                Status = SolverStatus.TimedOut,
                Trace = Trace(summary, run, clock, reason),
                Validation = summary.CreateValidation(),
                Reason = reason,
            };
        }

        var proven = !run.Aborted;
        return new SolverResult
        {
            Status = SolverStatus.Solved,
            RecommendedAction = plan[0],
            PrimaryPlan = plan,
            CandidatePlans = new[] { (IReadOnlyList<CraftAction>)plan },
            Metrics = new SolverMetrics
            {
                CompletionProbability = 1d,
                ThresholdProbability = 1d,
                HqProbability = current.Quality >= context.Craft.CraftQualityMax ? 1d : 0d,
                ExpectedQuality = current.Quality,
                MinQuality = current.Quality,
                MaxQuality = current.Quality,
                ExpectedSteps = plan.Length,
                ExpectedRemainingCp = current.RemainingCP,
                ExpectedRemainingDurability = current.Durability,
            },
            Trace = Trace(summary, run, clock, null) with
            {
                TruncationReason = proven ? null : $"Budget exhausted ({run.AbortReason}); plan verified but not proven minimal",
            },
            Validation = summary.CreateValidation(),
            Explanation = new SolverExplanation
            {
                ProgressMissing = Math.Max(0, context.Craft.CraftProgress - state.Progress),
                QualityMissing = Math.Max(0, goal.RequiredQuality - state.Quality),
                ReservedCp = current.RemainingCP,
                ReservedDurability = current.Durability,
                ConservativeFinishPath = "exact branch-and-bound",
                Reason = expert
                    ? "Fixed plan proven for every condition sequence of the modeled expert matrix (pending real-client validation)"
                    : proven
                    ? "Shortest plan reaching the goal on the nominal condition path (proven by exhaustive bounded search)"
                    : "Best plan found within budget; replay-verified, not proven shortest",
            },
            Reason = expert
                ? "专家配方：固定方案已对专家条件矩阵（待实机核对）中的全部条件序列证明可完成并达到品质目标"
                : proven ? null : "Exact search budget exhausted; best verified plan returned",
        };
    }

    // ---------------------------------------------------------------------------------------
    // Expert continuation. Proven plans are kept per (model, target); at a later step the plan's
    // suffix is proven again from the observed state, so the live loop does not depend on a new
    // bounded search succeeding at every step (which could abandon an already-guaranteed craft).
    // ---------------------------------------------------------------------------------------

    private sealed record ExpertPlanEntry(CompiledCraftModel Model, int Target, int StartIndex, CraftAction[] Plan);

    private readonly LinkedList<ExpertPlanEntry> _expertPlans = new();

    private void RememberExpert(CompiledCraftModel model, int target, int startIndex, CraftAction[] plan)
    {
        lock (_gate)
        {
            _expertPlans.AddFirst(new ExpertPlanEntry(model, target, startIndex, plan));
            while (_expertPlans.Count > 8)
                _expertPlans.RemoveLast();
        }
    }

    private CraftAction[]? TryContinueExpert(CompiledCraftModel model, StepState state, int target)
    {
        ExpertPlanEntry[] entries;
        lock (_gate)
            entries = _expertPlans.Where(entry => ReferenceEquals(entry.Model, model) && entry.Target == target).ToArray();
        foreach (var entry in entries)
        {
            // Every expert-model action consumes a step, so the observed step index locates the
            // position in the plan.
            var offset = state.Index - entry.StartIndex;
            if (offset < 0 || offset >= entry.Plan.Length)
                continue;
            var suffix = entry.Plan[offset..];
            var indices = new int[suffix.Length];
            var valid = true;
            for (var position = 0; position < suffix.Length; position++)
            {
                indices[position] = model.IndexOf(suffix[position]);
                valid &= indices[position] >= 0;
            }

            if (valid && ExpertPlanRobustness.WhyNotRobust(model, state, indices, target) is null)
                return suffix;
        }

        return null;
    }

    private static SolverResult BuildContinuation(CraftContext context, StepState state, CraftAction[] plan,
        SolverGoal goal, CraftContextSummary summary, Stopwatch clock)
    {
        var simulator = new CraftSimulator(context);
        var current = state;
        foreach (var action in plan)
            current = simulator.SimulateDeterministic(current, action).State;
        return new SolverResult
        {
            Status = SolverStatus.Solved,
            RecommendedAction = plan[0],
            PrimaryPlan = plan,
            CandidatePlans = new[] { (IReadOnlyList<CraftAction>)plan },
            Metrics = new SolverMetrics
            {
                CompletionProbability = 1d,
                ThresholdProbability = 1d,
                HqProbability = current.Quality >= context.Craft.CraftQualityMax ? 1d : 0d,
                ExpectedQuality = current.Quality,
                MinQuality = current.Quality,
                MaxQuality = current.Quality,
                ExpectedSteps = plan.Length,
                ExpectedRemainingCp = current.RemainingCP,
                ExpectedRemainingDurability = current.Durability,
            },
            Trace = summary.CreateTrace(AlgorithmName + "+RobustContinuation") with
            {
                ElapsedMilliseconds = clock.Elapsed.TotalMilliseconds,
            },
            Validation = summary.CreateValidation(),
            Reason = "专家配方：已有固定方案的剩余部分从当前实测状态重新证明对全部建模条件序列成立",
        };
    }

    private static SolverTrace Trace(CraftContextSummary summary, SearchRun run, Stopwatch clock, string? failure)
        => new()
        {
            Algorithm = AlgorithmName,
            ExpandedNodes = (int)Math.Min(int.MaxValue, run.Nodes),
            PrunedNodes = (int)Math.Min(int.MaxValue, run.Pruned),
            DominanceHits = (int)Math.Min(int.MaxValue, run.TranspositionHits),
            ElapsedMilliseconds = clock.Elapsed.TotalMilliseconds,
            RulesetFingerprint = summary.Fingerprint,
            RuleVersion = summary.RuleVersion,
            AlgorithmVersion = summary.AlgorithmVersion,
            TruncationReason = run.Aborted ? $"Exact search budget exhausted ({run.AbortReason})" : null,
            FailureReason = failure,
        };

    /// <summary>
    /// True when every continuation from the root is provably unable to reach the target on
    /// resources alone (depth-independent relaxation). Nodes whose condition/first-step status
    /// make the relaxation inapplicable are expanded a few levels instead of being assumed dead.
    /// </summary>
    private static bool RootResourceProof(CompiledCraftModel model, CraftBoundTables tables, in PackedCraftState state,
        int target, int depth)
    {
        if (BoundsApply(state))
        {
            var ub = tables.QualityGainUpperBound(state);
            return ub < 0 || state.Quality + ub < target;
        }

        if (depth >= 4)
            return false;
        for (var action = 0; action < model.ActionCount; action++)
        {
            if (!model.TryApply(state, action, out var child))
                continue;
            if (child.Progress >= model.MaxProgress)
            {
                if (child.Quality >= target)
                    return false;
                continue;
            }

            if (child.Durability <= 0)
                continue;
            if (!RootResourceProof(model, tables, child, target, depth + 1))
                return false;
        }

        return true;
    }

    private static int RootUpperBound(CompiledCraftModel model, CraftBoundTables tables, in PackedCraftState state, int depth)
    {
        if (BoundsApply(state))
        {
            var ub = tables.QualityGainUpperBound(state);
            return ub < 0 ? -1 : Math.Min(model.MaxQuality, state.Quality + ub);
        }

        if (depth >= 4)
            return model.MaxQuality;
        var best = -1;
        for (var action = 0; action < model.ActionCount; action++)
        {
            if (!model.TryApply(state, action, out var child))
                continue;
            if (child.Progress >= model.MaxProgress)
            {
                best = Math.Max(best, child.Quality);
                continue;
            }

            if (child.Durability > 0)
                best = Math.Max(best, RootUpperBound(model, tables, child, depth + 1));
        }

        return best;
    }

    /// <summary>One point of <see cref="BoundProfile"/>: bounds at a state versus what the plan achieved.</summary>
    public readonly record struct BoundSample(
        int Step,
        bool Applicable,
        int Quality,
        int QualityUpperBound,
        int FinalQuality,
        int ActionLowerBound,
        int ActionsRemaining);

    /// <summary>
    /// Diagnostic/test hook: replays <paramref name="plan"/> and reports, at every intermediate
    /// state, the admissible quality upper bound and action lower bound next to what the plan
    /// actually achieves from there. For any valid plan the bounds must never be violated.
    /// </summary>
    public IReadOnlyList<BoundSample> BoundProfile(CraftContext context, StepState state,
        IReadOnlyList<CraftAction> plan, int targetQuality)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (CompiledCraftModel.WhyUnsupported(context) is not null)
            return Array.Empty<BoundSample>();
        var model = GetModel(context);
        if (model.WhyUnsupported(state) is not null)
            return Array.Empty<BoundSample>();
        var tables = GetTables(model);
        var states = new List<PackedCraftState> { model.Pack(state) };
        foreach (var action in plan)
        {
            var index = model.IndexOf(action);
            if (index < 0 || !model.TryApply(states[^1], index, out var next))
                return Array.Empty<BoundSample>();
            states.Add(next);
        }

        var final = states[^1].Quality;
        var samples = new List<BoundSample>();
        for (var step = 0; step < states.Count - 1; step++)
        {
            var current = states[step];
            var applicable = BoundsApply(current);
            var gain = applicable ? tables.QualityGainUpperBound(current) : int.MaxValue;
            samples.Add(new BoundSample(
                step,
                applicable,
                current.Quality,
                applicable ? (gain < 0 ? -1 : (int)Math.Min(int.MaxValue, (long)current.Quality + gain)) : int.MaxValue,
                final,
                applicable ? tables.ActionLowerBound(current, Math.Max(0, Math.Min(targetQuality, model.MaxQuality) - current.Quality)) : 0,
                plan.Count - step));
        }

        return samples;
    }

    /// <summary>The relaxation assumes the Normal multipliers and no first-step actions.</summary>
    internal static bool BoundsApply(in PackedCraftState state)
        => !state.FirstStep && state.Condition is 0 or 3
           // Relaxation tables cover base buff lengths; Primed-extended buffs (only reachable
           // from a special root condition) are expanded instead of bounded.
           && state.Innovation <= 4 && state.GreatStrides <= 3 && state.Veneration <= 4 && state.MuscleMemory <= 5;

    private static SolverResult TerminalResult(StepState state, CraftResult result, SolverGoal goal, CraftContextSummary summary)
    {
        var success = (result is CraftResult.SucceededMaxQuality or CraftResult.SucceededSomeQuality
                or CraftResult.SucceededNoQualityReq or CraftResult.SucceededMetQualityReq)
            && HeuristicScorer.GoalSatisfied(state, goal);
        var reason = success ? null : $"Terminal state: {result}";
        return new SolverResult
        {
            Status = success ? SolverStatus.Solved : SolverStatus.Infeasible,
            Metrics = new SolverMetrics
            {
                CompletionProbability = success ? 1d : 0d,
                ThresholdProbability = HeuristicScorer.GoalSatisfied(state, goal) ? 1d : 0d,
                ExpectedQuality = state.Quality,
                MinQuality = state.Quality,
                MaxQuality = state.Quality,
            },
            Trace = summary.CreateTrace(AlgorithmName, reason),
            Validation = summary.CreateValidation(),
            Reason = reason,
        };
    }

    private static SolverGoal NormalizeGoal(SolverGoal goal, CraftState craft)
        => goal.Kind == SolverGoalKind.MaximizeHqQuality
           && (goal.QualityThreshold is null || goal.QualityThreshold.Value == int.MaxValue)
            ? goal with { QualityThreshold = craft.CraftQualityMax }
            : goal;

    private static CraftContextSummary Summary(CraftContext context)
        => new(context.Ruleset.Version.Display, context.Ruleset.Version.Fingerprint,
            context.Ruleset.AlgorithmVersion, context.Ruleset.PendingValidationFields);

    // ---------------------------------------------------------------------------------------
    // Per-context caches (compiled model, bound tables, transposition tables). Everything cached
    // is either immutable or a pure fact about the deterministic model, so reuse across live
    // steps and repeated crafts of the same recipe never changes a result, only its cost.
    // ---------------------------------------------------------------------------------------

    private readonly record struct ContextKey(CraftState Craft, string Fingerprint, string AlgorithmVersion);

    private sealed record CompiledEntry(ContextKey Key, CompiledCraftModel Model);

    private sealed record TableEntry(CompiledCraftModel Model, CraftBoundTables Tables);

    private readonly LinkedList<TranspositionEntry> _transpositions = new();

    private sealed record TranspositionEntry(CompiledCraftModel Model, int Target, DominanceTable Table);

    private static ContextKey KeyOf(CraftContext context)
        => new(context.Craft with
        {
            ItemId = 0,
            RecipeId = 0,
            ClassJobId = 0,
            RequireHq = false,
            CanHq = false,
            IsCollectable = false,
            RequiredQuality = 0,
            InitialQuality = 0,
        }, context.Ruleset.Version.Fingerprint, context.Ruleset.AlgorithmVersion);

    private CompiledCraftModel GetModel(CraftContext context)
    {
        var key = KeyOf(context);
        lock (_gate)
        {
            for (var node = _compiled.First; node is not null; node = node.Next)
            {
                if (node.Value.Key == key)
                {
                    _compiled.Remove(node);
                    _compiled.AddFirst(node);
                    return node.Value.Model;
                }
            }
        }

        var model = CompiledCraftModel.Compile(context);
        lock (_gate)
        {
            _compiled.AddFirst(new CompiledEntry(key, model));
            while (_compiled.Count > ModelCacheCapacity)
                _compiled.RemoveLast();
        }

        return model;
    }

    private CraftBoundTables GetTables(CompiledCraftModel model)
    {
        lock (_gate)
        {
            for (var node = _tables.First; node is not null; node = node.Next)
            {
                if (ReferenceEquals(node.Value.Model, model))
                {
                    _tables.Remove(node);
                    _tables.AddFirst(node);
                    return node.Value.Tables;
                }
            }
        }

        var tables = CraftBoundTables.Build(model, MaxPlanLength);
        lock (_gate)
        {
            _tables.AddFirst(new TableEntry(model, tables));
            while (_tables.Count > TableCacheCapacity)
                _tables.RemoveLast();
        }

        return tables;
    }

    /// <summary>Takes exclusive ownership of the transposition table for (model, target).</summary>
    private DominanceTable RentTransposition(CompiledCraftModel model, int target)
    {
        lock (_gate)
        {
            for (var node = _transpositions.First; node is not null; node = node.Next)
            {
                if (ReferenceEquals(node.Value.Model, model) && node.Value.Target == target)
                {
                    _transpositions.Remove(node);
                    return node.Value.Table;
                }
            }
        }

        return new DominanceTable(17);
    }

    /// <summary>Hands the table back. Entries are only written for completely searched subtrees,
    /// so a table from an aborted search is still a set of true facts.</summary>
    private void ReturnTransposition(CompiledCraftModel model, int target, DominanceTable table)
    {
        lock (_gate)
        {
            _transpositions.AddFirst(new TranspositionEntry(model, target, table));
            while (_transpositions.Count > 2)
                _transpositions.RemoveLast();
        }
    }


    /// <summary>
    /// Pareto transposition table. Entry = (context, quality, durability, CP, Inner Quiet) plus
    /// the largest remaining action budget for which that state was exhaustively proven unable to
    /// reach the target. The context holds every other field exactly (progress included), so a
    /// stored entry also proves failure for any state of the same context that is no better in
    /// quality, durability, CP and Inner Quiet (each is monotone-beneficial in the rules) and has
    /// no more remaining budget. Collisions overwrite: it is only a cache of proven facts.
    /// </summary>
    internal sealed class DominanceTable
    {
        private const int Ways = 4;
        private readonly ulong[] _context;
        private readonly int[] _quality;
        private readonly short[] _durability;
        private readonly short[] _cp;
        private readonly byte[] _innerQuiet;
        private readonly byte[] _failed;
        private readonly int _mask;
        private int _cursor;

        public DominanceTable(int bucketBits)
        {
            var buckets = 1 << bucketBits;
            var size = buckets * Ways;
            _context = new ulong[size];
            _quality = new int[size];
            _durability = new short[size];
            _cp = new short[size];
            _innerQuiet = new byte[size];
            _failed = new byte[size];
            _mask = buckets - 1;
        }

        public static ulong Context(in PackedCraftState state)
        {
            var key = CompiledCraftModel.Key(state);
            // Progress (low 24 bits of Low), condition (bits 24..27 of Low) and every field
            // above Inner Quiet in High (bits 36..63 -> 28 bits).
            return (key.Low & 0xFFFFFFFUL)
                | (key.High >> 36) << 28;
        }

        private int Bucket(ulong context)
        {
            var value = context * 0x9E3779B97F4A7C15UL;
            value ^= value >> 31;
            return (int)value & _mask;
        }

        public bool IsProvenFailure(in PackedCraftState state, ulong context, int remaining)
        {
            var start = Bucket(context) * Ways;
            for (var way = 0; way < Ways; way++)
            {
                var entry = start + way;
                var failed = _failed[entry];
                if (failed == 0 || _context[entry] != context || failed - 1 < remaining)
                    continue;
                if (_quality[entry] >= state.Quality && _durability[entry] >= state.Durability
                    && _cp[entry] >= state.Cp && _innerQuiet[entry] >= state.InnerQuiet)
                    return true;
            }

            return false;
        }

        public void Store(in PackedCraftState state, ulong context, int remaining)
        {
            var stored = (byte)Math.Clamp(remaining + 1, 1, 255);
            var start = Bucket(context) * Ways;
            var victim = -1;
            for (var way = 0; way < Ways; way++)
            {
                var entry = start + way;
                if (_failed[entry] == 0)
                {
                    victim = entry;
                    break;
                }

                if (_context[entry] != context)
                    continue;
                var entryDominates = _quality[entry] >= state.Quality && _durability[entry] >= state.Durability
                    && _cp[entry] >= state.Cp && _innerQuiet[entry] >= state.InnerQuiet;
                if (entryDominates && _failed[entry] >= stored)
                    return; // already implied
                var newDominates = state.Quality >= _quality[entry] && state.Durability >= _durability[entry]
                    && state.Cp >= _cp[entry] && state.InnerQuiet >= _innerQuiet[entry];
                if (newDominates && stored >= _failed[entry])
                {
                    victim = entry;
                    break;
                }
            }

            if (victim < 0)
            {
                victim = start + _cursor;
                _cursor = (_cursor + 1) & (Ways - 1);
            }

            _context[victim] = context;
            _quality[victim] = state.Quality;
            _durability[victim] = state.Durability;
            _cp[victim] = state.Cp;
            _innerQuiet[victim] = state.InnerQuiet;
            _failed[victim] = stored;
        }
    }

    private struct Child
    {
        public PackedCraftState State;
        public int Action;
        public int LowerBound;
        public int UpperBound;
    }

    /// <summary>
    /// One bounded search run (single-threaded, owns its table). Phase 1 orders children by the
    /// relaxed quality potential to find a first plan quickly; phase 2 orders by the action lower
    /// bound and keeps tightening the plan length until the space is exhausted or the budget ends.
    /// </summary>
    private sealed class SearchRun
    {
        private readonly CompiledCraftModel _model;
        private readonly CraftBoundTables _tables;
        private readonly int _target;
        private readonly DominanceTable _table;
        private readonly long _deadline;
        private readonly long _phaseOneDeadline;
        private readonly long _start;
        private readonly long _budgetTicks;
        private long _improveDeadline;
        private readonly long _nodeBudget;
        private readonly CancellationToken _token;
        private readonly int[] _path;
        private int _bound;
        private bool _valueFirst;
        private bool _halt;
        private bool _phaseOne;
        private bool _haltOnRecord;
        private readonly Func<int[], bool>? _accept;

        public bool UseImprovementWindow { get; init; } = true;

        public SearchRun(CompiledCraftModel model, CraftBoundTables tables, int target, DominanceTable table,
            long deadline, long nodeBudget, int maxLength, CancellationToken token, Func<int[], bool>? accept = null)
        {
            _accept = accept;
            _model = model;
            _tables = tables;
            _target = target;
            _table = table;
            _deadline = deadline;
            var now = Stopwatch.GetTimestamp();
            _start = now;
            _budgetTicks = Math.Max(0, deadline - now);
            // Plan finding may use most of the budget; improvement is bounded separately once a
            // plan exists (see Record), so a found plan is never held back by a long proof.
            // 85 %: in the 2026-10-18 benchmark (2 700 solved HQ scenarios) every first plan came
            // from a beam and none from the value-first dive that follows, so hard recipes whose
            // widest beam needs more than 60 % of the budget (r36212/r36213) were cut off; the
            // dive keeps the rest for small spaces it can exhaust.
            _phaseOneDeadline = now + _budgetTicks * 85 / 100;
            _improveDeadline = deadline;
            _nodeBudget = nodeBudget;
            _token = token;
            _bound = maxLength;
            _path = new int[MaxPlanLength + 2];
        }

        public long Nodes { get; private set; }
        public long Pruned { get; private set; }
        public long TranspositionHits { get; private set; }
        public bool Aborted { get; private set; }
        public string? AbortReason { get; private set; }
        public int[]? BestPlan { get; private set; }

        /// <summary>Completed plans refused by the acceptance check (expert robustness).</summary>
        public long RejectedPlans { get; private set; }

        public void MarkAborted(string reason)
        {
            Aborted = true;
            _halt = true;
            AbortReason ??= reason;
        }

        public void Search(in PackedCraftState root)
        {
            if (BoundsApply(root))
            {
                var ub = _tables.QualityGainUpperBound(root);
                if (ub < 0 || root.Quality + ub < _target)
                    return;
            }

            // Phase 1: a portfolio of widening beams (no commitment to one deep path). One beam
            // ranks by the action lower bound (short plans), the other by the relaxed quality
            // potential (resource-efficient plans); each records its shortest completion and the
            // shorter plan wins. If neither finds a plan, a value-guided dive follows.
            _phaseOne = true;
            for (var width = 64; width <= 16384 && !_halt; width *= 4)
            {
                Beam(root, width, shortFirst: true);
                if (_halt)
                    break;
                Beam(root, width, shortFirst: false);
                if (BestPlan is not null && width >= 256)
                    break;
            }

            if (Aborted)
                return;
            if (BestPlan is null)
            {
                _halt = false;
                _valueFirst = true;
                _haltOnRecord = true;
                var completed = Dfs(root, 0);
                _haltOnRecord = false;
                if (Aborted || completed)
                    return; // budget gone, or the whole bounded space was exhausted
            }

            // Phase 2: shortest-plan branch-and-bound with the incumbent bound.
            _phaseOne = false;
            _halt = false;
            _valueFirst = false;
            Dfs(root, 0);
        }

        private struct BeamNode
        {
            public PackedCraftState State;
            public int Parent;
            public int Action;
            public long Score;
        }

        /// <summary>
        /// Layered beam over the compiled model. States are ranked by the admissible quality
        /// potential (current quality + relaxed upper bound of what can still be added), so the
        /// beam keeps resource-efficient continuations; states whose bound cannot reach the target
        /// are discarded. The first layer that completes with the target quality yields the plan.
        /// </summary>
        private void Beam(in PackedCraftState root, int width, bool shortFirst)
        {
            // Only the working layer keeps full states; earlier layers keep (parent, action)
            // links for plan reconstruction, so wide beams stay small in memory.
            var history = new List<int[]>();
            var current = new[] { new BeamNode { State = root, Parent = -1, Action = -1 } };
            var seen = new Dictionary<PackedStateKey, int>();
            var next = new List<BeamNode>(width * 8);
            var sortKeys = Array.Empty<long>();
            var sortOrder = Array.Empty<int>();
            var tieComparer = new BeamTieComparer();
            for (var depth = 0; depth < _bound && current.Length > 0; depth++)
            {
                next.Clear();
                seen.Clear();
                for (var index = 0; index < current.Length; index++)
                {
                    Nodes++;
                    if ((Nodes & 255) == 0 && !CheckBudget())
                        return;
                    ref readonly var node = ref current[index];
                    for (var action = 0; action < _model.ActionCount; action++)
                    {
                        if (!_model.TryApply(node.State, action, out var child))
                            continue;
                        if (child.Progress >= _model.MaxProgress)
                        {
                            if (child.Quality >= _target)
                            {
                                if (RecordFromBeam(history, index, action, depth))
                                    return;
                            }

                            continue;
                        }

                        if (child.Durability <= 0)
                            continue;
                        long score;
                        if (BoundsApply(child))
                        {
                            var gain = _tables.QualityGainUpperBound(child);
                            if (gain < 0 || child.Quality + gain < _target)
                                continue;
                            var potential = Math.Min((long)child.Quality + gain, int.MaxValue);
                            if (shortFirst)
                            {
                                var lower = _tables.ActionLowerBound(child, Math.Max(0, _target - child.Quality));
                                if (depth + 1 + lower > _bound)
                                    continue;
                                score = (1024L - Math.Min(1024, lower)) << 32 | potential;
                            }
                            else
                            {
                                score = potential;
                            }
                        }
                        else
                        {
                            score = long.MaxValue / 4;
                        }

                        var key = CompiledCraftModel.Key(Normalize(child));
                        if (seen.TryGetValue(key, out var existing))
                        {
                            if (next[existing].Score >= score)
                                continue;
                            next[existing] = new BeamNode { State = child, Parent = index, Action = action, Score = score };
                            continue;
                        }

                        seen[key] = next.Count;
                        next.Add(new BeamNode { State = child, Parent = index, Action = action, Score = score });
                    }
                }

                if (next.Count == 0)
                    return;

                // Rank by score (descending), then progress, quality, CP, durability and Inner
                // Quiet (descending). The layer holds up to width x actions candidates (about
                // 400 000 at the widest beam) of which at most width are kept: sorting primitive
                // keys with an index permutation and ordering only the tie runs that are reached
                // replaces a full comparison-delegate sort of the 40-byte nodes, which took a third
                // of the beam time (2026-10-18 profile; hard level-100 first plans 35-40 % sooner).
                // Expert searches keep the legacy order: their plans must also pass the robustness
                // check, and the benchmark found the legacy tie order gives shorter robust plans.
                var count = next.Count;
                BeamNode[]? legacy = null;
                if (_accept is not null)
                {
                    legacy = next.ToArray();
                    Array.Sort(legacy, LegacyOrder);
                }
                else
                {
                    if (sortKeys.Length < count)
                    {
                        sortKeys = new long[Math.Max(count, sortKeys.Length * 2)];
                        sortOrder = new int[sortKeys.Length];
                    }

                    for (var position = 0; position < count; position++)
                    {
                        sortKeys[position] = -next[position].Score;
                        sortOrder[position] = position;
                    }

                    Array.Sort(sortKeys, sortOrder, 0, count);
                    tieComparer.Nodes = next;
                }

                // Keep the layer diverse: drop states that another kept state of the same
                // context (progress and buff timers equal) dominates in quality, durability,
                // CP and Inner Quiet.
                var kept = new List<BeamNode>(Math.Min(width, count));
                var byContext = new Dictionary<ulong, List<int>>();
                var runEnd = 0;
                for (var rank = 0; rank < count; rank++)
                {
                    if (kept.Count >= width)
                        break;
                    BeamNode candidate;
                    if (legacy is not null)
                    {
                        candidate = legacy[rank];
                    }
                    else
                    {
                        if (rank == runEnd)
                        {
                            runEnd = rank + 1;
                            while (runEnd < count && sortKeys[runEnd] == sortKeys[rank])
                                runEnd++;
                            if (runEnd - rank > 1)
                                Array.Sort(sortOrder, rank, runEnd - rank, tieComparer);
                        }

                        candidate = next[sortOrder[rank]];
                    }

                    var normalized = Normalize(candidate.State);
                    var context = DominanceTable.Context(normalized);
                    if (byContext.TryGetValue(context, out var members))
                    {
                        var dominated = false;
                        foreach (var member in members)
                        {
                            var other = Normalize(kept[member].State);
                            if (other.Quality >= normalized.Quality && other.Durability >= normalized.Durability
                                && other.Cp >= normalized.Cp && other.InnerQuiet >= normalized.InnerQuiet)
                            {
                                dominated = true;
                                break;
                            }
                        }

                        if (dominated)
                            continue;
                        members.Add(kept.Count);
                    }
                    else
                    {
                        byContext[context] = [kept.Count];
                    }

                    kept.Add(candidate);
                }

                var ordered = kept.ToArray();
                var links = new int[ordered.Length];
                for (var position = 0; position < ordered.Length; position++)
                    links[position] = ordered[position].Parent << 8 | ordered[position].Action;
                history.Add(links);
                current = ordered;
            }
        }

        private static readonly Comparison<BeamNode> LegacyOrder = static (left, right) =>
        {
            var comparison = right.Score.CompareTo(left.Score);
            if (comparison != 0)
                return comparison;
            comparison = right.State.Progress.CompareTo(left.State.Progress);
            if (comparison != 0)
                return comparison;
            return right.State.Quality.CompareTo(left.State.Quality);
        };

        /// <summary>
        /// Orders indices of equal-score beam candidates: progress, quality, CP, durability and
        /// Inner Quiet descending, then generation order. The former delegate sort stopped at
        /// quality and left the many remaining ties (states differing only in resources) in
        /// arbitrary introsort order, so which of them survived the width cut was accidental.
        /// </summary>
        private sealed class BeamTieComparer : IComparer<int>
        {
            public List<BeamNode> Nodes { get; set; } = [];

            public int Compare(int left, int right)
            {
                var a = Nodes[left].State;
                var b = Nodes[right].State;
                var comparison = b.Progress.CompareTo(a.Progress);
                if (comparison == 0)
                    comparison = b.Quality.CompareTo(a.Quality);
                if (comparison == 0)
                    comparison = b.Cp.CompareTo(a.Cp);
                if (comparison == 0)
                    comparison = b.Durability.CompareTo(a.Durability);
                if (comparison == 0)
                    comparison = b.InnerQuiet.CompareTo(a.InnerQuiet);
                return comparison != 0 ? comparison : left.CompareTo(right);
            }
        }

        private bool RecordFromBeam(List<int[]> history, int parentIndex, int action, int depth)
        {
            // Reconstruct the path into _path, then record through the common entry point.
            var index = parentIndex;
            for (var position = depth - 1; position >= 0; position--)
            {
                var link = history[position][index];
                _path[position] = link & 0xFF;
                index = link >> 8;
            }

            return Record(depth, action);
        }

        private PackedCraftState Normalize(in PackedCraftState state)
        {
            if (state.Quality < _target)
                return state;
            // Once the target is reached, quality-only fields cannot change the remaining
            // (progress-only) problem.
            var normalized = state;
            normalized.Quality = _target;
            normalized.InnerQuiet = 0;
            normalized.Innovation = 0;
            normalized.GreatStrides = 0;
            normalized.Combo = 0;
            return normalized;
        }

        private bool CheckBudget()
        {
            if (_token.IsCancellationRequested)
            {
                MarkAborted("cancelled");
                return false;
            }

            if (Nodes >= _nodeBudget)
            {
                MarkAborted("node budget");
                return false;
            }

            var now = Stopwatch.GetTimestamp();
            if (now >= _deadline)
            {
                MarkAborted("time budget");
                return false;
            }

            if (BestPlan is not null && now >= _improveDeadline)
            {
                MarkAborted("improvement window");
                return false;
            }

            if (_phaseOne && now >= _phaseOneDeadline)
            {
                _halt = true;
                return false;
            }

            return true;
        }

        /// <summary>Returns true when the subtree was searched completely (no halt).</summary>
        private bool Dfs(in PackedCraftState state, int depth)
        {
            if (_halt)
                return false;
            Nodes++;
            if ((Nodes & 255) == 0 && !CheckBudget())
                return false;

            var remaining = _bound - depth;
            if (remaining <= 0)
                return true;
            var normalized = Normalize(state);
            var context = DominanceTable.Context(normalized);
            if (_table.IsProvenFailure(normalized, context, remaining))
            {
                TranspositionHits++;
                return true;
            }

            // Plans refused by the acceptance check depend on the whole prefix, so a subtree
            // that refused any plan does not prove a prefix-independent failure fact.
            var rejectedBefore = RejectedPlans;
            Span<Child> children = stackalloc Child[_model.ActionCount];
            var count = 0;
            for (var action = 0; action < _model.ActionCount; action++)
            {
                if (!_model.TryApply(state, action, out var child))
                    continue;
                if (child.Progress >= _model.MaxProgress)
                {
                    if (child.Quality >= _target)
                        Record(depth, action);
                    continue;
                }

                if (child.Durability <= 0)
                    continue;
                int lowerBound;
                var upperBound = int.MaxValue;
                if (BoundsApply(child))
                {
                    var gain = _tables.QualityGainUpperBound(child);
                    if (gain < 0 || child.Quality + gain < _target)
                    {
                        Pruned++;
                        continue;
                    }

                    upperBound = child.Quality + gain;
                    lowerBound = _tables.ActionLowerBound(child, Math.Max(0, _target - child.Quality));
                }
                else
                {
                    lowerBound = 1;
                }

                children[count++] = new Child
                {
                    State = child,
                    Action = action,
                    LowerBound = lowerBound,
                    UpperBound = upperBound,
                };
            }

            if (_halt)
                return false; // a plan was recorded during phase one

            for (var i = 1; i < count; i++)
            {
                var current = children[i];
                var j = i - 1;
                while (j >= 0 && Before(current, children[j]))
                {
                    children[j + 1] = children[j];
                    j--;
                }

                children[j + 1] = current;
            }

            for (var index = 0; index < count; index++)
            {
                ref readonly var child = ref children[index];
                if (depth + 1 + child.LowerBound > _bound)
                {
                    Pruned++;
                    continue;
                }

                _path[depth] = child.Action;
                if (!Dfs(child.State, depth + 1))
                    return false;
            }

            if (RejectedPlans == rejectedBefore)
                _table.Store(normalized, context, _bound - depth);
            return true;
        }

        private bool Before(in Child left, in Child right)
        {
            if (_valueFirst)
            {
                if (left.UpperBound != right.UpperBound)
                    return left.UpperBound > right.UpperBound;
                return left.LowerBound < right.LowerBound;
            }

            if (left.LowerBound != right.LowerBound)
                return left.LowerBound < right.LowerBound;
            return left.UpperBound > right.UpperBound;
        }

        private bool Record(int depth, int action)
        {
            var length = depth + 1;
            if (BestPlan is not null && length >= BestPlan.Length)
                return false;
            var plan = new int[length];
            Array.Copy(_path, plan, depth);
            plan[depth] = action;
            if (_accept is not null && !_accept(plan))
            {
                RejectedPlans++;
                return false;
            }
            if (BestPlan is null && UseImprovementWindow)
            {
                // Improvement window: 35 % of the budget overall (at most 1.2 s) and a quarter
                // of the budget after the first plan (at most 0.6 s), never beyond the hard
                // deadline. Long preflight budgets therefore do not turn into long waits once a
                // verified plan exists.
                var now = Stopwatch.GetTimestamp();
                var afterFirst = Math.Min(_budgetTicks / 4, Stopwatch.Frequency * 6 / 10);
                var overall = Math.Min(_budgetTicks * 35 / 100, Stopwatch.Frequency * 12 / 10);
                _improveDeadline = Math.Min(_deadline, Math.Max(now + afterFirst, _start + overall));
            }

            BestPlan = plan;
            _bound = length - 1;
            if (_haltOnRecord)
                _halt = true;
            return true;
        }
    }
}