using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Execution;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Safety;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Ruri.Core.Timing;

namespace Ruri.Crafting.Execution;

/// <summary>Executes one craft in either offline simulation or observed live mode.</summary>
public sealed class CraftingExecutor
{
    private const int MaxSteps = 100;
    private const int MaxRejectedSnapshotRefreshes = 8;
    private const int MaxTempActionReplans = 4;
    private const int MaxStaleDowngradeRefreshes = 2;
    private static readonly TimeSpan StatusSettleTimeout = TimeSpan.FromMilliseconds(800);
    private static readonly TimeSpan FinishDiagnosticBudget = TimeSpan.FromMilliseconds(75);
    private static readonly TimeSpan ActionObservationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SessionReadyTimeout = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Hard ceiling for one live router solve. The live budget is 1 s plus at most a 3 s
    /// recovery search and sub-second model/finish probes, so 30 s is only reached by a
    /// search that ignores its own budget. On expiry no action is sent for the step and the
    /// craft fails closed exactly like any other unsolved state.
    /// </summary>
    internal static readonly TimeSpan LiveSolveHardTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Dry-run budget is 5 s plus a 3 s recovery search; 60 s means a wedged search.</summary>
    internal static readonly TimeSpan DryRunSolveHardTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Best-effort session close budget. The adapter deadlines add up to about 16 s (idle 6 s,
    /// synthesis window 3 s, recipe note about 7 s); the cap only matters when framework
    /// callbacks are never serviced (for example during plugin unload).
    /// </summary>
    internal static readonly TimeSpan SessionCloseBudget = TimeSpan.FromSeconds(20);

    /// <summary>
    /// After a stop the session is left under player control. Three seconds still lets the
    /// last action animation settle without holding the stop request for the full budget.
    /// </summary>
    internal static readonly TimeSpan CancelledSessionCloseBudget = TimeSpan.FromSeconds(3);

    private readonly ICraftSolver? _solver;
    private readonly SolverRouter? _router;
    private readonly ILogger? _logger;
    private readonly Action<CraftOutcomeRecord>? _onOutcome;

    public CraftingExecutor(ICraftSolver solver, ILogger? logger = null, Action<CraftOutcomeRecord>? onOutcome = null)
    {
        _solver = solver ?? throw new ArgumentNullException(nameof(solver));
        _logger = logger;
        _onOutcome = onOutcome;
    }

    /// <summary>Router-based executor: live steps are re-solved from observed state.</summary>
    public CraftingExecutor(SolverRouter router, ILogger? logger = null, Action<CraftOutcomeRecord>? onOutcome = null)
    {
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _logger = logger;
        _onOutcome = onOutcome;
    }

    public async Task<CraftExecutionResult> ExecuteDryRunAsync(
        CraftState craft,
        int startingQuality,
        CancellationToken cancellationToken = default)
    {
        if (_router != null)
            return await ExecuteRouterDryRunAsync(craft, startingQuality, cancellationToken).ConfigureAwait(false);

        var step = Simulator.CreateInitial(craft, startingQuality);
        var actionLog = new List<CraftActionLogEntry>();

        _logger?.Information($"[DryRun] Starting craft: Item={craft.ItemId}, Solver={_solver!.Name}");

        while (!cancellationToken.IsCancellationRequested)
        {
            var result = Simulator.GetResult(craft, step);
            if (result != CraftResult.InProgress)
            {
                // Physical GetResult never encodes order goals; map the order outcome here so
                // an HQ/collectable miss still reports FailedMinQuality.
                return Complete(
                    ClassifyObservedResult(craft, step, failed: result == CraftResult.FailedDurability),
                    step,
                    actionLog);
            }

            if (step.Index > MaxSteps)
                return Failure(CraftResult.Unsolvable, step, actionLog, "Exceeded max steps");

            var recommendation = _solver!.Solve(craft, step);
            if (!recommendation.IsValid)
            {
                return Failure(
                    CraftResult.Unsolvable,
                    step,
                    actionLog,
                    $"Solver exhausted: {recommendation.Comment}");
            }

            var action = recommendation.Action;
            var usable = Simulator.CanUseAction(craft, step, action);
            if (!usable)
            {
                return Failure(
                    CraftResult.Unsolvable,
                    step,
                    actionLog,
                    $"Solver recommended unusable action {action}");
            }

            actionLog.Add(CreateLogEntry(step, action, recommendation.Comment));
            step = Simulator.SimulateAction(craft, step, action);
            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
        }

        return Failure(CraftResult.Cancelled, step, actionLog, "已取消");
    }

    private async Task<CraftExecutionResult> ExecuteRouterDryRunAsync(
        CraftState craft,
        int startingQuality,
        CancellationToken cancellationToken)
    {
        var context = CraftContext.CreateDefault(craft);
        var simulator = new CraftSimulator(context);
        var step = simulator.CreateInitial(startingQuality);
        var actionLog = new List<CraftActionLogEntry>();
        var initialResult = simulator.GetResult(step);
        if (initialResult != CraftResult.InProgress)
        {
            return Complete(
                ClassifyObservedResult(craft, step, failed: initialResult == CraftResult.FailedDurability),
                step,
                actionLog);
        }

        _logger?.Information($"[DryRun] Starting craft: Item={craft.ItemId}, Solver=Router");
        SolverResult solve;
        try
        {
            solve = await SolveWithHardTimeoutAsync(
                    _router!.SolveAsync(
                        context,
                        step,
                        SolverOptions.ForDryRun() with
                        {
                            Goal = SolverGoal.FromCraft(craft),
                            RiskProfile = RiskProfile.Conservative,
                            AllowStochastic = false,
                        },
                        cancellationToken),
                    DryRunSolveHardTimeout,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            return Failure(CraftResult.Unsolvable, step, actionLog, ex.Message);
        }

        if (solve.Status is not (SolverStatus.Solved or SolverStatus.Partial)
            || solve.PrimaryPlan.Count == 0)
        {
            return Failure(
                CraftResult.Unsolvable,
                step,
                actionLog,
                $"Solver {solve.Status}: {solve.Reason ?? "no complete plan"} "
                + $"(ruleset {context.Ruleset.Version.Display})");
        }

        var comment = $"{solve.Trace.Algorithm}: {solve.Reason ?? "solved"}";
        foreach (var action in solve.PrimaryPlan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (actionLog.Count >= MaxSteps)
                return Failure(CraftResult.Unsolvable, step, actionLog, "Exceeded max steps");

            var result = simulator.GetResult(step);
            if (result != CraftResult.InProgress)
            {
                return Complete(
                    ClassifyObservedResult(craft, step, failed: result == CraftResult.FailedDurability),
                    step,
                    actionLog);
            }

            if (!simulator.CanUseAction(step, action))
            {
                return Failure(
                    CraftResult.Unsolvable,
                    step,
                    actionLog,
                    $"Solver plan contains unusable action {action}");
            }

            actionLog.Add(CreateLogEntry(step, action, comment));
            step = simulator.SimulateDeterministic(step, action).State;
            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
        }

        var finalResult = simulator.GetResult(step);
        if (finalResult == CraftResult.InProgress)
        {
            return Failure(
                CraftResult.Unsolvable,
                step,
                actionLog,
                "Solver plan ended before craft completion");
        }

        return Complete(
            ClassifyObservedResult(craft, step, failed: finalResult == CraftResult.FailedDurability),
            step,
            actionLog);
    }

    /// <summary>
    /// Execute against real observed game state. The local simulator is deliberately absent
    /// from this path: every solver input after an action comes from the adapter snapshot.
    /// An action is sent at most once because a failed acknowledgement cannot prove the game
    /// did not accept it.
    /// </summary>
    public async Task<CraftExecutionResult> ExecuteLiveAsync(
        CraftState craft,
        int startingQuality,
        ICraftActionExecutor actionExecutor,
        EmergencyStop emergencyStop,
        CancellationToken cancellationToken = default,
        bool closeSessionOnSuccess = true,
        long? requestedSessionId = null)
    {
        var clock = Stopwatch.StartNew();
        var trace = new CraftOutcomeTrace();
        var result = await ExecuteLiveCoreAsync(
            craft, startingQuality, actionExecutor, emergencyStop,
            cancellationToken, closeSessionOnSuccess, requestedSessionId, trace).ConfigureAwait(false);
        clock.Stop();
        result.DurationSeconds = clock.Elapsed.TotalSeconds;
        if (_onOutcome is not null)
        {
            try
            {
                _onOutcome(new CraftOutcomeRecord
                {
                    OccurredUtc = MonotonicClock.UtcNowOffset,
                    Success = result.Success,
                    Source = requestedSessionId.HasValue ? "制作笔记接管" : "订单自动制作",
                    RecipeId = craft.RecipeId,
                    ItemId = craft.ItemId,
                    Steps = result.ActionLog.Count,
                    DurationSeconds = result.DurationSeconds,
                    Progress = result.FinalStep.Progress,
                    MaxProgress = craft.CraftProgress,
                    Quality = result.FinalStep.Quality,
                    MaxQuality = craft.CraftQualityMax,
                    FailureReason = result.Success ? null : result.ErrorMessage ?? result.Result.ToString(),
                    Setup = trace.Setup,
                    StepLog = trace.Steps,
                });
            }
            catch (Exception ex)
            {
                _logger?.Warning($"[Live] 制作记录写入失败：{ex.Message}");
            }
        }

        return result;
    }

    private async Task<CraftExecutionResult> ExecuteLiveCoreAsync(
        CraftState craft,
        int startingQuality,
        ICraftActionExecutor actionExecutor,
        EmergencyStop emergencyStop,
        CancellationToken cancellationToken,
        bool closeSessionOnSuccess,
        long? requestedSessionId,
        CraftOutcomeTrace trace)
    {
        ArgumentNullException.ThrowIfNull(actionExecutor);
        ArgumentNullException.ThrowIfNull(emergencyStop);
        _ = startingQuality; // Live quality must come from the observed step.

        if (_solver == null && _router == null)
        {
            return Failure(
                CraftResult.Cancelled,
                new StepState(),
                new List<CraftActionLogEntry>(),
                "实机制作缺少求解器");
        }

        var step = new StepState();
        var actionLog = new List<CraftActionLogEntry>();

        if (!actionExecutor.IsLiveExecutionAvailable)
        {
            return Failure(
                CraftResult.Cancelled,
                step,
                actionLog,
                "当前游戏版本不能实机制作");
        }

        var liveGoal = SolverGoal.FromCraft(craft);
        // Set once an HQ goal became unreachable mid-craft. From then on the craft is finished for
        // completion only (NQ) with a verified route, so the materials already consumed become an
        // item instead of being destroyed by abandoning the synthesis.
        string? nqFinishReason = null;
        _logger?.Information($"[Live] Starting craft {craft.RecipeId}: durability={craft.CraftDurability} "
            + $"progress={craft.CraftProgress} qualityMax={craft.CraftQualityMax} cp={craft.StatCP} "
            + $"level={craft.StatLevel} craftsmanship={craft.StatCraftsmanship} control={craft.StatControl} "
            + $"requireHq={craft.RequireHq} requiredQuality={craft.RequiredQuality} "
            + $"specialist={craft.Specialist} unlockedManipulation={craft.UnlockedManipulation} "
            + $"goal={liveGoal.Kind} (threshold {liveGoal.RequiredQuality})");

        try
        {
            // The synthesis UI loads a few frames after the craft condition turns on; poll
            // until the observer reports an available, validated snapshot instead of failing
            // closed on the transient "addon missing/not ready" startup state.
            var snapshot = await WaitForSessionReadyAsync(actionExecutor, cancellationToken);
            if (requestedSessionId.HasValue && (requestedSessionId != snapshot.SessionId || snapshot.RecipeId != craft.RecipeId))
                return Failure(CraftResult.Cancelled, step, actionLog, "制作会话已变化，取消接管。");
            var validationError = ValidateSnapshot(craft, snapshot, requireActiveStep: true);
            if (validationError != null)
            {
                await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                return Failure(CraftResult.Cancelled, step, actionLog, validationError);
            }

            step = snapshot.Step!;
            trace.CaptureSetup(craft, step,
                _router is { UseSirenCraft: true } ? "SirenCraft" : _router is not null ? "Legacy" : "Direct",
                CraftContext.CreateDefault(craft).Ruleset.Version.Display);
            var expectedSessionId = snapshot.SessionId;
            var lastConfirmedAction = CraftAction.None;
            var rejectedSnapshotRefreshes = 0;
            var tempActionReplans = 0;
            var staleDowngradeRefreshes = 0;
            _logger?.Information($"[Live] Observed craft {craft.RecipeId} at step {step.Index}");
            OperationProgress.Report($"制作：配方 {craft.RecipeId} 第 {step.Index} 步");

            while (!cancellationToken.IsCancellationRequested)
            {
                emergencyStop.ThrowIfTriggered();

                validationError = ValidateSnapshot(
                    craft,
                    snapshot,
                    requireActiveStep: true,
                    expectedSessionId);
                if (validationError != null)
                {
                    await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                    return Failure(CraftResult.Cancelled, step, actionLog, validationError);
                }

                if (snapshot.IsFailed || snapshot.IsAborted)
                {
                    await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                    return Failure(ClassifyObservedResult(craft, step, failed: true), step, actionLog,
                        snapshot.ErrorMessage ?? (snapshot.IsAborted
                            ? "游戏显示制作已中止"
                            : "游戏显示制作失败"));
                }

                if (snapshot.IsComplete)
                {
                    var result = ClassifyObservedResult(craft, step, failed: false);
                    if (closeSessionOnSuccess)
                        await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                    var completed = Complete(result, step, actionLog);
                    return nqFinishReason is not null && !completed.Success
                        ? new CraftExecutionResult
                        {
                            Success = false,
                            Result = completed.Result,
                            FinalStep = completed.FinalStep,
                            ActionLog = completed.ActionLog,
                            ErrorMessage = nqFinishReason,
                        }
                        : completed;
                }

                var observedStep = actionExecutor.LimitMissionActions(snapshot.Step!);
                step = snapshot.HasObservedPreviousAction || lastConfirmedAction == CraftAction.None
                    ? observedStep
                    : observedStep with { PreviousAction = lastConfirmedAction };
                if (actionLog.Count >= MaxSteps)
                {
                    await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                    return Failure(CraftResult.Cancelled, step, actionLog, "制作步数超过上限，已停止");
                }

                _logger?.Information($"[Live] Step {step.Index}: durability={step.Durability} "
                    + $"progress={step.Progress}/{craft.CraftProgress} quality={step.Quality} "
                    + $"cp={step.RemainingCP} condition={step.Condition} "
                    + $"previousAction={step.PreviousAction} steady={step.SteadyHandSteps} handsLeft={step.SteadyHandLeft} "
                    + $"miracleMs={step.MaterialMiracleMs} miraclesLeft={step.MaterialMiracleLeft} "
                    + $"wasteNot={step.WasteNotSteps} manipulation={step.ManipulationSteps} "
                    + $"innerQuiet={step.InnerQuietStacks} veneration={step.VenerationSteps} "
                    + $"innovation={step.InnovationSteps} greatStrides={step.GreatStridesSteps} "
                    + $"finalAppraisal={step.FinalAppraisalSteps} muscleMemory={step.MuscleMemorySteps} "
                    + $"heartAndSoul={step.HasHeartAndSoul} trainedPerfection={step.HasTrainedPerfection}");

                if (snapshot.IsActionExecuting)
                {
                    await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                    return Failure(
                        CraftResult.Cancelled,
                        step,
                        actionLog,
                        "上一个制作技能还在执行");
                }
                if (!snapshot.CanExecuteAction)
                {
                    await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                    return Failure(
                        CraftResult.Cancelled,
                        step,
                        actionLog,
                        "当前制作状态不能执行技能");
                }

                // Decide the next action with the router (ruleset-driven dynamic solver) when
                // present, otherwise with the legacy step solver.
                CraftAction action;
                string? comment;
                if (_router != null)
                {
                    var activeGoal = nqFinishReason is null ? liveGoal : NqFinishGoal;
                    var liveOptions = SolverOptions.ForLive() with
                    {
                        Goal = activeGoal,
                        // Notebook HQ uses SirenCraft Best, including actions with a
                        // recoverable miss. Hard HQ orders retain their deterministic policy.
                        AllowStochastic = craft.IsExpert || (craft.CanHq && !craft.IsCollectable
                            && craft.LiveQualityTarget == craft.CraftQualityMax && craft.LiveQualityTarget > 0
                            && activeGoal.Kind == SolverGoalKind.CompleteOnly && craft.RequiredQuality == 0),
                    };

                    var solveStep = ForSolver(craft, step);
                    var solve = await SolveWithHardTimeoutAsync(
                            _router.SolveAsync(
                                CraftContext.CreateDefault(craft),
                                solveStep,
                                liveOptions,
                                cancellationToken),
                            LiveSolveHardTimeout,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (!LiveSolverDecision.CanExecute(solve, activeGoal))
                    {
                        // A legal progress action alone does not prove that durability will
                        // last to completion. Recover only with a complete verified suffix.
                        CraftAction? fallback = null;
                        string? fallbackComment = null;
                        var qualityGoalMet = activeGoal.RequiredQuality == 0
                                             || step.Quality >= activeGoal.RequiredQuality;
                        if (qualityGoalMet
                            && solve.Status is SolverStatus.Partial or SolverStatus.TimedOut)
                        {
                            var recovery = ReliableFinishSolver.TrySolve(
                                CraftContext.CreateDefault(craft), solveStep, liveOptions, cancellationToken);
                            if (recovery is not null)
                            {
                                _logger?.Warning($"[Live] Solver {solve.Status} at step {step.Index} "
                                    + $"(reason: {solve.Reason ?? "none"}, observed durability={step.Durability} "
                                    + $"progress={step.Progress}/{craft.CraftProgress} quality={step.Quality} "
                                    + $"cp={step.RemainingCP}); using verified finish action {recovery.RecommendedAction}.");
                                fallback = recovery.RecommendedAction;
                                fallbackComment = $"VerifiedFinish ({solve.Status})";
                            }
                        }

                        // The HQ goal can no longer be met (or proven) from the observed state.
                        // The synthesis already consumed the materials, so instead of abandoning
                        // it, finish for completion only along a verified route (NQ result).
                        if (fallback is null && nqFinishReason is null && CanFinishAsNq(liveGoal, solve.Status))
                        {
                            // Dropping the HQ goal is irreversible. If the game published a newer
                            // state while we were solving (status counters often land a frame after
                            // progress/quality), re-solve from it before giving up on HQ.
                            var latest = actionExecutor.GetCurrentState();
                            if (staleDowngradeRefreshes < MaxStaleDowngradeRefreshes
                                && CanReplanAfterRejectedSnapshotRefresh(snapshot, latest, expectedSessionId))
                            {
                                staleDowngradeRefreshes++;
                                _logger?.Warning($"[Live] HQ route not proven at step {step.Index} ({solve.Status}), but the "
                                    + $"observed state refreshed while solving (revision {snapshot.Revision} -> {latest.Revision}); "
                                    + "re-solving from the fresh snapshot before dropping the HQ goal.");
                                snapshot = latest;
                                continue;
                            }

                            var nqAction = await SolveNqFinishAsync(craft, solveStep, liveOptions, cancellationToken)
                                .ConfigureAwait(false);
                            if (nqAction is { } finishAction)
                            {
                                nqFinishReason = $"第 {step.Index} 步起无法保证 HQ（品质 {step.Quality}/{liveGoal.RequiredQuality}，{SolverFailureText.Describe(solve.Status, solve.Reason)}），已按 NQ 做完以保住材料。";
                                _logger?.Warning($"[Live] {nqFinishReason} First finish action: {finishAction}.");
                                fallback = finishAction;
                                fallbackComment = $"NqFinish ({solve.Status})";
                            }
                        }

                        if (fallback is { } greedyAction)
                        {
                            action = greedyAction;
                            comment = fallbackComment ?? $"VerifiedFinish ({solve.Status})";
                        }
                        else
                        {
                            _logger?.Warning($"[Live] Solver failed at step {step.Index}: {solve.Status}: "
                                + $"{solve.Reason ?? "no recommended action"}; observed durability={step.Durability} "
                                + $"progress={step.Progress}/{craft.CraftProgress} quality={step.Quality} "
                                + $"cp={step.RemainingCP} condition={step.Condition} "
                                + $"wasteNot={step.WasteNotSteps} manipulation={step.ManipulationSteps} "
                                + $"innerQuiet={step.InnerQuietStacks} veneration={step.VenerationSteps} "
                                + $"innovation={step.InnovationSteps} greatStrides={step.GreatStridesSteps} "
                                + $"finalAppraisal={step.FinalAppraisalSteps} muscleMemory={step.MuscleMemorySteps}");
                            _logger?.Information($"[Live] Failed solve detail: algorithm={solve.Trace.Algorithm} elapsed={solve.Trace.ElapsedMilliseconds:0}ms craft={craft} step={step}");
                            await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                            return Failure(
                                CraftResult.Cancelled,
                                step,
                                actionLog,
                                $"第 {step.Index} 步求解失败：{SolverFailureText.Describe(solve.Status, solve.Reason)}");
                        }
                    }
                    else
                    {
                        action = solve.RecommendedAction;
                        comment = $"{solve.Trace.Algorithm}: {solve.Reason ?? "solved"}";
                        _logger?.Information($"[Live] Solver selected {action}: {comment}");
                    }
                }
                else
                {
                    var recommendation = _solver!.Solve(craft, step);
                    if (!recommendation.IsValid)
                    {
                        await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                        return Failure(
                            CraftResult.Cancelled,
                            step,
                            actionLog,
                            $"Solver exhausted: {recommendation.Comment}");
                    }

                    action = recommendation.Action;
                    comment = recommendation.Comment;
                }

                var usable = new CraftSimulator(CraftContext.CreateDefault(craft)).CanUseAction(step, action);
                if (!usable)
                {
                    await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                    return Failure(
                        CraftResult.Cancelled,
                        step,
                        actionLog,
                        $"求解器给出了当前不能用的技能 {action}");
                }

                // Fail closed when the observed state itself cannot complete progress under
                // any legal action sequence. From such a state a progress action is doomed
                // (caught by the terminal guard below) and a no-step buff (Veneration / Final
                // Appraisal) can never complete the craft — it only stalls the observation
                // loop waiting for a revision that never advances. The finish search is
                // condition-aware: a current Good/Excellent condition unlocks Intensive
                // Synthesis, so a genuinely finishable state is never rejected. Scoped to
                // quality goals: a CompleteOnly order keeps its greedy-push policy.
                var finishDiagnostic = (nqFinishReason is null ? liveGoal : NqFinishGoal).RequiredQuality > 0
                    ? ValidateFinishStillPossible(craft, step)
                    : null;
                if (finishDiagnostic != null)
                {
                    await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                    return Failure(
                        CraftResult.Unsolvable,
                        step,
                        actionLog,
                        finishDiagnostic);
                }

                // Fail closed before sending an action that would terminally fail the craft
                // (durability exhausted with progress incomplete): executing it would burn the
                // last durability and surface a misleading FailedDurability, and an infeasible
                // order goal must produce an explicit diagnostic instead of a doomed send.
                var terminalDiagnostic = ValidateActionDoesNotEndCraft(craft, step, action);
                if (terminalDiagnostic != null)
                {
                    await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                    return Failure(
                        CraftResult.Unsolvable,
                        step,
                        actionLog,
                        terminalDiagnostic);
                }

                var mappingFingerprint = actionExecutor.ActionMappingFingerprint;
                if (string.IsNullOrWhiteSpace(mappingFingerprint))
                {
                    await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                    return Failure(
                        CraftResult.Cancelled,
                        step,
                        actionLog,
                        "制作技能对照表未就绪");
                }

                // Exactly one send. Retrying an unacknowledged action can execute it twice.
                var requestStep = snapshot.Step!;
                var actionRequest = new CraftActionRequest(
                    action,
                    craft.RecipeId,
                    craft.ClassJobId,
                    snapshot.SessionId,
                    snapshot.Revision,
                    requestStep.Index,
                    requestStep.Condition,
                    requestStep.RemainingCP,
                    requestStep.PreviousAction,
                    craft.StatLevel,
                    CraftActionStateFingerprint.Compute(requestStep),
                    mappingFingerprint);
                var attempt = await actionExecutor.ExecuteActionAsync(
                    actionRequest,
                    cancellationToken);
                if (attempt.Disposition == CraftActionDisposition.ReplanAfterTempAction
                    && tempActionReplans < MaxTempActionReplans)
                {
                    // The executor spent a known step (cosmic temporary action) instead of the
                    // requested one: nothing unknown happened, so re-plan from the settled state.
                    var settled = await WaitForReplanSnapshotAsync(actionExecutor, snapshot, cancellationToken)
                        .ConfigureAwait(false);
                    if (settled is { } fresh)
                    {
                        tempActionReplans++;
                        _logger?.Information(
                            $"[Live] {attempt.Reason ?? "Temporary action used"} Step {requestStep.Index} -> "
                            + $"{fresh.Step?.Index}; replanning instead of sending {action}.");
                        snapshot = fresh;
                        if (fresh.Step != null)
                            step = fresh.Step;
                        continue;
                    }
                }

                if (attempt.Disposition != CraftActionDisposition.Sent)
                {
                    if (attempt.Disposition == CraftActionDisposition.Rejected
                        && rejectedSnapshotRefreshes < MaxRejectedSnapshotRefreshes)
                    {
                        var refreshed = actionExecutor.GetCurrentState();
                        if (CanReplanAfterRejectedSnapshotRefresh(
                                snapshot,
                                refreshed,
                                expectedSessionId))
                        {
                            rejectedSnapshotRefreshes++;
                            _logger?.Warning(
                                $"[Live] Action {action} was rejected before send because the observed "
                                + $"state refreshed at step {requestStep.Index} "
                                + $"(revision {snapshot.Revision} -> {refreshed.Revision}); "
                                + "replanning from the fresh snapshot.");
                            snapshot = refreshed;
                            continue;
                        }
                    }

                    await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                    var reason = attempt.Reason ?? "未说明原因";
                    return Failure(
                        CraftResult.Cancelled,
                        step,
                        actionLog,
                        $"技能 {action} {DescribeDisposition(attempt.Disposition)}：{reason}；不会重试");
                }

                rejectedSnapshotRefreshes = 0;
                actionLog.Add(CreateLogEntry(step, action, comment));
                trace.BeginStep(step, action, comment ?? string.Empty);

                snapshot = await WaitForObservedAdvanceAsync(
                    actionExecutor,
                    snapshot,
                    action,
                    cancellationToken);

                validationError = ValidateSnapshot(
                    craft,
                    snapshot,
                    requireActiveStep: true,
                    expectedSessionId);
                validationError ??= ValidateStateAdvance(craft, step, action, snapshot);
                if (validationError != null)
                {
                    await SafeCloseSessionAsync(actionExecutor, cancellationToken);
                    return Failure(CraftResult.Cancelled, step, actionLog, validationError);
                }

                snapshot = await SettleStatusCountersAsync(actionExecutor, craft, step, action, snapshot, cancellationToken)
                    .ConfigureAwait(false);

                lastConfirmedAction = action;
                staleDowngradeRefreshes = 0;
                if (snapshot.Step != null)
                {
                    step = snapshot.Step;
                    trace.CompleteStep(step);
                }
                OperationProgress.Report(
                    $"制作：配方 {craft.RecipeId} 第 {step.Index} 步（已确认 {action}）");
            }

            await SafeCloseSessionAsync(actionExecutor, cancellationToken);
            return Failure(CraftResult.Cancelled, step, actionLog, "已取消");
        }
        catch (EmergencyStopException)
        {
            await SafeCloseSessionAsync(actionExecutor, cancellationToken);
            throw;
        }
        catch (OperationCanceledException)
        {
            await SafeCloseSessionAsync(actionExecutor, cancellationToken);
            return Failure(CraftResult.Cancelled, step, actionLog, "已取消");
        }
        catch (TimeoutException ex)
        {
            await SafeCloseSessionAsync(actionExecutor, cancellationToken);
            return Failure(CraftResult.Cancelled, step, actionLog, ex.Message);
        }
        catch (Exception ex)
        {
            _logger?.Error($"[Live] Unexpected error: {ex.Message}");
            await SafeCloseSessionAsync(actionExecutor, cancellationToken);
            return Failure(CraftResult.Cancelled, step, actionLog, $"意外错误：{ex.Message}");
        }
    }

    /// <summary>
    /// Polls the observer until it reports an available snapshot or the startup deadline
    /// expires. The synthesis UI loads a few frames after the craft condition turns on, so a
    /// single immediate read can catch the transient "addon missing / not ready" state and
    /// fail a craft that actually started fine.
    /// </summary>
    /// <summary>
    /// Last-resort live action when the solver cannot prove a finish path: the cheapest legal
    /// progress action, with a repair when durability is too low for any progress action.
    /// Returns <see cref="CraftAction.None"/> when nothing is legal — the caller then fails
    /// closed instead of sending.
    /// </summary>
    internal static CraftAction GreedyFinishAction(CraftState craft, StepState step)
    {
        if (step.Progress >= craft.CraftProgress || step.Durability <= 0)
            return CraftAction.None;

        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        bool Can(CraftAction action) => simulator.CanUseAction(step, action);

        // The current Good/Excellent condition unlocks Intensive Synthesis (400 potency,
        // 6 CP / 10 durability): the cheapest way to complete a durability-tight craft.
        if (step.Condition is CraftCondition.Good or CraftCondition.Excellent
            && Can(CraftAction.IntensiveSynthesis))
        {
            return CraftAction.IntensiveSynthesis;
        }

        // Repair only when no 5-durability progress action fits (Prudent Synthesis is the
        // cheapest per-durability progress action at 18 CP / 5 durability).
        if (step.Durability < 5 && Can(CraftAction.MastersMend))
            return CraftAction.MastersMend;
        if (Can(CraftAction.PrudentSynthesis))
            return CraftAction.PrudentSynthesis;
        if (step.Durability < 10 && Can(CraftAction.MastersMend))
            return CraftAction.MastersMend;
        if (Can(CraftAction.CarefulSynthesis))
            return CraftAction.CarefulSynthesis;
        if (Can(CraftAction.BasicSynthesis))
            return CraftAction.BasicSynthesis;
        if (Can(CraftAction.Groundwork))
            return CraftAction.Groundwork;
        if (Can(CraftAction.Groundwork2))
            return CraftAction.Groundwork2;
        if (Can(CraftAction.IntensiveSynthesis))
            return CraftAction.IntensiveSynthesis;
        if (Can(CraftAction.MuscleMemory))
            return CraftAction.MuscleMemory;
        return CraftAction.None;
    }

    /// <summary>
    /// Returns a diagnostic when the observed state cannot complete progress under any legal
    /// action sequence. The conservative finish search is condition-aware: a current
    /// Good/Excellent condition makes Intensive Synthesis legal, so a state that can still
    /// finish on the observed condition is never rejected. When the diagnostic is non-null,
    /// any action from this state is either doomed (ends the craft as FailedDurability) or a
    /// no-step buff that can never complete the craft — the live loop fails closed instead of
    /// sending it.
    /// </summary>
    internal static string? ValidateFinishStillPossible(CraftState craft, StepState step)
    {
        if (step.Progress >= craft.CraftProgress || step.Durability <= 0)
            return null;

        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        // This diagnostic runs once per observed live action. It must never monopolize the
        // framework while proving a finish path; an unproven budget result is deliberately
        // treated as "no diagnostic" and the main solver remains authoritative.
        var finish = new ProgressFeasibilitySolver(simulator, FinishDiagnosticBudget)
            .FindShortestReliableFinish(step);
        if (finish.Feasible)
            return null;
        if (!finish.Proven)
            return null;

        return $"从当前状态（耐久 {step.Durability}，制作力 {step.RemainingCP}，进展 {step.Progress}/{craft.CraftProgress}）已经没有稳妥的收尾方法，继续只会失败，已停止。";
    }

    /// <summary>
    /// Returns a diagnostic when the recommended action would terminally fail the craft
    /// (durability exhausted with progress incomplete): sending it can never satisfy an order
    /// quality goal. Returns null when the action is safe to send or the craft is already
    /// terminal (the caller owns those states).
    /// </summary>
    /// <summary>Completion-only goal used after an HQ goal became unreachable mid-craft.</summary>
    private static readonly SolverGoal NqFinishGoal = new(SolverGoalKind.CompleteOnly);

    /// <summary>
    /// Only an HQ goal falls back to an NQ finish, and only when the solver positively could not
    /// meet it (proven infeasible, out of budget, or only a partial route). Unsupported or unknown
    /// states and cancellation stay fail-closed. Collectable thresholds also keep failing closed:
    /// a below-threshold collectable looks the same in the inventory and could later be counted
    /// toward the order.
    /// </summary>
    internal static bool CanFinishAsNq(SolverGoal goal, SolverStatus status)
        => goal.Kind == SolverGoalKind.MaximizeHqQuality
           && status is SolverStatus.Infeasible or SolverStatus.TimedOut or SolverStatus.Partial;

    /// <summary>First action of a verified completion-only route from the observed state, if any.</summary>
    private async Task<CraftAction?> SolveNqFinishAsync(
        CraftState craft,
        StepState step,
        SolverOptions liveOptions,
        CancellationToken cancellationToken)
    {
        var options = liveOptions with { Goal = NqFinishGoal };
        var context = CraftContext.CreateDefault(craft);
        var solve = await SolveWithHardTimeoutAsync(
                _router!.SolveAsync(context, step, options, cancellationToken),
                LiveSolveHardTimeout,
                cancellationToken)
            .ConfigureAwait(false);
        if (LiveSolverDecision.CanExecute(solve, NqFinishGoal))
            return solve.RecommendedAction;

        var recovery = ReliableFinishSolver.TrySolve(context, step, options, cancellationToken);
        return recovery is { RecommendedAction: not CraftAction.None } ? recovery.RecommendedAction : null;
    }

    internal static string? ValidateActionDoesNotEndCraft(CraftState craft, StepState step, CraftAction action)
    {
        if (step.Progress >= craft.CraftProgress || step.Durability <= 0)
            return null;

        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        if (!simulator.CanUseAction(step, action))
            return null; // the caller's usability check owns this case

        var transition = simulator.SimulateDeterministic(step, action).State;
        if (simulator.GetResult(transition) != CraftResult.FailedDurability)
            return null;

        return $"下一步 {action} 会把耐久用完（进展 {transition.Progress}/{craft.CraftProgress}，品质 {transition.Quality}，要求 {SolverGoal.FromCraft(craft).RequiredQuality}），从这里达不到订单要求，已停止。";
    }

    private static async Task<CraftSnapshot> WaitForSessionReadyAsync(
        ICraftActionExecutor actionExecutor,
        CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + SessionReadyTimeout;
        CraftSnapshot snapshot;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            snapshot = actionExecutor.GetCurrentState();
            if (snapshot.IsAvailable)
                return snapshot;
            await Task.Delay(100, cancellationToken);
        }
        while (MonotonicClock.UtcNow < deadline);

        return snapshot;
    }

    private static async Task<CraftSnapshot> WaitForObservedAdvanceAsync(
        ICraftActionExecutor actionExecutor,
        CraftSnapshot beforeAction,
        CraftAction expectedAction,
        CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + ActionObservationTimeout;
        var current = beforeAction;
        while (MonotonicClock.UtcNow < deadline)
        {
            var remaining = deadline - MonotonicClock.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;
            CraftSnapshot next;
            try
            {
                next = await actionExecutor.WaitForStateChangeAsync(
                    current.Revision, remaining, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // A frame can arrive between the wait expiring and the timeout being observed.
                // Only a newer snapshot that passes the usual checks can acknowledge the action.
                next = actionExecutor.GetCurrentState();
                if (next.Revision <= current.Revision)
                    throw;
            }

            if (!next.IsAvailable)
                return next;
            if (next.Revision <= current.Revision)
            {
                // Some observer backends can wake on a UI pulse before the semantic craft
                // snapshot has advanced. The action has already been sent exactly once, so a
                // duplicate snapshot is neither an acknowledgement failure nor permission to
                // resend; keep polling until the real state change or the existing deadline.
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                continue;
            }

            current = next;
            // Never absorb a session replacement while waiting out an animation.
            // Return it to the normal identity validator immediately.
            if (next.SessionId != beforeAction.SessionId || next.RecipeId != beforeAction.RecipeId
                || next.ClassJobId != beforeAction.ClassJobId || next.Bounds != beforeAction.Bounds
                || next.IsComplete || next.IsFailed || next.IsAborted)
                return next;
            if (HasActionObservationChanged(beforeAction.Step, next.Step, expectedAction)
                && !next.IsActionExecuting && !next.IsOccupied && next.CanExecuteAction
                && next.HasCompleteActionResourceState)
                return next;
        }

        throw new TimeoutException("等待制作进入下一步超时");
    }

    /// <summary>
    /// The game can publish progress/quality/durability a frame before the status counters (Inner
    /// Quiet, Innovation, ...). When the observed counters disagree with the deterministic prediction
    /// for the action just confirmed, wait briefly for a newer revision so the solver never plans from
    /// a half-updated state. Returns the latest usable snapshot; never fails the craft.
    /// </summary>
    private static async Task<CraftSnapshot> SettleStatusCountersAsync(
        ICraftActionExecutor actionExecutor,
        CraftState craft,
        StepState before,
        CraftAction action,
        CraftSnapshot observed,
        CancellationToken cancellationToken)
    {
        if (observed.Step is not { } after || observed.IsComplete || observed.IsFailed || observed.IsAborted)
            return observed;
        if (!new CraftSimulator(CraftContext.CreateDefault(craft)).TryApplyDeterministic(before, action, out var predicted)
            || StatusCountersMatch(predicted, after))
            return observed;

        var deadline = MonotonicClock.UtcNow + StatusSettleTimeout;
        var current = observed;
        while (MonotonicClock.UtcNow < deadline)
        {
            var remaining = deadline - MonotonicClock.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;
            CraftSnapshot next;
            try
            {
                next = await actionExecutor.WaitForStateChangeAsync(current.Revision, remaining, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The action was already acknowledged. A stable buff count may differ
                // from the simulation and generate no additional revision.
                return current;
            }
            if (!next.IsAvailable || next.Revision <= current.Revision)
            {
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (next.SessionId != observed.SessionId || next.RecipeId != observed.RecipeId
                || next.IsComplete || next.IsFailed || next.IsAborted
                || next.Step is not { } refreshed || refreshed.Index != after.Index
                || next.IsActionExecuting || !next.CanExecuteAction)
                return current;

            current = next;
            if (StatusCountersMatch(predicted, refreshed))
                return current;
        }

        return current;
    }

    private static bool StatusCountersMatch(StepState predicted, StepState observed)
        => predicted.InnerQuietStacks == observed.InnerQuietStacks
           && predicted.SteadyHandSteps == observed.SteadyHandSteps
           && (predicted.MaterialMiracleMs > 0) == (observed.MaterialMiracleMs > 0)
           && predicted.InnovationSteps == observed.InnovationSteps
           && predicted.VenerationSteps == observed.VenerationSteps
           && predicted.WasteNotSteps == observed.WasteNotSteps
           && predicted.ManipulationSteps == observed.ManipulationSteps
           && predicted.GreatStridesSteps == observed.GreatStridesSteps;

    private static bool HasStepAdvanced(StepState? before, StepState? after)
    {
        if (before == null || after == null)
            return false;

        return !Equals(before, after);
    }

    /// <summary>
    /// After an executor-side temporary action: waits up to 3 s for a snapshot of the same
    /// session that is ready for the next action, at the same or a later step. Null otherwise.
    /// </summary>
    private static async Task<CraftSnapshot?> WaitForReplanSnapshotAsync(
        ICraftActionExecutor executor,
        CraftSnapshot stale,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        while (true)
        {
            var fresh = executor.GetCurrentState();
            if (fresh.IsAvailable
                && fresh.SessionId == stale.SessionId
                && fresh.RecipeId == stale.RecipeId
                && fresh.ClassJobId == stale.ClassJobId
                && fresh.Revision > stale.Revision
                && fresh.IsCrafting
                && !fresh.IsPreparingToCraft
                && !fresh.IsComplete
                && !fresh.IsFailed
                && !fresh.IsAborted
                && !fresh.IsActionExecuting
                && fresh.CanExecuteAction
                && fresh.Step is { } freshStep
                && stale.Step is { } staleStep
                && freshStep.Index >= staleStep.Index
                && freshStep.Progress == staleStep.Progress)
            {
                return fresh;
            }

            if (DateTime.UtcNow >= deadline)
                return null;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool CanReplanAfterRejectedSnapshotRefresh(
        CraftSnapshot stale,
        CraftSnapshot refreshed,
        long expectedSessionId)
    {
        if (!refreshed.IsAvailable
            || refreshed.Revision <= stale.Revision
            || refreshed.SessionId != expectedSessionId
            || refreshed.SessionId != stale.SessionId
            || refreshed.RecipeId != stale.RecipeId
            || refreshed.ClassJobId != stale.ClassJobId
            || refreshed.Bounds != stale.Bounds
            || !refreshed.IsCrafting
            || refreshed.IsPreparingToCraft
            || refreshed.IsComplete
            || refreshed.IsFailed
            || refreshed.IsAborted
            || refreshed.IsActionExecuting
            || refreshed.IsOccupied
            || !refreshed.CanExecuteAction
            || stale.Step is not { } staleStep
            || refreshed.Step is not { } refreshedStep)
        {
            return false;
        }

        // A changed step or previous action means something may have executed outside this
        // request. Only late observer corrections within the same untouched game step are safe
        // to feed back through the solver after a send was explicitly rejected.
        return refreshedStep.Index == staleStep.Index
            && refreshedStep.PreviousAction == staleStep.PreviousAction;
    }

    private static bool HasActionObservationChanged(
        StepState? before,
        StepState? after,
        CraftAction expectedAction)
    {
        if (before == null || after == null)
            return false;

        if (after.Index != before.Index || after.PreviousAction != before.PreviousAction)
            return true;

        return IsNoStepAction(expectedAction)
            // Native observations have no previous-action history. The real, action-specific
            // effect acknowledges a no-step action; ValidateStateAdvance still enforces CP
            // costs and any authoritative previous-action history supplied by the adapter.
            && HasExpectedNoStepEffect(before, after, expectedAction);
    }

    private static string? ValidateSnapshot(
        CraftState craft,
        CraftSnapshot snapshot,
        bool requireActiveStep,
        long? expectedSessionId = null)
    {
        if (!snapshot.IsAvailable)
            return snapshot.ErrorMessage ?? "读不到制作状态";
        if (snapshot.RecipeId != craft.RecipeId)
            return $"游戏里的配方 {snapshot.RecipeId?.ToString() ?? "未知"} 和要做的 {craft.RecipeId} 不一致";
        var terminalStateCount = (snapshot.IsComplete ? 1 : 0)
            + (snapshot.IsFailed ? 1 : 0)
            + (snapshot.IsAborted ? 1 : 0);
        if (terminalStateCount > 1)
            return "制作结束状态互相矛盾";
        if (terminalStateCount > 0 && snapshot.Step == null)
            return "制作已结束但缺少最后一步的数据";
        if (snapshot.SessionId <= 0)
            return "制作会话标识缺失";
        if (expectedSessionId.HasValue && snapshot.SessionId != expectedSessionId.Value)
            return "制作中途会话发生了变化";
        if (terminalStateCount == 0 && snapshot.IsPreparingToCraft)
            return "制作还在准备中";
        if (terminalStateCount == 0 && snapshot.IsOccupied)
            return "角色正忙，不能制作";
        if (snapshot.ClassJobId != craft.ClassJobId)
        {
            return $"游戏里的职业 {snapshot.ClassJobId?.ToString() ?? "未知"} 和配方职业 {craft.ClassJobId} 不一致";
        }
        if (snapshot.Bounds == null)
            return "缺少配方数值（进展/品质/耐久上限）";
        if (snapshot.Bounds.MaxDurability != craft.CraftDurability
            || snapshot.Bounds.MaxProgress != craft.CraftProgress
            || snapshot.Bounds.MaxQuality != craft.CraftQualityMax
            || snapshot.Bounds.MaxCP != craft.StatCP)
        {
            return $"游戏里的配方数值和所选配方、当前属性对不上（实测/预计 耐久 {snapshot.Bounds.MaxDurability}/{craft.CraftDurability}，"
                + $"进展 {snapshot.Bounds.MaxProgress}/{craft.CraftProgress}，品质 {snapshot.Bounds.MaxQuality}/{craft.CraftQualityMax}，CP {snapshot.Bounds.MaxCP}/{craft.StatCP}）";
        }
        if (terminalStateCount == 0 && !snapshot.HasCompleteActionResourceState)
            return "读不到限次技能的剩余次数";
        if (requireActiveStep && !snapshot.HasUsableStep && terminalStateCount == 0)
            return "当前没有进行中的制作步骤";
        if (snapshot.Step is { } step)
        {
            if (step.Index < 1)
                return $"制作步数异常（{step.Index}）";
            if (step.Index > MaxSteps + 1)
                return $"制作步数 {step.Index} 超过安全上限";
            if (!Enum.IsDefined(step.Condition))
                return $"未知的制作状态（球色）值 {(int)step.Condition}";
            if (!Enum.IsDefined(step.PreviousAction))
                return $"未知的上一个技能值 {(int)step.PreviousAction}";
            if (step.Durability < 0 || step.Durability > craft.CraftDurability)
                return $"耐久 {step.Durability} 超出范围 0..{craft.CraftDurability}";
            if (step.Progress < 0 || step.Progress > craft.CraftProgress)
                return $"进展 {step.Progress} 超出范围 0..{craft.CraftProgress}";
            if (step.Quality < 0 || step.Quality > craft.CraftQualityMax)
                return $"品质 {step.Quality} 超出范围 0..{craft.CraftQualityMax}";
            if (step.RemainingCP < 0 || step.RemainingCP > craft.StatCP)
                return $"制作力 {step.RemainingCP} 超出范围 0..{craft.StatCP}";
            if (step.InnerQuietStacks is < 0 or > 10)
                return $"内静层数 {step.InnerQuietStacks} 异常";
            if (step.WasteNotSteps is < 0 or > 10
                || step.ManipulationSteps is < 0 or > 10
                || step.VenerationSteps is < 0 or > 6
                || step.InnovationSteps is < 0 or > 6
                || step.GreatStridesSteps is < 0 or > 5
                || step.FinalAppraisalSteps is < 0 or > 7
                || step.MuscleMemorySteps is < 0 or > 7
                || step.ExpedienceSteps is < 0 or > 1
                || step.CarefulObservationLeft is < 0 or > 3)
            {
                return "制作增益剩余步数异常";
            }
            if (snapshot.HasUsableStep && !snapshot.IsComplete && !snapshot.IsFailed
                && step.Durability == 0)
                return "制作进行中但耐久已为 0";
            if (snapshot.HasUsableStep && terminalStateCount == 0
                && step.Progress >= craft.CraftProgress)
            {
                return "制作进行中但进展已满";
            }
            if (snapshot.IsComplete && step.Progress < craft.CraftProgress)
                return "制作显示完成但进展没满";
        }
        return null;
    }

    private static string? ValidateStateAdvance(
        CraftState craft,
        StepState previousStep,
        CraftAction expectedAction,
        CraftSnapshot snapshot)
    {
        if (!snapshot.IsAvailable)
            return snapshot.ErrorMessage ?? "制作状态读不到了";
        if (!snapshot.IsComplete && !snapshot.IsFailed && !snapshot.IsAborted
            && !snapshot.HasUsableStep)
            return "制作结束了，但没读到结果";
        if (snapshot.Step is not { } observedStep)
            return "技能发出后没读到新的制作步骤";

        // A terminal observation ends the craft. The game does not advance the step counter on
        // the final action (the window closes right after), so the step-advance contract below
        // does not apply; terminal consistency (full progress on success) is enforced by
        // ValidateSnapshot and the terminal classification.
        if (snapshot.IsComplete || snapshot.IsFailed || snapshot.IsAborted)
            return null;

        if (observedStep.Index < previousStep.Index)
            return $"制作步数倒退了（{previousStep.Index} -> {observedStep.Index}）";

        // The current client exposes no authoritative previous-action field. When the adapter
        // has one, the strict match below is required; otherwise acknowledgement relies on the
        // exact step advance, resource deltas and the action's minimum CP cost.
        if (snapshot.HasObservedPreviousAction)
        {
            if (observedStep.PreviousAction != expectedAction)
            {
                return $"游戏记录的上一个技能 {observedStep.PreviousAction} 和发出的 {expectedAction} 不一致";
            }
        }
        else
        {
            var minimumCpCost = new CraftSimulator(CraftContext.CreateDefault(craft))
                .GetCpCost(previousStep, expectedAction);
            if (observedStep.RemainingCP > previousStep.RemainingCP
                && expectedAction != CraftAction.TricksOfTheTrade)
            {
                return $"{expectedAction} 之后制作力反而增加了（{previousStep.RemainingCP} -> {observedStep.RemainingCP}）";
            }
            if (minimumCpCost > 0
                && observedStep.RemainingCP > previousStep.RemainingCP - minimumCpCost)
            {
                return $"{expectedAction} 之后制作力减少得比消耗少（{previousStep.RemainingCP} -> {observedStep.RemainingCP}，消耗 {minimumCpCost}）";
            }
        }

        if (observedStep.Progress < previousStep.Progress)
            return $"进展倒退了（{previousStep.Progress} -> {observedStep.Progress}）";
        if (observedStep.Quality < previousStep.Quality)
            return $"品质倒退了（{previousStep.Quality} -> {observedStep.Quality}）";
        if (expectedAction == CraftAction.TricksOfTheTrade)
        {
            var maximumExpectedCp = Math.Min(craft.StatCP, previousStep.RemainingCP + 20);
            if (observedStep.RemainingCP > maximumExpectedCp)
            {
                return $"制作力增加超过了秘诀能回复的量（{previousStep.RemainingCP} -> {observedStep.RemainingCP}）";
            }
        }
        else if (observedStep.RemainingCP > previousStep.RemainingCP)
        {
            return $"{expectedAction} 之后制作力反而增加了（{previousStep.RemainingCP} -> {observedStep.RemainingCP}）";
        }

        if (IsNoStepAction(expectedAction))
        {
            if (observedStep.Index != previousStep.Index)
            {
                return $"{expectedAction} 不该推进步数，但步数变了（{previousStep.Index} -> {observedStep.Index}）";
            }
            if (!HasExpectedNoStepEffect(previousStep, observedStep, expectedAction))
                return $"{expectedAction} 用了但没看到应有的效果";
        }
        else if (observedStep.Index != previousStep.Index + 1)
        {
            return $"{expectedAction} 之后步数没有正好前进一步（{previousStep.Index} -> {observedStep.Index}）";
        }

        if (!HasStepAdvanced(previousStep, observedStep))
            return "制作状态变了，但步数没前进";
        return null;
    }

    private static bool HasExpectedNoStepEffect(
        StepState before,
        StepState after,
        CraftAction action) => action switch
        {
            CraftAction.MaterialMiracle => before.MaterialMiracleMs == 0 && after.MaterialMiracleMs > 0,
            CraftAction.CarefulObservation => before.CarefulObservationLeft > 0
                && after.CarefulObservationLeft == before.CarefulObservationLeft - 1,
            CraftAction.FinalAppraisal => after.FinalAppraisalSteps > 0
                && after.FinalAppraisalSteps != before.FinalAppraisalSteps,
            CraftAction.RemoveFinalAppraisal => before.FinalAppraisalSteps > 0
                && after.FinalAppraisalSteps == 0,
            CraftAction.HeartAndSoul => before.HeartAndSoulAvailable
                && !after.HeartAndSoulAvailable
                && after.HasHeartAndSoul,
            CraftAction.QuickInnovation => before.QuickInnovationAvailable
                && !after.QuickInnovationAvailable
                && before.InnovationSteps == 0 && after.InnovationSteps > 0,
            _ => false,
        };

    private static bool IsNoStepAction(CraftAction action)
        => CraftRuleset.Current.TryGet(action, out var definition)
            && (definition.Flags & CraftActionFlags.ConsumesStep) == 0;

    private static CraftResult ClassifyObservedResult(CraftState craft, StepState step, bool failed)
    {
        if (failed || step.Progress < craft.CraftProgress)
            return step.Durability <= 0 ? CraftResult.FailedDurability : CraftResult.Cancelled;
        if (craft.RequiredQuality > 0 && step.Quality < craft.RequiredQuality)
            return CraftResult.FailedMinQuality;
        if (craft.RequireHq && step.Quality < craft.CraftQualityMax)
            return CraftResult.FailedMinQuality;
        if (step.Quality >= craft.CraftQualityMax)
            return CraftResult.SucceededMaxQuality;
        if (craft.RequiredQuality > 0)
            return CraftResult.SucceededMetQualityReq;
        return step.Quality > 0
            ? CraftResult.SucceededSomeQuality
            : CraftResult.SucceededNoQualityReq;
    }

    private static CraftActionLogEntry CreateLogEntry(
        StepState step,
        CraftAction action,
        string? comment) => new()
        {
            Step = step.Index,
            Action = action,
            Comment = comment ?? string.Empty,
            Durability = step.Durability,
            Progress = step.Progress,
            Quality = step.Quality,
            RemainingCP = step.RemainingCP,
            Condition = step.Condition,
        };

    private static CraftExecutionResult Complete(
        CraftResult result,
        StepState step,
        List<CraftActionLogEntry> actionLog) => new()
        {
            Success = IsSuccessful(result),
            Result = result,
            FinalStep = step,
            ActionLog = actionLog,
            ErrorMessage = IsSuccessful(result) ? null : result.ToString(),
        };

    private static CraftExecutionResult Failure(
        CraftResult result,
        StepState step,
        List<CraftActionLogEntry> actionLog,
        string error) => new()
        {
            Success = false,
            Result = result,
            FinalStep = step,
            ActionLog = actionLog,
            ErrorMessage = error,
        };

    private static bool IsSuccessful(CraftResult result) => result is
        CraftResult.SucceededMaxQuality
        or CraftResult.SucceededSomeQuality
        or CraftResult.SucceededNoQualityReq
        or CraftResult.SucceededMetQualityReq;

    /// <summary>
    /// The observed step as the solvers model it. The client does not expose the specialist flag
    /// (crafts are solved as non-specialist), but the synthesis still shows the specialist-only
    /// resources; the exact search refuses that mix (2026-11-23, cosmic recipe 38005 rejected at
    /// step 1 with a route that exists). Leaving those resources unused is always safe.
    /// </summary>
    public static StepState ForSolver(CraftState craft, StepState step)
        => craft.Specialist || (step.CarefulObservationLeft == 0 && !step.HeartAndSoulAvailable && !step.QuickInnovationAvailable)
            ? step
            : step with { CarefulObservationLeft = 0, HeartAndSoulAvailable = false, QuickInnovationAvailable = false };

    private static async Task SafeCloseSessionAsync(
        ICraftActionExecutor actionExecutor,
        CancellationToken operationToken = default)
    {
        // Closing never sends a crafting action, so a bounded, cancellable close is always safe.
        // A stop requested before or during the close shortens the remaining budget.
        using var budget = new CancellationTokenSource(operationToken.IsCancellationRequested
            ? CancelledSessionCloseBudget
            : SessionCloseBudget);
        using var shorten = operationToken.CanBeCanceled && !operationToken.IsCancellationRequested
            ? operationToken.Register(() =>
            {
                try
                {
                    budget.CancelAfter(CancelledSessionCloseBudget);
                }
                catch (ObjectDisposedException)
                {
                }
            })
            : default;
        try
        {
            await actionExecutor.CloseCraftSessionAsync(budget.Token)
                .WaitAsync(budget.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            // Closing is best-effort after the live executor has already stopped sending actions.
        }
    }

    /// <summary>
    /// Awaits a router solve with a hard ceiling. The router honours cancellation and its own
    /// time budget; this only protects the craft loop and the stop button from a search that
    /// does not. The abandoned search keeps running on the pool and its result is discarded.
    /// </summary>
    private static async Task<SolverResult> SolveWithHardTimeoutAsync(
        Task<SolverResult> solve,
        TimeSpan hardTimeout,
        CancellationToken cancellationToken)
    {
        try
        {
            return await solve.WaitAsync(hardTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                $"求解超过 {hardTimeout.TotalSeconds:0} 秒没有结果，这一步没有发技能。");
        }
    }

    private static string DescribeDisposition(CraftActionDisposition disposition) => disposition switch
    {
        CraftActionDisposition.Rejected => "被拒绝",
        CraftActionDisposition.Indeterminate => "结果无法确认",
        _ => "未发出",
    };
}

public static class LiveSolverDecision
{
    /// <summary>
    /// Every order needs a complete route or a solved condition policy. A legal partial prefix
    /// can spend the remaining resources without ever finishing, even for an NQ order.
    /// </summary>
    public static bool CanExecute(SolverResult result, SolverGoal goal)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(goal);
        if (result.RecommendedAction == CraftAction.None)
            return false;
        if (result.Status == SolverStatus.Solved)
            return true;
        // SirenCraft's live policy step is a single advisor action for the observed state,
        // already checked against Ruri's simulator. The loop re-solves after every action,
        // so it is not an unverified partial prefix that could drain resources forever.
        return SirenCraftCraftSolver.IsLiveKernelStep(result);
    }
}

public sealed class CraftExecutionResult
{
    public bool Success { get; init; }
    public CraftResult Result { get; init; }
    public StepState FinalStep { get; init; } = new();
    public List<CraftActionLogEntry> ActionLog { get; init; } = [];
    public string? ErrorMessage { get; init; }
    /// <summary>Wall time of the live synthesis, measured by ExecuteLiveAsync for every exit path.</summary>
    public double DurationSeconds { get; set; }
}

public sealed record CraftActionLogEntry
{
    public int Step { get; init; }
    public CraftAction Action { get; init; }
    public string Comment { get; init; } = string.Empty;
    public int Durability { get; init; }
    public int Progress { get; init; }
    public int Quality { get; init; }
    public int RemainingCP { get; init; }
    public CraftCondition Condition { get; init; }
}
