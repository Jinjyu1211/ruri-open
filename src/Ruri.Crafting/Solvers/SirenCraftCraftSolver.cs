using System;
using System.IO;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using SC = SirenCraft.Core;
using SCS = SirenCraft.Solver;

namespace Ruri.Crafting.Solvers;

/// <summary>
/// SirenCraft (MIT) as a dynamic crafting kernel. Translates Ruri's versioned craft context
/// and observed step into SirenCraft's value-net expectimax advisor, then validates the
/// recommendation against Ruri's own simulator before returning it. If the embedded network
/// or a translation is unavailable, the result is Unsupported so the router falls back.
/// </summary>
public sealed class SirenCraftCraftSolver : IDynamicCraftSolver
{
    public const string AlgorithmName = "SirenCraft";

    private static readonly Lazy<SCS.Planner?> Kernel = new(() =>
    {
        var stream = typeof(SCS.ValueNet).Assembly.GetManifestResourceStream("SirenCraft.Solver.Data.expert.net");
        if (stream is null)
            return null;
        using (stream)
            return new SCS.Planner(SCS.ValueNet.Load(stream, "SirenCraft.Solver.Data.expert.net"))
            {
                TimePrice = SCS.Planner.UsualTimePrice,
            };
    });

    private static readonly ConcurrentDictionary<AdvisorKey, SCS.Advisor> Advisors = new();

    /// <summary>Active SirenCraft 0.1.5 user tuning; null fields follow upstream defaults.</summary>
    public static SCS.Tuning Tuning { get; private set; } = new();

    /// <summary>Applies user tuning shared by every SolverRouter instance and drops stale advisors.</summary>
    public static void SetTuning(SCS.Tuning? tuning)
    {
        Tuning = tuning ?? new SCS.Tuning();
        ClearAdvisorCache();
    }

    /// <summary>Number of cached per-character/per-recipe advisors (cleared by the UI).</summary>
    public static int AdvisorCacheCount => Advisors.Count;

    /// <summary>Drops all cached advisors so the next solve rebuilds them from live stats.</summary>
    public static void ClearAdvisorCache() => Advisors.Clear();

    public string Name => AlgorithmName;

    /// <summary>Live per-step request: short budget, action-count-first ordering, live recovery.</summary>
    public static bool IsLiveStepRequest(SolverOptions options)
        => options.PreferCompletionMargin && options.EnableLiveRecovery;

    /// <summary>One advisor action for one observed state, verified executable by Ruri's simulator.</summary>
    public static bool IsLiveKernelStep(SolverResult result)
        => result.Status == SolverStatus.Partial
           && result.Trace.Algorithm == AlgorithmName
           && result.RecommendedAction != CraftAction.None
           && result.PrimaryPlan.Count == 1
           && result.PrimaryPlan[0] == result.RecommendedAction;

    public bool CanSolve(CraftContext context)
        => context is not null
           && Kernel.Value is not null
           && StateValidator.ValidateContext(context) is null
           && context.Ruleset.CanModel(context.Craft.IsExpert);

    public SolverResult Solve(CraftContext context, StepState state, SolverOptions options)
        => Solve(context, state, options, CancellationToken.None);

