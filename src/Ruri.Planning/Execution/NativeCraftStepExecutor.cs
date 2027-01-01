using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;
using Ruri.Core.Execution;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Safety;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Solvers;
using Ruri.Core.Timing;

namespace Ruri.Planning.Execution;

public sealed record NativeCraftExecutionOptions(
    TimeSpan SessionStartDelay,
    TimeSpan RetryDelay,
    TimeSpan InventoryObservationTimeout,
    TimeSpan CraftIdleTimeout,
    TimeSpan PollInterval,
    int MaxRetryAttempts)
{
    /// <summary>
    /// When the live loop observed the synthesis complete but the output never shows in the
    /// inventory, count the craft as done instead of Indeterminate. Only for cosmic exploration,
    /// whose missions can take a crafted item straight into the mission.
    /// </summary>
    public bool TrustObservedCompletion { get; init; }

    /// <summary>
    /// The products do not go to the bag (cosmic exploration: cosmo pouch / the mission itself), so a
    /// full bag does not block the craft. An unreadable bag still does.
    /// </summary>
    public bool IgnoreFullBag { get; init; }

    /// <summary>Use observed mission state for quality planning. Recipe minimums remain mandatory.</summary>
    public bool UseLiveMissionSolver { get; init; }
    public Func<CancellationToken, Task<string?>>? PrepareMissionConsumables { get; init; }

    /// <summary>
    /// Qualities a step aims for, best first (cosmic missions score by quality but take any). The
    /// first one the preflight proves becomes the craft's required quality; when none is, or the
    /// route is lost mid-craft, the craft goes on with the next lower one, down to completion only.
    /// Null or empty: the step's own quality rules, unchanged.
    /// </summary>
    public Func<PlanStep, IReadOnlyList<int>>? QualityTargets { get; init; }

    public static NativeCraftExecutionOptions Default { get; } = new(
        TimeSpan.FromMilliseconds(200),
        TimeSpan.FromMilliseconds(500),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromMilliseconds(100),
        2);

    public static NativeCraftExecutionOptions Immediate { get; } = new(
        TimeSpan.Zero,
        TimeSpan.Zero,
        TimeSpan.Zero,
        TimeSpan.Zero,
        TimeSpan.Zero,
        2);
}

public interface INativeCraftSessionRunner
{
    Task<CraftExecutionResult> ExecuteAsync(
        CraftState craft,
        ICraftActionExecutor actionExecutor,
        EmergencyStop emergencyStop,
        CancellationToken cancellationToken);

    /// <summary>
    /// Executes one craft and optionally keeps the native recipe/synthesis session available
    /// for the next output batch. The default implementation preserves the original behavior
    /// for external runners that do not support session reuse.
    /// </summary>
    Task<CraftExecutionResult> ExecuteAsync(
        CraftState craft,
        ICraftActionExecutor actionExecutor,
        EmergencyStop emergencyStop,
        bool closeSessionOnSuccess,
        CancellationToken cancellationToken)
        => ExecuteAsync(craft, actionExecutor, emergencyStop, cancellationToken);
}

public sealed class NativeCraftSessionRunner(
    SolverRouter solverRouter,
    ILogger? logger = null,
    Action<Ruri.Core.Models.CraftOutcomeRecord>? onOutcome = null) : INativeCraftSessionRunner
{
    public Task<CraftExecutionResult> ExecuteAsync(
        CraftState craft,
        ICraftActionExecutor actionExecutor,
        EmergencyStop emergencyStop,
        CancellationToken cancellationToken)
        => ExecuteAsync(craft, actionExecutor, emergencyStop, closeSessionOnSuccess: true, cancellationToken);

    public Task<CraftExecutionResult> ExecuteAsync(
        CraftState craft,
        ICraftActionExecutor actionExecutor,
        EmergencyStop emergencyStop,
        bool closeSessionOnSuccess,
        CancellationToken cancellationToken)
        => new CraftingExecutor(solverRouter, logger, onOutcome: onOutcome).ExecuteLiveAsync(
            craft,
            0,
            actionExecutor,
            emergencyStop,
            cancellationToken,
            closeSessionOnSuccess);
}

public sealed class NativeCraftStepExecutor : IPlanStepExecutor
{
    private static readonly IReadOnlyCollection<StepType> Supported = [StepType.Craft];

    private readonly IRecipeProvider _recipeProvider;
    private readonly IInventoryProvider _inventoryProvider;
    private readonly IGameStateProvider _gameStateProvider;
    private readonly SecurityGuard _securityGuard;
    private readonly EmergencyStop _emergencyStop;
    private readonly ICraftActionExecutor _actionExecutor;
    private readonly INativeCraftSessionRunner _sessionRunner;
    private readonly ICraftingConsumableService? _consumableService;
    private readonly Func<bool> _useConsumables;
    private readonly ICraftPreflightEvaluator? _preflightEvaluator;
    private readonly Func<int, CancellationToken, Task<bool>>? _prepareCraftingLocation;
    private readonly ILogger? _logger;
    private readonly Ruri.Core.Models.IProductionHistoryStore? _historyStore;
    private readonly Func<uint, string>? _itemName;
    private readonly Action<uint, int, int>? _onCraftOutput;
    private readonly NativeCraftExecutionOptions _options;
    private readonly Func<CollectableTierPreference> _collectableTierPreference;
    private readonly Func<GameState, bool>? _gearNeedsRepair;
    private readonly Func<CancellationToken, Task<string?>>? _repairGear;
    private readonly Func<CraftRecipe, CancellationToken, Task<string?>>? _wearRequiredItem;
    private readonly Action<Ruri.Core.Models.CraftOutcomeRecord>? _onOutcome;

