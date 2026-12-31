using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using SCS = SirenCraft.Solver;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// Routes a solve request to the right algorithm: expert recipes go to the expert policy
/// solver, stochastic requests to expectimax, everything else to the deterministic beam
/// search. Missing ruleset models produce Unsupported — the router never silently substitutes
/// a wrong algorithm. Results flow through the bounded LRU cache.
/// </summary>
public sealed class SolverRouter
{
    private readonly DeterministicBeamSearchSolver _beam = new();
    private readonly GlobalCraftSearchSolver _global = new();
    private readonly StochasticExpectimaxSolver _expectimax = new();
    private readonly ExpertPolicySolver _expert = new();
    private readonly ExactCraftSearchSolver _exact = new();
    private readonly SirenCraftCraftSolver _sirenCraft = new();
    private readonly SolverCache _cache;
    private readonly VerifiedCraftPlanCache _verifiedPlans = new();

    public SolverRouter(SolverCache? cache = null, bool useSirenCraft = true)
    {
        _cache = cache ?? new SolverCache();
        UseSirenCraft = useSirenCraft;
    }

    /// <summary>Production kernel selection; disabled only by callers that pin the legacy algorithms.</summary>
    public bool UseSirenCraft { get; }

    /// <summary>Active SirenCraft 0.1.5 tuning shared by all routers in the process.</summary>
    public static SCS.Tuning SirenCraftTuning => SirenCraftCraftSolver.Tuning;

    /// <summary>Applies user tuning to the shared kernel and invalidates cached advisors.</summary>
    public static void SetSirenCraftTuning(SCS.Tuning? tuning) => SirenCraftCraftSolver.SetTuning(tuning);

    public SolverCache Cache => _cache;

    /// <summary>Counts across all router-owned caches, including the SirenCraft advisor cache.</summary>
    public int CacheCount => _cache.Count + _verifiedPlans.Count + SirenCraftCraftSolver.AdvisorCacheCount;

    /// <summary>Drops every cached solution, continuation and advisor (used by the solver UI).</summary>
    public void ClearCache()
    {
        _cache.Clear();
        _verifiedPlans.Clear();
        SirenCraftCraftSolver.ClearAdvisorCache();
    }

    public SolverResult Solve(CraftContext context, StepState state, SolverOptions options)
        => SolveInternal(context, state, options, CancellationToken.None);