    public SolverResult Solve(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Cancelled(context);

        var summary = Summary(context);
        if (!CanSolve(context))
            return SolverResult.Unsupported("SirenCraft kernel unavailable or ruleset not modeled", summary, AlgorithmName);
        if (StateValidator.ValidateStep(context.Craft, state) is { } stepError)
            return SolverResult.Unsupported(stepError, summary, AlgorithmName);

        var clock = Stopwatch.StartNew();
        try
        {
            var planner = Kernel.Value!;
            var spec = BuildSpec(context, options);
            if (IsLiveStepRequest(options))
                spec = spec.With(miracles: state.MaterialMiracleLeft, steadyHands: state.SteadyHandLeft);
            var advisor = GetAdvisor(planner, context.Craft, spec, options);
            var scState = ToCraftState(state);
            var live = IsLiveStepRequest(options);
            var advice = advisor.Advise(scState, options: live ? 3 : 1);
            cancellationToken.ThrowIfCancellationRequested();
            var first = ToRuriAction(advice.Action);
            if (first == CraftAction.None)
                return SolverResult.Unsupported($"SirenCraft action {advice.Action} has no Ruri equivalent", summary, AlgorithmName);

            var simulator = new CraftSimulator(context);
            if (!simulator.CanUseAction(state, first))
                return SolverResult.Unsupported($"SirenCraft action {first} is illegal in Ruri's simulator", summary, AlgorithmName);

            if (live)
            {
                // Live policy step: the advisor re-evaluates the exact observed state on every
                // action. No deterministic continuation is fabricated; the executor calls the
                // router again with the next observed state, which is the real-time adjustment.
                var feasibility = new ProgressFeasibilitySolver(simulator, TimeSpan.FromMilliseconds(100), cancellationToken);
                var ordinaryBest = UsesOrdinaryBest(context.Craft, options);
                bool Viable(StepState next) => next.Progress >= context.Craft.CraftProgress
                    ? next.Quality >= spec.MinimumQuality
                    : feasibility.CanPossiblyFinish(next);
                bool CanRecommend(CraftAction action)
                {
                    if (action == CraftAction.Observe && state.PreviousAction == CraftAction.Observe
                        && state.Condition == CraftCondition.Normal && !context.IsExpert && !ordinaryBest)
                        return false;
                    if (action == CraftAction.None || !simulator.CanUseAction(state, action))
                        return false;
                    if (simulator.TryApplyDeterministic(state, action, out var next))
                        return Viable(next);
                    if (!options.AllowStochastic)
                        return false;
                    var branches = simulator.EnumerateOutcomes(state, action);
                    // Standard HQ advice may use Rapid Synthesis / Hasty Touch. Only
                    // spend the durability if a miss still has a deterministic finish.
                    if (ordinaryBest && branches.Any(branch => branch.Probability > 0
                        && branch.Status == TransitionStatus.Failed
                        && !feasibility.FindShortestReliableFinish(branch.State with { Condition = CraftCondition.Normal }).Feasible))
                        return false;
                    return branches.Count > 0 && branches.All(branch => branch.Probability <= 0
                        || branch.Status is (TransitionStatus.Applied or TransitionStatus.Failed) && Viable(branch.State));
                }
                var choices = advice.Options
                    .Select(option => new LiveActionEstimate(ToRuriAction(option.Action), option.Chance, option.Seconds))
                    .Where(option => CanRecommend(option.Action))
                    .ToArray();
                if (choices.Length == 0)
                    return SolverResult.Unsupported("No viable advisor action", summary, AlgorithmName);
                var selected = choices[0];
                first = selected.Action;
                var outcomes = simulator.EnumerateOutcomes(state, first);
                var after = outcomes[0].State;
                return new SolverResult
                {
                    Status = SolverStatus.Partial,
                    RecommendedAction = first,
                    PrimaryPlan = [first],
                    LiveGoalQuality = advice.GoalQuality,
                    LiveChoices = choices,
                    Metrics = new SolverMetrics
                    {
                        CompletionProbability = selected.Chance,
                        ThresholdProbability = selected.Chance,
                        HqProbability = advice.GoalQuality == spec.MaxQuality ? selected.Chance : 0d,
                        ExpectedQuality = outcomes.Sum(o => o.Probability * o.State.Quality),
                        MinQuality = outcomes.Min(o => o.State.Quality),
                        MaxQuality = outcomes.Max(o => o.State.Quality),
                        ExpectedSteps = 1,
                        ExpectedRemainingCp = after.RemainingCP,
                        ExpectedRemainingDurability = after.Durability,
                    },
                    Trace = summary.CreateTrace(AlgorithmName) with
                    {
                        AlgorithmVersion = "sirencraft-expert.net/live",
                        ElapsedMilliseconds = clock.Elapsed.TotalMilliseconds,
                    },
                    Validation = summary.CreateValidation() with
                    {
                        Note = "SirenCraft live policy step: advisor re-solves the observed state each action; action verified with Ruri's simulator.",
                    },
                    Reason = $"实时策略：球色 {state.Condition} → {first}，把握 {selected.Chance:0.0%}，"
                             + $"目标品质 {advice.GoalQuality}，每步按实机状态重算",
                };
            }

            var goal = NormalizeGoal(options.Goal, context.Craft);
            var plan = new List<CraftAction>();
            if (ExpandDeterministicPlan(context, simulator, spec, advisor, goal, advice.Action, state, plan, out var finalState) is { } expandError)
                return SolverResult.Unsupported($"SirenCraft continuation: {expandError}", summary, AlgorithmName);

            var elapsed = clock.Elapsed.TotalMilliseconds;
            return new SolverResult
            {
                Status = SolverStatus.Solved,
                RecommendedAction = first,
                PrimaryPlan = plan,
                Metrics = new SolverMetrics
                {
                    CompletionProbability = advice.Chance,
                    ThresholdProbability = advice.Chance,
                    HqProbability = goal.Kind == SolverGoalKind.MaximizeHqQuality ? advice.Chance : 0d,
                    ExpectedQuality = finalState.Quality,
                    MinQuality = finalState.Quality,
                    MaxQuality = finalState.Quality,
                    ExpectedSteps = plan.Count,
                    ExpectedRemainingCp = finalState.RemainingCP,
                    ExpectedRemainingDurability = finalState.Durability,
                },
                Trace = summary.CreateTrace(AlgorithmName) with
                {
                    AlgorithmVersion = "sirencraft-expert.net",
                    ElapsedMilliseconds = elapsed,
                },
                Validation = summary.CreateValidation() with
                {
                    Note = "SirenCraft value-net expectimax; action and plan verified with Ruri's offline simulator.",
                },
                Reason = $"SirenCraft goal={advice.GoalQuality} chance={advice.Chance:0.000} seconds={advice.Seconds:0.0}",
            };
        }
        catch (OperationCanceledException)
        {
            return Cancelled(context);
        }
        catch (Exception ex)
        {
            return SolverResult.Unsupported($"SirenCraft solve failed: {ex.GetType().Name}", summary, AlgorithmName)
                with { Reason = ex.Message };
        }
    }

