using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;
using Ruri.Fishing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Runs the complete fishing workflow while keeping provider transport separate from inventory
/// business success. A fish without a known world position is rejected.
/// </summary>
public sealed partial class FishingAutomationService : IFishingAutomationService
{
    private const string IntegrationName = "内置钓鱼";
    private const uint FisherClassJobId = 18;
    private static readonly TimeSpan DefaultInventoryTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultSpotAlertSettleDelay = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan JobReadyTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CleanupStopTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>How close (horizontally) the player must be to a snapped shore point before fishing starts.</summary>
    private const float ArrivalTolerance = 8f;

    /// <summary>Recorded stand points are exact player positions; arrive within this.</summary>
    private const float StandTolerance = 4f;

    /// <summary>Stand points tried per arrival before falling back to the map marker.</summary>
    private const int MaxStandAttempts = 4;

    /// <summary>A spot-alert relocation picks a stand point at least this far from the current one.</summary>
    private const float RelocateDistance = 10f;

    /// <summary>Closer than this to a target counts as standing on it (no walk).</summary>
    private const float AlreadyThereDistance = 1.5f;

    private const uint SpearfishSpotFlag = 1u << 31;

    /// <summary>A spearfishing window closes by itself within a minute; nothing else can be done before.</summary>
    private static readonly TimeSpan SpearWindowCloseTimeout = TimeSpan.FromSeconds(75);

    private readonly Dictionary<uint, SpearfishPatrol> _spearPatrols = [];

    /// <summary>Extra 3D paths tried when the first trip to a shadow position ends off it.</summary>
    private const int MaxSpearDiveAttempts = 2;

    /// <summary>Baits stocked per wanted fish, and the floor/ceiling of that stock.</summary>
    private const int BaitPerFish = 5;
    private const int MinimumBait = 20;
    private const int MaximumBait = 999;
    private static readonly TimeSpan DefaultMaxWindowWait = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan WindowPollInterval = TimeSpan.FromSeconds(5);

    private readonly IFishingDataProvider _dataProvider;
    private readonly INavigator _navigator;
    private readonly IExternalFishingService _fishingProvider;
    private readonly IInventoryProvider _inventoryProvider;
    private readonly IExternalPurchaseService? _purchaseService;
    private readonly IGameStateProvider? _gameStateProvider;
    private readonly IClassJobSwitcher? _jobSwitcher;
    private readonly ILogger _logger;
    private readonly Func<global::Ruri.Core.Models.GatherCompletionDestination>? _getReturnDestination;
    private readonly Func<global::Ruri.Core.Models.GatherCompletionDestination, CancellationToken, Task<LifestreamReturnResult>>? _returnAfterGather;
    private readonly Func<CancellationToken, Task<bool>>? _isInOceanFishing;
    private readonly object _sync = new();
    private IntegrationStatus _status = IntegrationStatus.Unavailable(
        IntegrationName, "钓鱼功能还没检测。");
    private CancellationTokenSource? _activeCancellation;
    private bool _baitPurchaseActive;
    private bool _disposed;

    /// <summary>How long a catch may take to appear in the inventory after the fisher stops.</summary>
    internal TimeSpan InventoryVerificationTimeout { get; init; } = DefaultInventoryTimeout;

    /// <summary>Inventory wait after a run that ended on a fault (only catches landed right before it).</summary>
    internal TimeSpan FailedRunInventoryTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Pause after relocating for a spot alert before the preset is restarted.</summary>
    internal TimeSpan SpotAlertSettleDelay { get; init; } = DefaultSpotAlertSettleDelay;

    /// <summary>Wall clock for fish windows (weather/time are real-time based).</summary>
    internal Func<DateTimeOffset> UtcNow { get; init; } = () => DateTimeOffset.UtcNow;

    /// <summary>A closed window that opens within this is waited for at the spot; later ones reject the order.</summary>
    internal TimeSpan MaxWindowWait { get; init; } = DefaultMaxWindowWait;

    /// <summary>Optional: makes sure a fish's folklore tome is read; returns why not, or null.</summary>
    public Func<uint, CancellationToken, Task<string?>>? EnsureFolklore { get; set; }

    public FishingAutomationService(
        IFishingDataProvider dataProvider,
        INavigator navigator,
        IExternalFishingService fishingProvider,
        IInventoryProvider inventoryProvider,
        IExternalPurchaseService? purchaseService,
        IGameStateProvider? gameStateProvider,
        ILogger logger,
        IClassJobSwitcher? jobSwitcher = null,
        Func<global::Ruri.Core.Models.GatherCompletionDestination>? getReturnDestination = null,
        Func<global::Ruri.Core.Models.GatherCompletionDestination, CancellationToken, Task<LifestreamReturnResult>>? returnAfterGather = null,
        Func<CancellationToken, Task<bool>>? isInOceanFishing = null)
    {
        _isInOceanFishing = isInOceanFishing;
        _dataProvider = dataProvider ?? throw new ArgumentNullException(nameof(dataProvider));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _fishingProvider = fishingProvider ?? throw new ArgumentNullException(nameof(fishingProvider));
        _inventoryProvider = inventoryProvider ?? throw new ArgumentNullException(nameof(inventoryProvider));
        _purchaseService = purchaseService;
        _gameStateProvider = gameStateProvider;
        _jobSwitcher = jobSwitcher;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _getReturnDestination = getReturnDestination;
        _returnAfterGather = returnAfterGather;
    }

    public IntegrationStatus GetStatus() => Volatile.Read(ref _status);

