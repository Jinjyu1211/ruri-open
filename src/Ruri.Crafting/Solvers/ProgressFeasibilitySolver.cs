using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Ruri.Core.Crafting;
using Ruri.Crafting.Simulation;
using Ruri.Core.Timing;

namespace Ruri.Crafting.Solvers;

/// <summary>Result of the conservative finish-path search.</summary>
public sealed record FinishBudget(
    bool Feasible,
    int MinimumSteps,
    IReadOnlyList<CraftAction> Path,
    StepState FinalState,
    string? Reason,
    bool Proven = false)
{
    public static FinishBudget Impossible(string reason) =>
        new(false, 0, Array.Empty<CraftAction>(), new StepState(), reason);

    /// <summary>
    /// A proven infeasibility: the physical state cannot complete progress under any legal
    /// action sequence (e.g. zero durability). Everything else — bounded search exhaustion —
    /// is NOT a proof and must be reported as a budget-limited outcome, never Infeasible.
    /// </summary>
    public static FinishBudget ProvenImpossible(string reason) =>
        new(false, 0, Array.Empty<CraftAction>(), new StepState(), reason, Proven: true);
}

/// <summary>
/// Layer-1 hard pruning: optimistic upper bounds to reject surely-dead states, plus a BFS that
/// finds the shortest reliable (deterministic-only) finish path. The beam search uses this to
/// keep a finish reserve, and the router uses it to prove infeasibility cheaply.
/// </summary>
public sealed class ProgressFeasibilitySolver
{
    private const int MaxFinishExpansions = 8192;
    private const int FinishBeamWidth = 16;
    private const int FinishMaxDepth = 64;

    private readonly CraftSimulator _simulator;
    private readonly CraftState _craft;
    private readonly CancellationToken _cancellationToken;
    private readonly DateTime? _deadlineUtc;
    private readonly bool _allowStochastic;
    // Finish actions never change quality. Keeping quality in this key creates a distinct BFS
    // entry for every quality prefix even though the continuation problem is identical.
    private readonly Dictionary<FinishStateKey, FinishBudget> _finishMemo = new();
    private readonly CraftAction[] _finishCandidates;
    private readonly int _cpSlotProgressGain;
    private readonly int _zeroCpSlotProgressGain;

    public ProgressFeasibilitySolver(
        CraftSimulator simulator,
        TimeSpan? timeBudget = null,
        CancellationToken cancellationToken = default,
        bool allowStochastic = false)
    {
        _simulator = simulator;
        _craft = simulator.Context.Craft;
        if (timeBudget is { } budget && budget < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeBudget));
        _cancellationToken = cancellationToken;
        _allowStochastic = allowStochastic;
        _deadlineUtc = timeBudget is { } boundedBudget
            ? MonotonicClock.UtcNow + boundedBudget
            : null;