    public Task<SolverResult> SolveAsync(
        CraftContext context,
        StepState state,
        SolverOptions options,
        CancellationToken cancellationToken)
        => Task.Run(() => Solve(context, state, options, cancellationToken), cancellationToken);

    /// <summary>
    /// Follows the advisor on the deterministic (Normal condition, all-success) path and
    /// replays every action through Ruri's simulator, so a reported Solved plan satisfies the
    /// same physical-completion and goal contract as every other Ruri solver. Returns a
    /// diagnostic string when the continuation cannot be verified, or null on success.
    /// </summary>
    private static string? ExpandDeterministicPlan(
        CraftContext context,
        CraftSimulator simulator,
        SC.CraftSpec spec,
        SCS.Advisor advisor,
        SolverGoal goal,
        SC.CraftAction first,
        StepState start,
        List<CraftAction> plan,
        out StepState finalState)
    {
        finalState = start;
        var scState = ToCraftState(start);
        for (var index = 0; index < 80; index++)
        {
            var action = index == 0 ? first : advisor.Decide(scState);
            var ruriAction = ToRuriAction(action);
            if (ruriAction == CraftAction.None)
                return $"step {finalState.Index}: unmappable action {action}";
            var scError = SC.Simulator.Check(spec, scState, action);
            if (scError != SC.ActionError.None)
                return $"step {finalState.Index}: {action} rejected by SirenCraft ({scError})";
            if (!simulator.CanUseAction(finalState, ruriAction))
                return $"step {finalState.Index}: {ruriAction} rejected by Ruri";

            // Waiting for a Good condition cannot be verified on a deterministic Normal path.
            if (action == SC.CraftAction.Observe && index > 0 && plan[^1] == CraftAction.Observe)
                return $"step {finalState.Index}: waiting for Good condition";

            plan.Add(ruriAction);
            finalState = simulator.SimulateDeterministic(finalState, ruriAction).State;
            scState = SC.Simulator.Apply(spec, scState, action, success: true, SC.Condition.Normal);
            if (SC.Simulator.IsFinished(spec, scState) || simulator.GetResult(finalState) != CraftResult.InProgress)
                break;
        }

        if (plan.Count >= 80)
            return "continuation exceeded 80 actions";

        // Independent replay through a fresh Ruri simulator, matching the router's own
        // verification contract: never report a plan that Ruri cannot execute to the goal.
        var verifier = new CraftSimulator(context);
        var replay = start;
        foreach (var action in plan)
        {
            if (!verifier.CanUseAction(replay, action))
                return $"replay: {action} unusable at step {replay.Index}";
            replay = verifier.SimulateDeterministic(replay, action).State;
        }
        if (verifier.GetResult(replay) is not (
                CraftResult.SucceededMaxQuality or CraftResult.SucceededSomeQuality
                or CraftResult.SucceededNoQualityReq or CraftResult.SucceededMetQualityReq))
            return $"replay ends {verifier.GetResult(replay)} (progress {replay.Progress}/{context.Craft.CraftProgress}, durability {replay.Durability})";
        if (!HeuristicScorer.GoalSatisfied(replay, goal))
            return $"replay quality {replay.Quality} misses {goal.RequiredQuality}";
        finalState = replay;
        return null;
    }

    private static SolverGoal NormalizeGoal(SolverGoal goal, CraftState craft)
        => goal.Kind == SolverGoalKind.MaximizeHqQuality
           && (goal.QualityThreshold is null || goal.QualityThreshold.Value == int.MaxValue)
            ? goal with { QualityThreshold = craft.CraftQualityMax }
            : goal;

