using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Safety;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Solvers;
using Ruri.Planning.Execution;
using Ruri.Core.Timing;

namespace Ruri.Planning;

/// <summary>
/// Orchestrates the complete order processing pipeline:
/// Import → Expand → Plan → Execute (dry-run or live) → Report
/// </summary>
public sealed class OrderOrchestrator
{
    private static string DescribeDisposition(Ruri.Core.Execution.PlanStepExecutionDisposition disposition)
        => disposition switch
        {
            Ruri.Core.Execution.PlanStepExecutionDisposition.Rejected => "被拒绝",
            Ruri.Core.Execution.PlanStepExecutionDisposition.Completed => "已完成",
            Ruri.Core.Execution.PlanStepExecutionDisposition.Cancelled => "已取消",
            Ruri.Core.Execution.PlanStepExecutionDisposition.Indeterminate => "结果不确定",
            _ => disposition.ToString(),
        };

    private static readonly TimeSpan InventoryObservationTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Bound for the failure-path return trip that closes an open purchase batch. A same-DC
    /// world visit needs a crystal teleport, the visit dialog, a possible queue and a loading
    /// screen; 30 s used to cancel healthy trips mid-transfer. Five minutes is below the
    /// navigator's own 10-minute travel ceiling, and a user stop still cancels it immediately
    /// because the cleanup token is linked to the operation token.
    /// </summary>
    private static readonly TimeSpan PurchaseBatchCleanupTimeout = TimeSpan.FromMinutes(5);
    private readonly OrderImporter _importer;
    private readonly IOrderExpander _expander;
    private readonly IRecipeProvider _recipeProvider;
    private readonly IInventoryProvider _inventoryProvider;
    private readonly IGameStateProvider _gameStateProvider;
    private readonly SecurityGuard _securityGuard;
    private readonly EmergencyStop _emergencyStop;
    private readonly PlanBuilder _planBuilder;
    private readonly SolverRouter _solverRouter;
    private readonly ILogger? _logger;
    private readonly ICrafterStatsSource? _crafterStats;
    private readonly ICraftingConsumableProjector? _consumableProjector;

    public OrderOrchestrator(
        IOrderExpander expander,
        IRecipeProvider recipeProvider,
        IInventoryProvider inventoryProvider,
        ILogger? logger = null)
        : this(expander, recipeProvider, inventoryProvider, null, null, null, logger)
    {
    }

    public OrderOrchestrator(
        IOrderExpander expander,
        IRecipeProvider recipeProvider,
        IInventoryProvider inventoryProvider,
        IGameStateProvider? gameStateProvider,
        SecurityGuard? securityGuard,
        EmergencyStop? emergencyStop,
        ILogger? logger = null,
        SolverRouter? solverRouter = null,
        AmountMode defaultAmountMode = AmountMode.Absolute,
        ICrafterStatsSource? crafterStats = null,
        ICraftingConsumableProjector? consumableProjector = null)
    {
        _importer = new OrderImporter(defaultAmountMode);
        _expander = expander;
        _recipeProvider = recipeProvider;
        _inventoryProvider = inventoryProvider;
        _gameStateProvider = gameStateProvider!;
        _securityGuard = securityGuard!;
        _emergencyStop = emergencyStop!;
        _planBuilder = new PlanBuilder(recipeProvider);
        _solverRouter = solverRouter ?? new SolverRouter();
        _logger = logger;
        _crafterStats = crafterStats;
        _consumableProjector = consumableProjector;
    }

    /// <summary>The live step of <see cref="ProcessAsync"/>, published for the progress overlay.</summary>
    public ActiveStepTracker StepTracker { get; } = new();

    /// <summary>
    /// Process orders from JSON through the full pipeline (dry-run).
    /// </summary>
    public Task<OrchestrationResult> ProcessDryRunAsync(
        string json,
        CancellationToken cancellationToken = default)
        => ProcessDryRunCoreAsync(json, null, null, cancellationToken);

    /// <summary>
    /// Plan check against the live executors: steps it cannot simulate (purchase, quick
    /// synthesis, gathering, ...) pass when an executor is registered and reports ready.
    /// </summary>
    public Task<OrchestrationResult> ProcessDryRunAsync(
        string json,
        IPlanStepExecutorRegistry? executorRegistry,
        CancellationToken cancellationToken = default)
        => ProcessDryRunCoreAsync(json, null, executorRegistry, cancellationToken);

    /// <summary>
    /// Expands a single order for the UI's recursive material tree without running the
    /// full dry-run pipeline. Pure read-only preview; never used for execution.
    /// </summary>
    public async Task<ExpansionResult> ExpandPreviewAsync(
        Order order,
        InventorySnapshot inventory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(inventory);

        if (!inventory.IsAvailable)
        {
            return new ExpansionResult
            {
                Success = false,
                ErrorMessage = inventory.UnavailableReason ?? "读不到背包",
            };
        }

        var selectionContext = RecipeSelectionContext.Unrestricted;
        return await _expander
            .ExpandAsync(new[] { order }, inventory, selectionContext)
            .ConfigureAwait(false);
    }

    public Task<OrchestrationResult> ProcessDryRunAsync(
        string json,
        DryRunProfile profile,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return ProcessDryRunCoreAsync(json, profile, null, cancellationToken);
    }

    private async Task<OrchestrationResult> ProcessDryRunCoreAsync(
        string json,
        DryRunProfile? requestedProfile,
        IPlanStepExecutorRegistry? executorRegistry,
        CancellationToken cancellationToken)
    {
        var timeline = new List<OrchestrationEvent>();

        // Step 1: Import
        _logger?.Information("[Orchestrator] Step 1: Importing orders...");
        OperationProgress.Report("计划检查：导入订单");
        var importResult = _importer.ImportFromJson(json);
        timeline.Add(new OrchestrationEvent("Import", importResult.Success,
            importResult.Success ? $"导入 {importResult.Orders.Count} 个订单" : importResult.ErrorMessage ?? "导入订单失败"));

        if (!importResult.Success)
            return OrchestrationResult.Failure(
                $"导入订单失败：{importResult.ErrorMessage ?? "没有有效订单"}", timeline);

        // Step 2: Expand
        _logger?.Information("[Orchestrator] Step 2: Expanding orders...");
        OperationProgress.Report("计划检查：展开材料");
        var inventory = _inventoryProvider.GetSnapshot();
        if (!inventory.IsAvailable)
        {
            var error = inventory.UnavailableReason ?? "库存快照不可用";
            timeline.Add(new OrchestrationEvent("Inventory", false, error));
            return OrchestrationResult.Failure(error, timeline);
        }

        foreach (var order in importResult.Orders)
            order.Status = OrderStatus.Expanding;

        var profile = requestedProfile ?? GetCurrentDryRunProfile();
        var selectionContext = RecipeSelectionContext.ForAutomaticJobSwitch(profile?.ClassJobId ?? 0);
        var expansion = await _expander
            .ExpandAsync(importResult.Orders, inventory, selectionContext)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var order in importResult.Orders)
            order.Status = expansion.Success ? OrderStatus.Planning : OrderStatus.Failed;

        timeline.Add(new OrchestrationEvent("Expand", expansion.Success,
            expansion.Success
                ? $"展开为 {expansion.SubOrders.Count} 项"
                : expansion.ErrorMessage ?? "展开材料失败"));

        if (!expansion.Success)
            return OrchestrationResult.Failure(
                $"展开材料失败：{expansion.ErrorMessage}", timeline);