        var finishCandidates = new List<CraftAction>();
        foreach (var action in simulator.CandidateActions(includeStochastic: false))
        {
            if (IsFinishAction(action))
                finishCandidates.Add(action);
        }
        _finishCandidates = finishCandidates.ToArray();
        _cpSlotProgressGain = OptimisticProgressGain(1200d);
        _zeroCpSlotProgressGain = OptimisticProgressGain(360d);
    }

    public CraftState Craft => _craft;

    /// <summary>
    /// Optimistic progress upper bound coupling CP and durability. Every progress action must
    /// consume durability, so CP-funded synthesis actions cannot be counted independently of
    /// the durability budget. Repairs and Waste Not are deliberately overestimated; therefore
    /// a false result is a proof of physical infeasibility, while a true result is only a hint.
    /// </summary>
    public bool CanPossiblyFinish(StepState state)
    {
        if (state.Progress >= _craft.CraftProgress)
            return true;
        // No legal action can restore durability from zero: progress is physically dead.
        if (state.Durability <= 0)
            return false;
        return OptimisticProgressMax(state) >= _craft.CraftProgress;
    }

    /// <summary>
    /// Returns an optimistic progress ceiling using the same deliberately loose resource
    /// relaxation as <see cref="CanPossiblyFinish"/>. It is a ranking bound, never a proof of
    /// completion: repairs, Waste Not and favourable buffs are all over-counted on purpose.
    /// </summary>
    public int OptimisticProgressMax(StepState state)
    {
        if (state.Progress >= _craft.CraftProgress)
            return _craft.CraftProgress;

        // Expert conditions change repair costs, durability and synthesis potency. A currently
        // legal CP recovery also invalidates a bound based solely on the current CP. Do not
        // report physical impossibility from that incomplete relaxation.
        if (_allowStochastic || _craft.IsExpert)
            return _craft.CraftProgress;

        var cp = state.RemainingCP;
        if (_simulator.CanUseAction(state, CraftAction.TricksOfTheTrade))
            cp += state.HasHeartAndSoul ? 40 : 20;
        var durabilityBudget = (long)state.Durability
            + (long)state.ManipulationSteps * 5
            + (long)(cp / 88) * 30
            + (long)(cp / 96) * 40
            + (long)(cp / 112) * _craft.CraftDurability;
        if (cp >= 56 || state.HasWasteNot)
            durabilityBudget *= 2;
        if (state.TrainedPerfectionAvailable || state.HasTrainedPerfection)
            durabilityBudget += 20;

        var actionSlots = Math.Max(0L, (durabilityBudget + 4) / 5);
        var cpActionSlots = Math.Min(actionSlots, cp / 5L);
        var zeroCpActionSlots = actionSlots - cpActionSlots;
        return OptimisticProgressMax(state, cpActionSlots, zeroCpActionSlots);
    }

    private int OptimisticProgressMax(StepState state, long cpActionSlots, long zeroCpActionSlots)
    {
        var upper = (long)state.Progress
            + cpActionSlots * _cpSlotProgressGain
            + zeroCpActionSlots * _zeroCpSlotProgressGain;
        return (int)Math.Min(_craft.CraftProgress, Math.Min(int.MaxValue, upper));
    }

    /// <summary>
    /// Optimistic quality upper bound used for threshold reachability. Assumes Advanced Touch
    /// combos at 18 CP under Great Strides + Innovation + Excellent + 10 Inner Quiet stacks,
    /// plus one Byregots Blessing dump (100+20×IQ potency under the same peak multipliers)
    /// once an Inner Quiet stack exists — Byregots is a deterministic action and omitting it
    /// would UNDER-estimate the bound and cause false "unreachable" verdicts.
    /// </summary>
    public bool CanPossiblyReachQuality(StepState state, int requiredQuality)
    {
        if (state.Quality >= requiredQuality)
            return true;

        var cpActions = state.RemainingCP / 18;
        var upper = (long)state.Quality;
        // 150 potency × (1 + 1.0 GS + 0.5 Innovation) × 4 Excellent × (1 + 1.0 IQ10) = 3000.
        upper += (long)cpActions * OptimisticQualityGain(3000d);
        // Byregots Blessing: 300 potency at IQ10 under Excellent × GS × Innovation × IQ10.
        if (state.InnerQuietStacks > 0 && state.RemainingCP >= 24)
            upper += OptimisticQualityGain(7200d);
        return upper >= requiredQuality;
    }

    public int OptimisticQualityMax(StepState state)
    {
        var cpActions = state.RemainingCP / 18;
        var upper = (long)state.Quality + (long)cpActions * OptimisticQualityGain(3000d);
        if (state.InnerQuietStacks > 0 && state.RemainingCP >= 24)
            upper += OptimisticQualityGain(7200d);
        return (int)Math.Min(int.MaxValue, upper);
    }

    /// <summary>
    /// Shortest reliable finish path (BFS over deterministic progress/repair actions). Results
    /// are memoized per session so the beam search can query the finish reserve cheaply.
    /// </summary>
    public FinishBudget FindShortestReliableFinish(StepState state)
    {
        var key = FinishStateKey.From(state);
        if (_finishMemo.TryGetValue(key, out var cached))
        {
            // The cached suffix is quality-neutral. Reattach the caller's quality so the
            // returned final state remains a faithful replay result for that prefix.
            return cached with { FinalState = cached.FinalState with { Quality = state.Quality } };
        }

        if (!CanContinueSearch())
            return FinishBudget.Impossible("Finish-path search budget exhausted");

        var result = FindShortestReliableFinishCore(state);
        if (_finishMemo.Count < 50_000)
            _finishMemo[key] = result;
        return result;
    }

    private FinishBudget FindShortestReliableFinishCore(StepState start)
    {
        if (start.Progress >= _craft.CraftProgress)
            return new FinishBudget(true, 0, Array.Empty<CraftAction>(), start, null);
        if (start.Durability <= 0)
            return FinishBudget.ProvenImpossible("No durability remains");
        if (!CanPossiblyFinish(start))
            return FinishBudget.ProvenImpossible("Even the optimistic CP/durability progress bound cannot finish the craft");

        // Beam search over deterministic finish actions. BFS over the full (progress, durability,
        // CP) space explodes before reaching deep paths; a beam keeps the search bounded while
        // still finding a short reliable finish path.
        var beam = new List<(StepState State, List<CraftAction> Path)>
        {
            (start, new List<CraftAction>()),
        };
        var visited = new Dictionary<CraftStateKey, int>
        {
            [CraftStateKey.From(start)] = 0,
        };
        // A state with the same continuation context but more progress, durability, CP and
        // remaining resources dominates the weaker state. Keeping this Pareto frontier prevents
        // repair/buff permutations from exhausting the bounded finish-search budget.
        var dominanceFrontier = new Dictionary<CraftStateKey, List<StepState>>
        {
            [DominanceContext(start)] = [start],
        };
        var expansions = 0;

        for (var depth = 0; depth < FinishMaxDepth && beam.Count > 0; depth++)
        {
            if (!CanContinueSearch())
                return FinishBudget.Impossible("Finish-path search budget exhausted");

            var next = new List<(StepState State, List<CraftAction> Path)>();
            foreach (var (state, path) in beam)
            {
                // Same order and set as GetLegalActions filtered by IsFinishAction.
                foreach (var action in _finishCandidates)
                {
                    if (!_simulator.CanUseAction(state, action))
                        continue;
                    if (!CanContinueSearch())
                        return FinishBudget.Impossible("Finish-path search budget exhausted");

                    if (expansions++ >= MaxFinishExpansions)
                        return FinishBudget.Impossible(
                            $"Finish-path search exceeded {MaxFinishExpansions} expansions");

                    _simulator.TryApplyDeterministic(state, action, out var childState);
                    if (childState == state)
                        continue;

                    var nextPath = new List<CraftAction>(path.Count + 1);
                    nextPath.AddRange(path);
                    nextPath.Add(action);

                    var result = _simulator.GetResult(childState);
                    // Physical terminal only: durability exhaustion with incomplete progress.
                    // (Order quality goals are never visible to GetResult, so a finished
                    // progress path is never pruned here for missing HQ.)
                    if (result == CraftResult.FailedDurability)
                        continue;

                    // Completing progress is a success even when durability reaches exactly 0
                    // (GetResult checks progress first); ending with a positive margin is not
                    // required for feasibility.
                    if (childState.Progress >= _craft.CraftProgress)
                    {
                        return new FinishBudget(true, nextPath.Count, nextPath, childState, null);
                    }

                    var key = CraftStateKey.From(childState);
                    if (visited.TryGetValue(key, out var visitedDepth) && visitedDepth <= nextPath.Count)
                        continue;

                    var contextKey = DominanceContext(childState);
                    if (!dominanceFrontier.TryGetValue(contextKey, out var frontier))
                        dominanceFrontier[contextKey] = frontier = [];
                    if (frontier.Any(existing => StateDominance.Dominates(existing, childState)))
                        continue;

                    frontier.RemoveAll(existing => StateDominance.Dominates(childState, existing));
                    frontier.Add(childState);
                    visited[key] = nextPath.Count;
                    next.Add((childState, nextPath));
                }
            }

            if (next.Count == 0)
                break;

            // Keep the most promising nodes: more progress first, but always retain the best
            // durability/CP node — repair-needed branches (which trail in progress) are the
            // only viable finish paths for durability-tight states.
            next.Sort(static (left, right) =>
            {
                var comparison = right.Item1.Progress.CompareTo(left.Item1.Progress);
                if (comparison != 0)
                    return comparison;
                comparison = right.Item1.Durability.CompareTo(left.Item1.Durability);
                if (comparison != 0)
                    return comparison;
                return right.Item1.RemainingCP.CompareTo(left.Item1.RemainingCP);
            });
            var finishBeam = next.Take(FinishBeamWidth).ToList();
            var resourceChampion = next
                .OrderByDescending(candidate => candidate.Item1.Durability * 100L + candidate.Item1.RemainingCP)
                .First();
            if (finishBeam.Count > 0 && !finishBeam.Contains(resourceChampion))
                finishBeam[^1] = resourceChampion;
            beam = finishBeam;
        }

        return expansions >= MaxFinishExpansions
            ? FinishBudget.Impossible($"Finish-path search exceeded {MaxFinishExpansions} expansions")
            : FinishBudget.Impossible("No reliable finish path exists");
    }

    private bool CanContinueSearch()
    {
        _cancellationToken.ThrowIfCancellationRequested();
        return !_deadlineUtc.HasValue || MonotonicClock.UtcNow < _deadlineUtc.Value;
    }

    // Only fields compared monotonically by StateDominance may vary within a bucket.
    // Buff timelines, conditions and limited-use effects still have to match exactly.
    private static CraftStateKey DominanceContext(StepState state)
        => CraftStateKey.From(state) with
        {
            Index = 0, Durability = 0, Progress = 0, Quality = 0,
            RemainingCp = 0, InnerQuietStacks = 0,
        };

    private static bool IsFinishAction(CraftAction action) => action is
        CraftAction.BasicSynthesis or CraftAction.CarefulSynthesis or CraftAction.MuscleMemory
        or CraftAction.Groundwork or CraftAction.Groundwork2 or CraftAction.PrudentSynthesis
        or CraftAction.IntensiveSynthesis
        or CraftAction.MastersMend or CraftAction.WasteNot or CraftAction.WasteNot2
        or CraftAction.Manipulation or CraftAction.ImmaculateMend
        // Progress-only finish paths may need a zero-durability-cost ramp action before the
        // final synthesis block. These actions do not change quality, so they remain safe for
        // the quality-neutral finish memo and are required by modern level-100 rotations.
        or CraftAction.TrainedPerfection or CraftAction.Veneration or CraftAction.TricksOfTheTrade;

    private readonly record struct FinishStateKey(
        int Index,
        int Durability,
        int Progress,
        int RemainingCp,
        CraftCondition Condition,
        int CarefulObservationLeft,
        bool HeartAndSoulAvailable,
        bool HasHeartAndSoul,
        bool TrainedPerfectionAvailable,
        bool HasTrainedPerfection,
        bool QuickInnovationAvailable,
        int ExpedienceSteps,
        CraftAction PreviousAction,
        int WasteNotSteps,
        int ManipulationSteps,
        int InnerQuietStacks,
        int VenerationSteps,
        int InnovationSteps,
        int GreatStridesSteps,
        int FinalAppraisalSteps,
        int MuscleMemorySteps)
    {
        public static FinishStateKey From(StepState state) => new(
            state.Index,
            state.Durability,
            state.Progress,
            state.RemainingCP,
            state.Condition,
            state.CarefulObservationLeft,
            state.HeartAndSoulAvailable,
            state.HasHeartAndSoul,
            state.TrainedPerfectionAvailable,
            state.HasTrainedPerfection,
            state.QuickInnovationAvailable,
            state.ExpedienceSteps,
            state.PreviousAction,
            state.WasteNotSteps,
            state.ManipulationSteps,
            state.InnerQuietStacks,
            state.VenerationSteps,
            state.InnovationSteps,
            state.GreatStridesSteps,
            state.FinalAppraisalSteps,
            state.MuscleMemorySteps);
    }

    private int OptimisticProgressGain(double potency)
    {
        var divider = Math.Max(1, _craft.CraftProgressDivider);
        var modifier = _craft.CraftProgressModifier > 0 ? _craft.CraftProgressModifier : 100;
        var baseValue = _craft.StatCraftsmanship * 10d / divider + 2d;
        if (_craft.StatLevel <= _craft.CraftLevel)
            baseValue *= modifier / 100d;
        baseValue = Math.Floor(baseValue);
        return Math.Max(1, (int)Math.Floor(baseValue * potency / 100d));
    }

    private int OptimisticQualityGain(double potency)
    {
        var divider = Math.Max(1, _craft.CraftQualityDivider);
        var modifier = _craft.CraftQualityModifier > 0 ? _craft.CraftQualityModifier : 100;
        var baseValue = _craft.StatControl * 10d / divider + 35d;
        if (_craft.StatLevel <= _craft.CraftLevel)
            baseValue *= modifier / 100d;
        baseValue = Math.Floor(baseValue);
        return Math.Max(1, (int)Math.Floor(baseValue * potency / 100d));
    }
}