    private static bool UsesOrdinaryBest(CraftState craft, SolverOptions options)
        => !craft.IsExpert && craft.CanHq && !craft.IsCollectable && craft.RequiredQuality == 0
            && (options.Goal.Kind == SolverGoalKind.MaximizeExpectedQuality
                || options.Goal.Kind == SolverGoalKind.CompleteOnly && craft.LiveQualityTarget == craft.CraftQualityMax);

    private SCS.Advisor GetAdvisor(SCS.Planner planner, CraftState craft, SC.CraftSpec spec, SolverOptions options)
    {
        var live = IsLiveStepRequest(options);
        var missionTarget = Math.Min(craft.LiveQualityTarget, spec.MaxQuality);
        var adaptive = live && (options.Goal.Kind == SolverGoalKind.MaximizeExpectedQuality
            || missionTarget > spec.MinimumQuality);
        var top = options.Goal.Kind switch
        {
            SolverGoalKind.MaximizeExpectedQuality when adaptive => spec.MaxQuality,
            _ when adaptive => missionTarget,
            SolverGoalKind.CompleteOnly => 0,
            _ => Math.Min(spec.MaxQuality, options.Goal.RequiredQuality == int.MaxValue
                ? spec.MaxQuality
                : options.Goal.RequiredQuality),
        };
        // A regular HQ item uses SirenCraft's Aim.Best utility (HQ curve plus
        // completion value). Keep the separate ladder for mission score floors.
        var hqBest = adaptive && UsesOrdinaryBest(craft, options);
        var tuning = Tuning;
        var key = new AdvisorKey(
            craft.RecipeId, craft.StatCraftsmanship, craft.StatControl, craft.StatCP, craft.StatLevel,
            craft.Specialist, craft.UnlockedManipulation, craft.HasEnhancedGoodCondition, craft.ConditionFlags,
            craft.IsExpert, craft.CraftProgress, craft.CraftQualityMax, craft.CraftDurability, craft.RequiredQuality,
            top, spec.MinimumQuality, adaptive, spec.BaseProgress, spec.BaseQuality, hqBest, craft.CraftLevel,
            spec.MaterialMiracleCharges, spec.SteadyHandCharges,
            tuning.Pace, tuning.SafeBelow, tuning.TimedPace, tuning.Depth);
        return Advisors.GetOrAdd(key, _ => new SCS.Advisor(planner, BuildRecipe(craft, spec), spec, top,
            depth: (int)SCS.Knob.Depth.Of(tuning), topOnly: !hqBest, tuning: tuning,
            qualityFloor: adaptive && !hqBest ? spec.MinimumQuality : null));
    }

    private static SC.CraftSpec BuildSpec(CraftContext context, SolverOptions options)
    {
        var craft = context.Craft;
        var odds = new double[11];
        var row = context.Ruleset.ConditionTransitions.EnumerateNextConditions(CraftCondition.Normal);
        if (row is null || Math.Abs(row.Sum(entry => entry.Probability) - 1d) > 1e-6)
            throw new NotSupportedException("Condition transition row is not usable by SirenCraft");
        foreach (var (condition, probability) in row)
            odds[(int)condition] = probability;

        if (IsLiveStepRequest(options) && !craft.IsExpert && (UsesOrdinaryBest(craft, options) || craft.LiveQualityTarget > 0)
            && craft.CraftLevel >= 90 && odds[(int)SC.Condition.Good] > 0)
        {
            // Match SolveService.Prepare for high-level ordinary recipes.
            var good = SCS.SolveService.UsualGoodChance;
            odds[(int)SC.Condition.Excellent] *= good / odds[(int)SC.Condition.Good];
            odds[(int)SC.Condition.Good] = good;
            odds[(int)SC.Condition.Normal] = 1 - good - odds[(int)SC.Condition.Excellent];
        }

        var required = options.Goal.Kind == SolverGoalKind.MaximizeExpectedQuality
            ? craft.RequiredQuality : options.Goal.RequiredQuality;
        var baseProgress = SC.CraftFactory.BaseValue(
            craft.StatCraftsmanship, 2, Math.Max(1, craft.CraftProgressDivider),
            craft.CraftProgressModifier > 0 ? craft.CraftProgressModifier : 100,
            craft.StatLevel <= craft.CraftLevel);
        var baseQuality = SC.CraftFactory.BaseValue(
            craft.StatControl, 35, Math.Max(1, craft.CraftQualityDivider),
            craft.CraftQualityModifier > 0 ? craft.CraftQualityModifier : 100,
            craft.StatLevel <= craft.CraftLevel);

        return new SC.CraftSpec
        {
            MaxProgress = craft.CraftProgress,
            MaxQuality = craft.CraftQualityMax,
            MaxDurability = craft.CraftDurability,
            MaxCP = craft.StatCP,
            BaseProgress = baseProgress,
            BaseQuality = baseQuality,
            Level = craft.StatLevel,
            MinimumQuality = Math.Min(craft.CraftQualityMax, required == int.MaxValue ? craft.CraftQualityMax : Math.Max(0, required)),
            Tiers = (0, 0, 0),
            InitialQuality = 0,
            Expert = craft.IsExpert,
            Specialist = craft.Specialist,
            ManipulationUnlocked = craft.UnlockedManipulation,
            TrainedEyeAllowed = !craft.IsExpert && craft.StatLevel >= craft.CraftLevel + 10,
            GoodMultiplier = craft.HasEnhancedGoodCondition ? 1.75f : 1.5f,
            ConditionOdds = odds,
            GoodReturnsToNormal = !craft.IsExpert,
            Rules = SC.RuleOptions.Default,
        };
    }