        var allSubOrders = expansion.SubOrders;
        if (allSubOrders.Count == 0)
            return OrchestrationResult.Failure("没有生成任何步骤", timeline);

        // Step 3: Build plan
        _logger?.Information("[Orchestrator] Step 3: Building execution plan...");
        var plan = _planBuilder.BuildPlan(allSubOrders);
        // Only crafts are simulated. Every other step stays Pending ("runs at execution") when
        // its live executor is registered and ready, and is blocked with the reason otherwise.
        var liveOnlySteps = await CheckLiveOnlyStepsAsync(plan, executorRegistry, cancellationToken)
            .ConfigureAwait(false);

        var planReady = plan.Status != PlanStatus.Failed
            && plan.Steps.All(step => step.Status != StepStatus.Deferred);
        plan.Status = planReady ? PlanStatus.Pending : PlanStatus.Failed;
        timeline.Add(new OrchestrationEvent("Plan", planReady,
            $"共 {plan.Steps.Count} 步（可执行 {plan.Steps.Count(s => s.Status != StepStatus.Deferred)}，待处理 {plan.Steps.Count(s => s.Status == StepStatus.Deferred)}）"));

        // Step 4: Execute (dry-run simulation for craft steps)
        _logger?.Information("[Orchestrator] Step 4: Dry-run execution...");
        var craftResults = new List<CraftExecutionResult>();
        var craftableSteps = plan.Steps
            .Where(s => s.Type == StepType.Craft && s.Status == StepStatus.Pending)
            .ToList();

        // Each craft is simulated with the stats of its recipe's job: live stats when the player
        // is on that job, else this character's recorded stats for it, else (as before) the
        // current job's stats. An explicitly requested profile applies to every craft.
        // Keyed by reference: plan steps are records, and two identical steps are still two crafts.
        var stepProfiles = new Dictionary<PlanStep, DryRunProfile?>(ReferenceEqualityComparer.Instance);
        foreach (var step in craftableSteps)
        {
            stepProfiles[step] = ResolveDryRunProfile(
                requestedProfile,
                profile,
                _recipeProvider.GetRecipe(step.RecipeId)?.ClassJobId ?? 0);
        }

        if (craftableSteps.Any(step => stepProfiles[step]?.IsUsable != true))
        {
            var missingJobs = craftableSteps
                .Where(step => stepProfiles[step]?.IsUsable != true)
                .Select(step => _recipeProvider.GetRecipe(step.RecipeId)?.ClassJobId ?? 0)
                .Where(static job => job != 0)
                .Distinct()
                .Select(CrafterJobName)
                .ToArray();
            var error = missingJobs.Length == 0
                ? "计划检查缺少制作属性数据：请提供有效的属性配置，或用制作职业登录后再试"
                : $"计划检查缺少{string.Join("、", missingJobs)}的制作属性：切换到该职业一次，或为它保存一个套装后再试";
            foreach (var step in craftableSteps)
            {
                step.Status = StepStatus.Failed;
                step.FailureReason = error;
            }

            plan.Status = PlanStatus.Failed;
            timeline.Add(new OrchestrationEvent("Profile", false, error));
            return OrchestrationResult.Failure(error, timeline, plan);
        }

        // Unbuffed stats get the food/medicine the craft will run with (the live run eats before
        // each craft), and HQ materials the plan makes or buys count toward starting quality
        // just as they will be in the bag when the craft starts.
        await AddPlannedConsumablesAsync(stepProfiles, cancellationToken).ConfigureAwait(false);
        var plannedHq = PlannedHqOutputs(plan);

        // The craft simulations are independent (each solves its own recipe from its own starting
        // state), so a few run side by side; results are applied in plan order, so the timeline,
        // statuses and craft results are the same as a sequential check.
        using var simulationSlots = new SemaphoreSlim(DryRunConcurrency, DryRunConcurrency);
        var simulations = craftableSteps
            .Select(step => SimulateDryRunStepAsync(
                step, stepProfiles[step]!, profile, inventory, plannedHq, simulationSlots, cancellationToken))
            .ToArray();
        await Task.WhenAll(simulations).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        for (var index = 0; index < craftableSteps.Count; index++)
        {
            var step = craftableSteps[index];
            var simulation = await simulations[index].ConfigureAwait(false);
            if (simulation is null)
            {
                step.Status = StepStatus.Failed;
                step.FailureReason = $"找不到配方 {step.RecipeId}";
                timeline.Add(new OrchestrationEvent("Execute", false, $"找不到配方 {step.RecipeId}"));
                continue;
            }

            var result = simulation.Result;
            craftResults.Add(result);
            step.Status = result.Success
                ? StepStatus.Completed
                : result.ErrorMessage?.Contains("Solver Unsupported", StringComparison.Ordinal) == true
                    ? StepStatus.Unsupported
                    : StepStatus.Failed;
            if (!result.Success)
            {
                step.FailureReason = DryRunFailureText.Describe(
                    result, simulation.Craft, simulation.StartingQuality, stepProfiles[step]!);
                _logger?.Information(
                    $"[DryRun] Item {step.ItemId} failed: {result.ErrorMessage ?? result.Result.ToString()} "
                    + $"(stats {simulation.Craft.StatCraftsmanship}/{simulation.Craft.StatControl}/{simulation.Craft.StatCP}, "
                    + $"starting quality {simulation.StartingQuality})");
            }

            timeline.Add(new OrchestrationEvent("Execute", result.Success,
                $"物品 {step.ItemId}：{(result.Success ? $"模拟成功，共 {result.ActionLog.Count} 步" : step.FailureReason)}"));
        }

        // Step 5: Finalize
        var completedSteps = plan.Steps.Count(s => s.Status == StepStatus.Completed);
        var failedSteps = plan.Steps.Count(s => s.Status is StepStatus.Failed or StepStatus.Unsupported);
        var deferredSteps = plan.Steps.Count(s => s.Status == StepStatus.Deferred);
        var pendingSteps = plan.Steps.Count(s => s.Status is StepStatus.Pending or StepStatus.InProgress);

        var overallSuccess = plan.Steps.All(
            step => step.Status is StepStatus.Completed or StepStatus.Skipped
                || (step.Status == StepStatus.Pending && liveOnlySteps.Contains(step)));
        plan.Status = overallSuccess ? PlanStatus.Completed : PlanStatus.Failed;

        timeline.Add(new OrchestrationEvent("Finalize", overallSuccess,
            $"完成 {completedSteps}，失败 {failedSteps}，待处理 {deferredSteps}，执行时处理 {pendingSteps}"));