    public NativeCraftStepExecutor(
        IRecipeProvider recipeProvider,
        IInventoryProvider inventoryProvider,
        IGameStateProvider gameStateProvider,
        SecurityGuard securityGuard,
        EmergencyStop emergencyStop,
        ICraftActionExecutor actionExecutor,
        INativeCraftSessionRunner sessionRunner,
        ILogger? logger = null,
        NativeCraftExecutionOptions? options = null,
        ICraftingConsumableService? consumableService = null,
        Func<bool>? useConsumables = null,
        ICraftPreflightEvaluator? preflightEvaluator = null,
        Func<int, CancellationToken, Task<bool>>? prepareCraftingLocation = null,
        Ruri.Core.Models.IProductionHistoryStore? historyStore = null,
        Func<uint, string>? itemName = null,
        Action<uint, int, int>? onCraftOutput = null,
        Func<CollectableTierPreference>? collectableTierPreference = null,
        Func<GameState, bool>? gearNeedsRepair = null,
        Func<CancellationToken, Task<string?>>? repairGear = null,
        Func<CraftRecipe, CancellationToken, Task<string?>>? wearRequiredItem = null,
        Action<Ruri.Core.Models.CraftOutcomeRecord>? onOutcome = null)
    {
        _recipeProvider = recipeProvider ?? throw new ArgumentNullException(nameof(recipeProvider));
        _inventoryProvider = inventoryProvider ?? throw new ArgumentNullException(nameof(inventoryProvider));
        _gameStateProvider = gameStateProvider ?? throw new ArgumentNullException(nameof(gameStateProvider));
        _securityGuard = securityGuard ?? throw new ArgumentNullException(nameof(securityGuard));
        _emergencyStop = emergencyStop ?? throw new ArgumentNullException(nameof(emergencyStop));
        _actionExecutor = actionExecutor ?? throw new ArgumentNullException(nameof(actionExecutor));
        _sessionRunner = sessionRunner ?? throw new ArgumentNullException(nameof(sessionRunner));
        _consumableService = consumableService;
        _useConsumables = useConsumables ?? (() => false);
        _preflightEvaluator = preflightEvaluator;
        _prepareCraftingLocation = prepareCraftingLocation;
        _logger = logger;
        _historyStore = historyStore;
        _itemName = itemName;
        _onCraftOutput = onCraftOutput;
        _collectableTierPreference = collectableTierPreference ?? (() => CollectableTierPreference.Highest);
        _gearNeedsRepair = gearNeedsRepair;
        _repairGear = repairGear;
        _wearRequiredItem = wearRequiredItem;
        _onOutcome = onOutcome;
        _options = options ?? NativeCraftExecutionOptions.Default;
        if (_options.MaxRetryAttempts <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "At least one craft attempt is required.");
        }
    }

    public IReadOnlyCollection<StepType> SupportedStepTypes => Supported;

    public string? UnavailableReason => _actionExecutor.IsLiveExecutionAvailable
        ? null
        : _actionExecutor.LiveExecutionUnavailableReason ?? "本地制作接口不可用。";

    public async Task<PlanStepExecutionResult> ExecuteAsync(
        PlanStep step,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.Type != StepType.Craft)
        {
            return PlanStepExecutionResult.Rejected(
                $"制作模块不能执行{step.Type}步骤。");
        }
        if (step.Quantity <= 0)
        {
            return PlanStepExecutionResult.Rejected("制作数量必须大于 0。");
        }
        if (UnavailableReason is { } unavailableReason)
        {
            return PlanStepExecutionResult.Rejected(unavailableReason);
        }

        _emergencyStop.ThrowIfTriggered();
        // The previous step (a quick synthesis, a craft, a gearset change) can leave the client
        // in its crafting state for a moment; let it settle instead of rejecting the step.
        var settled = await WaitForCraftIdleAsync(cancellationToken).ConfigureAwait(false);
        // Still in a synthesis after that: one left by a plugin reload mid-craft (2026-11-23, cosmic
        // exploration: every retry was rejected as "正在制作"). It is taken over when the current job
        // makes this recipe; the live executor checks the recipe itself before acting. Never without
        // the wait first: between two steps the crafting flag stays on for a moment, and taking that
        // over skipped the job switch (same day, GC supply intermediates).
        var current = _gameStateProvider.GetState();
        var adoptLeftover = !settled && IsLeftoverSynthesis(current)
            && _recipeProvider.GetRecipe(step.RecipeId) is { } running
            && (running.ClassJobId == 0 || running.ClassJobId == current.CurrentClassJobId);
        if (adoptLeftover)
            _logger?.Warning($"[NativeCraft] A synthesis is already running; taking it over for recipe {step.RecipeId}.");
        if (!adoptLeftover && await MaintainGearAsync(cancellationToken).ConfigureAwait(false) is { } stepRepairFailure)
        {
            return PlanStepExecutionResult.Rejected($"自动修理失败：{stepRepairFailure}");
        }

        var safety = CheckCanCraft(adoptLeftover);
        if (!safety.CanProceed)
        {
            return PlanStepExecutionResult.Rejected(
                $"安全检查未通过：{safety.BlockReason}");
        }

        var recipe = _recipeProvider.GetRecipe(step.RecipeId);
        if (recipe is null)
        {
            return PlanStepExecutionResult.Rejected($"找不到配方 {step.RecipeId}。");
        }

        // Not while a synthesis is open: the character cannot move then.
        // Every step: a small first step may stay put while a long batch later goes home; already home costs nothing.
        if (_prepareCraftingLocation is not null && !adoptLeftover)
        {
            var prepared = await _prepareCraftingLocation(step.Quantity, cancellationToken).ConfigureAwait(false);
            if (!prepared)
            {
                return PlanStepExecutionResult.Rejected(
                    "没能到达制作地点，没有开始制作。");
            }
        }

        var gameState = _gameStateProvider.GetState();
        if (recipe.ClassJobId != 0 && gameState.CurrentClassJobId != recipe.ClassJobId)
        {
            _logger?.Information(
                $"[NativeCraft] Recipe {recipe.RecipeId} requires job {recipe.ClassJobId}; switching from {gameState.CurrentClassJobId}.");
            var switched = await _actionExecutor.EnsureClassJobAsync(
                recipe.ClassJobId,
                cancellationToken).ConfigureAwait(false);
            gameState = _gameStateProvider.GetState();
            if (!switched || gameState.CurrentClassJobId != recipe.ClassJobId)
            {
                return PlanStepExecutionResult.Rejected(
                    $"配方 {recipe.RecipeId} 需要职业 {recipe.ClassJobId}，当前是 {gameState.CurrentClassJobId}，自动切换职业失败。");
            }
        }

        // Relic recipes are refused without their tool in hand. Checked here and not only once per order:
        // an intermediate of another job puts that job's gear set on, and the way back puts the owner's
        // usual tool on again.
        if (recipe.RequiredItemId != 0 && _wearRequiredItem is not null && !adoptLeftover)
        {
            if (await _wearRequiredItem(recipe, cancellationToken).ConfigureAwait(false) is { } notWorn)
                return PlanStepExecutionResult.Rejected(notWorn);
        }

        int? collectableTierCap = null;
        var requestedTargets = _options.QualityTargets?.Invoke(step) ?? [];
        // Only offline plans need a ladder of lower thresholds to retry.
        IReadOnlyList<int> qualityTargets = _options.UseLiveMissionSolver
            ? [] : WithCompletionFallbacks(requestedTargets, recipe.RequiredQuality);
        var firstQualityTarget = 0;
        var outputSpent = 0;
        for (var craftIndex = 0; craftIndex < step.Quantity; craftIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _emergencyStop.ThrowIfTriggered();
            OperationProgress.Report(
                $"制作：物品 {step.ItemId} 第 {craftIndex + 1}/{step.Quantity} 次（配方 {step.RecipeId}）");

            // Also before the first item: a job switch just above closes and reopens the crafting
            // log, and the client briefly reports "crafting" while it does (seen 2026-10-22 after a
            // quick synthesis: the next craft was rejected as "Already crafting").
            var takeOver = adoptLeftover && craftIndex == 0;
            if (!takeOver && !await WaitForCraftIdleAsync(cancellationToken).ConfigureAwait(false))
            {
                return craftIndex > 0
                    ? PlanStepExecutionResult.Indeterminate(
                        $"做第 {craftIndex + 1}/{step.Quantity} 个前，上一次制作没有结束。")
                    : PlanStepExecutionResult.Rejected("上一步结束后制作状态没有恢复，没有开始制作。");
            }

            // Order preparation repairs only once; a long order wears gear down mid-step
            // (seen 2026-10-22: 24% at order start, below the 10% safety floor at item 22/67).
            if (!takeOver && await MaintainGearAsync(cancellationToken).ConfigureAwait(false) is { } itemRepairFailure)
            {
                return PlanStepExecutionResult.Rejected(
                    $"做第 {craftIndex + 1}/{step.Quantity} 个前自动修理失败：{itemRepairFailure}");
            }

            var itemSafety = CheckCanCraft(takeOver);
            if (!itemSafety.CanProceed)
            {
                return PlanStepExecutionResult.Rejected(
                    $"做第 {craftIndex + 1}/{step.Quantity} 个前安全检查未通过：{itemSafety.BlockReason}");
            }

            gameState = _gameStateProvider.GetState();
            if (!takeOver && _options.PrepareMissionConsumables is { } prepareMission)
            {
                if (await prepareMission(cancellationToken).ConfigureAwait(false) is { } error)
                    return PlanStepExecutionResult.Rejected($"宇宙制作前准备失败：{error}");
                cancellationToken.ThrowIfCancellationRequested();
                gameState = _gameStateProvider.GetState();
            }
            else if (!takeOver && _useConsumables() && Ruri.Core.Execution.CraftInPlace.ConsumablesAllowed && _consumableService is not null)
            {
                var ownBefore = OwnCount(step);
                var preparation = await _consumableService.PrepareAsync(
                    new CraftingConsumablePreparationRequest(
                        recipe.ClassJobId,
                        new PlayerCraftingStats(
                            gameState.Craftsmanship,
                            gameState.Control,
                            gameState.MaxCraftingPoints),
                        step.RequireHq),
                    cancellationToken).ConfigureAwait(false);
                if (!preparation.Success)
                {
                    return PlanStepExecutionResult.Rejected(
                        $"准备食物/药水失败：{preparation.Detail}");
                }

                _logger?.Information($"[NativeCraft] {preparation.Detail}");
                gameState = _gameStateProvider.GetState();
                if (ownBefore is { } had && OwnCount(step) is { } has && has < had)
                    outputSpent += had - has;
            }

            // Right after a job switch the attributes are still those of the job before (a combat job: all 0) for a
            // moment (user report 2026-11-25: 烹调师 葡萄干 "读不到角色制作属性").
            if (!HasCraftingStats(gameState))
                gameState = await WaitForCraftingStatsAsync(cancellationToken).ConfigureAwait(false);
            var craft = BuildCraftState(step, recipe, gameState);
            if (requestedTargets.Count > 0)
                craft = craft with { LiveQualityTarget = Math.Clamp(requestedTargets[0], 0, craft.CraftQualityMax) };
            if (craft.StatCraftsmanship <= 0 || craft.StatControl <= 0 || craft.StatCP <= 0)
            {
                var reason = MissingStatsReason(gameState);
                RecordSetupFailure(step, reason);
                return PlanStepExecutionResult.Rejected(reason);
            }

            // Capture the per-craft baseline after consumable preparation. This prevents
            // consuming a target food/medicine from masking the output of crafting that item,
            // and avoids cumulative drift across repeated crafts.
            var craftStarted = MonotonicClock.UtcNow;
            var craftBaseline = _inventoryProvider.GetSnapshot();
            if (!craftBaseline.IsAvailable)
            {
                return PlanStepExecutionResult.Rejected(
                    craftBaseline.UnavailableReason ?? "读不到背包。");
            }

            var collectableTiers = CollectableTargetPolicy.Tiers(recipe, step.Collectable);
            if (_options.UseLiveMissionSolver)
            {
                _logger?.Information($"[NativeCraft] 宇宙实时求解 配方 {recipe.RecipeId}，最低品质 {craft.RequiredQuality}，"
                    + $"目标 {Math.Max(craft.RequiredQuality, craft.LiveQualityTarget)}/{craft.CraftQualityMax}。");
            }
            else if (_preflightEvaluator is not null)
            {
                var startingQuality = qualityTargets.Count > 0 || craft.RequireHq || craft.IsCollectable || craft.RequiredQuality > 0
                    ? CraftStartingQualityCalculator.Calculate(recipe, craftBaseline) : 0;
                if (collectableTiers.Count > 0)
                {
                    // Aim for the highest turn-in tier the preflight can guarantee. Later crafts of
                    // the same step start at the tier chosen before (materials only run down), so
                    // a tier already proven out of reach is not searched again.
                    CraftState? acceptedCraft = null;
                    string? lastDetail = null;
                    var top = CollectableTargetPolicy.FirstTierToTry(
                        collectableTiers.Count,
                        collectableTierCap,
                        _collectableTierPreference());
                    for (var tier = top; tier >= 0; tier--)
                    {
                        var candidate = craft with
                        {
                            RequiredQuality = CollectableTargetPolicy.RequiredQuality(recipe, collectableTiers[tier]),
                        };
                        var evaluation = await _preflightEvaluator.EvaluateAsync(
                            candidate,
                            startingQuality,
                            cancellationToken).ConfigureAwait(false);
                        if (!evaluation.Success)
                        {
                            lastDetail = evaluation.Detail;
                            continue;
                        }

                        acceptedCraft = candidate;
                        collectableTierCap = tier;
                        _logger?.Information(
                            $"[NativeCraft] Collectable target tier {tier + 1}/{collectableTiers.Count} "
                            + $"(collectability >= {candidate.RequiredQuality / 10}). {evaluation.Detail}");
                        break;
                    }

                    if (acceptedCraft is null)
                    {
                        var reason = $"制作前检查未通过（材料未消耗）：保证不了任何一档收藏价值（最低档 {collectableTiers[0] / 10}）。{lastDetail}";
                        RecordSetupFailure(step, reason);
                        return PlanStepExecutionResult.Rejected(reason);
                    }

                    craft = acceptedCraft;
                }
                else if (await SelectQualityTargetAsync(recipe, craft, craftBaseline, qualityTargets, requestedTargets.Count, firstQualityTarget, cancellationToken)
                             .ConfigureAwait(false) is { } aimed)
                {
                    craft = aimed.Craft;
                    firstQualityTarget = aimed.Index;
                    _logger?.Information($"[NativeCraft] 品质目标 {craft.RequiredQuality}/{craft.CraftQualityMax}。{aimed.Detail}");
                }
                else
                {
                    // A failed search is not proof that later items cannot earn quality.
                    if (qualityTargets.Count > 0)
                    {
                        firstQualityTarget = 0;
                        _logger?.Warning($"[NativeCraft] 配方 {recipe.RecipeId} 未验证到提高品质的完工路线，本件优先保进度，下件重新预检。");
                    }
                    var preflight = await _preflightEvaluator.EvaluateAsync(
                        craft,
                        startingQuality,
                        cancellationToken).ConfigureAwait(false);
                    // A synthesis taken over is past its start: only the live solver can tell.
                    if (!preflight.Success && !takeOver)
                    {
                        var reason = $"制作前检查未通过（材料未消耗）：{preflight.Detail}";
                        RecordSetupFailure(step, reason);
                        return PlanStepExecutionResult.Rejected(reason);
                    }

                    _logger?.Information($"[NativeCraft] {preflight.Detail}");
                }
            }
            else if (collectableTiers.Count > 0)
            {
                // Without a preflight only the lowest tier is targeted: it is the minimum that makes
                // the result turn-in-able, and the live solver still refuses unproven routes.
                craft = craft with { RequiredQuality = CollectableTargetPolicy.RequiredQuality(recipe, collectableTiers[0]) };
            }

            var completed = false;
            string? failure = null;
            for (var attempt = 1; attempt <= _options.MaxRetryAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _emergencyStop.ThrowIfTriggered();

                var preferHqMaterials = craft.RequireHq || craft.IsCollectable || craft.RequiredQuality > 0 || craft.LiveQualityTarget > 0;
                var opened = craftIndex == 0
                    ? await _actionExecutor.OpenCraftSessionAsync(
                        step.RecipeId,
                        preferHqMaterials,
                        cancellationToken).ConfigureAwait(false)
                    : await _actionExecutor.ContinueCraftSessionAsync(
                        step.RecipeId,
                        preferHqMaterials,
                        cancellationToken).ConfigureAwait(false);

                // A continuation is deliberately the fast path. If the game did not restore
                // the between-craft recipe note in time, let the adapter recover once through
                // the full recipe-open flow rather than spinning on a stale session.
                if (!opened && craftIndex > 0)
                {
                    _logger?.Warning(
                        $"[NativeCraft] Continuation failed for item {craftIndex + 1}/{step.Quantity}; "
                        + "recovering through the full recipe-open flow.");
                    opened = await _actionExecutor.OpenCraftSessionAsync(
                        step.RecipeId,
                        preferHqMaterials,
                        cancellationToken).ConfigureAwait(false);
                }
                if (!opened)
                {
                    failure = $"打不开配方 {step.RecipeId} 的制作（第 {craftIndex + 1}/{step.Quantity} 个，第 {attempt} 次尝试）。";
                    if (attempt >= _options.MaxRetryAttempts)
                    {
                        RecordSetupFailure(step, failure);
                        return PlanStepExecutionResult.Rejected(failure);
                    }

                    _logger?.Warning($"[NativeCraft] {failure} Retrying session recovery.");
                    await DelayAsync(_options.RetryDelay, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await DelayAsync(_options.SessionStartDelay, cancellationToken).ConfigureAwait(false);
                // Food and medicine can take effect after preflight. Keep the selected
                // quality goal, but verify the opened synthesis against current attributes.
                var liveStats = _gameStateProvider.GetState();
                if (liveStats.CurrentClassJobId == craft.ClassJobId && HasCraftingStats(liveStats))
                {
                    craft = craft with
                    {
                        StatCraftsmanship = liveStats.Craftsmanship,
                        StatControl = liveStats.Control,
                        StatCP = liveStats.MaxCraftingPoints,
                        HasEnhancedGoodCondition = liveStats.HasEnhancedGoodCondition,
                    };
                }
                var result = await _sessionRunner.ExecuteAsync(
                    craft,
                    _actionExecutor,
                    _emergencyStop,
                    closeSessionOnSuccess: craftIndex == step.Quantity - 1,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Success)
                {
                    completed = true;
                    break;
                }

                failure = result.ErrorMessage ?? DescribeCraftResult(result.Result);
                if (result.Result == CraftResult.FailedMinQuality && recipe.RequiredQuality > 0
                    && (result.FinalStep?.Quality ?? 0) < recipe.RequiredQuality)
                {
                    await CloseSessionBestEffortAsync(cancellationToken).ConfigureAwait(false);
                    return PlanStepExecutionResult.Rejected($"配方 {recipe.RecipeId} 未达到游戏要求的最低品质 {recipe.RequiredQuality}。");
                }

                if (qualityTargets.Count > 0 && result.Result == CraftResult.FailedMinQuality)
                {
                    // Aimed, not required: the item is made and counts with the quality it has.
                    _logger?.Information($"[NativeCraft] 品质 {result.FinalStep?.Quality} 没到目标 {craft.RequiredQuality}，按已做出的品质继续。");
                    completed = true;
                    break;
                }

                if (craft.RequiredQuality > recipe.RequiredQuality && qualityTargets.Count > 0
                    && IsLostRoute(result) && _actionExecutor.IsCraftSessionActive)
                {
                    // The synthesis is still open and nothing unknown was sent: go on from the observed
                    // state with the next lower target. Every pass lowers it, so this ends.
                    var lower = qualityTargets.Where(quality => quality < craft.RequiredQuality && quality > recipe.RequiredQuality)
                        .DefaultIfEmpty(recipe.RequiredQuality).Max();
                    _logger?.Warning($"[NativeCraft] 品质目标 {craft.RequiredQuality} 走不下去（{failure}），降到 {lower} 继续这次制作。");
                    craft = craft with { RequiredQuality = lower };
                    attempt--;
                    continue;
                }

                if (result.Result == CraftResult.FailedMinQuality)
                {
                    // The synthesis completed below its quality goal — typically an HQ goal that
                    // became unreachable mid-craft and was finished as NQ to keep the materials.
                    // The item exists, so the inventory decides: an in-game HQ roll still
                    // satisfies an HQ order and the step simply continues.
                    var expected = Math.Max(1, recipe.AmountResult);
                    var landed = await WaitForInventoryIncreaseAsync(
                        craftBaseline,
                        step.ItemId,
                        requireHq: false,
                        expected,
                        cancellationToken).ConfigureAwait(false);
                    if (landed.Success && step.RequireHq && landed.HqIncrease >= expected)
                    {
                        _logger?.Information(
                            $"[NativeCraft] Item {craftIndex + 1}/{step.Quantity} finished below the HQ quality goal "
                            + "but the in-game roll still produced HQ; continuing.");
                        completed = true;
                        break;
                    }

                    if (landed.Success)
                        RecordCraftOutput(step, landed.TotalIncrease, landed.HqIncrease, MonotonicClock.UtcNow - craftStarted);
                    await CloseSessionBestEffortAsync(cancellationToken).ConfigureAwait(false);
                    return PlanStepExecutionResult.Rejected(
                        $"第 {craftIndex + 1}/{step.Quantity} 个做完了但品质没达标：{failure}");
                }

                var retryable = LiveAutomationDecisions.IsRetryable(result.Success, result.Result)
                    && !LiveAutomationDecisions.IsNonRetryableSetupFailure(result.ErrorMessage);
                if (!retryable)
                {
                    return PlanStepExecutionResult.Rejected(
                        $"第 {craftIndex + 1}/{step.Quantity} 个制作失败：{failure}");
                }

                if (attempt < _options.MaxRetryAttempts)
                {
                    _logger?.Warning(
                        $"[NativeCraft] Item {craftIndex + 1}/{step.Quantity} failed ({result.Result}); retrying.");
                    await DelayAsync(_options.RetryDelay, cancellationToken).ConfigureAwait(false);
                }
            }

            if (!completed)
            {
                return PlanStepExecutionResult.Rejected(
                    $"第 {craftIndex + 1}/{step.Quantity} 个试了 {_options.MaxRetryAttempts} 次仍失败：{failure}");
            }

            var expectedIncrease = Math.Max(1, recipe.AmountResult);
            var verification = await WaitForInventoryIncreaseAsync(
                craftBaseline,
                step.ItemId,
                step.RequireHq,
                expectedIncrease,
                cancellationToken).ConfigureAwait(false);
            if (!verification.Success)
            {
                if (!_options.TrustObservedCompletion)
                    return PlanStepExecutionResult.Indeterminate(verification.Detail);
                _logger?.Information(
                    $"[NativeCraft] {verification.Detail} The synthesis was observed complete; counting it "
                    + "(the mission took the item directly).");
            }

            OperationProgress.Report(
                $"制作：物品 {step.ItemId} 第 {craftIndex + 1}/{step.Quantity} 次已入包");
            RecordCraftOutput(step, verification.TotalIncrease, verification.HqIncrease, MonotonicClock.UtcNow - craftStarted);
            _onCraftOutput?.Invoke(
                step.ItemId,
                verification.TotalIncrease,
                verification.HqIncrease);
        }

        // The output is already inventory-confirmed. Session cleanup is deliberately
        // best-effort so a UI cleanup timeout can never cause the completed craft to be
        // retried and duplicate the item.
        await CloseSessionBestEffortAsync(cancellationToken).ConfigureAwait(false);

        return PlanStepExecutionResult.Completed(
            $"物品 {step.ItemId}：{step.Quantity} 次制作全部完成，已确认到背包。"
            + (outputSpent > 0 ? $"其中 {outputSpent} 个被当作食物/药水用掉。" : string.Empty),
            outputSpent: outputSpent);
    }

    /// <summary>The solver found no route on (as opposed to a rejected, unconfirmed or unreadable action).</summary>
    private static bool IsLostRoute(CraftExecutionResult result)
        => result.Result == CraftResult.Unsolvable
           || (result.Result == CraftResult.Cancelled && result.ErrorMessage?.Contains("求解失败", StringComparison.Ordinal) == true);

    /// <summary>The first quality target (from <paramref name="first"/> on) the preflight proves, or null.</summary>
    // Only mission orders opt in. Keep the chosen rating tiers first, then try
    // attainable quality below the lowest tier before sacrificing all further gains.
    private static IReadOnlyList<int> WithCompletionFallbacks(IReadOnlyList<int> targets, int minimum)
    {
        if (targets.Count == 0 || targets[^1] <= minimum)
            return targets;
        var expanded = targets.ToList();
        foreach (var percent in new[] { 90, 80, 65, 45, 25, 10 })
        {
            var quality = minimum + (int)((targets[^1] - minimum) * (long)percent / 100);
            if (quality > minimum && quality < expanded[^1])
                expanded.Add(quality);
        }
        return expanded;
    }

    private async Task<(CraftState Craft, int Index, string Detail)?> SelectQualityTargetAsync(
        CraftRecipe recipe,
        CraftState craft,
        InventorySnapshot materials,
        IReadOnlyList<int> targets,
        int requestedCount,
        int first,
        CancellationToken cancellationToken)
    {
        if (_preflightEvaluator is null)
            return null;
        var initial = CraftStartingQualityCalculator.Calculate(recipe, materials);
        for (var index = first; index < targets.Count; index++)
        {
            if (targets[index] <= craft.RequiredQuality)
                continue;
            var candidate = craft with { RequiredQuality = Math.Min(targets[index], craft.CraftQualityMax) };
            cancellationToken.ThrowIfCancellationRequested();
            var evaluation = index < requestedCount
                ? await _preflightEvaluator.EvaluateAsync(candidate, initial, cancellationToken).ConfigureAwait(false)
                : await _preflightEvaluator.EvaluateFeasibilityAsync(candidate, initial, cancellationToken).ConfigureAwait(false);
            if (evaluation.Success)
                return (candidate, index, evaluation.Detail);
        }

        return null;
    }

    /// <summary>
    /// Highest of <paramref name="targets"/> the preflight proves for a recipe with the current stats
    /// and the held materials; 0 when only completion is proven, -1 when not even that. Null when it
    /// cannot be evaluated now (other job, unreadable stats or bag).
    /// </summary>
    public async Task<int?> ProvenQualityAsync(PlanStep step, IReadOnlyList<int> targets, CancellationToken cancellationToken)
    {
        var state = _gameStateProvider.GetState();
        if (_preflightEvaluator is null || _recipeProvider.GetRecipe(step.RecipeId) is not { } recipe
            || recipe.ClassJobId != state.CurrentClassJobId)
            return null;
        var craft = BuildCraftState(step, recipe, state);
        var materials = _inventoryProvider.GetSnapshot();
        if (craft.StatCraftsmanship <= 0 || craft.StatControl <= 0 || craft.StatCP <= 0 || !materials.IsAvailable)
            return null;
        if (await SelectQualityTargetAsync(recipe, craft, materials, WithCompletionFallbacks(targets, craft.RequiredQuality), targets.Count, 0, cancellationToken).ConfigureAwait(false) is { } proven)
            return proven.Craft.RequiredQuality;
        var plain = await _preflightEvaluator.EvaluateAsync(craft, 0, cancellationToken).ConfigureAwait(false);
        return plain.Success ? 0 : -1;
    }

    private async Task CloseSessionBestEffortAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _actionExecutor.CloseCraftSessionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.Warning($"[NativeCraft] Native session cleanup failed: {ex.Message}");
        }
    }

    private void RecordCraftOutput(PlanStep step, int totalIncrease, int hqIncrease, TimeSpan elapsed)
    {
        if (_historyStore is null || totalIncrease <= 0)
            return;

        var name = _itemName?.Invoke(step.ItemId) ?? step.ItemId.ToString();
        // One synthesis: the duration goes on the first entry only so merged rows do not double it.
        var timed = true;
        ProductionHistoryEntry Entry(int quantity, ProductionHistoryQuality quality)
        {
            var entry = new ProductionHistoryEntry
            {
                EventType = ProductionHistoryEventType.Craft,
                ItemId = step.ItemId,
                ItemName = name,
                Quantity = quantity,
                Quality = quality,
                RecipeId = step.RecipeId,
                Operations = 1,
                DurationSeconds = timed && elapsed > TimeSpan.Zero ? elapsed.TotalSeconds : null,
            };
            timed = false;
            return entry;
        }

        if (step.Collectable)
        {
            _historyStore.Append(Entry(totalIncrease, ProductionHistoryQuality.Collectable));
            return;
        }

        var nqIncrease = Math.Max(0, totalIncrease - hqIncrease);
        if (hqIncrease > 0)
            _historyStore.Append(Entry(hqIncrease, ProductionHistoryQuality.Hq));
        if (nqIncrease > 0)
            _historyStore.Append(Entry(nqIncrease, ProductionHistoryQuality.Nq));
    }

    /// <summary>
    /// Repairs gear between crafts when the host says it is needed. The game refuses repair
    /// while the crafting log is open, so the session is closed first and the client must
    /// leave its crafting stance; the next craft reopens the log. Returns a failure detail, or
    /// null when no repair was needed or the repair succeeded.
    /// </summary>
    private async Task<string?> MaintainGearAsync(CancellationToken cancellationToken)
    {
        if (_gearNeedsRepair is null || _repairGear is null || !_gearNeedsRepair(_gameStateProvider.GetState()))
        {
            return null;
        }

        await CloseSessionBestEffortAsync(cancellationToken).ConfigureAwait(false);
        var deadline = MonotonicClock.UtcNow + _options.CraftIdleTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _emergencyStop.ThrowIfTriggered();
            var state = _gameStateProvider.GetState();
            if (!state.IsInCrafting && !state.IsPreparingToCraft && !state.IsOccupied)
            {
                break;
            }
            if (MonotonicClock.UtcNow >= deadline)
            {
                return "制作笔记关不掉，没法修理装备。";
            }
            await DelayAsync(_options.PollInterval, cancellationToken).ConfigureAwait(false);
        }

        _logger?.Information("[NativeCraft] Gear needs maintenance (repair or materia extraction); handling it between crafts.");
        return await _repairGear(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A synthesis in progress (not the recipe note between two crafts).</summary>
    private static bool IsLeftoverSynthesis(GameState state)
        => state.IsInCrafting && !state.IsPreparingToCraft;

    /// <summary>The safety check; when taking over a running synthesis, "crafting" itself is not a blocker.</summary>
    private SecurityCheckResult CheckCanCraft(bool takingOver)
    {
        if (!takingOver && !_options.IgnoreFullBag)
            return _securityGuard.CheckCanCraft();
        var state = _gameStateProvider.GetState();
        if (takingOver)
            state = state with { IsInCrafting = false };
        if (_options.IgnoreFullBag && state.FreeInventorySlots == 0)
            state = state with { FreeInventorySlots = 1 };
        return _securityGuard.CheckCanCraft(state);
    }

    private async Task<bool> WaitForCraftIdleAsync(CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + _options.CraftIdleTimeout;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            _emergencyStop.ThrowIfTriggered();
            var state = _gameStateProvider.GetState();
            if (state.IsPreparingToCraft || (!state.IsInCrafting && !state.IsOccupied))
            {
                return true;
            }
            await DelayAsync(_options.PollInterval, cancellationToken).ConfigureAwait(false);
        }
        while (MonotonicClock.UtcNow < deadline);

        return false;
    }

    private async Task<(bool Success, string Detail, int TotalIncrease, int HqIncrease)> WaitForInventoryIncreaseAsync(
        InventorySnapshot before,
        uint itemId,
        bool requireHq,
        int expectedIncrease,
        CancellationToken cancellationToken)
    {
        var baseline = before.GetItemCount(itemId);
        var deadline = MonotonicClock.UtcNow + _options.InventoryObservationTimeout;
        var observedIncrease = 0;
        InventorySnapshot current;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            current = _inventoryProvider.GetSnapshot();
            if (!current.IsAvailable)
            {
                return (false, current.UnavailableReason ?? "读不到背包了。", 0, 0);
            }

            var observed = current.GetItemCount(itemId);
            observedIncrease = requireHq
                ? observed.Hq - baseline.Hq
                : observed.Total - baseline.Total;
            if (observedIncrease >= expectedIncrease)
            {
                return (true, string.Empty, observed.Total - baseline.Total, observed.Hq - baseline.Hq);
            }
            await DelayAsync(_options.PollInterval, cancellationToken).ConfigureAwait(false);
        }
        while (MonotonicClock.UtcNow < deadline);

        return (false,
            $"物品 {itemId} 应增加 {expectedIncrease} 个，实际增加 {observedIncrease} 个。",
            Math.Max(0, current.GetItemCount(itemId).Total - baseline.Total),
            Math.Max(0, current.GetItemCount(itemId).Hq - baseline.Hq));
    }

    /// <summary>Copies of the step's item in the bag, in the quality the step counts; null when unreadable.</summary>
    private int? OwnCount(PlanStep step)
    {
        var snapshot = _inventoryProvider.GetSnapshot();
        if (!snapshot.IsAvailable)
            return null;
        var count = snapshot.GetItemCount(step.ItemId);
        return step.RequireHq ? count.Hq : count.Total;
    }

    internal static readonly TimeSpan StatsSettleTime = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan StatsPoll = TimeSpan.FromMilliseconds(200);

    private static bool HasCraftingStats(GameState state)
        => state.Craftsmanship > 0 && state.Control > 0 && state.MaxCraftingPoints > 0;

    private async Task<GameState> WaitForCraftingStatsAsync(CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + StatsSettleTime;
        var state = _gameStateProvider.GetState();
        while (!HasCraftingStats(state) && MonotonicClock.UtcNow < deadline)
        {
            await Task.Delay(StatsPoll, cancellationToken).ConfigureAwait(false);
            state = _gameStateProvider.GetState();
        }

        if (HasCraftingStats(state))
            _logger?.Information($"[NativeCraft] Crafting attributes arrived after the job switch ({state.Craftsmanship}/{state.Control}/{state.MaxCraftingPoints}).");
        return state;
    }

    /// <summary>
    /// Records a rejection that happened before the synthesis started (no live executor result),
    /// so 诊断 → 制作记录 explains e.g. missing attributes or a failed preflight.
    /// </summary>
    private void RecordSetupFailure(PlanStep step, string reason)
    {
        if (_onOutcome is null)
            return;
        try
        {
            _onOutcome(new Ruri.Core.Models.CraftOutcomeRecord
            {
                Success = false,
                Source = "订单自动制作",
                RecipeId = step.RecipeId,
                ItemId = step.ItemId,
                FailureReason = reason,
            });
        }
        catch (Exception ex)
        {
            _logger?.Warning($"[NativeCraft] 制作记录写入失败：{ex.Message}");
        }
    }

    /// <summary>Why the attributes cannot be used, in words the player can act on.</summary>
    public static string MissingStatsReason(GameState state)
    {
        if (!state.IsLoggedIn)
            return "读不到角色制作属性（角色信息没有加载）。";
        var missing = new List<string>(3);
        if (state.Craftsmanship <= 0)
            missing.Add("作业精度");
        if (state.Control <= 0)
            missing.Add("加工精度");
        if (state.MaxCraftingPoints <= 0)
            missing.Add("制作力");
        return $"读不到角色制作属性：{string.Join("、", missing)}是 0。通常是这个职业身上没有装备（至少要装上主工具），换好装备并保存到套装后再试。";
    }

    private static Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        => delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, cancellationToken);

    private static CraftState BuildCraftState(
        PlanStep step,
        CraftRecipe recipe,
        GameState gameState) => new()
        {
            ItemId = step.ItemId,
            RecipeId = step.RecipeId,
            ClassJobId = recipe.ClassJobId,
            StatCraftsmanship = gameState.Craftsmanship,
            StatControl = gameState.Control,
            StatCP = gameState.MaxCraftingPoints,
            StatLevel = gameState.CurrentLevel,
            UnlockedManipulation = gameState.UnlockedManipulation,
            Specialist = gameState.Specialist,
            HasEnhancedGoodCondition = gameState.CurrentClassJobId == recipe.ClassJobId && gameState.HasEnhancedGoodCondition,
            CraftLevel = recipe.CraftLevel,
            CraftDurability = recipe.CraftDurability,
            CraftProgress = recipe.CraftProgress,
            CraftQualityMax = recipe.CraftQualityMax,
            CraftProgressDivider = recipe.CraftProgressDivider,
            CraftProgressModifier = recipe.CraftProgressModifier,
            CraftQualityDivider = recipe.CraftQualityDivider,
            CraftQualityModifier = recipe.CraftQualityModifier,
            CanHq = recipe.CanHq,
            RequireHq = step.RequireHq,
            IsExpert = recipe.IsExpert,
            ConditionFlags = recipe.ConditionFlags,
            IsCollectable = step.Collectable,
            RequiredQuality = recipe.RequiredQuality,
        };

    private static string DescribeCraftResult(CraftResult result) => result switch
    {
        CraftResult.FailedDurability => "耐久耗尽，制作失败",
        CraftResult.FailedMinQuality => "品质没达到要求",
        CraftResult.Cancelled => "制作已取消",
        CraftResult.Unsolvable => "找不到可行的制作方案",
        _ => "制作没有成功",
    };
}