    private static SC.Recipe BuildRecipe(CraftState craft, SC.CraftSpec spec) => new()
    {
        Id = (int)craft.RecipeId,
        Name = "",
        Item = (int)craft.ItemId,
        Job = 0,
        RecipeLevel = craft.CraftLevel,
        MaxAdjustLevel = 0,
        DifficultyFactor = 100,
        QualityFactor = 100,
        DurabilityFactor = 100,
        MaterialFactor = 0,
        RequiredQuality = spec.MinimumQuality,
        RequiredCraftsmanship = 0,
        RequiredControl = 0,
        CanHq = craft.CanHq,
        ExpertFlag = craft.IsExpert,
        SpecialistOnly = false,
        Collectable = craft.IsCollectable,
        TiersArePercent = false,
        Tiers = (0, 0, 0),
        Mission = 0,
        MissionAction = spec.SteadyHandCharges > 0 ? 46843 : spec.MaterialMiracleCharges > 0 ? 41269 : 0,
        MissionCharges = Math.Max(spec.SteadyHandCharges, spec.MaterialMiracleCharges),
        MissionSeconds = 0,
        RequiredItem = 0,
        RequiredStatus = 0,
        TierWorth = (0, 0),
        Ingredients = [],
        Patch = 0,
    };

    private static SC.CraftState ToCraftState(StepState state) => new()
    {
        Progress = state.Progress,
        Quality = state.Quality,
        Durability = (short)state.Durability,
        CP = (short)state.RemainingCP,
        Step = (short)state.Index,
        Condition = (SC.Condition)(int)state.Condition,
        Combo = state.PreviousAction switch
        {
            CraftAction.BasicTouch => SC.Combo.BasicTouch,
            CraftAction.StandardTouch => SC.Combo.StandardTouch,
            CraftAction.Observe => SC.Combo.Observe,
            _ => SC.Combo.None,
        },
        InnerQuiet = (byte)Math.Min(byte.MaxValue, state.InnerQuietStacks),
        WasteNot = (byte)Math.Min(byte.MaxValue, state.WasteNotSteps),
        Manipulation = (byte)Math.Min(byte.MaxValue, state.ManipulationSteps),
        GreatStrides = (byte)Math.Min(byte.MaxValue, state.GreatStridesSteps),
        Innovation = (byte)Math.Min(byte.MaxValue, state.InnovationSteps),
        Veneration = (byte)Math.Min(byte.MaxValue, state.VenerationSteps),
        MuscleMemory = (byte)Math.Min(byte.MaxValue, state.MuscleMemorySteps),
        FinalAppraisal = (byte)Math.Min(byte.MaxValue, state.FinalAppraisalSteps),
        SteadyHand = (byte)state.SteadyHandSteps,
        Expedience = (byte)Math.Min(byte.MaxValue, state.ExpedienceSteps),
        TrainedPerfectionReady = state.TrainedPerfectionAvailable,
        TrainedPerfectionActive = state.HasTrainedPerfection,
        HeartAndSoulReady = state.HeartAndSoulAvailable,
        HeartAndSoulActive = state.HasHeartAndSoul,
        QuickInnovationLeft = (byte)(state.QuickInnovationAvailable ? 1 : 0),
        CarefulObservationLeft = (byte)Math.Min(byte.MaxValue, state.CarefulObservationLeft),
        MaterialMiracleLeft = (byte)state.MaterialMiracleLeft,
        SteadyHandLeft = (byte)state.SteadyHandLeft,
        MaterialMiracleMs = state.MaterialMiracleMs,
    };