    public async Task<IntegrationStatus> ProbeAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        try
        {
            var data = await _dataProvider.ProbeAsync(cancellationToken).ConfigureAwait(false);
            if (!data.IsAvailable)
                return Publish(IntegrationStatus.Unavailable(
                    IntegrationName, data.Detail ?? "读不到鱼类数据。"));
            var provider = await _fishingProvider.ProbeAsync(cancellationToken).ConfigureAwait(false);
            if (!provider.IsAvailable)
                return Publish(IntegrationStatus.Unavailable(
                    IntegrationName, provider.Detail ?? "内置钓鱼不可用。", provider.Version));
            return Publish(IntegrationStatus.Available(
                IntegrationName,
                provider.IsBusy,
                provider.Version,
                "鱼类数据和内置钓鱼已就绪。"));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Fishing] Workflow probe failed.");
            return Publish(IntegrationStatus.Unavailable(
                IntegrationName, $"检测钓鱼功能失败：{ex.GetType().Name}: {ex.Message}"));
        }
    }

    public async Task<ExternalRunResult> ExecuteFishingOrderAsync(
        uint itemId,
        int quantity,
        FishingExecutionOptions options,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (itemId == 0 || quantity <= 0)
            return ExternalRunResult.Rejected("钓鱼需要有效的鱼和数量。");
        if (options == null)
            return ExternalRunResult.Rejected("缺少钓鱼执行设置。");

        CancellationTokenSource activeCancellation;
        lock (_sync)
        {
            if (_activeCancellation != null)
                return ExternalRunResult.Rejected("已经有钓鱼任务在进行。");
            activeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeCancellation = activeCancellation;
        }
        cancellationToken = activeCancellation.Token;

        var dispatched = false;
        try
        {
            var status = await ProbeAsync(cancellationToken).ConfigureAwait(false);
            if (!status.IsAvailable)
                return ExternalRunResult.Rejected(status.Detail ?? "钓鱼功能不可用。");
            if (status.IsBusy)
                return ExternalRunResult.Rejected("内置钓鱼已经在运行。");

            // On the ocean fishing boat the player is already where the fish are: no travel,
            // bait comes from the deck vendor, and the duty condition is expected.
            var onBoat = _isInOceanFishing != null
                && await _isInOceanFishing(cancellationToken).ConfigureAwait(false);
            var location = await _dataProvider.GetFishLocationAsync(
                    new FishLocationQuery(itemId), cancellationToken)
                .ConfigureAwait(false);
            if ((!location.Success || location.Snapshot == null) && !onBoat)
                return ExternalRunResult.Rejected(location.Detail ?? "找不到这条鱼的钓场。");

            var snapshot = location.Snapshot
                ?? new FishLocationSnapshot(itemId, $"Item {itemId}", 0, string.Empty, null, []);
            if (onBoat)
                _logger.Information($"[Fishing] On the ocean fishing boat: fishing item {itemId} in place.");
            if (_jobSwitcher is not null)
            {
                _logger.Information($"[Fishing] Ensuring Fisher class/job {FisherClassJobId} before bait preparation.");
                var fisherReady = await _jobSwitcher
                    .EnsureClassJobAsync(FisherClassJobId, cancellationToken)
                    .ConfigureAwait(false);
                if (!fisherReady)
                {
                    _logger.Warning($"[Fishing] Fisher class/job {FisherClassJobId} could not be verified; fishing was not started.");
                    return ExternalRunResult.Rejected(
                        $"钓鱼需要捕鱼人（职业 {FisherClassJobId}），自动切换职业没有成功。");
                }

                if (!onBoat && !await WaitForFishingJobReadyAsync(cancellationToken).ConfigureAwait(false))
                {
                    _logger.Warning("[Fishing] Fisher job was selected but the client did not become ready; fishing was not started.");
                    return ExternalRunResult.Indeterminate(
                        "已切到捕鱼人，但等待游戏就绪超时。");
                }

                _logger.Information($"[Fishing] Fisher class/job {FisherClassJobId} confirmed.");
            }
            else
            {
                _logger.Warning("[Fishing] No class/job switcher is configured; using the current job without verification.");
            }

            // Legendary fish need their folklore tome read first (bought with scrips if needed).
            if (EnsureFolklore is { } ensureFolklore
                && await ensureFolklore(itemId, cancellationToken).ConfigureAwait(false) is { } folkloreProblem)
                return ExternalRunResult.Rejected(folkloreProblem);

            // Spearfishing needs its unlock quest and a 渔叉 in the off hand: say so before travelling.
            if (_fishingProvider is IFishingPositionService blockers
                && await blockers.FindBlockerAsync(itemId, cancellationToken).ConfigureAwait(false) is { } blocker)
                return ExternalRunResult.Rejected($"不能刺“{snapshot.Name}”：{blocker}，没有出发。");

            // A preset fishes with its own bait (and others in its nested methods): stock those
            // instead of the fish database's bait.
            if (_fishingProvider is IFishingPositionService planBaits && planBaits.PlanBaits(itemId) is { Count: > 0 } presetBaits)
            {
                var extra = presetBaits.Skip(1).Concat(snapshot.AdditionalBaitIds).Where(id => id != presetBaits[0]).Distinct().ToArray();
                _logger.Information($"[Fishing] Preset baits for item {itemId}: {string.Join(", ", presetBaits)}.");
                snapshot = snapshot with { InitialBaitId = presetBaits[0], InitialBaitName = string.Empty, AdditionalBaitIds = extra };
            }

            var baitResult = onBoat
                ? ExternalRunResult.Completed("出海垂钓：鱼饵由船上提供。")
                : await PrepareBaitAsync(snapshot, quantity, options, cancellationToken)
                    .ConfigureAwait(false);
            if (baitResult.Disposition != ExternalRunDisposition.Completed)
                return baitResult;

            _logger.Information("[Fishing] Bait preparation completed; resolving navigation and starting the built-in fisher.");

            var before = _inventoryProvider.GetSnapshot();
            if (!before.IsAvailable)
                return ExternalRunResult.Rejected(
                    before.UnavailableReason ?? "开钓前读不到背包。");

            var spot = snapshot.BestSpot;
            var hasWorldPosition = !onBoat && spot?.HasWorldPosition == true;
            FishingPositionChoice? standPoint = null;
            var spearPatrol = onBoat ? null : CreateSpearPatrol(spot);

            // A fish with weather/time conditions only bites inside its window: going there
            // early (or late) just burns bait until the run times out.
            var window = onBoat ? null : spot?.Window;
            if (window is { } w && !IsWindowOpen(w))
            {
                if (w.Start is not { } opens)
                    return ExternalRunResult.Rejected(
                        $"{snapshot.Name} 近期没有可钓的时间窗（天气/时间条件不满足），没有出发。");
                var untilOpen = opens - UtcNow();
                if (untilOpen > MaxWindowWait)
                    return ExternalRunResult.Rejected(
                        $"{snapshot.Name} 现在钓不到，下一个时间窗 {opens.ToLocalTime():MM-dd HH:mm} 开始"
                        + $"（还要 {Math.Ceiling(untilOpen.TotalMinutes):0} 分钟），没有出发。");
                _logger.Information($"[Fishing] Window for item {itemId} opens at {opens:O}; travelling now and waiting there.");
            }

            if (onBoat)
            {
                // Nothing to travel to.
            }
            else if (hasWorldPosition)
            {
                var position = ToVector3(spot!.WorldPositions[0]);
                var currentTerritory = _gameStateProvider?.GetState().TerritoryId ?? spot.TerritoryId;
                var needsAreaTravel = currentTerritory != 0
                    && spot.TerritoryId != 0
                    && currentTerritory != spot.TerritoryId;
                _logger.Information(
                    $"[Fishing] Navigation: currentTerritory={currentTerritory}, "
                    + $"spotTerritory={spot.TerritoryId}, needsAreaTravel={needsAreaTravel}, "
                    + $"position={position}, spotName='{spot.TerritoryName}'.");
                var hasClosestAetheryte = spot.ClosestAetheryteId != 0
                    && !string.IsNullOrWhiteSpace(spot.ClosestAetheryteName);
                // With the built-in fisher the last leg (aetheryte → stand point) is its own
                // mounted/flying move below, so only get into the zone here: a vnavmesh ground
                // path from the aetheryte walked the whole way (2026-10-22, 遗产之地).
                var positionService = _fishingProvider as IFishingPositionService;
                var alreadyInZone = positionService != null
                    && spot.TerritoryId != 0
                    && _gameStateProvider?.GetState().TerritoryId == spot.TerritoryId;
                var teleported = positionService != null && hasClosestAetheryte && !alreadyInZone
                    ? await _navigator.TeleportToAetheryte(
                        spot.ClosestAetheryteId,
                        spot.ClosestAetheryteName,
                        spot.TerritoryId,
                        cancellationToken).ConfigureAwait(false)
                    : null;
                var travelled = alreadyInZone
                    ? true
                    : teleported is { } teleportOk
                    ? teleportOk
                    : hasClosestAetheryte
                    ? await _navigator.TravelViaAetheryte(
                        spot.ClosestAetheryteId,
                        spot.ClosestAetheryteName,
                        spot.TerritoryId,
                        position,
                        cancellationToken: cancellationToken).ConfigureAwait(false)
                    : needsAreaTravel
                        ? await _navigator.TravelToArea(
                        string.IsNullOrWhiteSpace(spot.TerritoryName)
                            ? spot.TerritoryId.ToString()
                            : spot.TerritoryName,
                        position,
                        cancellationToken: cancellationToken).ConfigureAwait(false)
                        : await _navigator.TravelTo(position, cancellationToken: cancellationToken)
                            .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var mode = alreadyInZone
                    ? "已在该区域"
                    : teleported != null
                    ? "TeleportToAetheryte/native"
                    : hasClosestAetheryte
                    ? "TravelViaAetheryte/native"
                    : needsAreaTravel
                        ? "TravelToArea/native"
                        : "TravelTo/vnavmesh";
                if (!travelled)
                {
                    // The teleport can succeed while the local path to the first position fails;
                    // in the spot's zone the other positions are still worth trying from here.
                    var arrivedTerritory = _gameStateProvider?.GetState().TerritoryId ?? 0;
                    var inZone = (spot.TerritoryId != 0 && arrivedTerritory == spot.TerritoryId)
                                 || (!hasClosestAetheryte && !needsAreaTravel);
                    if (_fishingProvider is not IFishingPositionService || !inZone)
                        return ExternalRunResult.Rejected($"没到钓场“{spot.Name}”：导航失败（{mode}），没有开钓。");
                    _logger.Warning($"[Fishing] Navigation ({mode}) to {position} failed inside the spot's zone; trying the spot's other positions.");
                }

                // Walk to a recorded stand point (or, without one, the shore nearest the map
                // marker), get off the mount, face the water and check that Cast is usable.
                // Fishing only starts once the player is really there.
                // Spearfishing: go down to the recorded shadow positions, one after the other.
                var standResult = spearPatrol != null
                    ? await ReachNextSpearPointAsync(itemId, spot, spearPatrol, cancellationToken).ConfigureAwait(false)
                    : await ReachFishingPositionAsync(itemId, spot, avoid: null, cancellationToken).ConfigureAwait(false);
                if (standResult.Failure is { } failure)
                    return failure;
                standPoint = standResult.Choice;
            }
            else
            {
                _logger.Error($"[Fishing] Fish data has no world position for item {itemId}; cannot navigate.");
                return ExternalRunResult.Rejected("鱼类数据没有该鱼的钓场坐标，无法前往。");
            }

            var providerOptions = options with { InitialBaitId = snapshot.InitialBaitId };
            // A fishing spot can go "on alert" after a few catches (LogMessage 3516/5517/5518:
            // "……警惕……换个位置"), which stops the fisher with the target unmet. Moving a few
            // meters and starting again clears it, so the whole dispatch-monitor-verify cycle
            // runs in a retry loop that relocates on that condition.
            const int MaxSpotAlertRetries = 3;
            var spotPosition = hasWorldPosition ? standPoint?.Position ?? ToVector3(spot!.WorldPositions[0]) : (Vector3?)null;

            if (window is { Start: { } windowStart } && !IsWindowOpen(window))
            {
                // Already at the water: wait here for the window instead of casting into nothing.
                while (UtcNow() < windowStart)
                {
                    var left = windowStart - UtcNow();
                    OperationProgress.Report($"钓鱼：等 {snapshot.Name} 的时间窗（{windowStart.ToLocalTime():HH:mm} 开始，还剩 {Math.Ceiling(left.TotalMinutes):0} 分钟）");
                    await Task.Delay(left < WindowPollInterval ? left : WindowPollInterval, cancellationToken).ConfigureAwait(false);
                }
            }

            var windowEnd = window?.End;
            for (var attempt = 1; ; attempt++)
            {
                var attemptBefore = _inventoryProvider.GetSnapshot();
                if (!attemptBefore.IsAvailable)
                    return ExternalRunResult.Rejected(
                        attemptBefore.UnavailableReason ?? "开钓前读不到背包。");

                var remainingQuantity = Math.Max(
                    0,
                    quantity - Math.Max(0, attemptBefore.GetItemCount(itemId).Total - before.GetItemCount(itemId).Total));
                if (remainingQuantity == 0)
                {
                    var doneVerification = await WaitForInventoryIncreaseAsync(
                            before, itemId, quantity, cancellationToken)
                        .ConfigureAwait(false);
                    await RememberStandPointAsync(spot, onBoat, cancellationToken).ConfigureAwait(false);
                    var doneReturn = await RunPostCatchReturnAsync(cancellationToken).ConfigureAwait(false);
                    return ExternalRunResult.Completed(doneVerification.Detail + doneReturn);
                }

                if (windowEnd is { } closes && UtcNow() >= closes)
                    return ExternalRunResult.Indeterminate(
                        $"{snapshot.Name} 的时间窗已结束（{closes.ToLocalTime():HH:mm}），还差 {remainingQuantity} 条，已停止。");

                _logger.Information(
                    $"[Fishing] Starting the built-in fisher for item {itemId}, quantity {remainingQuantity} "
                    + $"(attempt {attempt}), spot {spot?.SpotId ?? 0}, bait {providerOptions.InitialBaitId}.");

                var beforeCount = attemptBefore.GetItemCount(itemId).Total;
                var targetCount = beforeCount + remainingQuantity;
                _logger.Information(
                    $"[Fishing] Inventory monitor: itemId={itemId}, before={beforeCount}, target={targetCount}.");

                using var stopEarly = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var windowClosed = false;
                var bagFull = false;
                // Progress in order terms (caught/wanted), not the raw bag count the monitor
                // compares against: "目标 27" for a one-fish order read like a quantity bug.
                var caughtBefore = Math.Max(0, beforeCount - before.GetItemCount(itemId).Total);
                OperationProgress.Report(attempt == 1
                    ? $"钓鱼：{snapshot.Name} 开钓（0/{quantity}）"
                    : $"钓鱼：{snapshot.Name} 第 {attempt} 次开钓（{caughtBefore}/{quantity}）");
                var monitorTask = Task.Run(async () =>
                {
                    try
                    {
                        var lastSeen = beforeCount;
                        while (!stopEarly.Token.IsCancellationRequested)
                        {
                            await Task.Delay(500, stopEarly.Token).ConfigureAwait(false);
                            var current = ReadItemTotal(itemId).Total;
                            if (current > lastSeen)
                            {
                                // A catch is the only real progress signal while the fisher
                                // waits for bites.
                                lastSeen = current;
                                OperationProgress.Report(
                                    $"钓鱼：{snapshot.Name} {caughtBefore + current - beforeCount}/{quantity}");
                            }
                            if (options.MinimumFreeSlots > 0 && current < targetCount
                                && _inventoryProvider.GetSnapshot() is { IsAvailable: true } bag && bag.EmptySlots <= options.MinimumFreeSlots)
                            {
                                _logger.Information($"[Fishing] {bag.EmptySlots} bag slots left; stopping the fisher.");
                                bagFull = true;
                                await _fishingProvider.StopAsync(stopEarly.Token).ConfigureAwait(false);
                                return;
                            }

                            if (windowEnd is { } end && current < targetCount && UtcNow() >= end)
                            {
                                _logger.Information($"[Fishing] Window for item {itemId} closed at {end:O}; stopping the fisher.");
                                windowClosed = true;
                                await _fishingProvider.StopAsync(stopEarly.Token).ConfigureAwait(false);
                                return;
                            }
                            if (current >= targetCount)
                            {
                                _logger.Information(
                                    $"[Fishing] Target reached (have {current}, needed {targetCount}); "
                                    + "stopping the fisher early.");
                                await _fishingProvider.StopAsync(stopEarly.Token).ConfigureAwait(false);
                                return;
                            }
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        _logger.Warning($"[Fishing] Inventory monitor stopped: {ex.Message}");
                    }
                }, stopEarly.Token);

                dispatched = true;
                if (spearPatrol != null && _fishingProvider is IFishingPositionService spearProvider)
                    spearProvider.SetSpearPositions(spot!.WorldPositions
                        .Where(p => p.Kind == FishingPositionKind.Node).Select(ToVector3).ToArray());
                var run = await _fishingProvider.ExecuteFishingAsync(
                        itemId, remainingQuantity, providerOptions, cancellationToken)
                    .ConfigureAwait(false);

                stopEarly.Cancel();
                try { await monitorTask.ConfigureAwait(false); } catch { }
                if (run.Disposition != ExternalRunDisposition.Completed)
                {
                    // The provider reports failure/indeterminate; make sure the rod is put away so a
                    // failed run cannot leave an unattended session fishing.
                    _logger.Warning(
                        $"[Fishing] Provider returned {run.Disposition}; ensuring the fisher is stopped.");
                    try
                    {
                        await _fishingProvider.StopAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception stopEx)
                    {
                        _logger.Warning($"[Fishing] Stop after provider failure also failed: {stopEx.Message}");
                    }
                }

                // A catch shows up in the bags a moment after it is landed. After a run that
                // ended on a fault there is nothing to wait for beyond that moment; waiting the
                // full timeout left the order looking stuck for 15 s before relocating.
                var verification = await WaitForInventoryIncreaseAsync(
                        before, itemId, quantity, CancellationToken.None,
                        run.Disposition == ExternalRunDisposition.Completed ? InventoryVerificationTimeout : FailedRunInventoryTimeout)
                    .ConfigureAwait(false);
                var speared = _fishingProvider is IFishingPositionService spearedSource
                    ? spearedSource.TakeSpearedPositions()
                    : [];
                foreach (var used in speared)
                    spearPatrol?.Record(used, SpearStopOutcome.Spent);

                if (verification.Success)
                {
                    if (spearPatrol != null)
                        await WaitForSpearWindowAsync(cancellationToken).ConfigureAwait(false);

                    // Inventory-confirmed catch: run the post-gather return (same convenience
                    // flow as gathering). A return failure never downgrades the confirmed catch.
                    await RememberStandPointAsync(spot, onBoat, cancellationToken).ConfigureAwait(false);
                    var returnDetail = await RunPostCatchReturnAsync(cancellationToken).ConfigureAwait(false);
                    return ExternalRunResult.Completed(verification.Detail + returnDetail);
                }

                if (bagFull)
                    return ExternalRunResult.Indeterminate($"背包快满了，先停：{verification.Detail}");
                if (windowClosed)
                    return ExternalRunResult.Indeterminate(
                        $"{snapshot.Name} 的时间窗已结束，{verification.Detail}");

                // The fisher stopped without meeting the target. When it reported that it could not
                // cast (spot alert), relocate a few meters and retry instead of failing the order.
                // The catch count needs a fresh snapshot: attemptBefore is this attempt.s baseline.
                var attemptAfter = _inventoryProvider.GetSnapshot();
                var caughtThisAttempt = attemptAfter.IsAvailable
                    ? Math.Max(0, attemptAfter.GetItemCount(itemId).Total - beforeCount)
                    : 0;
                // Spearfishing: nothing (more) to spear around this position. Only some of the spot's
                // positions are up at a time, so search the others before giving up.
                if (spearPatrol != null && spotPosition is { } searched
                    && SpearfishReport.Classify(run.Detail) is { } classified)
                {
                    var outcome = speared.Count > 0 || caughtThisAttempt > 0 ? SpearStopOutcome.Spent : classified;
                    if (speared.Count == 0)
                        spearPatrol.Record(searched, outcome, outcome is SpearStopOutcome.NotOpened or SpearStopOutcome.Refused ? run.Detail : null);
                    if (caughtThisAttempt > 0)
                        spearPatrol.NoteCatch();
                    _logger.Information(
                        $"[Fishing] Spearfish stop {searched:0.0} of spot {spot!.SpotId} ended ({outcome}, {speared.Count} points, caught {caughtThisAttempt}): "
                        + $"{run.Detail} Searching the spot's other positions.");
                    OperationProgress.Report(
                        $"钓鱼：{snapshot.Name} 换下一个鱼影位置（{quantity - remainingQuantity + caughtThisAttempt}/{quantity}）");
                    var nextPoint = await ReachNextSpearPointAsync(itemId, spot, spearPatrol, cancellationToken).ConfigureAwait(false);
                    if (nextPoint.Choice is { } nextChoice)
                    {
                        spotPosition = nextChoice.Position;
                        continue;
                    }

                    return ExternalRunResult.Indeterminate(
                        $"刺鱼“{snapshot.Name}”没刺够，钓场“{spot.Name}”停止搜索：{spearPatrol.Describe()}；{verification.Detail}。");
                }

                // "无法抛竿" with nothing caught usually means this stand point is not at the
                // water after all; another recorded point is worth a try then too.
                var hasOtherStand = spot?.WorldPositions.Count(p => p.Kind == FishingPositionKind.Stand) > 1;
                var isSpotAlertPattern = run.Detail?.Contains("警惕", StringComparison.Ordinal) == true
                                         || ((caughtThisAttempt > 0 || hasOtherStand)
                                             && run.Detail?.Contains("无法抛竿", StringComparison.Ordinal) == true);
                if (!isSpotAlertPattern || attempt > MaxSpotAlertRetries || spotPosition is null)
                    return ExternalRunResult.Indeterminate(
                        $"{run.Detail}；{verification.Detail}"
                        + $"（第 {attempt} 次尝试后仍未钓够；"
                        + (isSpotAlertPattern ? "钓点警惕重试已达上限。" : "钓鱼提前停止且库存未达标。")
                        + "）");

                _logger.Warning(
                    $"[Fishing] Spot alert suspected (caught {caughtThisAttempt} of {remainingQuantity} "
                    + $"this attempt); relocating and retrying ({attempt}/{MaxSpotAlertRetries}).");

                // Move to another recorded stand point at least RelocateDistance away (GBR's
                // choice), or without one to a random point 10-15m off along the shore, and wait
                // for the fish to calm down before casting again.
                var moved = await RelocateAsync(itemId, spot!, spotPosition.Value, cancellationToken).ConfigureAwait(false);
                if (moved.Failure is { } relocateFailure)
                    return relocateFailure;
                if (moved.Choice is { } next)
                    spotPosition = next.Position;

                await Task.Delay(SpotAlertSettleDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return await StopAfterCancellationAsync(dispatched).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Fishing] Workflow execution failed.");
            return dispatched
                ? ExternalRunResult.Indeterminate($"钓鱼结果无法确认：{ex.GetType().Name}: {ex.Message}")
                : ExternalRunResult.Rejected($"钓鱼失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_activeCancellation, activeCancellation))
                    _activeCancellation = null;
            }
            activeCancellation.Dispose();
        }
    }

    public async Task<ExternalRunResult> StopAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using var stopCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stopCancellation.CancelAfter(CleanupStopTimeout);
        var stopToken = stopCancellation.Token;
        var baitPurchaseActive = false;
        CancellationTokenSource? activeCancellation;
        lock (_sync)
        {
            baitPurchaseActive = _baitPurchaseActive;
            activeCancellation = _activeCancellation;
        }

        // Only stop what this workflow currently owns, so cancelling an unrelated order never
        // reels in a fishing session the player started by hand.
        if (activeCancellation is null && !baitPurchaseActive)
            return ExternalRunResult.Cancelled("当前没有钓鱼任务。");

        try
        {
            activeCancellation?.Cancel();
            _navigator.Stop();
            ExternalRunResult? baitStop = null;
            if (baitPurchaseActive && _purchaseService != null)
            {
                _logger.Information("[Fishing] Stopping the active bait purchase before fishing cleanup.");
                try
                {
                    baitStop = await _purchaseService.StopAsync(stopToken)
                        .WaitAsync(stopToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "[Fishing] Bait purchase stop failed; continuing fishing cleanup.");
                    baitStop = ExternalRunResult.Indeterminate(
                        $"停止鱼饵购买失败：{ex.GetType().Name}: {ex.Message}");
                }
            }

            var provider = await _fishingProvider.StopAsync(stopToken)
                .WaitAsync(stopToken)
                .ConfigureAwait(false);
            return provider.Disposition == ExternalRunDisposition.Cancelled && baitStop == null
                ? provider
                : ExternalRunResult.Indeterminate(
                    string.Join(
                        " ",
                        new[] { baitStop?.Detail, provider.Detail }
                            .Where(detail => !string.IsNullOrWhiteSpace(detail)))
                    is { Length: > 0 } detail
                        ? detail
                        : "没能确认钓鱼已完全停下。");
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Fishing] Stop failed.");
            return ExternalRunResult.Indeterminate($"停止钓鱼失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? activeCancellation;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            activeCancellation = _activeCancellation;
            Volatile.Write(ref _status, IntegrationStatus.Unavailable(
                IntegrationName, "钓鱼功能已关闭。", _status.Version));
        }
        activeCancellation?.Cancel();
    }

    /// <summary>
    /// Every cast uses a bait, and most casts land something else (off-tug bites, mooch fish,
    /// predators), so one bait per wanted fish runs out after the first miss. Stock up to
    /// <see cref="BaitTarget"/> for the target's bait and <see cref="MinimumBait"/> for each
    /// predator bait. A failed top-up only blocks fishing when there is no bait (and no
    /// Versatile Lure) at all.
    /// </summary>
    private async Task<ExternalRunResult> PrepareBaitAsync(
        FishLocationSnapshot snapshot,
        int quantity,
        FishingExecutionOptions options,
        CancellationToken cancellationToken)
    {
        if (snapshot.InitialBaitId == 0 && snapshot.AdditionalBaitIds.Count == 0)
            return ExternalRunResult.Completed("这条鱼不需要准备鱼饵。");

        var notes = new List<string>();
        var baits = new List<(uint Id, string Name, int Wanted)>();
        if (snapshot.InitialBaitId != 0)
            baits.Add((snapshot.InitialBaitId, snapshot.InitialBaitName, BaitTarget(quantity)));
        foreach (var id in snapshot.AdditionalBaitIds.Where(id => id != 0 && id != snapshot.InitialBaitId).Distinct())
            baits.Add((id, string.Empty, MinimumBait));

        foreach (var (baitId, baitName, wanted) in baits)
        {
            var result = await StockBaitAsync(baitId, baitName, wanted, options, cancellationToken).ConfigureAwait(false);
            if (result.Disposition != ExternalRunDisposition.Completed)
                return result;
            notes.Add(result.Detail ?? string.Empty);
        }

        return ExternalRunResult.Completed(string.Join(" ", notes));
    }

    internal static int BaitTarget(int quantity)
        => (int)Math.Clamp((long)quantity * BaitPerFish, MinimumBait, MaximumBait);

    private async Task<ExternalRunResult> StockBaitAsync(
        uint baitId,
        string baitName,
        int wanted,
        FishingExecutionOptions options,
        CancellationToken cancellationToken)
    {
        var inventory = _inventoryProvider.GetSnapshot();
        if (!inventory.IsAvailable)
            return ExternalRunResult.Rejected(
                inventory.UnavailableReason ?? "准备鱼饵前读不到背包。");
        var current = CountBait(inventory, baitId);
        var missing = Math.Max(0, wanted - current);
        if (missing == 0)
            return ExternalRunResult.Completed($"鱼饵 {baitId}：背包里有 {current} 个。");

        // With some bait (or the Versatile Lure the fisher falls back to) a failed top-up is
        // only a warning; with none fishing cannot start.
        var canFishAnyway = current > 0 || CountBait(inventory, Ruri.Fishing.FishingItems.VersatileLure) > 0;
        var allowed = Ruri.Core.Execution.BaitPurchases.Allow(baitId, missing);
        if (allowed < missing)
        {
            _logger.Information($"[Fishing] Bait {baitId}: {allowed} of {missing} may be bought in this run (have {current}).");
            if (allowed <= 0)
                return canFishAnyway
                    ? ExternalRunResult.Completed($"鱼饵 {baitId}：这次不买，先用现有的钓。")
                    : ExternalRunResult.Rejected($"鱼饵 {baitId} 一个都没有，这次不买（超过花费上限）。");
            missing = allowed;
        }

        if (_purchaseService == null)
        {
            return canFishAnyway
                ? ExternalRunResult.Completed($"鱼饵 {baitId}：只有 {current} 个，没有购买服务，先用现有的钓。")
                : ExternalRunResult.Rejected($"鱼饵 {baitId} 还差 {missing} 个，且没有可用的购买服务。");
        }

        _logger.Information(
            $"[Fishing] Preparing bait: {baitName} (ItemId={baitId}) x{missing} (have {current}, want {wanted}), Source={options.BaitSource}.");
        ExternalRunResult purchased;
        lock (_sync)
            _baitPurchaseActive = true;
        try
        {
            purchased = await _purchaseService.ExecutePurchaseAsync(
                    baitId,
                    missing,
                    options.BaitSource,
                    isHq: false,
                    maxUnitPrice: options.BaitMaxUnitPrice,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
                _baitPurchaseActive = false;
        }

        // Stopped mid-purchase: report what the purchase reported, never carry on to fishing.
        if (cancellationToken.IsCancellationRequested)
            return purchased.Disposition == ExternalRunDisposition.Completed
                ? ExternalRunResult.Indeterminate("刚买完鱼饵钓鱼就被停止了。")
                : purchased;
        var after = _inventoryProvider.GetSnapshot();
        var increase = after.IsAvailable ? after.GetItemCount(baitId).Total - current : 0;
        if (purchased.Disposition == ExternalRunDisposition.Completed && increase >= missing)
            return ExternalRunResult.Completed("鱼饵已买到并确认在背包。");

        if (canFishAnyway || increase > 0)
        {
            _logger.Warning(
                $"[Fishing] Bait {baitId} top-up was not confirmed ({purchased.Disposition}: {purchased.Detail}); "
                + $"fishing with {current + Math.Max(0, increase)} in the bags.");
            return ExternalRunResult.Completed($"鱼饵 {baitId}：补货没确认到账，先用现有的钓。");
        }

        return purchased.Disposition == ExternalRunDisposition.Completed
            ? ExternalRunResult.Indeterminate("鱼饵购买结束，但背包里没看到数量增加。")
            : purchased;
    }

    private int CountBait(InventorySnapshot inventory, uint baitId)
    {
        var snapshotCount = inventory.GetItemCount(baitId).Total;
        if (_inventoryProvider is not ILiveInventoryItemCounter liveCounter
            || !liveCounter.TryGetLiveItemCount(baitId, out var liveCount))
            return snapshotCount;
        if (liveCount.Total != snapshotCount)
        {
            _logger.Warning(
                $"[Fishing] Bait inventory count mismatch for ItemId={baitId}: "
                + $"Snapshot={snapshotCount}, Live={liveCount.Total}, LiveHq={liveCount.Hq}; using live count.");
        }

        return liveCount.Total;
    }

    private async Task<(bool Success, string Detail)> WaitForInventoryIncreaseAsync(
        InventorySnapshot before,
        uint itemId,
        int quantity,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        var baseline = before.GetItemCount(itemId).Total;
        var deadline = MonotonicClock.UtcNow + (timeout ?? InventoryVerificationTimeout);
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = ReadItemTotal(itemId);
            if (!current.IsAvailable)
                return (false, current.UnavailableReason ?? "钓鱼后读不到背包。");
            var increase = current.Total - baseline;
            if (increase >= quantity)
                return (true, $"钓鱼确认到手 {increase} 个（物品 {itemId}）。");
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        var have = ReadItemTotal(itemId);
        return (false, $"背包里只多了 {Math.Max(0, have.Total - baseline)}/{quantity} 条（物品 {itemId}）");
    }

    /// <summary>
    /// After the zone travel: get the player to a place where Cast works. Recorded stand points
    /// are tried in order (walk there, confirm the player is within <see cref="StandTolerance"/>,
    /// dismount, face the recorded direction, check Cast); without a working one, the map marker
    /// (centre of the water, height unknown) is snapped to the nearest shore on the navmesh.
    /// Fails with "没到钓场" when nothing works, so fishing never starts away from the water.
    /// Without a position service (another fishing provider) the navigator's answer is trusted.
    /// </summary>
    private async Task<(FishingPositionChoice? Choice, ExternalRunResult? Failure)> ReachFishingPositionAsync(
        uint itemId,
        FishSpotSnapshot spot,
        Vector3? avoid,
        CancellationToken cancellationToken)
    {
        if (_fishingProvider is not IFishingPositionService positions)
            return (new FishingPositionChoice(ToVector3(spot.WorldPositions[0]), null), null);

        var problems = new List<string>();
        var stands = spot.WorldPositions
            .Where(p => p.Kind == FishingPositionKind.Stand)
            .Where(p => avoid is not { } a || Horizontal(ToVector3(p), a) >= RelocateDistance)
            .Take(MaxStandAttempts)
            .ToList();
        foreach (var stand in stands)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = ToVector3(stand);
            var reached = await WalkToAsync(positions, target, StandTolerance, cancellationToken).ConfigureAwait(false);
            if (reached is not null)
            {
                _logger.Warning($"[Fishing] Stand point {target:0.0} of spot {spot.SpotId} ({stand.Source}): {reached}");
                problems.Add(reached);
                continue;
            }

            var notReady = await positions.PrepareToFishAsync(itemId, stand.Rotation, cancellationToken).ConfigureAwait(false);
            if (notReady is null)
            {
                _logger.Information($"[Fishing] At stand point {target:0.0} of spot {spot.SpotId} ({stand.Source}); ready to cast.");
                return (new FishingPositionChoice(target, stand.Rotation), null);
            }

            _logger.Warning($"[Fishing] Stand point {target:0.0} of spot {spot.SpotId}: {notReady}");
            problems.Add(notReady);
        }

        // Spearfishing node points: the gig loop walks between nodes itself; be in the area.
        var node = spot.WorldPositions.FirstOrDefault(p => p.Kind == FishingPositionKind.Node
            || (p.Kind == FishingPositionKind.Unknown && !IsMarker(p)));
        if (node != null && stands.Count == 0 && avoid is null)
        {
            var target = ToVector3(node);
            var reached = await WalkToAsync(positions, target, ArrivalTolerance, cancellationToken).ConfigureAwait(false);
            if (reached is null)
            {
                var notReady = await positions.PrepareToFishAsync(itemId, null, cancellationToken).ConfigureAwait(false);
                if (notReady is null)
                    return (new FishingPositionChoice(target, null), null);
                problems.Add(notReady);
            }
            else
            {
                problems.Add(reached);
            }
        }

        var marker = spot.WorldPositions.FirstOrDefault(IsMarker);
        if (marker != null)
        {
            var markerPosition = ToVector3(marker);
            var snapped = await positions
                .ResolveStandPointAsync(markerPosition, Math.Clamp(spot.Radius, 0f, 50f), cancellationToken)
                .ConfigureAwait(false);
            if (snapped is null)
            {
                _logger.Warning($"[Fishing] No navmesh point near spot {spot.SpotId} marker {markerPosition}.");
                problems.Add("钓场标记附近找不到能走到的岸边（寻路插件没有这片区域的网格，或钓场坐标不准）");
            }
            else if (avoid is { } a && Horizontal(snapped.Value, a) < RelocateDistance)
            {
                problems.Add("没有别的站位可换");
            }
            else
            {
                _logger.Information($"[Fishing] Spot {spot.SpotId} marker {markerPosition} snapped to shore {snapped.Value}; walking there.");
                var reached = await WalkToAsync(positions, snapped.Value, ArrivalTolerance, cancellationToken).ConfigureAwait(false);
                if (reached is not null)
                {
                    problems.Add(reached);
                }
                else if (await positions.PrepareToFishAsync(itemId, null, cancellationToken).ConfigureAwait(false) is { } notReady)
                {
                    problems.Add(notReady);
                }
                else
                {
                    return (new FishingPositionChoice(snapped.Value, null), null);
                }
            }
        }
        else if (stands.Count == 0 && node == null)
        {
            problems.Add("鱼类数据没有这个钓场的站位");
        }

        return (null, ExternalRunResult.Rejected(
            $"没到钓场“{spot.Name}”：{string.Join("；", problems.Distinct())}，没有开钓。"));
    }

    /// <summary>Search order for a spearfishing spot with recorded shadow positions; null otherwise.</summary>
    private SpearfishPatrol? CreateSpearPatrol(FishSpotSnapshot? spot)
    {
        if (spot is null || (spot.SpotId & SpearfishSpotFlag) == 0 || _fishingProvider is not IFishingPositionService)
            return null;
        var patrol = new SpearfishPatrol(spot.WorldPositions
            .Where(p => p.Kind == FishingPositionKind.Node)
            .Select(ToVector3));
        if (patrol.Count == 0)
            return null;

        // Keep the rotation of the last order at this spot (which point was used last).
        if (_spearPatrols.TryGetValue(spot.SpotId, out var known) && known.Count == patrol.Count)
        {
            known.Restart();
            return known;
        }

        _spearPatrols[spot.SpotId] = patrol;
        return patrol;
    }

    /// <summary>After enough fish the last spearfishing window may still be open; teleports and job changes fail until it closes.</summary>
    private async Task WaitForSpearWindowAsync(CancellationToken cancellationToken)
    {
        if (_gameStateProvider is null)
            return;
        var deadline = MonotonicClock.UtcNow + SpearWindowCloseTimeout;
        var reported = false;
        while (_gameStateProvider.GetState().IsGathering)
        {
            if (MonotonicClock.UtcNow >= deadline)
            {
                _logger.Warning("[Fishing] The spearfishing window is still open; going on.");
                return;
            }

            if (!reported)
            {
                reported = true;
                OperationProgress.Report("钓鱼：已刺够，等刺鱼窗口结束");
                _logger.Information("[Fishing] Enough fish; waiting for the spearfishing window to close.");
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gets the player to the nearest recorded shadow position not searched yet, at its depth
    /// (the positions are on the lake bed: 特利湖 has its shore at Y -18 and its points at Y -76).
    /// Positions that cannot be reached are recorded and skipped.
    /// </summary>
    private async Task<(FishingPositionChoice? Choice, ExternalRunResult? Failure)> ReachNextSpearPointAsync(
        uint itemId,
        FishSpotSnapshot spot,
        SpearfishPatrol patrol,
        CancellationToken cancellationToken)
    {
        var positions = (IFishingPositionService)_fishingProvider;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var player = await positions.GetPlayerPositionAsync(cancellationToken).ConfigureAwait(false);
            if (!patrol.TryNext(player, out var point))
                break;

            var problem = await ApproachSpearPointAsync(positions, point, cancellationToken).ConfigureAwait(false)
                ?? await positions.PrepareToFishAsync(itemId, null, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (problem is null)
            {
                player = await positions.GetPlayerPositionAsync(cancellationToken).ConfigureAwait(false);
                _logger.Information(
                    $"[Fishing] At spearfish position {point:0.0} of spot {spot.SpotId}; player {player?.ToString("0.0") ?? "unknown"}"
                    + $"{(SpearApproach.Problem(player, point) is { } drift ? $" (off it after dismounting: {drift})" : string.Empty)}.");
                return (new FishingPositionChoice(point, null), null);
            }

            _logger.Warning($"[Fishing] Spearfish position {point:0.0} of spot {spot.SpotId}: {problem}");
            patrol.Record(point, SpearStopOutcome.Unreachable, problem);
        }

        return (null, ExternalRunResult.Rejected(
            $"没到刺鱼点“{spot.Name}”：{patrol.Describe()}，没有开刺。"));
    }

    /// <summary>
    /// Flies/rides to the point, then (when still off it, usually above the water) follows a 3D
    /// path down. Null when the player is at the point in all three dimensions, else why not.
    /// </summary>
    private async Task<string?> ApproachSpearPointAsync(IFishingPositionService positions, Vector3 point, CancellationToken cancellationToken)
    {
        var player = await positions.GetPlayerPositionAsync(cancellationToken).ConfigureAwait(false);
        if (SpearApproach.Problem(player, point) is null)
            return null;
        OperationProgress.Report("钓鱼：前往鱼影位置");
        await positions.MoveToAsync(point, cancellationToken).ConfigureAwait(false);
        for (var dive = 1; ; dive++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            player = await positions.GetPlayerPositionAsync(cancellationToken).ConfigureAwait(false);
            var problem = SpearApproach.Problem(player, point);
            if (problem is null || dive > MaxSpearDiveAttempts)
                return problem;

            // vnavmesh's fly flag makes the path and the movement three-dimensional. There is no
            // dive action: a flying mount (or a diver) goes under by moving down.
            _logger.Information($"[Fishing] Not at spearfish position {point:0.0} yet ({problem}); following a 3D path to it (try {dive}).");
            OperationProgress.Report("钓鱼：潜到鱼影位置");
            await _navigator.TravelTo(point, skipLanding: true, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Spot alert: move to another stand point at least <see cref="RelocateDistance"/> away.
    /// Without one, a random point 10-15m off (the old behaviour) as long as Cast works there.
    /// </summary>
    private async Task<(FishingPositionChoice? Choice, ExternalRunResult? Failure)> RelocateAsync(
        uint itemId,
        FishSpotSnapshot spot,
        Vector3 from,
        CancellationToken cancellationToken)
    {
        if (_fishingProvider is IFishingPositionService
            && spot.WorldPositions.Any(p => p.Kind == FishingPositionKind.Stand && Horizontal(ToVector3(p), from) >= RelocateDistance))
        {
            _logger.Information($"[Fishing] Relocating from {from:0.0} to another recorded stand point of spot {spot.SpotId}.");
            return await ReachFishingPositionAsync(itemId, spot, from, cancellationToken).ConfigureAwait(false);
        }

        var offset = Vector3.Normalize(
            new Vector3(
                Random.Shared.NextSingle() * 2f - 1f,
                0f,
                Random.Shared.NextSingle() * 2f - 1f)) * (10f + Random.Shared.NextSingle() * 5f);
        var relocated = from + offset;
        _logger.Information($"[Fishing] Relocating from {from:0.0} to {relocated:0.0} to reset spot alert.");
        try
        {
            if (!await _navigator.TravelTo(relocated, cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                // Off the mesh (often in the water): stay where the rod worked before.
                _logger.Warning("[Fishing] Relocation move failed; retrying from the current position.");
                return (null, null);
            }
        }
        catch (Exception moveEx) when (moveEx is not OperationCanceledException)
        {
            _logger.Warning($"[Fishing] Relocation move failed: {moveEx.Message}");
            return (null, null);
        }

        if (_fishingProvider is IFishingPositionService positions
            && await positions.PrepareToFishAsync(itemId, null, cancellationToken).ConfigureAwait(false) is { } notReady)
        {
            _logger.Warning($"[Fishing] Cannot fish after relocating ({notReady}); walking back to {from:0.0}.");
            await _navigator.TravelTo(from, cancellationToken: cancellationToken).ConfigureAwait(false);
            return (null, null);
        }

        return (new FishingPositionChoice(relocated, null), null);
    }

    /// <summary>Walks to <paramref name="target"/> unless already there. Null when the player ends within <paramref name="tolerance"/>, else why not.</summary>
    private async Task<string?> WalkToAsync(IFishingPositionService positions, Vector3 target, float tolerance, CancellationToken cancellationToken)
    {
        // Already standing on it: no trip. "Close enough" only counts after a walk, so a
        // nearby point where Cast was refused is still walked to.
        var distance = await DistanceToAsync(positions, target, cancellationToken).ConfigureAwait(false);
        if (distance <= AlreadyThereDistance)
            return null;

        var walked = await positions.MoveToAsync(target, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        distance = await DistanceToAsync(positions, target, cancellationToken).ConfigureAwait(false);
        if (distance <= tolerance)
            return null;
        if (float.IsPositiveInfinity(distance))
            return "读不到角色位置";
        return walked
            ? $"导航说到了，但离站位还有 {distance:0} 米"
            : $"走不到站位（还差 {distance:0} 米）";
    }

    private static async Task<float> DistanceToAsync(IFishingPositionService positions, Vector3 target, CancellationToken cancellationToken)
    {
        var player = await positions.GetPlayerPositionAsync(cancellationToken).ConfigureAwait(false);
        return player is { } p ? Horizontal(p, target) : float.PositiveInfinity;
    }

    /// <summary>Saves where a line-fishing catch was landed so the next order goes straight there.</summary>
    private async Task RememberStandPointAsync(FishSpotSnapshot? spot, bool onBoat, CancellationToken cancellationToken)
    {
        if (onBoat || spot is null || (spot.SpotId & SpearfishSpotFlag) != 0 || _fishingProvider is not IFishingPositionService positions)
            return;
        try
        {
            await positions.RememberStandPointAsync(spot.SpotId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning($"[Fishing] Could not remember the stand point of spot {spot.SpotId}: {ex.Message}");
        }
    }

    private bool IsWindowOpen(FishingWindowSnapshot window)
    {
        var now = UtcNow();
        return window.Start is { } start && start <= now && (window.End is not { } end || now < end);
    }

    private static bool IsMarker(FishingWorldPosition position)
        => position.Kind == FishingPositionKind.Marker
           || (position.Kind == FishingPositionKind.Unknown
               && (position.Y == 0 || position.Source.Contains("map marker", StringComparison.OrdinalIgnoreCase)));

    private static float Horizontal(Vector3 a, Vector3 b)
        => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));

    private async Task<bool> WaitForFishingJobReadyAsync(CancellationToken cancellationToken)
    {
        if (_gameStateProvider is null)
            return true;

        var deadline = MonotonicClock.UtcNow + JobReadyTimeout;
        var lastReason = "游戏状态未知";
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = _gameStateProvider.GetState();
            if (!state.IsLoggedIn)
            {
                lastReason = "角色数据还没加载";
            }
            else if (state.CurrentClassJobId != FisherClassJobId)
            {
                lastReason = $"当前职业是 {state.CurrentClassJobId}，需要 {FisherClassJobId}";
            }
            else if (state.IsBetweenAreas)
            {
                lastReason = "正在切换区域";
            }
            else if (state.IsInCrafting || state.IsPreparingToCraft || state.IsGathering)
            {
                lastReason = "还在制作或采集中";
            }
            else if (state.IsInCutscene || state.IsOccupied)
            {
                lastReason = "正在过场动画或与游戏交互";
            }
            else if (state.IsInCombat || state.IsInDuty || state.IsDead)
            {
                lastReason = "正在战斗、副本中或已死亡";
            }
            else
            {
                return true;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        _logger.Warning($"[Fishing] Fisher readiness timed out after {JobReadyTimeout.TotalSeconds:0.#}s: {lastReason}.");
        return false;
    }

    /// <summary>
    /// Runs the configured post-catch return (estate/inn) after an inventory-confirmed
    /// catch. Mirrors the gather adapter's convenience flow: any failure here is logged
    /// and appended to the detail but never downgrades the confirmed catch.
    /// </summary>
    private async Task<string> RunPostCatchReturnAsync(CancellationToken cancellationToken)
    {
        // The fisher can stop with the rod still out; teleport commands issued in that
        // state are silently swallowed and the return times out into the Lifestream
        // fallback. Wait for the fishing/gathering condition to clear first (the game
        // drops it a few seconds after the last catch or a short move).
        if (_gameStateProvider != null)
        {
            var clearDeadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(15);
            while (MonotonicClock.UtcNow < clearDeadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var state = _gameStateProvider.GetState();
                if (!state.IsGathering)
                    break;
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }

            if (_gameStateProvider.GetState().IsGathering)
                _logger.Warning("[Fishing] Gathering/fishing condition still set before return; continuing anyway.");
            else
                _logger.Information("[Fishing] Fishing state cleared; starting the post-catch return.");
        }

        GatherCompletionDestination destination;
        try
        {
            destination = _getReturnDestination?.Invoke() ?? GatherCompletionDestination.None;
        }
        catch (Exception ex)
        {
            _logger.Warning($"[Fishing] Could not read the post-catch return setting: {ex.Message}");
            return string.Empty;
        }

        if (destination == GatherCompletionDestination.None || _returnAfterGather == null)
            return string.Empty;

        try
        {
            var result = await _returnAfterGather(destination, cancellationToken).ConfigureAwait(false);
            if (!result.Success)
                _logger.Warning($"[Fishing] Post-catch return failed: {result.Detail}");
            return $" {result.Detail}";
        }
        catch (Exception ex)
        {
            _logger.Warning($"[Fishing] Post-catch return threw: {ex.Message}");
            return string.Empty;
        }
    }

    private async Task<ExternalRunResult> StopAfterCancellationAsync(bool dispatched)
    {
        if (!dispatched)
            return ExternalRunResult.Cancelled("钓鱼在开始前被取消。");
        // Provider cleanup is best effort. Never let a third-party stop call hold the order
        // cancellation path indefinitely when the provider ignores cancellation.
        using var cleanupCancellation = new CancellationTokenSource(CleanupStopTimeout);
        var stop = await StopAsync(cleanupCancellation.Token).ConfigureAwait(false);
        return stop.Disposition == ExternalRunDisposition.Cancelled
            ? stop
            : ExternalRunResult.Indeterminate(
                $"钓鱼已取消，但没能确认完全停下：{stop.Detail}");
    }

    private IntegrationStatus Publish(IntegrationStatus status)
    {
        lock (_sync)
        {
            if (_disposed)
                status = IntegrationStatus.Unavailable(
                    IntegrationName,
                    "钓鱼功能已关闭。",
                    status.Version ?? _status.Version);
            Volatile.Write(ref _status, status);
            return status;
        }
    }

    private void ThrowIfDisposed()
    {
        lock (_sync)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(FishingAutomationService));
        }
    }

    private static Vector3 ToVector3(FishingWorldPosition position)
        => new(position.X, position.Y, position.Z);

    /// <summary>One item's snapshot count without building the whole inventory dictionary when the provider supports it.</summary>
    private InventoryItemTotal ReadItemTotal(uint itemId)
    {
        if (_inventoryProvider is IInventoryItemTotalReader reader)
            return reader.ReadItemTotal(itemId);
        var snapshot = _inventoryProvider.GetSnapshot();
        return new InventoryItemTotal(snapshot.IsAvailable, snapshot.UnavailableReason, snapshot.GetItemCount(itemId).Total);
    }
}

/// <summary>Where fishing starts: position and, for a recorded stand point, the facing.</summary>
internal sealed record FishingPositionChoice(Vector3 Position, float? Rotation);

/// <summary>Same value as <c>GetSnapshot().GetItemCount(itemId).Total</c> plus the snapshot's availability.</summary>
internal readonly record struct InventoryItemTotal(bool IsAvailable, string? UnavailableReason, int Total);

/// <summary>Inventory providers that can count a single item with exactly the snapshot's rules.</summary>
internal interface IInventoryItemTotalReader
{
    InventoryItemTotal ReadItemTotal(uint itemId);
}