        return new OrchestrationResult
        {
            Success = overallSuccess,
            Plan = plan,
            CraftResults = craftResults,
            Timeline = timeline,
        };
    }

    /// <summary>
    /// Plan check for the steps it does not simulate. A step without a registered executor, or
    /// whose executor reports it unavailable, is Deferred with a user-facing reason; the rest
    /// are returned (still Pending) and count as ready. Probes are read-only and run once per
    /// executor.
    /// </summary>
    private async Task<HashSet<PlanStep>> CheckLiveOnlyStepsAsync(
        Plan plan,
        IPlanStepExecutorRegistry? executorRegistry,
        CancellationToken cancellationToken)
    {
        var ready = new HashSet<PlanStep>(ReferenceEqualityComparer.Instance);
        var probed = new Dictionary<(IPlanStepExecutor Executor, MaterialSourceType Source), string?>();
        foreach (var step in plan.Steps.Where(
                     step => step.Type != StepType.Craft && step.Status == StepStatus.Pending))
        {
            var typeName = DescribeStepType(step.Type);
            if (executorRegistry is null || !executorRegistry.TryGetExecutor(step.Type, out var executor))
            {
                step.Status = StepStatus.Deferred;
                step.FailureReason = executorRegistry is null
                    ? $"离线计划检查无法确认{typeName}步骤，请在游戏内重新检查计划。"
                    : $"没有可执行{typeName}步骤的模块，请检查 ruri 的模块设置。";
                continue;
            }

            // A source-aware probe (purchases: market board vs NPC shop) runs once per source.
            var probeKey = (executor, executor is IPlanStepSourceReadinessProbe ? step.Source : MaterialSourceType.Unknown);
            if (!probed.TryGetValue(probeKey, out var reason))
            {
                reason = executor.UnavailableReason;
                if (reason is null && executor is IPlanStepSourceReadinessProbe sourceProbe)
                {
                    OperationProgress.Report($"计划检查：确认{typeName}模块");
                    try
                    {
                        reason = await sourceProbe.CheckReadinessAsync(step.Source, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger?.Warning($"[DryRun] {step.Type} ({step.Source}) readiness probe failed: {ex.Message}");
                        reason = $"{typeName}模块状态查询失败：{ex.Message}";
                    }
                }
                else if (reason is null && executor is IPlanStepReadinessProbe probe)
                {
                    OperationProgress.Report($"计划检查：确认{typeName}模块");
                    try
                    {
                        reason = await probe.CheckReadinessAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger?.Warning($"[DryRun] {step.Type} readiness probe failed: {ex.Message}");
                        reason = $"{typeName}模块状态查询失败：{ex.Message}";
                    }
                }

                probed[probeKey] = reason;
            }

            if (reason is null)
            {
                ready.Add(step);
                continue;
            }

            step.Status = StepStatus.Deferred;
            step.FailureReason = step.Type == StepType.Purchase
                ? $"无法购买（ruri 通过 Omni Toolbox 购买）：{reason}"
                : reason;
        }

        return ready;
    }

    /// <summary>
    /// Plan-check simulations solved at the same time (CPU-bound, independent). The former
    /// sequential check spent up to the full 5 s dry-run budget per craft step one after another.
    /// </summary>
    internal static int DryRunConcurrency { get; } = Math.Clamp(Environment.ProcessorCount / 4, 1, 3);

    private sealed record DryRunSimulation(CraftExecutionResult Result, CraftState Craft, int StartingQuality);

    /// <summary>
    /// Replaces each unbuffed profile with its stats plus the food/medicine the live run would
    /// use (one projection per distinct profile). Without a projector, or when the projection
    /// fails, the unbuffed stats stay: the check may then fail a craft the food would carry,
    /// but it never passes one on stats the player will not have.
    /// </summary>
    private async Task AddPlannedConsumablesAsync(
        Dictionary<PlanStep, DryRunProfile?> stepProfiles,
        CancellationToken cancellationToken)
    {
        if (_consumableProjector is null)
            return;

        var projected = new Dictionary<DryRunProfile, DryRunProfile>();
        foreach (var step in stepProfiles.Keys.ToArray())
        {
            if (stepProfiles[step] is not { IsBaseStats: true } baseProfile)
                continue;

            if (!projected.TryGetValue(baseProfile, out var withConsumables))
            {
                var baseStats = new PlayerCraftingStats(
                    baseProfile.Craftsmanship, baseProfile.Control, baseProfile.CraftingPoints);
                CraftingConsumableProjection projection;
                try
                {
                    projection = await _consumableProjector.ProjectAsync(baseStats, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger?.Warning($"[DryRun] Food/medicine projection failed: {ex.Message}");
                    projection = CraftingConsumableProjection.None;
                }

                var buffed = projection.Apply(baseStats);
                withConsumables = baseProfile with
                {
                    Craftsmanship = buffed.Craftsmanship,
                    Control = buffed.Control,
                    CraftingPoints = buffed.CraftingPoints,
                    IsBaseStats = false,
                    Consumables = projection.Describe(),
                };
                projected[baseProfile] = withConsumables;
                _logger?.Information(
                    $"[DryRun] Job {baseProfile.ClassJobId}: base {baseStats.Craftsmanship}/{baseStats.Control}/{baseStats.CraftingPoints}"
                    + $" with {projection.Describe()} -> {buffed.Craftsmanship}/{buffed.Control}/{buffed.CraftingPoints}.");
            }

            stepProfiles[step] = withConsumables;
        }
    }

    /// <summary>
    /// HQ units each item gains from steps of this plan that are bound to deliver HQ: HQ crafts,
    /// and HQ purchases that may not fall back to NQ. Gathering is not assumed to yield HQ.
    /// </summary>
    internal static Dictionary<uint, int> PlannedHqOutputs(Plan plan)
    {
        var planned = new Dictionary<uint, int>();
        foreach (var step in plan.Steps)
        {
            if (!step.RequireHq || step.Status is StepStatus.Deferred or StepStatus.Failed)
                continue;
            var deliversHq = step.Type switch
            {
                StepType.Craft => true,
                StepType.Purchase => !step.FallbackPolicy.AllowNqMarketPurchase,
                _ => false,
            };
            if (!deliversHq)
                continue;

            var units = step.OutputQuantity > 0 ? step.OutputQuantity : step.Quantity;
            planned[step.ItemId] = planned.GetValueOrDefault(step.ItemId) + Math.Max(0, units);
        }

        return planned;
    }

    /// <summary>Simulates one craft step of the plan check; null when its recipe is missing.</summary>
    private async Task<DryRunSimulation?> SimulateDryRunStepAsync(
        PlanStep step,
        DryRunProfile stepProfile,
        DryRunProfile? currentProfile,
        InventorySnapshot inventory,
        IReadOnlyDictionary<uint, int> plannedHq,
        SemaphoreSlim slots,
        CancellationToken cancellationToken)
    {
        await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            step.Status = StepStatus.InProgress;
            OperationProgress.Report($"计划检查：模拟制作物品 {step.ItemId}");
            var recipe = _recipeProvider.GetRecipe(step.RecipeId);
            if (recipe == null)
                return null;

            if (stepProfile.ClassJobId != currentProfile?.ClassJobId)
            {
                _logger?.Information(
                    $"[DryRun] Recipe {recipe.RecipeId} (job {recipe.ClassJobId}) simulated with "
                    + $"{(stepProfile.ClassJobId == recipe.ClassJobId ? "recorded" : "current-job")} stats "
                    + $"{stepProfile.Craftsmanship}/{stepProfile.Control}/{stepProfile.CraftingPoints}"
                    + (stepProfile.Consumables is { } consumables ? $" ({consumables})" : string.Empty) + ".");
            }

            // Build craft state from recipe (simplified for dry-run)
            var craft = new CraftState
            {
                ItemId = step.ItemId,
                RecipeId = step.RecipeId,
                ClassJobId = recipe.ClassJobId,
                StatCraftsmanship = stepProfile.Craftsmanship,
                StatControl = stepProfile.Control,
                StatCP = stepProfile.CraftingPoints,
                StatLevel = stepProfile.Level,
                UnlockedManipulation = stepProfile.UnlockedManipulation,
                Specialist = stepProfile.Specialist,
                CraftLevel = recipe.CraftLevel,
                CraftDurability = recipe.CraftDurability,
                CraftProgress = recipe.CraftProgress,
                CraftQualityMax = recipe.CraftQualityMax,
                CraftProgressDivider = Math.Max(1, recipe.CraftProgressDivider),
                CraftProgressModifier = recipe.CraftProgressModifier > 0 ? recipe.CraftProgressModifier : 100,
                CraftQualityDivider = Math.Max(1, recipe.CraftQualityDivider),
                CraftQualityModifier = recipe.CraftQualityModifier > 0 ? recipe.CraftQualityModifier : 100,
                CanHq = recipe.CanHq,
                RequireHq = step.RequireHq,
                IsExpert = recipe.IsExpert,
                ConditionFlags = recipe.ConditionFlags,
                IsCollectable = step.Collectable,
                // A collectable plan check must reach at least the lowest turn-in tier; the live
                // executor later aims for the highest tier its preflight can guarantee.
                RequiredQuality = Execution.CollectableTargetPolicy.Tiers(recipe, step.Collectable) is { Count: > 0 } tiers
                    ? Execution.CollectableTargetPolicy.RequiredQuality(recipe, tiers[0])
                    : recipe.RequiredQuality,
            };

            // Expert recipes are solved by the expert policy solver through the router; only an
            // incomplete ruleset, a timeout or a provably infeasible state fails with a
            // structured reason.
            var executor = new CraftingExecutor(_solverRouter, _logger);
            var startingQuality = CraftStartingQualityCalculator.Calculate(
                recipe,
                itemId => inventory.GetItemCount(itemId).Hq + plannedHq.GetValueOrDefault(itemId));
            var result = await executor.ExecuteDryRunAsync(craft, startingQuality, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new DryRunSimulation(result, craft, startingQuality);
        }
        finally
        {
            slots.Release();
        }
    }

    private DryRunProfile? ResolveDryRunProfile(
        DryRunProfile? requestedProfile,
        DryRunProfile? currentProfile,
        uint recipeClassJobId)
    {
        if (requestedProfile is not null)
            return requestedProfile;
        if (currentProfile is { IsUsable: true }
            && (recipeClassJobId == 0 || currentProfile.ClassJobId == recipeClassJobId))
        {
            return currentProfile;
        }

        if (recipeClassJobId != 0 && _crafterStats?.Get(recipeClassJobId) is { IsUsable: true } recorded)
        {
            var recordedProfile = DryRunProfile.FromCrafterStats(recorded);
            if (recorded.IsGearsetEstimate)
            {
                return recordedProfile with
                {
                    Consumables = $"{CrafterJobName(recipeClassJobId)}属性按套装估算；切换到{CrafterJobName(recipeClassJobId)}一次即可用实际属性",
                };
            }

            // Snapshots from before 2026-10-25 may or may not include food/medicine, so they are
            // used as they are; the reason tells the player how to replace them.
            return recorded.IsBaseStats
                ? recordedProfile
                : recordedProfile with
                {
                    Consumables = $"{CrafterJobName(recipeClassJobId)}属性是旧记录，不确定是否含食物/药水；切换到{CrafterJobName(recipeClassJobId)}一次即可刷新",
                };
        }
        return currentProfile is { IsUsable: true } ? currentProfile : null;
    }

    private static string CrafterJobName(uint classJobId) => classJobId switch
    {
        8 => "刻木匠",
        9 => "锻铁匠",
        10 => "铸甲匠",
        11 => "雕金匠",
        12 => "制革匠",
        13 => "裁衣匠",
        14 => "炼金术士",
        15 => "烹调师",
        _ => $"职业 {classJobId} ",
    };

    private DryRunProfile? GetCurrentDryRunProfile()
    {
        if (_gameStateProvider == null)
            return null;

        return DryRunProfile.FromGameStateBase(_gameStateProvider.GetState());
    }

    public async Task<PlanPreparationResult> PreparePlanAsync(
        string json,
        InventorySnapshot? inventory = null,
        CancellationToken cancellationToken = default)
    {
        var importResult = _importer.ImportFromJson(json);
        if (!importResult.Success)
            return PlanPreparationResult.Failed(importResult.ErrorMessage ?? "导入订单失败");

        var snapshot = inventory ?? _inventoryProvider.GetSnapshot();
        if (!snapshot.IsAvailable)
        {
            return PlanPreparationResult.Failed(
                snapshot.UnavailableReason ?? "读不到背包");
        }

        var selectionContext = _gameStateProvider is null
            ? RecipeSelectionContext.Unrestricted
            : RecipeSelectionContext.ForAutomaticJobSwitch(
                _gameStateProvider.GetState().CurrentClassJobId);
        var expansion = await _expander.ExpandAsync(
                importResult.Orders,
                snapshot,
                selectionContext)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!expansion.Success)
            return PlanPreparationResult.Failed(expansion.ErrorMessage ?? "展开材料失败");

        var plan = _planBuilder.BuildPlan(expansion.SubOrders);
        return plan.Status == PlanStatus.Failed
            ? PlanPreparationResult.Failed("计划里有无法执行的步骤。", plan)
            : PlanPreparationResult.Ready(plan);
    }

    /// <summary>
    /// Executes one dependency-ordered plan through the registered native and provider-backed
    /// step executors. Every completed item-producing step is independently inventory-confirmed
    /// before its dependents are released.
    /// </summary>
    public async Task<OrchestrationResult> ProcessAsync(
        string json,
        IPlanStepExecutorRegistry executorRegistry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executorRegistry);
        if (_gameStateProvider == null || _securityGuard == null || _emergencyStop == null)
        {
            throw new InvalidOperationException("执行订单需要游戏服务，当前不可用。");
        }

        var timeline = new List<OrchestrationEvent>();
        _emergencyStop.ThrowIfTriggered();
        OperationProgress.Report("订单：安全检查与计划生成");
        var preflight = _securityGuard.CheckCanCraft();
        // A synthesis left open (stopped run, reload): the craft step takes it over and checks the rest itself
        // (2026-11-29: 辉煌 parts, every rerun was refused as "正在制作").
        if (!preflight.CanProceed && _gameStateProvider.GetState() is { IsInCrafting: true, IsPreparingToCraft: false } inSynthesis)
            preflight = _securityGuard.CheckCanCraft(inSynthesis with { IsInCrafting = false });
        if (!preflight.CanProceed)
        {
            var reason = $"安全检查未通过：{preflight.BlockReason}";
            timeline.Add(new OrchestrationEvent("PreFlight", false, reason));
            return OrchestrationResult.Failure(reason, timeline);
        }
        timeline.Add(new OrchestrationEvent("PreFlight", true, "安全检查通过"));

        var importResult = _importer.ImportFromJson(json);
        timeline.Add(new OrchestrationEvent(
            "Import",
            importResult.Success,
            importResult.Success
                ? $"导入 {importResult.Orders.Count} 个订单"
                : importResult.ErrorMessage ?? "导入订单失败"));
        if (!importResult.Success)
        {
            return OrchestrationResult.Failure(
                importResult.ErrorMessage ?? "导入订单失败",
                timeline);
        }

        var inventory = _inventoryProvider.GetSnapshot();
        if (!inventory.IsAvailable)
        {
            var reason = inventory.UnavailableReason ?? "库存快照不可用";
            timeline.Add(new OrchestrationEvent("Inventory", false, reason));
            return OrchestrationResult.Failure(reason, timeline);
        }

        var selectionContext = RecipeSelectionContext.ForAutomaticJobSwitch(
            _gameStateProvider.GetState().CurrentClassJobId);
        var expansion = await _expander.ExpandAsync(
            importResult.Orders,
            inventory,
            selectionContext).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        timeline.Add(new OrchestrationEvent(
            "Expand",
            expansion.Success,
            expansion.Success
                ? $"展开为 {expansion.SubOrders.Count} 项"
                : expansion.ErrorMessage ?? "展开材料失败"));
        if (!expansion.Success)
        {
            return OrchestrationResult.Failure(
                expansion.ErrorMessage ?? "展开材料失败",
                timeline);
        }

        var plan = _planBuilder.BuildPlan(expansion.SubOrders);
        var missingTypes = plan.Steps
            .Where(step => step.Status == StepStatus.Pending
                && !executorRegistry.TryGetExecutor(step.Type, out _))
            .Select(step => step.Type)
            .Distinct()
            .ToArray();
        if (missingTypes.Length > 0)
        {
            foreach (var step in plan.Steps.Where(step => missingTypes.Contains(step.Type)))
            {
                step.Status = StepStatus.Deferred;
                step.FailureReason = $"没有可执行{DescribeStepType(step.Type)}步骤的模块，请检查 ruri 的模块设置。";
            }
        }

        var planReady = plan.Status != PlanStatus.Failed
            && plan.Steps.All(step => step.Status == StepStatus.Pending);
        timeline.Add(new OrchestrationEvent(
            "Plan",
            planReady,
            planReady
                ? $"{plan.Steps.Count} 个步骤已就绪"
                : missingTypes.Length > 0
                    ? $"缺少执行模块：{string.Join("、", missingTypes)}"
                    : "计划里有无法执行的步骤"));
        if (!planReady)
        {
            plan.Status = PlanStatus.Failed;
            var reason = missingTypes.Length > 0
                ? $"没有能执行这些步骤的模块：{string.Join("、", missingTypes)}。"
                : "计划里有无法执行的步骤。";
            return OrchestrationResult.Failure(reason, timeline, plan);
        }

        // Check the whole plan before purchasing/travelling. A registered executor can
        // still be unusable after initialization; discovering this only at the craft step
        // leaves the player at the market after buying materials for an order that cannot run.
        foreach (var step in plan.Steps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (executorRegistry.TryGetExecutor(step.Type, out var executor)
                && executor.UnavailableReason is { } unavailableReason)
            {
                step.Status = StepStatus.Failed;
                step.FailureReason = unavailableReason;
                plan.Status = PlanStatus.Failed;
                timeline.Add(new OrchestrationEvent("PreFlight", false, unavailableReason));
                return OrchestrationResult.Failure(unavailableReason, timeline, plan);
            }
        }

        plan.Status = PlanStatus.InProgress;
        PlanStepExecutionDisposition? failureDisposition = null;
        IPlanStepBatchExecutor? activeBatch = null;
        var handBacksWithoutGain = 0;
        try
        {
            for (var stepIndex = 0; stepIndex < plan.Steps.Count; stepIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _emergencyStop.ThrowIfTriggered();
                // Null without timed nodes: the plan order (and the same-zone chaining) stays as it is.
                var gathering = await ScheduleTimedGatheringAsync(plan, stepIndex, executorRegistry, timeline, cancellationToken)
                    .ConfigureAwait(false);
                if (gathering is null
                    && await PullForwardNearbyGatherAsync(plan, stepIndex, executorRegistry, cancellationToken)
                        .ConfigureAwait(false) is { } nearby)
                {
                    _logger?.Information(nearby);
                }

                if (gathering is { Choice.Kind: TimedGatherChoiceKind.Wait }
                    && await PullForwardIndependentCraftAsync(plan, stepIndex, executorRegistry, timeline, cancellationToken)
                        .ConfigureAwait(false) is { } crafted)
                {
                    _logger?.Information(crafted);
                }

                var step = plan.Steps[stepIndex];

                if (step.Type == StepType.Purchase
                    && activeBatch is null
                    && executorRegistry.TryGetExecutor(StepType.Purchase, out var purchaseExecutor)
                    && purchaseExecutor is IPlanStepBatchExecutor purchaseBatch)
                {
                    var batchSteps = plan.Steps
                        .Skip(stepIndex)
                        .TakeWhile(candidate => candidate.Type == StepType.Purchase)
                        .ToArray();
                    var begin = await purchaseBatch.BeginBatchAsync(batchSteps, cancellationToken)
                        .ConfigureAwait(false);
                    timeline.Add(new OrchestrationEvent(
                        "PurchaseBatch",
                        begin.Disposition == PlanStepExecutionDisposition.Completed,
                        begin.Detail ?? "开始批量购买"));
                    if (begin.Disposition != PlanStepExecutionDisposition.Completed)
                    {
                        failureDisposition = begin.Disposition;
                        step.Status = StepStatus.Failed;
                        step.FailureReason = $"{DescribeDisposition(begin.Disposition)}：{begin.Detail}";
                        break;
                    }

                    activeBatch = purchaseBatch;
                }

                var before = _inventoryProvider.GetSnapshot();
                if (!before.IsAvailable)
                {
                    step.Status = StepStatus.Failed;
                    step.FailureReason = before.UnavailableReason ?? "读不到背包了";
                    timeline.Add(new OrchestrationEvent("Execute", false, step.FailureReason));
                    break;
                }

                step.Status = StepStatus.InProgress;
                step.MoreGatheringFollows = stepIndex + 1 < plan.Steps.Count
                    && plan.Steps[stepIndex + 1].Type is StepType.Gather or StepType.Fisher;
                // Steps that keep handing back without a single item gained are run to the end
                // instead, so a wrong availability answer can never make the run spin.
                var mayHandBack = step.Type == StepType.Gather
                    && handBacksWithoutGain <= 2 * plan.Steps.Count(static s => s.Type == StepType.Gather) + 4;
                step.GatherSchedule = mayHandBack && gathering?.Step == step ? gathering.Schedule : null;
                step.OtherGatherReadyAt = !mayHandBack ? null
                    : gathering?.Step == step ? gathering.OtherReadyAt
                    : await OtherGatherReadyAtAsync(plan, stepIndex, executorRegistry, cancellationToken).ConfigureAwait(false);
                step.MayDefer = step.OtherGatherReadyAt != null || step.GatherSchedule?.DeferIfWaitAtLeast != null;
                var alreadyGathered = step.AlreadyGathered;
                OperationProgress.Report(
                    $"订单步骤 {stepIndex + 1}/{plan.Steps.Count}：{DescribeStepType(step.Type)} 物品 {step.ItemId} ×{step.Quantity - alreadyGathered}");
                StepTracker.Begin(new ActiveStepInfo(
                    step,
                    stepIndex,
                    plan.Steps.Count,
                    ActiveStepInfo.CountFor(step, before.GetItemCount(step.ItemId)) - alreadyGathered,
                    DateTimeOffset.UtcNow,
                    plan.Steps));
                PlanStepExecutionResult run;
                try
                {
                    run = await executorRegistry.ExecuteAsync(step, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    StepTracker.End(step);
                }
                cancellationToken.ThrowIfCancellationRequested();
                _emergencyStop.ThrowIfTriggered();
                if (run.Deferred && (step.MayDefer || step.GatherSchedule?.YieldAt != null))
                {
                    // Stopped for other work: book what is really in the bag, then either the step is
                    // done after all or the rest of it stays pending and the scheduling at the top of
                    // the loop decides what runs now.
                    var afterRun = _inventoryProvider.GetSnapshot();
                    if (!afterRun.IsAvailable)
                    {
                        step.Status = StepStatus.Failed;
                        step.FailureReason = afterRun.UnavailableReason ?? "读不到背包了";
                        timeline.Add(new OrchestrationEvent("Execute", false, step.FailureReason));
                        break;
                    }

                    var gained = Math.Max(0,
                        ActiveStepInfo.CountFor(step, afterRun.GetItemCount(step.ItemId))
                        - ActiveStepInfo.CountFor(step, before.GetItemCount(step.ItemId)));
                    handBacksWithoutGain = gained > 0 ? 0 : handBacksWithoutGain + 1;
                    if (alreadyGathered + gained < step.Quantity)
                    {
                        step.AlreadyGathered = alreadyGathered + gained;
                        step.Status = StepStatus.Pending;
                        if (step.GatherSchedule?.YieldAt is null)
                        {
                            // Waiting for its own node: behind the other gathering.
                            var last = LastPendingGatherIndex(plan, stepIndex);
                            plan.Steps.RemoveAt(stepIndex);
                            plan.Steps.Insert(last, step);
                        }

                        timeline.Add(new OrchestrationEvent("GatherOrder", true, run.Detail ?? "已延后"));
                        _logger?.Information(
                            $"[GatherOrder] {run.Detail} Gained {gained}, {step.AlreadyGathered}/{step.Quantity} in total.");
                        stepIndex--;
                        continue;
                    }

                    run = PlanStepExecutionResult.Completed(run.Detail);
                }

                handBacksWithoutGain = 0;
                timeline.Add(new OrchestrationEvent(
                    step.Type.ToString(),
                    run.Disposition == PlanStepExecutionDisposition.Completed,
                    run.Detail ?? run.Disposition.ToString()));

                if (run.Disposition != PlanStepExecutionDisposition.Completed)
                {
                    failureDisposition = run.Disposition;
                    step.Status = StepStatus.Failed;
                    step.FailureReason = $"{DescribeDisposition(run.Disposition)}：{run.Detail}";
                    if (run.Disposition == PlanStepExecutionDisposition.Cancelled)
                    {
                        plan.Status = PlanStatus.Cancelled;
                    }
                    break;
                }

                var expectedIncrease = (step.OutputQuantity > 0
                    ? step.OutputQuantity
                    : step.Quantity) - alreadyGathered - run.OutputSpent;
                var verification = await WaitForInventoryIncreaseAsync(
                    before,
                    step.ItemId,
                    run.InventoryRequireHq ?? step.RequireHq,
                    expectedIncrease,
                    cancellationToken).ConfigureAwait(false);
                if (!verification.Success)
                {
                    failureDisposition = PlanStepExecutionDisposition.Indeterminate;
                    step.Status = StepStatus.Failed;
                    step.FailureReason = verification.ErrorMessage;
                    timeline.Add(new OrchestrationEvent(
                        "VerifyInventory",
                        false,
                        verification.ErrorMessage));
                    break;
                }

                inventory = verification.Snapshot;
                if (step.Type == StepType.Gather)
                    step.AlreadyGathered = step.Quantity;
                step.Status = StepStatus.Completed;
                OperationProgress.Report(
                    $"订单步骤 {stepIndex + 1}/{plan.Steps.Count} 已完成并核对库存");
                timeline.Add(new OrchestrationEvent(
                    "VerifyInventory",
                    true,
                    $"物品 {step.ItemId} 已到手至少 {expectedIncrease} 个"));

                var batchEnded = activeBatch is not null
                                 && (stepIndex + 1 >= plan.Steps.Count
                                     || plan.Steps[stepIndex + 1].Type != StepType.Purchase);
                if (batchEnded)
                {
                    var completingBatch = activeBatch!;
                    activeBatch = null;
                    var complete = await completingBatch.CompleteBatchAsync(cancellationToken)
                        .ConfigureAwait(false);
                    timeline.Add(new OrchestrationEvent(
                        "PurchaseBatch",
                        complete.Disposition == PlanStepExecutionDisposition.Completed,
                        complete.Detail ?? "批量购买完成"));
                    if (complete.Disposition != PlanStepExecutionDisposition.Completed)
                    {
                        failureDisposition = complete.Disposition;
                        step.Status = StepStatus.Failed;
                        step.FailureReason = $"{complete.Disposition}: {complete.Detail}";
                        break;
                    }
                }
            }
        }
        finally
        {
            if (activeBatch is not null)
            {
                using var cleanupCancellation =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cleanupCancellation.CancelAfter(PurchaseBatchCleanupTimeout);
                await activeBatch.CompleteBatchAsync(cleanupCancellation.Token).ConfigureAwait(false);
            }
        }

        var success = plan.Steps.All(
            step => step.Status is StepStatus.Completed or StepStatus.Skipped);
        if (plan.Status != PlanStatus.Cancelled)
        {
            plan.Status = success ? PlanStatus.Completed : PlanStatus.Failed;
        }
        timeline.Add(new OrchestrationEvent(
            "Finalize",
            success,
            $"完成 {plan.Steps.Count(step => step.Status == StepStatus.Completed)}/{plan.Steps.Count} 步"));

        return new OrchestrationResult
        {
            Success = success,
            ErrorMessage = success
                ? null
                : plan.Steps.FirstOrDefault(step => step.Status == StepStatus.Failed)?.FailureReason,
            FailureDisposition = failureDisposition,
            Plan = plan,
            Timeline = timeline,
        };
    }

    /// <summary>
    /// When the soonest later pending gather/fish step can start, or null when none is pending.
    /// Without an availability probe the others count as ready now.
    /// </summary>
    private static async Task<DateTimeOffset?> OtherGatherReadyAtAsync(
        Plan plan,
        int stepIndex,
        IPlanStepExecutorRegistry executorRegistry,
        CancellationToken cancellationToken)
    {
        var probe = executorRegistry.TryGetExecutor(StepType.Gather, out var executor)
            ? executor as IGatherAvailabilityProbe
            : null;
        var now = DateTimeOffset.UtcNow;
        DateTimeOffset? soonest = null;
        for (var i = stepIndex + 1; i < plan.Steps.Count; i++)
        {
            var candidate = plan.Steps[i];
            if (candidate.Status != StepStatus.Pending || candidate.Type is not (StepType.Gather or StepType.Fisher))
                continue;

            var wait = candidate.Type == StepType.Gather && probe != null
                ? await ProbeAsync(probe, candidate, cancellationToken).ConfigureAwait(false) ?? TimeSpan.Zero
                : TimeSpan.Zero;
            var readyAt = now + wait;
            if (soonest is not { } best || readyAt < best)
                soonest = readyAt;
            if (wait == TimeSpan.Zero)
                break;
        }

        return soonest;
    }

    /// <summary>
    /// Among gathering that can start now, prefer an item in the zone the player is already in
    /// (no teleport) and then one for the current job (no gearset change), so the run chains
    /// nearby nodes instead of teleporting back and forth. Only reorders gather steps.
    /// </summary>
    private static async Task<string?> PullForwardNearbyGatherAsync(
        Plan plan,
        int stepIndex,
        IPlanStepExecutorRegistry executorRegistry,
        CancellationToken cancellationToken)
    {
        var current = plan.Steps[stepIndex];
        if (current.Type != StepType.Gather
            || !executorRegistry.TryGetExecutor(StepType.Gather, out var executor)
            || executor is not IGatherAvailabilityProbe probe
            || await probe.PreviewAsync(current, cancellationToken).ConfigureAwait(false) is not { } own
            || own.Wait > GatherDeferThreshold)
        {
            return null;
        }

        static int Score(GatherAvailability a) => (a.InCurrentZone ? 2 : 0) + (a.CurrentJob ? 1 : 0);
        var bestScore = Score(own);
        if (bestScore == 3)
            return null;

        var best = -1;
        for (var i = stepIndex + 1; i < plan.Steps.Count; i++)
        {
            var candidate = plan.Steps[i];
            if (candidate.Status != StepStatus.Pending || candidate.Type != StepType.Gather)
                continue;
            if (await probe.PreviewAsync(candidate, cancellationToken).ConfigureAwait(false) is not { } info
                || info.Wait > GatherDeferThreshold
                || Score(info) <= bestScore)
            {
                continue;
            }

            best = i;
            bestScore = Score(info);
            if (bestScore == 3)
                break;
        }

        if (best < 0)
            return null;

        var next = plan.Steps[best];
        plan.Steps.RemoveAt(best);
        plan.Steps.Insert(stepIndex, next);
        return $"[GatherOrder] Item {next.ItemId} is in the current zone / for the current job; gathering it before item {current.ItemId}.";
    }

    /// <summary>Rough cost of one craft operation and of getting to the crafting spot and back.</summary>
    private static readonly TimeSpan CraftOperationEstimate = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan CraftDetourOverhead = TimeSpan.FromMinutes(2);

    /// <summary>
    /// When the gather step at <paramref name="stepIndex"/> would wait for a timed node and no
    /// other gathering is up sooner, moves a later craft step in front of it if none of its
    /// ingredients is still to be produced by a pending step (so it only uses what is already in
    /// the bag) and it fits in the wait with room to travel back. Returns a log line when it did.
    /// </summary>
    private async Task<string?> PullForwardIndependentCraftAsync(
        Plan plan,
        int stepIndex,
        IPlanStepExecutorRegistry executorRegistry,
        List<OrchestrationEvent> timeline,
        CancellationToken cancellationToken)
    {
        var current = plan.Steps[stepIndex];
        if (current.Type != StepType.Gather
            || !executorRegistry.TryGetExecutor(StepType.Gather, out var executor)
            || executor is not IGatherAvailabilityProbe probe
            || await ProbeAsync(probe, current, cancellationToken).ConfigureAwait(false) is not { } wait
            || wait <= GatherDeferThreshold)
        {
            return null;
        }

        // The scheduling of gathering ran first; if another gather fitted in, it would be here.
        for (var i = stepIndex + 1; i < plan.Steps.Count; i++)
        {
            if (IndependentCraftGap(plan, stepIndex, i, executorRegistry) is not { } gap || gap > wait)
                continue;

            var candidate = plan.Steps[i];
            plan.Steps.RemoveAt(i);
            plan.Steps.Insert(stepIndex, candidate);
            var detail = $"物品 {current.ItemId} 的采集点 {wait.TotalMinutes:0.#} 分钟后才出现，先制作物品 {candidate.ItemId}（材料已齐）。";
            timeline.Add(new OrchestrationEvent("GatherOrder", true, detail));
            return $"[GatherOrder] {detail}";
        }

        return null;
    }

    /// <summary>
    /// The wait the craft step at <paramref name="craftIndex"/> needs to be run before the gather
    /// step at <paramref name="stepIndex"/>, or null when it is no craft or needs something a
    /// pending step still has to deliver.
    /// </summary>
    private TimeSpan? IndependentCraftGap(
        Plan plan,
        int stepIndex,
        int craftIndex,
        IPlanStepExecutorRegistry executorRegistry)
    {
        var candidate = plan.Steps[craftIndex];
        if (candidate.Status != StepStatus.Pending
            || candidate.Type is not (StepType.Craft or StepType.QuickSynth)
            || !executorRegistry.TryGetExecutor(candidate.Type, out _)
            || _recipeProvider.GetRecipe(candidate.RecipeId) is not { } recipe)
        {
            return null;
        }

        for (var i = stepIndex; i < plan.Steps.Count; i++)
        {
            var pending = plan.Steps[i];
            if (pending.Status == StepStatus.Pending && recipe.Ingredients.Any(ingredient => ingredient.ItemId == pending.ItemId))
                return null;
        }

        return CraftOperationEstimate * Math.Max(1, candidate.Quantity) + CraftDetourOverhead + GatherDeferThreshold;
    }

    /// <summary>Asks how long a gather step would wait and remembers the answer on the step for the overlay.</summary>
    private static async Task<TimeSpan?> ProbeAsync(
        IGatherAvailabilityProbe probe,
        PlanStep step,
        CancellationToken cancellationToken)
    {
        var wait = await probe.TimeUntilAvailableAsync(step, cancellationToken).ConfigureAwait(false);
        step.GatherableAt = wait is { } w && w > TimeSpan.Zero ? DateTimeOffset.UtcNow + w : null;
        return wait;
    }

    /// <summary>Index of the last pending gather/fish step after <paramref name="stepIndex"/>, or stepIndex.</summary>
    private static int LastPendingGatherIndex(Plan plan, int stepIndex)
    {
        var last = stepIndex;
        for (var i = stepIndex + 1; i < plan.Steps.Count; i++)
        {
            if (plan.Steps[i].Status == StepStatus.Pending && plan.Steps[i].Type is StepType.Gather or StepType.Fisher)
                last = i;
        }

        return last;
    }

    /// <summary>Waits shorter than this are not worth reordering for (travel takes about as long).</summary>
    private static readonly TimeSpan GatherDeferThreshold = TimeSpan.FromSeconds(90);

    /// <summary>Rough gathering time per item, and fishing time per fish; only for steps that cannot be stopped on time.</summary>
    private static readonly TimeSpan GatherItemEstimate = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan FishItemEstimate = TimeSpan.FromSeconds(60);

    /// <summary>Room between the wait a running gather reports and the one seen when planning again.</summary>
    private static readonly TimeSpan HandBackSlack = TimeSpan.FromSeconds(60);

    private sealed record TimedGathering(
        PlanStep Step,
        TimedGatherChoice Choice,
        GatherSchedule Schedule,
        DateTimeOffset? OtherReadyAt);

    /// <summary>
    /// When pending gathering includes timed nodes, moves the step to run next to
    /// <paramref name="stepIndex"/> (see <see cref="TimedGatherPlanner"/>) and returns how it has to
    /// run. All queued orders are merged into one plan, so this covers gathering for every order.
    /// Gather steps depend on nothing, so moving one earlier is always safe; nothing else is moved.
    /// Null when no timed node is involved or the executor cannot tell.
    /// </summary>
    private async Task<TimedGathering?> ScheduleTimedGatheringAsync(
        Plan plan,
        int stepIndex,
        IPlanStepExecutorRegistry executorRegistry,
        List<OrchestrationEvent> timeline,
        CancellationToken cancellationToken)
    {
        if (plan.Steps[stepIndex].Type is not (StepType.Gather or StepType.Fisher)
            || !executorRegistry.TryGetExecutor(StepType.Gather, out var executor)
            || executor is not IGatherAvailabilityProbe probe)
        {
            return null;
        }

        var indexes = new List<int>();
        for (var i = stepIndex; i < plan.Steps.Count; i++)
        {
            if (plan.Steps[i] is { Status: StepStatus.Pending, Type: StepType.Gather or StepType.Fisher })
                indexes.Add(i);
        }

        // Asked together: the gathering service answers everything asked at once in one framework run.
        var candidates = await Task.WhenAll(indexes.Select(i => DescribeGatherAsync(probe, plan.Steps[i], cancellationToken)))
            .ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        var options = TimedGatherOptions.Default;
        if (TimedGatherPlanner.Choose(candidates, now, options) is not { } choice)
            return null;

        // Other work that would fit whole into a later, longer wait of this very step: a craft whose
        // materials are in the bag, or gathering that cannot be interrupted.
        var wholeFill = TimedGatherPlanner.ShortestWholeFill(candidates, choice.Index, options);
        for (var i = stepIndex; i < plan.Steps.Count; i++)
        {
            if (IndependentCraftGap(plan, stepIndex, i, executorRegistry) is { } gap && (wholeFill is not { } best || gap < best))
                wholeFill = gap;
        }

        var target = plan.Steps[indexes[choice.Index]];
        var waitingFor = choice is { Kind: TimedGatherChoiceKind.Fill, WaitingIndex: >= 0 }
            ? candidates[choice.WaitingIndex].ItemId
            : 0;
        var schedule = new GatherSchedule
        {
            YieldAt = choice.YieldAt,
            WaitingForItemId = waitingFor,
            WaitingForOpensAt = choice.WaitingOpensAt,
            DeferThreshold = options.DeferThreshold,
            DeferIfWaitAtLeast = wholeFill + HandBackSlack,
        };
        if (indexes[choice.Index] != stepIndex)
        {
            plan.Steps.RemoveAt(indexes[choice.Index]);
            plan.Steps.Insert(stepIndex, target);
        }

        var detail = choice.Kind switch
        {
            TimedGatherChoiceKind.Fill => schedule.DescribeFill(target.ItemId, now),
            TimedGatherChoiceKind.Open when indexes[choice.Index] != stepIndex => $"物品 {target.ItemId} 的限时采集点正开着，先采它。",
            _ => null,
        };
        if (detail is not null)
        {
            timeline.Add(new OrchestrationEvent("GatherOrder", true, detail));
            _logger?.Information($"[GatherOrder] {detail} Yield at {choice.YieldAt?.ToLocalTime().ToString("HH:mm:ss") ?? "-"}.");
        }

        return new TimedGathering(
            target,
            choice,
            schedule,
            TimedGatherPlanner.OtherReadyAt(candidates, choice.Index, now, options));
    }

    /// <summary>One pending gather/fish step for the planner; remembers its wait on the step for the overlay.</summary>
    private static async Task<TimedGatherCandidate> DescribeGatherAsync(
        IGatherAvailabilityProbe probe,
        PlanStep step,
        CancellationToken cancellationToken)
    {
        var remaining = Math.Max(1, step.Quantity - step.AlreadyGathered);
        // Fishing has no node window here and cannot be stopped on time.
        if (step.Type == StepType.Fisher)
        {
            return new TimedGatherCandidate(step.ItemId, remaining, TimeSpan.Zero, null)
            {
                CanInterrupt = false,
                Estimate = FishItemEstimate * remaining,
            };
        }

        // An unknown wait is treated as ready (the step fails on its own).
        var preview = await probe.PreviewAsync(step, cancellationToken).ConfigureAwait(false) ?? default;
        var wait = preview.Wait > TimeSpan.Zero ? preview.Wait : TimeSpan.Zero;
        step.GatherableAt = wait > TimeSpan.Zero ? DateTimeOffset.UtcNow + wait : null;
        return new TimedGatherCandidate(step.ItemId, remaining, wait, preview.WindowEnd)
        {
            InCurrentZone = preview.InCurrentZone,
            CurrentJob = preview.CurrentJob,
            CanInterrupt = !preview.Uninterruptible,
            Estimate = GatherItemEstimate * remaining,
        };
    }

    private static string DescribeStepType(StepType type) => type switch
    {
        StepType.Craft => "制作",
        StepType.QuickSynth => "简易制作",
        StepType.Gather => "采集",
        StepType.Fisher => "钓鱼",
        StepType.Purchase => "购买",
        StepType.Repair => "修理",
        StepType.EquipGear => "换装",
        StepType.Desynth => "分解",
        _ => type.ToString(),
    };

    private async Task<InventoryVerification> WaitForInventoryIncreaseAsync(
        InventorySnapshot before,
        uint itemId,
        bool requireHq,
        int expectedIncrease,
        CancellationToken cancellationToken)
    {
        var baseline = before.GetItemCount(itemId);
        var deadline = MonotonicClock.UtcNow + InventoryObservationTimeout;
        InventorySnapshot current;
        var observedIncrease = 0;

        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            current = _inventoryProvider.GetSnapshot();
            if (!current.IsAvailable)
            {
                return new InventoryVerification(
                    false,
                    current,
                    current.UnavailableReason ?? "读不到背包了");
            }

            var observed = current.GetItemCount(itemId);
            observedIncrease = requireHq
                ? observed.Hq - baseline.Hq
                : observed.Total - baseline.Total;
            if (observedIncrease >= expectedIncrease)
                return new InventoryVerification(true, current, string.Empty);

            await Task.Delay(100, cancellationToken);
        }
        while (MonotonicClock.UtcNow < deadline);

        return new InventoryVerification(
            false,
            current,
            $"物品 {itemId} 应增加 {expectedIncrease} 个，实际增加 {observedIncrease} 个；" +
            $"背包里共 {current.GetItemCount(itemId).Total} 个（HQ {current.GetItemCount(itemId).Hq}）。" +
            "只有四个背包和水晶栏里的物品算数。");
    }

}