    private static CraftAction ToRuriAction(SC.CraftAction action) => action switch
    {
        SC.CraftAction.None => CraftAction.None,
        SC.CraftAction.BasicSynthesis => CraftAction.BasicSynthesis,
        SC.CraftAction.CarefulSynthesis => CraftAction.CarefulSynthesis,
        SC.CraftAction.RapidSynthesis => CraftAction.RapidSynthesis,
        SC.CraftAction.Groundwork => CraftAction.Groundwork,
        SC.CraftAction.IntensiveSynthesis => CraftAction.IntensiveSynthesis,
        SC.CraftAction.PrudentSynthesis => CraftAction.PrudentSynthesis,
        SC.CraftAction.MuscleMemory => CraftAction.MuscleMemory,
        SC.CraftAction.BasicTouch => CraftAction.BasicTouch,
        SC.CraftAction.StandardTouch => CraftAction.StandardTouch,
        SC.CraftAction.AdvancedTouch => CraftAction.AdvancedTouch,
        SC.CraftAction.HastyTouch => CraftAction.HastyTouch,
        SC.CraftAction.DaringTouch => CraftAction.DaringTouch,
        SC.CraftAction.PreparatoryTouch => CraftAction.PreparatoryTouch,
        SC.CraftAction.PreciseTouch => CraftAction.PreciseTouch,
        SC.CraftAction.PrudentTouch => CraftAction.PrudentTouch,
        SC.CraftAction.TrainedFinesse => CraftAction.TrainedFinesse,
        SC.CraftAction.RefinedTouch => CraftAction.RefinedTouch,
        SC.CraftAction.Reflect => CraftAction.Reflect,
        SC.CraftAction.ByregotsBlessing => CraftAction.ByregotsBlessing,
        SC.CraftAction.TrainedEye => CraftAction.TrainedEye,
        SC.CraftAction.DelicateSynthesis => CraftAction.DelicateSynthesis,
        SC.CraftAction.Veneration => CraftAction.Veneration,
        SC.CraftAction.Innovation => CraftAction.Innovation,
        SC.CraftAction.GreatStrides => CraftAction.GreatStrides,
        SC.CraftAction.WasteNot => CraftAction.WasteNot,
        SC.CraftAction.WasteNot2 => CraftAction.WasteNot2,
        SC.CraftAction.Manipulation => CraftAction.Manipulation,
        SC.CraftAction.MastersMend => CraftAction.MastersMend,
        SC.CraftAction.ImmaculateMend => CraftAction.ImmaculateMend,
        SC.CraftAction.TricksOfTheTrade => CraftAction.TricksOfTheTrade,
        SC.CraftAction.Observe => CraftAction.Observe,
        SC.CraftAction.FinalAppraisal => CraftAction.FinalAppraisal,
        SC.CraftAction.TrainedPerfection => CraftAction.TrainedPerfection,
        SC.CraftAction.CarefulObservation => CraftAction.CarefulObservation,
        SC.CraftAction.HeartAndSoul => CraftAction.HeartAndSoul,
        SC.CraftAction.SteadyHand => CraftAction.SteadyHand,
        SC.CraftAction.MaterialMiracle => CraftAction.MaterialMiracle,
        SC.CraftAction.QuickInnovation => CraftAction.QuickInnovation,
        _ => CraftAction.None,
    };