    public async Task<SolverResult> SolveMacroAsync(CraftContext context, StepState state,
        SolverOptions options, CancellationToken cancellationToken)
    {
        var result = await SolveAsync(context, state, options, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var goal = NormalizeGoal(options.Goal, context.Craft);

        var maximize = goal.Kind is SolverGoalKind.MaximizeHqQuality or SolverGoalKind.MaximizeExpectedQuality;
        var simulator = new CraftSimulator(context);
        // Only SirenCraft produces actions on the production path. The legacy router is kept
        // for callers that explicitly pin the old algorithms (regression tests only).
        SolverRouter? legacyFixedRouter = UseSirenCraft ? null : new SolverRouter(useSirenCraft: false);
        Func<SolverOptions, CancellationToken, Task<SolverResult>> fixedSolve = UseSirenCraft
            ? (o, token) => Task.FromResult(_sirenCraft.SolveFixedMacro(context, state, o, token)
                ?? SolverResult.Unsupported("SirenCraft MacroSolver found no fixed macro",
                    CreateSummary(context), SirenCraftCraftSolver.AlgorithmName))
            : (o, token) => legacyFixedRouter!.SolveAsync(context, state, o, token);
        var fixedOptions = SolverOptions.ForDryRun() with { Goal = goal, Seed = options.Seed };
        SolverResult? best = null;
        StepState? final = null;
        int? upperBound = result.NominalQualityUpperBound;
        if (UseSirenCraft && upperBound is null)
        {
            // Legacy exact search is used only as a cheap resource proof, never to generate actions.
            var proof = SolveExact(context, state, fixedOptions with
            {
                MaxExpandedNodes = 0,
                TimeBudget = TimeSpan.FromMilliseconds(250),
            }, Stopwatch.StartNew(), cancellationToken, out _);
            upperBound = proof?.NominalQualityUpperBound;
        }

        // Score the commands the client will receive, including action aliases.
        void Consider(SolverResult candidate)
        {
            if (candidate.Status is not (SolverStatus.Solved or SolverStatus.Partial or SolverStatus.TimedOut)
                || candidate.PrimaryPlan.Count == 0)
                return;
            var plan = SirenCraftCraftSolver.ParseMacroText(SirenCraftCraftSolver.ToMacroText(candidate.PrimaryPlan));
            if (plan.Count != candidate.PrimaryPlan.Count)
                return;
            var current = state;
            foreach (var action in plan)
            {
                if (!simulator.TryApplyDeterministic(current, action, out var next))
                    return;
                current = next;
            }
            if (!IsPhysicallySuccessful(simulator.GetResult(current))
                || current.Quality < context.Craft.RequiredQuality
                || (!maximize && !HeuristicScorer.GoalSatisfied(current, goal)))
                return;
            if (final != null && (current.Quality < final.Quality
                || current.Quality == final.Quality && plan.Count >= best!.PrimaryPlan.Count))
                return;
            best = candidate with
            {
                Status = SolverStatus.Solved, PrimaryPlan = plan, RecommendedAction = plan[0],
                PolicyTree = null, Explanation = null,
            };
            final = current;
        }

        Consider(result);
        var maximum = context.Craft.CraftQualityMax;
        if (result.Status == SolverStatus.Cancelled)
            return result;
        if (best == null || maximize && final!.Quality < maximum)
        {
            var fixedGoal = maximize ? new SolverGoal(SolverGoalKind.MaximizeHqQuality, maximum) : goal;
            var fallback = await fixedSolve(fixedOptions with { Goal = fixedGoal },
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            upperBound ??= fallback.NominalQualityUpperBound;
            Consider(fallback);
            if (fallback.Status == SolverStatus.Infeasible)
                result = fallback;
        }

        // MacroSolver already bisects quality targets internally; the legacy threshold probes
        // only exist for the pinned legacy kernel.
        if (!UseSirenCraft && maximize && (final?.Quality ?? -1) < maximum)
        {
            // Search smaller thresholds only in the offline preview. A failed probe narrows
            // the search budget, never the reported mathematical upper bound.
            var high = upperBound ?? maximum;
            var low = Math.Max(context.Craft.RequiredQuality, final?.Quality ?? state.Quality);
            for (var i = 0; i < 6 && high > low; i++)
            {
                var target = low + (high - low + 1) / 2;
                var probe = fixedOptions with
                {
                    Goal = new SolverGoal(SolverGoalKind.MeetCollectableThreshold, target),
                    TimeBudget = TimeSpan.FromMilliseconds(800),
                };
                var candidate = await fixedSolve(probe, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                Consider(candidate);
                low = Math.Max(low, final?.Quality ?? 0);
                if (low < target)
                    high = target - 1;
            }
            if (best == null)
            {
                var completion = await fixedSolve(fixedOptions with
                {
                    Goal = new SolverGoal(SolverGoalKind.CompleteOnly),
                }, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                Consider(completion);
            }
        }

        if (best == null || final == null)
            return result with
            {
                Status = result.Status == SolverStatus.Solved ? SolverStatus.Partial : result.Status,
                Reason = "未找到可完整回放的固定宏，以下仅为搜索参考。",
            };

        var metrics = new SolverMetrics
        {
            ExpectedSteps = best.PrimaryPlan.Count,
            ExpectedQuality = final.Quality, MinQuality = final.Quality, MaxQuality = final.Quality,
            ExpectedRemainingCp = final.RemainingCP, ExpectedRemainingDurability = final.Durability,
            ThresholdProbability = HeuristicScorer.GoalSatisfied(final, goal) ? 1 : 0,
        };
        var report = options.MonteCarloRounds > 0
            ? await Task.Run(() => new MonteCarloEvaluator(context, options.Seed)
                .EvaluateMacro(state, best.PrimaryPlan, options.MonteCarloRounds, goal, metrics),
                cancellationToken).ConfigureAwait(false)
            : null;
        return best with
        {
            Metrics = metrics, MonteCarlo = report, ReplayedQuality = final.Quality,
            ReplayedProgress = final.Progress, NominalQualityUpperBound = upperBound,
            Reason = maximize && final.Quality < maximum
                ? "已验证完工，未达满品质。以下为本次搜索找到的最高品质固定宏。"
                : "固定宏已通过普通状态回放。",
        };
    }

    public Task<SolverResult> SolveAsync(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(options);

        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult(CancelledResult(context));

        if (TryGetCached(context, state, options, out var key, out var cached))
            return Task.FromResult(cached);

        return Task.Run(
            () =>
            {
                try
                {
                    return SolveUncached(context, state, options, key, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return CancelledResult(context);
                }
            },
            CancellationToken.None);
    }

    /// <summary>
    /// Second independent simulation of every deterministic Solved plan: replay it from the
    /// given state with a fresh simulator and confirm physical completion plus goal
    /// satisfaction. Policy-based plans (expectimax/expert) are validated per step by the
    /// live loop instead. A plan that fails replay is never reported as Solved.
    /// </summary>
    private static SolverResult VerifySolvedPlan(
        CraftContext context,
        StepState state,
        SolverOptions options,
        SolverResult result)
    {
        if (result.Status != SolverStatus.Solved || result.PrimaryPlan.Count == 0)
            return result;
        if (result.Trace.Algorithm is "StochasticExpectimax" or "ExpertPolicy" or SirenCraftCraftSolver.AlgorithmName)
            return result;

        var goal = NormalizeGoal(options.Goal, context.Craft);
        var simulator = new CraftSimulator(context);
        var current = state;
        for (var index = 0; index < result.PrimaryPlan.Count; index++)
        {
            var action = result.PrimaryPlan[index];
            if (!simulator.TryApplyDeterministic(current, action, out var next)
                && !simulator.CanUseAction(current, action))
            {
                return DowngradeToTimedOut(
                    result,
                    $"Plan verification failed: {action} is not usable at step {current.Index} (action {index + 1}/{result.PrimaryPlan.Count})");
            }

            current = next;
        }

        var terminal = simulator.GetResult(current);
        // Physical-terminal contract: a Solved plan must replay to a SUCCESSFUL completion
        // (progress full). Durability exhaustion with the quality goal met is a failed craft,
        // and a still-running craft is not a plan at all — neither may be reported Solved.
        if (!IsPhysicallySuccessful(terminal))
        {
            return DowngradeToTimedOut(
                result,
                $"Plan verification failed: replay ends {terminal} (progress {current.Progress}/{context.Craft.CraftProgress})");
        }

        if (!HeuristicScorer.GoalSatisfied(current, goal))
        {
            return DowngradeToTimedOut(
                result,
                $"Plan verification failed: replay ends with quality {current.Quality} "
                + $"(required {goal.RequiredQuality})");
        }

        return result;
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

    private static bool IsPhysicallySuccessful(CraftResult result) => result is
        CraftResult.SucceededMaxQuality
        or CraftResult.SucceededSomeQuality
        or CraftResult.SucceededNoQualityReq
        or CraftResult.SucceededMetQualityReq;

    private static SolverResult DowngradeToTimedOut(SolverResult result, string reason)
        => result with
        {
            Status = SolverStatus.TimedOut,
            Reason = reason,
            Trace = result.Trace with { FailureReason = reason },
        };

    private SolverResult SolveInternal(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return CancelledResult(context);

        if (TryGetCached(context, state, options, out var key, out var cached))
            return cached;

        try
        {
            return SolveUncached(context, state, options, key, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return CancelledResult(context);
        }
    }

    private bool TryGetCached(
        CraftContext context,
        StepState state,
        SolverOptions options,
        out string key,
        out SolverResult result)
    {
        if (UseSirenCraft && SirenCraftCraftSolver.IsLiveStepRequest(options))
        {
            key = string.Empty;
            result = null!;
            return false;
        }
        var algorithm = SelectAlgorithm(context, options);
        key = SolverCache.BuildKey(context, state, options, algorithm);
        if (!_cache.TryGet(key, out var cached))
        {
            result = null!;
            return false;
        }

        RememberConventionalPlan(context, state, options, cached);
        result = cached with
        {
            Trace = cached.Trace with { CacheHits = cached.Trace.CacheHits + 1 },
        };
        return true;
    }

    private static SolverResult CancelledResult(CraftContext context)
        => SolverResult.Unsupported("Cancelled", CreateSummary(context), "Router") with
        {
            Status = SolverStatus.Cancelled,
            Reason = "Cancelled",
        };

    private SolverResult SolveUncached(
        CraftContext context,
        StepState state,
        SolverOptions options,
        string key,
        CancellationToken cancellationToken)
    {
        // Verify BEFORE caching: a Solved plan that fails independent replay must never be
        // stored (a later cache hit would otherwise return the unverified result).
        var routerClock = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        // SirenCraft is the primary production kernel. A policy-based single-step live result
        // is already validated by the adapter; full non-live plans are replayed by Ruri's
        // simulator inside the adapter. Unsupported results fall through to the legacy stack.
        var siren = UseSirenCraft
            ? _sirenCraft.Solve(context, state, options, cancellationToken)
            : null;
        // A live kernel step is a single advisor action for the observed state. It is not a
        // complete plan, but the executor re-solves every step, so it is the primary kernel
        // decision rather than a fallback to the legacy stack.
        var liveKernelStep = siren is not null
            && SirenCraftCraftSolver.IsLiveStepRequest(options)
            && SirenCraftCraftSolver.IsLiveKernelStep(siren);
        if (siren is not { Status: SolverStatus.Solved or SolverStatus.Partial }
            || siren.Status == SolverStatus.Partial && !liveKernelStep)
            siren = null;
        if (liveKernelStep)
        {
            // A recommendation may replace a proven route only if its successor
            // still admits a verified finish from the new resources and combo.
            if (options.Goal.RequiredQuality > 0
                && _verifiedPlans.TryReplay(context, state, options, cancellationToken) is { } reserve)
            {
                if (reserve.RecommendedAction == siren!.RecommendedAction)
                    return siren;
                var simulator = new CraftSimulator(context);
                if (!simulator.TryApplyDeterministic(state, siren.RecommendedAction, out var after))
                    return reserve;
                if (IsPhysicallySuccessful(simulator.GetResult(after))
                    && HeuristicScorer.GoalSatisfied(after, NormalizeGoal(options.Goal, context.Craft)))
                    return siren;
                var next = _verifiedPlans.TryReplay(context, after, options, cancellationToken);
                if (next == null || next.Metrics.MinQuality < reserve.Metrics.MinQuality)
                    return reserve;
                return siren;
            }
            // Retain the resource impossibility check without running a full route search
            // or waiting for an offline plan on each observation.
            var proof = SolveExact(context, state, options with { MaxExpandedNodes = 0 },
                routerClock, cancellationToken, out _);
            cancellationToken.ThrowIfCancellationRequested();
            // A nominal quality bound excludes future Good/Excellent conditions.
            // Live non-HQ recipes with mandatory quality can still benefit from them.
            // A progress impossibility has no quality bound and remains blocking.
            if (proof is { Status: SolverStatus.Infeasible, NominalQualityUpperBound: not null }
                && !context.Craft.CanHq && context.Craft.RequiredQuality > 0
                && options.Goal.RequiredQuality == context.Craft.RequiredQuality)
                return siren!;
            return proof is { Status: SolverStatus.Infeasible } ? proof : siren!;
        }
        var finish = options.EnableLiveRecovery
            ? ReliableFinishSolver.TrySolve(context, state, options, cancellationToken) : null;
        var continuation = finish is null && options.EnableLiveRecovery
            ? _verifiedPlans.TryReplay(context, state, options, cancellationToken) : null;
        string? exactNote = null;
        var exact = finish is null && continuation is null
            ? SolveExact(context, state, options, routerClock, cancellationToken, out exactNote)
            : null;

        var result = siren ?? finish ?? continuation ?? exact
            ?? VerifySolvedPlan(context, state, options,
                Dispatch(context, state, RemainingBudget(options, routerClock), cancellationToken));
        if (exact is null && exactNote is not null)
            result = result with { Reason = $"{exactNote}；{result.Reason ?? result.Status.ToString()}" };
        if (finish is null
            && CompletionRescue(context, state, options, routerClock, result, cancellationToken) is { } rescued)
            result = rescued;
        if (continuation is null && NeedsLiveRecovery(context, options, result))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // First obtain a complete quality-safe route. Shortest-action optimization must
            // not abandon an active craft just because its one-second search was truncated.
            var recoveryOptions = options with
            {
                PreferCompletionMargin = false,
                TimeBudget = TimeSpan.FromSeconds(3),
                MaxExpandedNodes = 180_000,
            };
            var recoveryClock = Stopwatch.StartNew();
            // The exact search resumes with the facts proven by the primary attempt (shared
            // per-context tables); the reference quality-first search keeps the remaining time.
            var recovered = SolveExact(context, state, recoveryOptions with
                    { TimeBudget = TimeSpan.FromMilliseconds(recoveryOptions.TimeBudget.TotalMilliseconds * 2 / 3) },
                    recoveryClock, cancellationToken, out _)
                ?? VerifySolvedPlan(context, state, recoveryOptions,
                    Dispatch(context, state, RemainingBudget(recoveryOptions, recoveryClock), cancellationToken));
            result = recovered with
            {
                Reason = $"传统算法恢复搜索（原结果 {result.Status}），结果 {recovered.Status}；"
                    + (recovered.Reason ?? "完整方案已通过校验"),
            };
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (continuation is null)
            RememberConventionalPlan(context, state, options, result);
        if (key.Length > 0 && result.Status is not (SolverStatus.Cancelled or SolverStatus.TimedOut or SolverStatus.Partial))
        {
            _cache.Set(key, result with
            {
                Trace = result.Trace with { CacheMisses = 1 },
            });
        }

        return result;
    }

    /// <summary>Share of the request budget given to the exact search; the rest stays with the
    /// reference solvers as a safety net.</summary>
    private const double ExactBudgetShare = 0.85d;

    /// <summary>
    /// Exact branch-and-bound for deterministic quality goals on ordinary recipes. Returns a
    /// replay-verified Solved plan or a resource-proven Infeasible result; any other outcome
    /// returns null (with a note) so the reference solvers keep their full fallback behaviour.
    /// </summary>
    private SolverResult? SolveExact(CraftContext context, StepState state, SolverOptions options, Stopwatch clock,
        CancellationToken cancellationToken, out string? note)
    {
        note = null;
        if (context.Craft.IsExpert || options.AllowStochastic || options.PreferProbabilityAnalysis
            || options.Goal.Kind is not (SolverGoalKind.MaximizeHqQuality or SolverGoalKind.MeetCollectableThreshold))
            return null;
        var remaining = RemainingBudget(options, clock);
        SolverResult? result;
        try
        {
            result = _exact.TrySolve(context, state, remaining with
            {
                TimeBudget = TimeSpan.FromTicks((long)(remaining.TimeBudget.Ticks * ExactBudgetShare)),
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The exact search is an accelerator; a fault in it must never block the reference path.
            note = $"精确搜索异常 {ex.GetType().Name}，改用传统算法";
            return null;
        }

        if (result is null)
            return null;
        if (result.Status == SolverStatus.Solved)
        {
            var verified = VerifySolvedPlan(context, state, options, result);
            if (verified.Status == SolverStatus.Solved)
                return verified;
            note = $"精确搜索方案未通过独立校验（{verified.Reason}），改用传统算法";
            return null;
        }

        if (result.Status == SolverStatus.Infeasible)
            return result;
        note = $"精确搜索 {result.Status}（{result.Reason}）";
        return null;
    }

    /// <summary>
    /// Complete-only goals on ordinary recipes are served by the reliable-finish search and the
    /// deterministic beam. On durability-starved recipes both can miss a route that exists
    /// (2026-10-18: r36212, level 100, audit stats: beam "No reliable finish path exists" after
    /// 15 ms while the exact search finds a verified 22-action route), which rejected NQ orders.
    /// When they fail, the exact search gets the rest of the request budget with a quality target
    /// of 0. Only a replay-verified Solved route or a resource-proven Infeasible result replaces the
    /// reference outcome. Expert crafts take part too (2026-11-23, cosmic recipe 38005: the expert
    /// policy failed at step 1 in 20 ms while the preflight had a 16-step route): for completion
    /// no expert condition lowers progress or raises durability cost, so a route proven under
    /// Normal is a lower bound, and it is re-solved from the observed state every step.
    /// </summary>
    private SolverResult? CompletionRescue(CraftContext context, StepState state, SolverOptions options,
        Stopwatch clock, SolverResult reference, CancellationToken cancellationToken)
    {
        if (reference.Status is not (SolverStatus.Partial or SolverStatus.TimedOut)
            || options.Goal.Kind != SolverGoalKind.CompleteOnly
            || options.PreferProbabilityAnalysis)
            return null;
        var remaining = RemainingBudget(options, clock);
        if (remaining.TimeBudget <= TimeSpan.Zero)
            return null;
        SolverResult? result;
        try
        {
            // The rescue route is deterministic (Normal conditions), so it is searched and
            // verified without the expert policy's stochastic flag.
            remaining = remaining with { AllowStochastic = false };
            result = _exact.TrySolve(context, state, remaining, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null; // accelerator only
        }

        if (result is { Status: SolverStatus.Solved })
        {
            var verified = VerifySolvedPlan(context, state, options with { AllowStochastic = false }, result);
            return verified.Status == SolverStatus.Solved
                ? verified with
                {
                    Reason = $"传统算法 {reference.Trace.Algorithm} {reference.Status}（{reference.Reason ?? "无完整路线"}），"
                        + "精确搜索找到经过校验的完成路线",
                }
                : null;
        }

        return result is { Status: SolverStatus.Infeasible } ? result : null;
    }

    /// <summary>
    /// Expert recipes: exact search on the nominal path whose plans are only accepted when
    /// <see cref="ExpertPlanRobustness"/> proves them for every modeled condition sequence.
    /// Returns a verified Solved result or null (never Infeasible: the nominal model proves
    /// nothing about the stochastic policy space).
    /// </summary>
    private SolverResult? SolveRobustExpert(CraftContext context, StepState state, SolverOptions options,
        CancellationToken cancellationToken)
    {
        if (options.Goal.Kind == SolverGoalKind.MaximizeExpectedQuality)
            return null;
        SolverResult? result;
        try
        {
            result = _exact.TrySolve(context, state, options with
            {
                AllowStochastic = false,
                PreferProbabilityAnalysis = false,
                TimeBudget = TimeSpan.FromTicks(options.TimeBudget.Ticks / 2),
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null; // accelerator only; the expert policy route remains authoritative
        }

        if (result is not { Status: SolverStatus.Solved })
            return null;
        var verified = VerifySolvedPlan(context, state, options, result);
        return verified.Status == SolverStatus.Solved ? verified : null;
    }

    private static SolverOptions RemainingBudget(SolverOptions options, Stopwatch clock)
    {
        var remaining = options.TimeBudget - clock.Elapsed;
        return options with { TimeBudget = remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero };
    }

    private static bool NeedsLiveRecovery(CraftContext context, SolverOptions options, SolverResult result)
        => options.EnableLiveRecovery && !context.IsExpert
           && !options.AllowStochastic && !options.PreferProbabilityAnalysis
           && options.Goal.RequiredQuality > 0 && options.PreferCompletionMargin
           && options.MaxDepth > 0 && options.TimeBudget > TimeSpan.Zero
           && result.Status is SolverStatus.Partial or SolverStatus.TimedOut;

    private void RememberConventionalPlan(CraftContext context, StepState state, SolverOptions options, SolverResult result)
    {
        if (result.Trace.Algorithm is "GlobalParetoSearch" or "DeterministicBeamSearch" or ExactCraftSearchSolver.AlgorithmName or SirenCraftCraftSolver.AlgorithmName)
            _verifiedPlans.Remember(context, state, options, result);
    }

    private SolverResult Dispatch(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken)
    {
        var validationError = StateValidator.ValidateContext(context);
        validationError ??= StateValidator.ValidateStep(context.Craft, state);
        if (validationError != null)
        {
            return SolverResult.Unsupported(
                validationError,
                new CraftContextSummary(
                    context.Ruleset.Version.Display,
                    context.Ruleset.Version.Fingerprint,
                    context.Ruleset.AlgorithmVersion,
                    context.Ruleset.PendingValidationFields),
                "Router");
        }

        if (context.Craft.IsExpert)
        {
            if (!context.Ruleset.IsExpertConditionModeled)
            {
                return SolverResult.Unsupported(
                    "Expert ruleset is not modeled; refusing to run the normal solver on an expert recipe",
                    CreateSummary(context),
                    "Router");
            }

            // A fixed plan proven for EVERY modeled expert condition sequence is a guarantee of
            // the same strength as a fully verified expectimax policy; try it first with half of
            // the budget, then keep the condition-policy solvers with the remainder.
            var expertClock = Stopwatch.StartNew();
            var robust = SolveRobustExpert(context, state, options, cancellationToken);
            if (robust is not null)
                return robust;
            var remaining = RemainingBudget(options, expertClock);
            return options.AllowStochastic || options.PreferProbabilityAnalysis
                ? _expectimax.Solve(context, state, remaining, cancellationToken)
                : _expert.Solve(context, state, remaining, cancellationToken);
        }

        if (options.AllowStochastic || options.PreferProbabilityAnalysis)
            return _expectimax.Solve(context, state, options, cancellationToken);

        // Deterministic quality goals use the global Pareto search. It evaluates quality and progress in one
        // state space and returns a finish-capable prefix when the live condition changes. The
        // executor sends only the first action and re-solves from the next observed state.
        if (options.Goal.Kind is SolverGoalKind.MaximizeHqQuality or SolverGoalKind.MeetCollectableThreshold)
        {
            return _global.Solve(context, state, options, cancellationToken);
        }

        return _beam.Solve(context, state, options, cancellationToken);
    }

    /// <summary>Cheap feasibility probe used by the UI to explain why a solve is infeasible.</summary>
    public bool CanPossiblyFinish(CraftContext context, StepState state)
    {
        var validationError = StateValidator.ValidateContext(context);
        validationError ??= StateValidator.ValidateStep(context.Craft, state);
        if (validationError != null)
            return false;

        return new ProgressFeasibilitySolver(new CraftSimulator(context)).CanPossiblyFinish(state);
    }

    public string SelectAlgorithm(CraftContext context, SolverOptions options)
    {
        if (UseSirenCraft && _sirenCraft.CanSolve(context))
            return SirenCraftCraftSolver.AlgorithmName;
        if (context.Craft.IsExpert)
            return options.AllowStochastic || options.PreferProbabilityAnalysis
                ? "StochasticExpectimax"
                : "ExpertPolicy";
        if (!context.Ruleset.CanModel(context.Craft.IsExpert))
            return "Unsupported";
        if (options.AllowStochastic || options.PreferProbabilityAnalysis)
            return "StochasticExpectimax";
        if (options.Goal.Kind is SolverGoalKind.MaximizeHqQuality or SolverGoalKind.MeetCollectableThreshold)
            return "GlobalParetoSearch";
        return "DeterministicBeamSearch";
    }

    private static CraftContextSummary CreateSummary(CraftContext context)
        => new(
            context.Ruleset.Version.Display,
            context.Ruleset.Version.Fingerprint,
            context.Ruleset.AlgorithmVersion,
            context.Ruleset.PendingValidationFields);
}