internal sealed record InventoryVerification(
    bool Success,
    InventorySnapshot Snapshot,
    string ErrorMessage);

public sealed class CraftSolverFactory
{
    public ICraftSolver CreateSolver(CraftState craft)
    {
        var standard = new Crafting.Solvers.StandardSolver();
        if (standard.CanSolve(craft))
            return standard;

        throw new NotSupportedException("高难度配方需要单独验证过的求解器");
    }
}

public sealed class OrchestrationResult
{
    public bool Success { get; init; }
    public Plan Plan { get; init; } = new();
    public List<CraftExecutionResult> CraftResults { get; init; } = [];
    public List<OrchestrationEvent> Timeline { get; init; } = [];
    public string? ErrorMessage { get; init; }
    public PlanStepExecutionDisposition? FailureDisposition { get; init; }

    public static OrchestrationResult Failure(
        string message,
        List<OrchestrationEvent> timeline,
        Plan? plan = null) => new()
        {
            Success = false,
            ErrorMessage = message,
            Timeline = timeline,
            Plan = plan ?? new Plan { Status = PlanStatus.Failed },
        };
}

public sealed record PlanPreparationResult
{
    public bool Success { get; init; }
    public string? ErrorMessage { get; init; }
    public Plan Plan { get; init; } = new();

    public static PlanPreparationResult Ready(Plan plan)
        => new() { Success = true, Plan = plan };

    public static PlanPreparationResult Failed(string error, Plan? plan = null)
        => new()
        {
            ErrorMessage = error,
            Plan = plan ?? new Plan { Status = PlanStatus.Failed },
        };
}

public sealed record OrchestrationEvent(string Phase, bool Success, string Detail)
{
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
}