    /// <summary>
    /// Condition-blind fixed macro built by SirenCraft's own MacroSolver (upstream 0.1.4).
    /// The value network is the only action-generating kernel here; Ruri's simulator still
    /// verifies every emitted command in SolverRouter.SolveMacroAsync. Null when the budget
    /// runs out or no usable plan exists, so the caller stays fail-closed.
    /// </summary>
    public SolverResult? SolveFixedMacro(CraftContext context, StepState state,
        SolverOptions options, CancellationToken cancellationToken)
    {
        if (!CanSolve(context) || StateValidator.ValidateStep(context.Craft, state) is not null)
            return null;
        cancellationToken.ThrowIfCancellationRequested();

        var craft = context.Craft;
        var goal = options.Goal;
        var top = goal.Kind is SolverGoalKind.MaximizeHqQuality or SolverGoalKind.MaximizeExpectedQuality
            ? craft.CraftQualityMax
            : Math.Min(craft.CraftQualityMax, goal.RequiredQuality == int.MaxValue
                ? craft.CraftQualityMax : Math.Max(0, goal.RequiredQuality));
        var lowest = Math.Max(0, craft.RequiredQuality);
        // Cap the number of value-net evaluations, not wall time: under full-suite CPU load a
        // short wall-clock budget would abort the same search that succeeds on an idle machine.
        // 0.1.6 MacroExact explores several million states before its first full pass;
        // a wall-clock budget would abort under CPU load, so cap evaluations instead.
        const long MaxStates = 40_000_000;
        try
        {
            var spec = BuildSpec(context, options)
                .With(miracles: state.MaterialMiracleLeft, steadyHands: state.SteadyHandLeft,
                    timePrice: Tuning.Pace is null ? null : SCS.Knob.Pace.Of(Tuning));
            var macro = new SCS.MacroSolver(Kernel.Value!, spec, ToCraftState(state), guard: true);
            var plan = macro.Solve(top, lowest, width: 96, most: 48,
                progress: p =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (p.Seen > MaxStates) throw new OperationCanceledException();
                });
            if (plan is null || plan.Actions.Length == 0)
                return null;
            var actions = plan.Actions.Select(ToRuriAction).ToArray();
            if (actions.Contains(CraftAction.None))
                return null;

            var summary = Summary(context);
            return new SolverResult
            {
                Status = SolverStatus.Solved,
                PrimaryPlan = actions,
                RecommendedAction = actions[0],
                Trace = summary.CreateTrace(AlgorithmName) with
                {
                    AlgorithmVersion = "sirencraft-expert.net/macro",
                },
                Validation = summary.CreateValidation(),
                Reason = "SirenCraft MacroSolver 生成的固定宏（普通球色、必定成功技能）",
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Maximum command lines in one in-game macro.</summary>
    public const int MacroLineLimit = 15;

    private static readonly Regex MacroCommand = new(
        @"^\s*/(?:ac|action)\s+(?:""([^""]+)""|(\S+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, SC.CraftAction> ActionByName =
        Enum.GetValues<SC.CraftAction>()
            .Where(action => action != SC.CraftAction.None && ToRuriAction(action) != CraftAction.None)
            .GroupBy(action => SC.ActionInfo.Of(action).Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

    /// <summary>Chinese client skill name of a Ruri logical action, when available.</summary>
    public static string ActionChineseName(CraftAction action)
    {
        var sc = ToSirenCraftAction(action);
        return sc == SC.CraftAction.None
            ? (CraftRuleset.Current.TryGet(action, out var definition) ? definition.Name : action.ToString())
            : SC.ActionInfo.Of(sc).Name;
    }

    /// <summary>Standard in-game macro wait (in 0.1s ticks) for one action; 0 if unmapped.</summary>
    public static int MacroWait(CraftAction action)
    {
        var sc = ToSirenCraftAction(action);
        return sc == SC.CraftAction.None ? 0 : SC.ActionInfo.Of(sc).MacroWait;
    }

    /// <summary>Renders one action as an in-game macro command with the standard wait.</summary>
    public static string MacroLine(CraftAction action)
    {
        var sc = ToSirenCraftAction(action);
        return sc == SC.CraftAction.None
            ? string.Empty
            : $"/ac \"{SC.ActionInfo.Of(sc).Name}\" <wait.{SC.ActionInfo.Of(sc).MacroWait}>";
    }

    /// <summary>Renders a full plan as macro text (all lines in one block).</summary>
    public static string ToMacroText(IEnumerable<CraftAction> plan)
        => string.Join(Environment.NewLine, plan.Select(MacroLine).Where(static line => line.Length > 0));

    /// <summary>Splits a plan into in-game macros of at most <see cref="MacroLineLimit"/> lines each.</summary>
    public static IReadOnlyList<string> ToMacroChunks(IEnumerable<CraftAction> plan, int lineLimit = MacroLineLimit)
    {
        var lines = plan.Select(MacroLine).Where(static line => line.Length > 0).ToArray();
        if (lines.Length == 0)
            return Array.Empty<string>();
        var limit = Math.Max(1, lineLimit);
        var chunks = new List<string>();
        for (var start = 0; start < lines.Length; start += limit)
            chunks.Add(string.Join(Environment.NewLine, lines.Skip(start).Take(limit)));
        return chunks;
    }

    /// <summary>Parses in-game macro text back into Ruri logical actions; unknown lines are ignored.</summary>
    public static IReadOnlyList<CraftAction> ParseMacroText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Array.Empty<CraftAction>();
        var actions = new List<CraftAction>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            var match = MacroCommand.Match(line);
            if (!match.Success)
                continue;
            var name = (match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value).Trim();
            if (ActionByName.TryGetValue(name, out var sc))
                actions.Add(ToRuriAction(sc));
        }
        return actions;
    }

    /// <summary>Public view of the Ruri → SirenCraft action mapping (for JSONL exports).</summary>
    public static SC.CraftAction SirenCraftActionOf(CraftAction action) => ToSirenCraftAction(action);

    private static SC.CraftAction ToSirenCraftAction(CraftAction action) => action switch
    {
        CraftAction.BasicSynthesis => SC.CraftAction.BasicSynthesis,
        CraftAction.CarefulSynthesis or CraftAction.CarefulSynthesis2 or CraftAction.CarefulSynthesis3 => SC.CraftAction.CarefulSynthesis,
        CraftAction.RapidSynthesis => SC.CraftAction.RapidSynthesis,
        CraftAction.Groundwork or CraftAction.Groundwork2 => SC.CraftAction.Groundwork,
        CraftAction.IntensiveSynthesis => SC.CraftAction.IntensiveSynthesis,
        CraftAction.PrudentSynthesis => SC.CraftAction.PrudentSynthesis,
        CraftAction.MuscleMemory => SC.CraftAction.MuscleMemory,
        CraftAction.BasicTouch => SC.CraftAction.BasicTouch,
        CraftAction.StandardTouch => SC.CraftAction.StandardTouch,
        CraftAction.AdvancedTouch => SC.CraftAction.AdvancedTouch,
        CraftAction.HastyTouch => SC.CraftAction.HastyTouch,
        CraftAction.DaringTouch => SC.CraftAction.DaringTouch,
        CraftAction.PreparatoryTouch => SC.CraftAction.PreparatoryTouch,
        CraftAction.PreciseTouch => SC.CraftAction.PreciseTouch,
        CraftAction.PrudentTouch => SC.CraftAction.PrudentTouch,
        CraftAction.TrainedFinesse => SC.CraftAction.TrainedFinesse,
        CraftAction.RefinedTouch => SC.CraftAction.RefinedTouch,
        CraftAction.Reflect => SC.CraftAction.Reflect,
        CraftAction.ByregotsBlessing => SC.CraftAction.ByregotsBlessing,
        CraftAction.TrainedEye => SC.CraftAction.TrainedEye,
        CraftAction.DelicateSynthesis => SC.CraftAction.DelicateSynthesis,
        CraftAction.Veneration => SC.CraftAction.Veneration,
        CraftAction.Innovation => SC.CraftAction.Innovation,
        CraftAction.GreatStrides => SC.CraftAction.GreatStrides,
        CraftAction.WasteNot => SC.CraftAction.WasteNot,
        CraftAction.WasteNot2 => SC.CraftAction.WasteNot2,
        CraftAction.Manipulation => SC.CraftAction.Manipulation,
        CraftAction.MastersMend => SC.CraftAction.MastersMend,
        CraftAction.ImmaculateMend => SC.CraftAction.ImmaculateMend,
        CraftAction.TricksOfTheTrade => SC.CraftAction.TricksOfTheTrade,
        CraftAction.Observe => SC.CraftAction.Observe,
        CraftAction.FinalAppraisal => SC.CraftAction.FinalAppraisal,
        CraftAction.TrainedPerfection => SC.CraftAction.TrainedPerfection,
        CraftAction.CarefulObservation => SC.CraftAction.CarefulObservation,
        CraftAction.HeartAndSoul => SC.CraftAction.HeartAndSoul,
        CraftAction.SteadyHand => SC.CraftAction.SteadyHand,
        CraftAction.MaterialMiracle => SC.CraftAction.MaterialMiracle,
        CraftAction.QuickInnovation => SC.CraftAction.QuickInnovation,
        _ => SC.CraftAction.None,
    };

    private static SolverResult Cancelled(CraftContext context)
        => SolverResult.Unsupported("Cancelled", Summary(context), AlgorithmName) with
        {
            Status = SolverStatus.Cancelled,
            Reason = "Cancelled",
        };

    private static CraftContextSummary Summary(CraftContext context)
        => new(
            context.Ruleset.Version.Display,
            context.Ruleset.Version.Fingerprint,
            context.Ruleset.AlgorithmVersion,
            context.Ruleset.PendingValidationFields);

    private sealed record AdvisorKey(
        uint RecipeId, int Craftsmanship, int Control, int Cp, int Level,
        bool Specialist, bool Manipulation, bool EnhancedGood, ushort ConditionFlags,
        bool Expert, int MaxProgress, int MaxQuality, int MaxDurability, int RequiredQuality,
        int Top, int Floor, bool Adaptive, int BaseProgress, int BaseQuality, bool HqBest, int RecipeLevel,
        int Miracles, int Hands,
        float? Pace, float? SafeBelow, float? TimedPace, float? Depth);
}
