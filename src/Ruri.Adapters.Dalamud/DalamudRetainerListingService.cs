using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Ruri.Core.Interfaces;
using Ruri.Core.Inventory;
using Ruri.Core.Models;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Owns one fail-closed retainer listing run. DailyRoutines provides only the live
/// market-price hook; all navigation, UI ownership and observed completion stay here.
/// </summary>
public sealed class DalamudRetainerListingService : IRetainerListingService
{
    private const uint SentinelPrice = RetainerListingUiPolicy.PlaceholderPrice;
    private const InventoryType RetainerMarket = (InventoryType)12002;
    private const float BellInteractionDistance = 4.8f;
    private static readonly TimeSpan UiTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PriceTimeout = TimeSpan.FromSeconds(30);
    /// <summary>Pause before listing an item again after DailyRoutines could not price it (market query throttling).</summary>
    private static readonly TimeSpan RepriceRetryDelay = TimeSpan.FromSeconds(5);
    private const int MaxPriceAttempts = 2;
    private static readonly TimeSpan DailyRoutinesTimeout = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly InventoryType[] MainBags =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];
    /// <summary>Where a gear set piece usually is: worn or in the armoury chest.</summary>
    private static readonly InventoryType[] GearContainers =
    [
        InventoryType.EquippedItems, InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead,
        InventoryType.ArmoryBody, InventoryType.ArmoryHands, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets,
        InventoryType.ArmoryEar, InventoryType.ArmoryNeck, InventoryType.ArmoryWrist, InventoryType.ArmoryRings,
    ];

    private static readonly string[] SellInventoryLabels =
    [
        "玩家所持物品",
        "Sell items in your inventory",
        "プレイヤー所持品から",
        "플레이어 소지품에서 선택",
        "Gegenstände aus dem eigenen Inventar verkaufen",
        "Mettre en vente un objet de votre inventaire",
    ];
    private static readonly string[] RetainerSellInventoryLabels =
    [
        "雇员所持物品",
        "雇員所持物品",
        "Sell items in your retainer's inventory",
        "リテイナー所持品から",
        "리테이너 소지품에서 선택",
        "Gegenstände aus dem Inventar des Gehilfen verkaufen",
        "Mettre en vente un objet de l'inventaire du servant",
    ];
    /// <summary>Only used when the client has no text for the entry; 「查看雇员探险情况　[结束]」 must never match.</summary>
    private static readonly string[] QuitLabels =
    [
        "让雇员返回",
        "離開",
        "Quit",
        "終了",
        "그만두기",
        "Beenden",
        "Quitter",
    ];

    private readonly IClientState _clientState;
    private readonly IObjectTable _objectTable;
    private readonly ICondition _condition;
    private readonly IDataManager _dataManager;
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;
    private readonly DalamudInventoryProvider _inventoryProvider;
    private readonly LifestreamIpcNavigator _lifestream;
    private readonly VnavmeshIpcNavigator _vnavmesh;
    private readonly DailyRoutinesRetainerBridge _dailyRoutines;
    private readonly RetainerInventoryTracker _inventoryTracker;
    private readonly IProductionHistoryStore? _historyStore;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly CancellationTokenSource _unloadCancellation = new();
    private readonly object _sync = new();

    private RetainerListingStatusSnapshot _status = RetainerListingStatusSnapshot.Idle;
    private CancellationTokenSource? _activeCancellation;
    private bool _ownsBellSession;
    private bool _disposed;

    private readonly record struct BellTarget(nint Address, Vector3 Position, string Name);
    private readonly record struct RetainerTarget(uint SortedIndex, string Name, int MarketItemCount);
    private readonly record struct ListedSlot(bool Matches, uint Price);

    private enum PriceOutcome
    {
        /// <summary>DailyRoutines set a real price.</summary>
        Priced,
        /// <summary>The item is listed but still at the placeholder (DailyRoutines gave up or timed out).</summary>
        Unpriced,
        /// <summary>The slot never showed the item.</summary>
        Missing,
    }


    public DalamudRetainerListingService(
        IClientState clientState,
        IObjectTable objectTable,
        ICondition condition,
        IDataManager dataManager,
        IFramework framework,
        IGameGui gameGui,
        IPluginLog log,
        DalamudInventoryProvider inventoryProvider,
        LifestreamIpcNavigator lifestream,
        VnavmeshIpcNavigator vnavmesh,
        DailyRoutinesRetainerBridge dailyRoutines,
        RetainerInventoryTracker inventoryTracker,
        IProductionHistoryStore? historyStore = null)
    {
        _clientState = clientState ?? throw new ArgumentNullException(nameof(clientState));
        _objectTable = objectTable ?? throw new ArgumentNullException(nameof(objectTable));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _dataManager = dataManager ?? throw new ArgumentNullException(nameof(dataManager));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _inventoryProvider = inventoryProvider ?? throw new ArgumentNullException(nameof(inventoryProvider));
        _lifestream = lifestream ?? throw new ArgumentNullException(nameof(lifestream));
        _vnavmesh = vnavmesh ?? throw new ArgumentNullException(nameof(vnavmesh));
        _dailyRoutines = dailyRoutines ?? throw new ArgumentNullException(nameof(dailyRoutines));
        _inventoryTracker = inventoryTracker ?? throw new ArgumentNullException(nameof(inventoryTracker));
        _historyStore = historyStore;
    }

    public RetainerListingStatusSnapshot GetStatus() => Volatile.Read(ref _status);

    public RetainerListingStatusSnapshot ProbeReadiness()
    {
        ThrowIfDisposed();
        var dependency = _dailyRoutines.Probe();
        var current = GetStatus();
        var next = current with
        {
            DailyRoutinesReady = dependency.Available && !dependency.Busy,
            DailyRoutinesDetail = dependency.Detail,
        };
        Volatile.Write(ref _status, next);
        return next;
    }

    public Task<RetainerListingResult> ListAsync(
        PresetDocument preset,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ThrowIfDisposed();
        return RetainerListingPlanBuilder.TryBuild(preset, out var lines, out var planError)
            ? ListAsync(lines, cancellationToken)
            : Task.FromResult(Fail(planError ?? "方案无法上架。", Array.Empty<RetainerListingLineStatus>()));
    }

    public ListingInventoryView ReadListingInventory()
    {
        ThrowIfDisposed();
        return _inventoryTracker.ReadView();
    }

    public async Task<RetainerListingResult> ListAsync(
        IReadOnlyList<RetainerListingLine> requested,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ThrowIfDisposed();

        var lines = requested.Where(static line => line.Quantity > 0).ToArray();
        if (lines.Length == 0)
            return Fail("没有选择要上架的物品。", Array.Empty<RetainerListingLineStatus>());
        if (lines.GroupBy(static line => (line.ItemId, line.Hq, line.RetainerId)).Any(static group => group.Count() > 1))
            return Fail("上架清单里有重复的物品行。", Array.Empty<RetainerListingLineStatus>());
        if (!await _runGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return Fail("已有雇员上架任务正在运行。", Array.Empty<RetainerListingLineStatus>());

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _unloadCancellation.Token);
        lock (_sync)
            _activeCancellation = linked;

        var statuses = lines.Select(static line =>
            new RetainerListingLineStatus(line, 0, line.Quantity, 0, "待上架")).ToArray();
        var bagLines = lines.Where(static line => !line.FromRetainer).ToArray();
        var retainerGroups = lines.Where(static line => line.FromRetainer)
            .GroupBy(static line => line.RetainerId)
            .ToArray();
        _ownsBellSession = false;
        try
        {
            SetStatus(RetainerListingState.Preparing, "正在校验物品、背包与 DailyRoutines…", null, statuses);
            var readiness = await _framework.Run(
                () =>
                {
                    _dailyRoutines.RestoreMarketModules();
                    var available = _dailyRoutines.TryGetContract(out var contract, out var bridgeStatus);
                    return (available, contract, bridgeStatus);
                },
                linked.Token).ConfigureAwait(false);
            if (!readiness.available || readiness.contract is null)
                return Fail(readiness.bridgeStatus.Detail, statuses, readiness.bridgeStatus);
            var bridge = readiness.bridgeStatus;
            if (bridge.Busy)
            {
                SetStatus(RetainerListingState.Preparing, "DailyRoutines 正在处理雇员，等它结束…", null, statuses, bridge);
                if (!await WaitForAsync(() => !_dailyRoutines.IsDrivingRetainers, DailyRoutinesTimeout, linked.Token).ConfigureAwait(false))
                    return Fail("DailyRoutines 自动雇员作业一直在执行其他任务。", statuses, bridge);
            }

            // AutoRetainerWork looks the price up through DailyRoutines' BetterMarketBoard module;
            // without it every new listing keeps the placeholder price.
            var lookup = await _framework.Run(
                () => (Ok: _dailyRoutines.TryEnsurePriceLookup(out var detail), Detail: detail),
                linked.Token).ConfigureAwait(false);
            if (!lookup.Ok)
                return Fail(lookup.Detail, statuses, bridge);
            if (!await WaitForAsync(() => _dailyRoutines.PriceLookupReady, UiTimeout, linked.Token).ConfigureAwait(false))
                return Fail("DailyRoutines 的“优化市场板”模块没有就绪，自动改价无法查价，未开始上架。", statuses, bridge);

            var itemError = await _framework.Run(
                () => ValidateTradableItems(lines), linked.Token).ConfigureAwait(false);
            if (itemError is not null)
                return Fail(itemError, statuses, bridge);

            if (bagLines.Length > 0)
            {
                var snapshot = _inventoryProvider.GetSnapshot();
                if (!snapshot.IsAvailable)
                    return Fail(snapshot.UnavailableReason ?? "背包数据不可用。", statuses, bridge);
                var sources = await _framework.Run(ReadPlayerSourceStacks, linked.Token).ConfigureAwait(false);
                var deficit = DescribeDeficit(bagLines, sources, "背包");
                if (deficit is not null)
                    return Fail(deficit, statuses, bridge);
                var gear = await _framework.Run(() => DescribeGearProblem(bagLines, sources), linked.Token).ConfigureAwait(false);
                if (gear is not null)
                    return Fail(gear, statuses, bridge);
            }

            // Retainer-held items are checked against the last capture now and against the live
            // retainer pages once that retainer is open.
            foreach (var group in retainerGroups)
            {
                if (_inventoryTracker.GetCached(group.Key) is { } cached)
                {
                    var deficit = DescribeDeficit(group.ToArray(), CachedStacks(cached), $"雇员 {cached.RetainerName}");
                    if (deficit is not null)
                        return Fail(deficit + "（按上次打开该雇员时的记录）", statuses, bridge);
                }
            }

            if (!await EnsureHomeWorldAsync(statuses, bridge, linked.Token).ConfigureAwait(false))
                return Fail("无法返回角色所属服务器，雇员市场上架已停止。", statuses, bridge);

            if (!await EnsureBellOpenAsync(statuses, bridge, linked.Token).ConfigureAwait(false))
                return Fail("无法打开传唤铃或雇员列表。", statuses, bridge);

            var insideRetainer = false;
            if (bagLines.Length > 0)
            {
                var bagResult = await ListBagLinesAsync(bagLines, statuses, bridge, linked.Token).ConfigureAwait(false);
                if (bagResult.Error is not null)
                    return Fail(bagResult.Error, statuses, bridge);
                insideRetainer = bagResult.InsideRetainer;
            }

            foreach (var group in retainerGroups)
            {
                if (insideRetainer && !await LeaveCurrentRetainerAsync(linked.Token).ConfigureAwait(false))
                    return Fail("无法返回雇员列表选择下一个雇员。", statuses, bridge);
                insideRetainer = false;

                var error = await ListRetainerHeldLinesAsync(group.Key, group.ToArray(), statuses, bridge, linked.Token).ConfigureAwait(false);
                if (error is not null)
                    return Fail(error, statuses, bridge);
                insideRetainer = true;
            }

            var left = statuses.Where(static line => line.Remaining > 0).Select(static line => $"{line.Line.Name}（{line.State}）").ToArray();
            SetStatus(
                RetainerListingState.Completed,
                $"上架完成，共 {statuses.Sum(static line => line.Listed)} 个物品。" + (left.Length == 0 ? string.Empty : $"没上架：{string.Join("、", left)}。"),
                null,
                statuses,
                bridge);
            return new RetainerListingResult(true, RetainerListingState.Completed, GetStatus().Message, statuses.ToArray());
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            SetStatus(RetainerListingState.Cancelled, "雇员上架已取消。", null, statuses);
            return new RetainerListingResult(false, RetainerListingState.Cancelled, "雇员上架已取消。", statuses.ToArray());
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[RetainerListing] Listing failed.");
            return Fail($"雇员上架异常：{ex.GetType().Name}: {ex.Message}", statuses);
        }
        finally
        {
            await CleanupOwnedUiAsync().ConfigureAwait(false);
            try
            {
                await _framework.Run(_dailyRoutines.ReleasePriceLookup).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "[RetainerListing] Releasing the price lookup module failed.");
            }

            lock (_sync)
            {
                if (ReferenceEquals(_activeCancellation, linked))
                    _activeCancellation = null;
            }
            _runGate.Release();
        }
    }

    /// <summary>Player-bag items go to any retainer with free market slots, retainer by retainer.</summary>
    private async Task<(string? Error, bool InsideRetainer)> ListBagLinesAsync(
        RetainerListingLine[] lines,
        RetainerListingLineStatus[] statuses,
        DailyRoutinesRetainerBridgeStatus bridge,
        CancellationToken token)
    {
        var remaining = lines.ToDictionary(
            static line => (line.ItemId, line.Hq),
            static line => line.Quantity);
        var visitedRetainers = new HashSet<uint>();
        var inside = false;
        while (remaining.Values.Any(static quantity => quantity > 0))
        {
            token.ThrowIfCancellationRequested();
            if (inside && !await LeaveCurrentRetainerAsync(token).ConfigureAwait(false))
                return ("当前雇员已满，但无法返回雇员列表选择下一个雇员。", true);
            inside = false;

            var retainer = await _framework.Run(
                () => FindAvailableRetainer(visitedRetainers), token).ConfigureAwait(false);
            if (retainer is null)
                return ("所有可用雇员的市场栏位都已满，剩余物品未上架。", false);

            SetStatus(RetainerListingState.SelectingRetainer, $"正在选择雇员 {retainer.Value.Name}…", retainer.Value.Name, statuses, bridge);
            if (!await EnterRetainerAsync(retainer.Value, token).ConfigureAwait(false))
                return ($"无法进入雇员 {retainer.Value.Name}。", false);
            inside = true;
            visitedRetainers.Add(retainer.Value.SortedIndex);

            if (!await OpenSellInventoryAsync(SellInventoryLabels, token).ConfigureAwait(false))
                return ($"无法打开 {retainer.Value.Name} 的“玩家所持物品”页面。", true);

            var error = await ListIntoOpenRetainerAsync(
                lines, remaining, ReadPlayerSourceStacks, RetainerListingSource.PlayerBags, retainer.Value.Name, statuses, bridge, token).ConfigureAwait(false);
            if (error is not null)
                return (error, true);
        }

        return (null, inside);
    }

    /// <summary>Items held by a retainer can only be listed by that retainer, from its own inventory.</summary>
    private async Task<string?> ListRetainerHeldLinesAsync(
        ulong retainerId,
        RetainerListingLine[] lines,
        RetainerListingLineStatus[] statuses,
        DailyRoutinesRetainerBridgeStatus bridge,
        CancellationToken token)
    {
        var retainer = await _framework.Run(() => FindRetainerById(retainerId), token).ConfigureAwait(false);
        if (retainer is null)
            return "找不到持有这些物品的雇员，或该雇员当前不可用。";
        if (retainer.Value.MarketItemCount >= RetainerListingAllocationPlanner.MaximumMarketSlots)
            return $"雇员 {retainer.Value.Name} 的出售栏位已满，他持有的物品不能上架。";

        SetStatus(RetainerListingState.SelectingRetainer, $"正在选择雇员 {retainer.Value.Name}…", retainer.Value.Name, statuses, bridge);
        if (!await EnterRetainerAsync(retainer.Value, token).ConfigureAwait(false))
            return $"无法进入雇员 {retainer.Value.Name}。";
        if (await _framework.Run(ReadActiveRetainerId, token).ConfigureAwait(false) != retainerId)
            return $"进入的不是雇员 {retainer.Value.Name}，已停止避免错误上架。";
        if (!await OpenSellInventoryAsync(RetainerSellInventoryLabels, token).ConfigureAwait(false))
            return $"无法打开 {retainer.Value.Name} 的“雇员所持物品”页面。";

        var deficit = DescribeDeficit(lines, await _framework.Run(ReadRetainerSourceStacks, token).ConfigureAwait(false), $"雇员 {retainer.Value.Name}");
        if (deficit is not null)
            return deficit;

        var remaining = lines.ToDictionary(
            static line => (line.ItemId, line.Hq),
            static line => line.Quantity);
        var error = await ListIntoOpenRetainerAsync(
            lines, remaining, ReadRetainerSourceStacks, retainerId, retainer.Value.Name, statuses, bridge, token).ConfigureAwait(false);
        if (error is not null)
            return error;
        return remaining.Values.Any(static quantity => quantity > 0)
            ? $"雇员 {retainer.Value.Name} 的出售栏位不够，他持有的物品还有一部分没有上架。"
            : null;
    }

    /// <summary>Moves stacks into the open retainer's empty market slots until done or the slots run out.</summary>
    private async Task<string?> ListIntoOpenRetainerAsync(
        RetainerListingLine[] lines,
        Dictionary<(uint ItemId, bool Hq), int> remaining,
        Func<IReadOnlyList<RetainerListingSourceStack>> readSources,
        ulong sourceRetainerId,
        string retainerName,
        RetainerListingLineStatus[] statuses,
        DailyRoutinesRetainerBridgeStatus bridge,
        CancellationToken token)
    {
        var attempts = new Dictionary<(uint ItemId, bool Hq), int>();
        while (remaining.Values.Any(static quantity => quantity > 0))
        {
            token.ThrowIfCancellationRequested();
            var batchData = await _framework.Run(
                () => (Sources: readSources(), Slots: ReadEmptyMarketSlots()),
                token).ConfigureAwait(false);
            if (batchData.Slots.Count == 0)
                return null;

            var batch = RetainerListingAllocationPlanner.BuildBatch(lines, remaining, batchData.Sources, batchData.Slots);
            if (batch.Count == 0)
                return "物品所在位置与剩余上架清单不一致，已停止避免错误上架。";

            var rebuild = false;
            foreach (var move in batch)
            {
                token.ThrowIfCancellationRequested();
                SetLineState(statuses, move.ItemId, move.Hq, sourceRetainerId, "正在提交最低价上架…");
                SetStatus(RetainerListingState.Listing, $"正在上架 {move.Name} ×{move.Quantity}…", retainerName, statuses, bridge);

                var moved = await _framework.Run(() => MoveOne(move), token).ConfigureAwait(false);
                if (!moved.Success)
                    return moved.Error!;

                PriceOutcome outcome;
                ListedSlot observed;
                try
                {
                    (outcome, observed) = await WaitForListedSlotAsync(move, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await SettleCancelledAsync(move).ConfigureAwait(false);
                    throw;
                }

                if (outcome == PriceOutcome.Missing)
                    return $"{move.Name} 的雇员市场栏位未在超时前确认，已停止避免重复上架。";

                if (outcome == PriceOutcome.Unpriced)
                {
                    // DailyRoutines could not get a market price (its price query timed out), so
                    // the listing still carries the placeholder. Never leave that up: take the
                    // item back, and list it once more after a pause; a second failure stops.
                    var key = (move.ItemId, move.Hq);
                    attempts[key] = attempts.GetValueOrDefault(key) + 1;
                    var withdrawn = await WithdrawAsync(move, CancellationToken.None).ConfigureAwait(false);
                    _log.Warning($"[RetainerListing] {move.Name}: DailyRoutines did not price the listing (attempt {attempts[key]}); withdrawn={withdrawn}.");
                    if (!withdrawn)
                        return $"{move.Name} 没拿到市场价，撤回出售列表也失败了，请手动检查这个栏位的价格。";
                    rebuild = true;
                    if (attempts[key] >= MaxPriceAttempts)
                    {
                        // One item without a price must not keep the others off the board.
                        remaining[key] = 0;
                        SetLineState(statuses, move.ItemId, move.Hq, sourceRetainerId, "没拿到市场价，已撤回");
                        SetStatus(RetainerListingState.Listing, $"{move.Name} 两次都没拿到市场价（没人卖过，或查价被限流），已撤回，接着上架别的。", retainerName, statuses, bridge);
                        break;
                    }

                    SetLineState(statuses, move.ItemId, move.Hq, sourceRetainerId, "查价超时，稍后重试…");
                    SetStatus(RetainerListingState.Listing, $"{move.Name} 查价超时，已撤回，{RepriceRetryDelay.TotalSeconds:0} 秒后重试…", retainerName, statuses, bridge);
                    await Task.Delay(RepriceRetryDelay, token).ConfigureAwait(false);
                    // DailyRoutines asks nothing when the board already shows the item, even if its own price
                    // is gone: ask for it, so the next try finds one.
                    await _framework.Run(() => _dailyRoutines.TrySearchItem(move.ItemId), token).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                    break;
                }

                // DailyRoutines has no floor unless one is set up there: never sell below what a vendor pays.
                var vendorPrice = await _framework.Run(() => VendorPrice(move.ItemId), token).ConfigureAwait(false);
                if (NewListingPriceGuard.Refuse(observed.Price, vendorPrice, move.Hq) is { } refused)
                {
                    var back = await WithdrawAsync(move, CancellationToken.None).ConfigureAwait(false);
                    _log.Warning($"[RetainerListing] {move.Name}: {refused}; withdrawn={back}.");
                    if (!back)
                        return $"{move.Name} {refused}，撤回出售列表也失败了，请手动检查这个栏位的价格。";
                    remaining[(move.ItemId, move.Hq)] = 0;
                    SetLineState(statuses, move.ItemId, move.Hq, sourceRetainerId, refused);
                    rebuild = true;
                    break;
                }

                remaining[(move.ItemId, move.Hq)] -= move.Quantity;
                RecordListed(move, retainerName, observed.Price);
                UpdateLineProgress(statuses, move, sourceRetainerId, observed.Price, remaining[(move.ItemId, move.Hq)]);
                _log.Information($"[RetainerListing] {retainerName} {move.MarketSlot + 1}号 {move.Name}{(move.Hq ? "HQ" : string.Empty)}×{move.Quantity} 单价 {observed.Price:N0}。");
                SetStatus(RetainerListingState.Listing, $"{move.Name} 已按 {observed.Price:N0} 金币/个上架。", retainerName, statuses, bridge);
            }

            // A withdrawn item went back to some bag slot: the next batch is planned from scratch.
            if (rebuild)
                continue;
        }

        return null;
    }

    /// <summary>
    /// Stopped while DailyRoutines was still pricing a listing: gives it a moment, and takes the listing
    /// back when the placeholder stays, so a stop never leaves 999,999,999 on the board.
    /// </summary>
    private async Task SettleCancelledAsync(RetainerListingMove move)
    {
        try
        {
            var priced = await WaitForAsync(() =>
            {
                var slot = ReadListedSlot(move);
                return slot.Matches && !RetainerListingUiPolicy.IsPlaceholderPrice(slot.Price, move.Quantity);
            }, TimeSpan.FromSeconds(8), CancellationToken.None).ConfigureAwait(false);
            if (!priced)
                _log.Warning($"[RetainerListing] {move.Name}: stopped before it had a price; withdrawn={await WithdrawAsync(move, CancellationToken.None).ConfigureAwait(false)}.");
        }
        catch (Exception ex)
        {
            _log.Warning($"[RetainerListing] {move.Name}: not settled after the stop: {ex.Message}");
        }
    }

    private uint VendorPrice(uint itemId) => _dataManager.GetExcelSheet<Item>()?.GetRowOrDefault(itemId)?.PriceLow ?? 0;

    private void RecordListed(RetainerListingMove move, string retainerName, uint unitPrice)
    {
        try
        {
            _historyStore?.Append(RetainerListingHistory.Listed(move, retainerName, unitPrice, DateTimeOffset.UtcNow));
        }
        catch (Exception ex)
        {
            // The listing itself succeeded; a history write failure must not stop the run.
            _log.Warning($"[RetainerListing] Could not record {move.Name} in history: {ex.Message}");
        }
    }

    private static IReadOnlyList<RetainerListingSourceStack> CachedStacks(RetainerInventoryCache cache)
        => cache.Items.Select(static (item, index) => new RetainerListingSourceStack(0, checked((ushort)index), item.ItemId, item.Hq, false, item.Quantity, !item.Marketable)).ToArray();

    public void Cancel()
    {
        lock (_sync)
            _activeCancellation?.Cancel();
        _vnavmesh.Stop();
        _lifestream.Stop();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _unloadCancellation.Cancel();
            _activeCancellation?.Cancel();
        }
        // The run gate and the unload token source are deliberately not disposed: a run that is
        // still unwinding after unload must be able to Release() the gate and observe the
        // cancelled token (OperationCanceledException), not hit ObjectDisposedException. Neither
        // holds an unmanaged handle here (no AvailableWaitHandle, no CancelAfter timer).
    }

    private async Task<bool> EnsureHomeWorldAsync(
        RetainerListingLineStatus[] statuses,
        DailyRoutinesRetainerBridgeStatus bridgeStatus,
        CancellationToken cancellationToken)
    {
        var worlds = await _framework.Run(
            () =>
            {
                var player = _objectTable.LocalPlayer;
                var current = player?.CurrentWorld.IsValid == true ? player.CurrentWorld.Value.Name.ToString() : null;
                var home = player?.HomeWorld.IsValid == true ? player.HomeWorld.Value.Name.ToString() : null;
                return (Current: current, Home: home);
            }, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(worlds.Home) || string.IsNullOrWhiteSpace(worlds.Current))
            return false;
        if (string.Equals(worlds.Current, worlds.Home, StringComparison.OrdinalIgnoreCase))
            return true;

        SetStatus(
            RetainerListingState.ReturningHome,
            $"正在返回角色所属服务器 {worlds.Home}…",
            null,
            statuses,
            bridgeStatus);
        var result = await _lifestream.ChangeWorldAsync(worlds.Home, cancellationToken).ConfigureAwait(false);
        return result.Success;
    }

    private async Task<bool> EnsureBellOpenAsync(
        RetainerListingLineStatus[] statuses,
        DailyRoutinesRetainerBridgeStatus bridgeStatus,
        CancellationToken cancellationToken)
    {
        var alreadyOpen = await _framework.Run(IsRetainerListOpen, cancellationToken).ConfigureAwait(false);
        if (alreadyOpen)
            return await WaitListFreeAsync(cancellationToken).ConfigureAwait(false);

        SetStatus(RetainerListingState.Navigating, "正在寻找最近的传唤铃…", null, statuses, bridgeStatus);
        var bell = await _framework.Run(FindNearestBell, cancellationToken).ConfigureAwait(false);
        if (bell is not null)
        {
            var distance = await _framework.Run(
                () => Vector3.Distance(_objectTable.LocalPlayer?.Position ?? Vector3.Zero, bell.Value.Position),
                cancellationToken).ConfigureAwait(false);
            if (distance > BellInteractionDistance
                && !await _vnavmesh.TravelTo(bell.Value.Position, cancellationToken: cancellationToken).ConfigureAwait(false))
                return false;
        }
        else
        {
            var territory = await _framework.Run(() => _clientState.TerritoryType, cancellationToken).ConfigureAwait(false);
            var route = RetainerBellRouteCatalog.FindForTerritory(territory);
            var arrived = route is { } currentRoute
                ? await _vnavmesh.TravelTo(currentRoute.Position, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await _lifestream.TravelToArea(
                    RetainerBellRouteCatalog.Fallback.Name,
                    RetainerBellRouteCatalog.Fallback.Position,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!arrived)
                return false;
        }

        SetStatus(RetainerListingState.OpeningBell, "正在与传唤铃交互…", null, statuses, bridgeStatus);
        if (!await MountGuard.EnsureDismountedAsync(_framework, _condition, _log, "Summoning bell", cancellationToken).ConfigureAwait(false))
            return false;
        var interacted = await _framework.Run(
            () =>
            {
                unsafe
                {
                    var target = FindNearestBell();
                    if (target is null || Vector3.Distance(
                            _objectTable.LocalPlayer?.Position ?? Vector3.Zero,
                            target.Value.Position) > BellInteractionDistance + 1f)
                        return false;
                    var wasOccupied = _condition[ConditionFlag.OccupiedSummoningBell];
                    TargetSystem.Instance()->OpenObjectInteraction(
                        (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)target.Value.Address);
                    _ownsBellSession = !wasOccupied;
                    return true;
                }
            }, cancellationToken).ConfigureAwait(false);
        if (!interacted)
            return false;

        // DailyRoutines takes the list over the moment it opens when a venture is finished.
        return await WaitForAsync(
                () =>
                {
                    DismissTalkIfOpen();
                    return _condition[ConditionFlag.OccupiedSummoningBell] && (IsRetainerListOpen() || _dailyRoutines.IsDrivingRetainers);
                },
                UiTimeout,
                cancellationToken).ConfigureAwait(false)
            && await WaitListFreeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The list has stayed open for 2 s with DailyRoutines idle (it collects ventures and reprices on its own).</summary>
    private async Task<bool> WaitListFreeAsync(CancellationToken cancellationToken)
    {
        var since = DateTime.MinValue;
        return await WaitForAsync(
            () =>
            {
                if (!IsRetainerListOpen() || _dailyRoutines.IsDrivingRetainers)
                {
                    since = DateTime.MinValue;
                    return false;
                }

                if (since == DateTime.MinValue)
                    since = MonotonicClock.UtcNow;
                return MonotonicClock.UtcNow - since >= TimeSpan.FromSeconds(2);
            },
            DailyRoutinesTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> EnterRetainerAsync(RetainerTarget retainer, CancellationToken cancellationToken)
    {
        if (!await WaitListFreeAsync(cancellationToken).ConfigureAwait(false))
            return false;
        var selected = await _framework.Run(
            () => FireRetainerListSelection(retainer.SortedIndex), cancellationToken).ConfigureAwait(false);
        if (!selected)
            return false;
        return await WaitForAsync(
            () =>
            {
                DismissTalkIfOpen();
                return IsSelectStringOpen() && ReadActiveRetainerId() != 0;
            },
            UiTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> OpenSellInventoryAsync(IReadOnlyList<string> labels, CancellationToken cancellationToken)
    {
        var selected = await _framework.Run(
            () => SelectStringEntry(labels), cancellationToken).ConfigureAwait(false);
        if (!selected)
            return false;
        return await WaitForAsync(
            () =>
            {
                unsafe
                {
                    var agentModule = AgentModule.Instance();
                    var inventoryManager = InventoryManager.Instance();
                    var agent = agentModule == null ? null : agentModule->GetAgentByInternalId(AgentId.Retainer);
                    var market = inventoryManager == null ? null : inventoryManager->GetInventoryContainer(RetainerMarket);
                    var sellList = _gameGui.GetAddonByName<AtkUnitBase>("RetainerSellList", 1);
                    return RetainerListingUiPolicy.IsSellInventoryReady(new RetainerSellUiSnapshot(
                        agent != null && agent->IsAgentActive(),
                        sellList != null && sellList->IsVisible,
                        sellList != null && sellList->IsReady,
                        market != null && market->IsLoaded,
                        market == null ? 0 : market->Size));
                }
            },
            UiTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> LeaveCurrentRetainerAsync(CancellationToken cancellationToken)
    {
        var closed = await _framework.Run(
            ExitRetainerSellInventoryIfOpen, cancellationToken).ConfigureAwait(false);
        if (!closed || !await WaitForAsync(IsSelectStringOpen, UiTimeout, cancellationToken).ConfigureAwait(false))
            return false;
        if (!await _framework.Run(SelectQuitEntry, cancellationToken).ConfigureAwait(false))
            return false;
        return await WaitForAsync(
            () =>
            {
                DismissTalkIfOpen();
                return IsRetainerListOpen();
            },
            UiTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    private (bool Success, string? Error) MoveOne(RetainerListingMove move)
    {
        if (!_dailyRoutines.TryGetContract(out var contract, out var status))
            return (false, status.Detail);
        if (contract!.IsBusy)
            return (false, "DailyRoutines 正在执行其他雇员任务，未提交上架。请稍后重试。");

        unsafe
        {
            var manager = InventoryManager.Instance();
            if (manager == null)
                return (false, "InventoryManager 不可用。");
            var sourceType = (InventoryType)move.SourceContainer;
            var source = manager->GetInventorySlot(sourceType, move.SourceSlot);
            if (source == null
                || source->GetBaseItemId() != move.ItemId
                || source->IsHighQuality() != move.Hq
                || source->IsCollectable()
                || !RetainerInventoryTracker.IsInstanceSellable(source)
                || source->Quantity < move.Quantity)
                return (false, $"{move.Name} 的来源背包栏位在提交前发生变化。");

            var market = manager->GetInventoryContainer(RetainerMarket);
            var destination = market == null ? null : market->GetInventorySlot(move.MarketSlot);
            if (market == null || !market->IsLoaded || destination == null || destination->ItemId != 0)
                return (false, $"雇员市场栏位 {move.MarketSlot + 1} 已不再为空。");

            using (contract.BeginQuantityOverride(move.ItemId, move.Hq, move.Quantity))
            {
                manager->MoveToRetainerMarket(
                    sourceType,
                    move.SourceSlot,
                    RetainerMarket,
                    move.MarketSlot,
                    checked((uint)move.Quantity),
                    SentinelPrice);
            }
        }
        return (true, null);
    }

    /// <summary>
    /// Waits until DailyRoutines has priced the new listing. DailyRoutines becomes busy while it
    /// queries the market; once it is idle again with the placeholder still in place it has given
    /// up (its own query timeout), so there is no point waiting out the full timeout.
    /// </summary>
    private async Task<(PriceOutcome Outcome, ListedSlot Slot)> WaitForListedSlotAsync(
        RetainerListingMove move,
        CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + PriceTimeout;
        var sawBusy = false;
        var idleSince = DateTime.MinValue;
        ListedSlot last = default;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (observed, busy) = await _framework.Run(
                () => (ReadListedSlot(move), !_dailyRoutines.TryGetContract(out var contract, out _) || contract!.IsBusy),
                cancellationToken).ConfigureAwait(false);
            last = observed;
            sawBusy |= busy;
            if (observed.Matches && !busy)
            {
                if (!RetainerListingUiPolicy.IsPlaceholderPrice(observed.Price, move.Quantity))
                    return (PriceOutcome.Priced, observed);

                // Idle with the placeholder: given up once it had started, or never started.
                if (idleSince == DateTime.MinValue)
                    idleSince = MonotonicClock.UtcNow;
                if (sawBusy && MonotonicClock.UtcNow - idleSince > TimeSpan.FromSeconds(1.5))
                    return (PriceOutcome.Unpriced, observed);
            }
            else
            {
                idleSince = DateTime.MinValue;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return (last.Matches ? PriceOutcome.Unpriced : PriceOutcome.Missing, last);
    }

    /// <summary>Takes a listing back from the retainer market to where it came from and confirms the slot is empty.</summary>
    private async Task<bool> WithdrawAsync(RetainerListingMove move, CancellationToken cancellationToken)
    {
        var fromRetainer = RetainerInventoryTracker.RetainerPages.Contains((InventoryType)move.SourceContainer);
        var sent = await _framework.Run(() =>
        {
            unsafe
            {
                var manager = InventoryManager.Instance();
                if (manager == null)
                    return false;
                if (fromRetainer)
                    manager->MoveFromRetainerMarketToRetainerInventory(RetainerMarket, move.MarketSlot, checked((uint)move.Quantity));
                else
                    manager->MoveFromRetainerMarketToPlayerInventory(RetainerMarket, move.MarketSlot, checked((uint)move.Quantity));
                return true;
            }
        }, cancellationToken).ConfigureAwait(false);
        if (!sent)
            return false;

        return await WaitForAsync(
            () => !ReadListedSlot(move).Matches && SlotEmpty(move.MarketSlot),
            UiTimeout,
            cancellationToken).ConfigureAwait(false);
    }

    private unsafe bool SlotEmpty(ushort marketSlot)
    {
        var manager = InventoryManager.Instance();
        var market = manager == null ? null : manager->GetInventoryContainer(RetainerMarket);
        var slot = market == null ? null : market->GetInventorySlot(marketSlot);
        return market != null && market->IsLoaded && slot != null && slot->ItemId == 0;
    }

    private unsafe ListedSlot ReadListedSlot(RetainerListingMove move)
    {
        var manager = InventoryManager.Instance();
        var market = manager == null ? null : manager->GetInventoryContainer(RetainerMarket);
        var slot = market == null ? null : market->GetInventorySlot(move.MarketSlot);
        if (manager == null || market == null || !market->IsLoaded || slot == null)
            return default;
        var matches = slot->GetBaseItemId() == move.ItemId
            && slot->IsHighQuality() == move.Hq
            && slot->Quantity == move.Quantity;
        var price = manager->GetRetainerMarketPrice(checked((short)move.MarketSlot));
        return new ListedSlot(matches, price > uint.MaxValue ? 0 : (uint)price);
    }

    private string? ValidateTradableItems(IReadOnlyList<RetainerListingLine> lines)
    {
        var sheet = _dataManager.GetExcelSheet<Item>();
        if (sheet is null)
            return "游戏 Item 数据表不可用。";
        foreach (var line in lines)
        {
            var item = sheet.GetRowOrDefault(line.ItemId);
            if (item is null)
                return $"找不到物品 {line.Name}（{line.ItemId}）的数据。";
            if (item.Value.IsUntradable || item.Value.ItemSearchCategory.RowId == 0)
                return $"{line.Name} 不能在市场出售。";
        }
        return null;
    }

    private IReadOnlyList<RetainerListingSourceStack> ReadPlayerSourceStacks()
        => ReadSourceStacks(MainBags);

    private IReadOnlyList<RetainerListingSourceStack> ReadRetainerSourceStacks()
        => ReadSourceStacks(RetainerInventoryTracker.RetainerPages);

    private unsafe IReadOnlyList<RetainerListingSourceStack> ReadSourceStacks(IReadOnlyList<InventoryType> containers)
    {
        var result = new List<RetainerListingSourceStack>();
        var manager = InventoryManager.Instance();
        if (manager == null)
            return result;
        foreach (var type in containers)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null || item->ItemId == 0 || item->Quantity == 0)
                    continue;
                result.Add(new RetainerListingSourceStack(
                    (int)type,
                    checked((ushort)i),
                    item->GetBaseItemId(),
                    item->IsHighQuality(),
                    item->IsCollectable(),
                    checked((int)item->Quantity),
                    !RetainerInventoryTracker.IsInstanceSellable(item)));
            }
        }
        return result;
    }

    /// <summary>
    /// For the bag cleanup (2026-11-29: one spiritbonded 仪仗精准护臂 stopped all 39 listings): the lines cut to what
    /// lies in the bag and the market takes, without the last copy of a gear set piece. What is cut, with why.
    /// </summary>
    public async Task<(IReadOnlyList<RetainerListingLine> Listable, IReadOnlyList<string> Skipped)> TrimToBagAsync(
        IReadOnlyList<RetainerListingLine> lines,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var sources = await _framework.Run(ReadPlayerSourceStacks, cancellationToken).ConfigureAwait(false);
        var listable = new List<RetainerListingLine>(lines.Count);
        var skipped = new List<string>();
        foreach (var line in lines)
        {
            var available = sources.Where(source =>
                    source.ItemId == line.ItemId && source.Hq == line.Hq && !source.Collectable && !source.InstanceUnsellable)
                .Sum(static source => source.Quantity);
            if (available <= 0)
            {
                skipped.Add($"{line.Name}：这件不能上架（有精炼度、部队徽章或幻化）");
                continue;
            }

            var cut = line with { Quantity = Math.Min(line.Quantity, available) };
            if (await _framework.Run(() => DescribeGearProblem([cut], sources), cancellationToken).ConfigureAwait(false) is { } gear)
            {
                skipped.Add(gear);
                continue;
            }

            listable.Add(cut);
        }

        return (listable, skipped);
    }

    private static string? DescribeDeficit(
        IReadOnlyList<RetainerListingLine> lines,
        IReadOnlyList<RetainerListingSourceStack> sources,
        string location)
    {
        var deficits = lines.Select(line =>
            {
                var available = sources.Where(source =>
                        source.ItemId == line.ItemId && source.Hq == line.Hq && !source.Collectable && !source.InstanceUnsellable)
                    .Sum(static source => source.Quantity);
                return (line, available);
            })
            .Where(static pair => pair.available < pair.line.Quantity)
            .Select(static pair =>
                $"{pair.line.Name}（{(pair.line.Hq ? "HQ" : "NQ")}）缺少 {pair.line.Quantity - pair.available} 个")
            .ToArray();
        return deficits.Length == 0 ? null : $"{location}数量不足：" + string.Join("；", deficits);
    }

    /// <summary>A line that would list the last copy of a gear set piece, or null.</summary>
    private unsafe string? DescribeGearProblem(IReadOnlyList<RetainerListingLine> lines, IReadOnlyList<RetainerListingSourceStack> sources)
    {
        var sets = RaptureGearsetModule.Instance();
        var manager = InventoryManager.Instance();
        if (sets == null || manager == null)
            return "套装还没读到，先不上架。";
        var inSets = new HashSet<uint>();
        for (var id = 0; id < 100; id++)
        {
            var entry = sets->IsValidGearset(id) ? sets->GetGearset(id) : null;
            if (entry == null)
                continue;
            foreach (var item in entry->Items)
            {
                if (item.ItemId != 0)
                    inSets.Add(item.ItemId % 1_000_000);
            }
        }

        foreach (var line in lines.Where(line => inSets.Contains(line.ItemId)))
        {
            var elsewhere = false;
            foreach (var type in GearContainers)
            {
                var container = manager->GetInventoryContainer(type);
                if (container == null || !container->IsLoaded)
                    return "兵装库还没读到，先不上架套装里的装备。";
                for (var i = 0; i < container->Size && !elsewhere; i++)
                {
                    var item = container->GetInventorySlot(i);
                    elsewhere = item != null && item->GetBaseItemId() == line.ItemId && item->IsHighQuality() == line.Hq;
                }
            }

            var inBag = sources.Where(s => s.ItemId == line.ItemId && s.Hq == line.Hq && !s.Collectable && !s.InstanceUnsellable).Sum(static s => s.Quantity);
            if (line.Quantity > ListingGearGuard.Listable(true, inBag, elsewhere))
                return $"{line.Name} 在套装里，身上和兵装库没有另一件，要留一件，没有上架。";
        }

        return null;
    }

    private unsafe IReadOnlyList<ushort> ReadEmptyMarketSlots()
    {
        var manager = InventoryManager.Instance();
        var container = manager == null ? null : manager->GetInventoryContainer(RetainerMarket);
        if (container == null || !container->IsLoaded || container->Size < 20)
            return Array.Empty<ushort>();
        var slots = new List<ushort>(20);
        for (ushort i = 0; i < 20; i++)
        {
            var slot = container->GetInventorySlot(i);
            if (slot != null && slot->ItemId == 0)
                slots.Add(i);
        }
        return slots;
    }

    private unsafe RetainerTarget? FindAvailableRetainer(IReadOnlySet<uint> visited)
    {
        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
            return null;
        // The one with the most free slots: fewest retainers opened.
        RetainerTarget? best = null;
        for (uint index = 0; index < manager->GetRetainerCount(); index++)
        {
            var retainer = manager->GetRetainerBySortedIndex(index);
            if (retainer == null || !retainer->Available || retainer->MarketItemCount >= 20
                || visited.Contains(index))
                continue;
            if (best is null || retainer->MarketItemCount < best.Value.MarketItemCount)
                best = new RetainerTarget(index, retainer->NameString, retainer->MarketItemCount);
        }

        return best;
    }

    private unsafe RetainerTarget? FindRetainerById(ulong retainerId)
    {
        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
            return null;
        for (uint index = 0; index < manager->GetRetainerCount(); index++)
        {
            var retainer = manager->GetRetainerBySortedIndex(index);
            if (retainer == null || retainer->RetainerId != retainerId || !retainer->Available)
                continue;
            return new RetainerTarget(index, retainer->NameString, retainer->MarketItemCount);
        }
        return null;
    }

    private unsafe ulong ReadActiveRetainerId()
    {
        var manager = RetainerManager.Instance();
        var retainer = manager == null ? null : manager->GetActiveRetainer();
        return retainer == null ? 0 : retainer->RetainerId;
    }

    private BellTarget? FindNearestBell()
    {
        var local = _objectTable.LocalPlayer;
        if (local is null)
            return null;
        return _objectTable
            .Where(static gameObject => gameObject is not null && gameObject.IsTargetable)
            .Where(gameObject =>
            {
                var name = gameObject.Name.TextValue;
                return RetainerBellRouteCatalog.IsKnownBellDataId(gameObject.BaseId)
                    || name.Contains("传唤铃", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Summoning Bell", StringComparison.OrdinalIgnoreCase);
            })
            .OrderBy(gameObject => Vector3.DistanceSquared(local.Position, gameObject.Position))
            .Select(gameObject => new BellTarget(gameObject.Address, gameObject.Position, gameObject.Name.TextValue))
            .Cast<BellTarget?>()
            .FirstOrDefault();
    }

    private unsafe bool FireRetainerListSelection(uint sortedIndex)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>("RetainerList", 1);
        if (addon == null || !addon->IsVisible || !addon->IsReady)
            return false;
        var values = stackalloc AtkValue[4];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = 2 };
        values[1] = new AtkValue { Type = AtkValueType.UInt, UInt = sortedIndex };
        values[2] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        values[3] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        addon->FireCallback(4, values, true);
        return true;
    }

    private unsafe bool SelectStringEntry(IReadOnlyList<string> labels)
    {
        var addon = _gameGui.GetAddonByName<AddonSelectString>("SelectString", 1);
        if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady)
            return false;
        var entries = ReadMenuEntries(addon);
        for (var i = 0; i < entries.Count; i++)
        {
            if (!labels.Any(candidate => entries[i].Contains(candidate, StringComparison.OrdinalIgnoreCase)))
                continue;
            var value = new AtkValue { Type = AtkValueType.Int, Int = i };
            addon->AtkUnitBase.FireCallback(1, &value, true);
            return true;
        }
        return false;
    }

    private static unsafe IReadOnlyList<string> ReadMenuEntries(AddonSelectString* addon)
    {
        var entries = new List<string>();
        var count = addon->PopupMenu.PopupMenu.EntryCount;
        for (var i = 0; i < count; i++)
            entries.Add(MemoryHelper.ReadSeStringNullTerminated((nint)addon->PopupMenu.PopupMenu.EntryNames[i].Value).TextValue);
        return entries;
    }

    /// <summary>The whole text of the entry has to match: a finished venture's entry contains 「结束」 too.</summary>
    private unsafe bool SelectQuitEntry()
    {
        var addon = _gameGui.GetAddonByName<AddonSelectString>("SelectString", 1);
        if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady)
            return false;
        var localized = _dataManager.GetExcelSheet<Lumina.Excel.Sheets.Addon>()?
            .GetRowOrDefault(2383)?.Text.ExtractText();
        var index = RetainerMenu.FindExact(ReadMenuEntries(addon), localized, QuitLabels);
        if (index < 0)
            return false;
        var value = new AtkValue { Type = AtkValueType.Int, Int = index };
        addon->AtkUnitBase.FireCallback(1, &value, true);
        return true;
    }

    private unsafe bool IsRetainerListOpen()
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>("RetainerList", 1);
        return addon != null && addon->IsVisible && addon->IsReady;
    }

    private unsafe bool IsSelectStringOpen()
    {
        var addon = _gameGui.GetAddonByName<AddonSelectString>("SelectString", 1);
        return addon != null && addon->AtkUnitBase.IsVisible && addon->AtkUnitBase.IsReady;
    }

    private unsafe bool DismissTalkIfOpen()
    {
        var talk = _gameGui.GetAddonByName<AddonTalk>("Talk", 1);
        if (talk == null || !talk->AtkUnitBase.IsVisible || !talk->AtkUnitBase.IsReady)
            return false;
        var addon = &talk->AtkUnitBase;
        var evt = new AtkEvent
        {
            Listener = (AtkEventListener*)addon,
            Target = &AtkStage.Instance()->AtkEventTarget,
            State = new AtkEventState { StateFlags = (AtkEventStateFlags)132 },
        };
        var data = default(AtkEventData);
        addon->ReceiveEvent(AtkEventType.MouseDown, 0, &evt, &data);
        addon->ReceiveEvent(AtkEventType.MouseClick, 0, &evt, &data);
        addon->ReceiveEvent(AtkEventType.MouseUp, 0, &evt, &data);
        return true;
    }

    private async Task<bool> WaitForAsync(
        Func<bool> predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + timeout;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _framework.Run(predicate, cancellationToken).ConfigureAwait(false))
                return true;
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }

    private async Task CleanupOwnedUiAsync()
    {
        if (!_ownsBellSession)
            return;
        using var cleanupCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var cleanupToken = cleanupCancellation.Token;
        try
        {
            var sellInventoryWasOpen = await _framework.Run(
                    ExitRetainerSellInventoryIfOpen,
                    cleanupToken)
                .ConfigureAwait(false);
            if (sellInventoryWasOpen)
                await WaitForAsync(IsSelectStringOpen, TimeSpan.FromSeconds(3), cleanupToken).ConfigureAwait(false);

            var menuWasOpen = await _framework.Run(
                () => IsSelectStringOpen() && SelectQuitEntry(),
                cleanupToken).ConfigureAwait(false);
            if (menuWasOpen)
            {
                await WaitForAsync(
                    () =>
                    {
                        DismissTalkIfOpen();
                        return IsRetainerListOpen();
                    },
                    TimeSpan.FromSeconds(3),
                    cleanupToken).ConfigureAwait(false);
            }

            await _framework.Run(CloseRetainerListIfOpen, cleanupToken).ConfigureAwait(false);
            var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(3);
            while (MonotonicClock.UtcNow < deadline)
            {
                var closed = await _framework.Run(
                    () =>
                    {
                        DismissTalkIfOpen();
                        return !IsRetainerListOpen() && !_condition[ConditionFlag.OccupiedSummoningBell];
                    },
                    cleanupToken).ConfigureAwait(false);
                if (closed)
                    break;
                await Task.Delay(PollInterval, cleanupToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _log.Warning($"[RetainerListing] Owned UI cleanup failed: {ex.Message}");
        }
        finally
        {
            _ownsBellSession = false;
        }
    }

    private unsafe bool ExitRetainerSellInventoryIfOpen()
    {
        var agentModule = AgentModule.Instance();
        if (agentModule == null)
            return IsSelectStringOpen();

        var retainerAgent = agentModule->GetAgentByInternalId(AgentId.Retainer);
        var inventoryAgent = agentModule->GetAgentByInternalId(AgentId.Inventory);
        if (retainerAgent == null || !retainerAgent->IsAgentActive())
            return IsSelectStringOpen();

        var sellList = _gameGui.GetAddonByName<AtkUnitBase>("RetainerSellList", 1);
        if (sellList != null && sellList->IsVisible && sellList->IsReady)
        {
            var closeValue = new AtkValue { Type = AtkValueType.Int, Int = -1 };
            sellList->FireCallback(1, &closeValue, true);
        }

        var unitManager = RaptureAtkUnitManager.Instance();
        if (unitManager != null)
        {
            var retainerAddon = unitManager->GetAddonById(checked((ushort)retainerAgent->GetAddonId()));
            if (retainerAddon != null)
                retainerAddon->Close(true);

            if (inventoryAgent != null)
            {
                var inventoryAddon = unitManager->GetAddonById(checked((ushort)inventoryAgent->GetAddonId()));
                if (inventoryAddon != null)
                {
                    var closeValue = new AtkValue { Type = AtkValueType.Int, Int = -1 };
                    inventoryAddon->FireCallback(1, &closeValue, true);
                }
            }
        }

        var result = default(AtkValue);
        var eventValue = new AtkValue { Type = AtkValueType.Int, Int = -1 };
        retainerAgent->ReceiveEvent(&result, &eventValue, 1, 0);
        return true;
    }

    private unsafe bool CloseRetainerListIfOpen()
    {
        var list = _gameGui.GetAddonByName<AtkUnitBase>("RetainerList", 1);
        if (list == null || !list->IsVisible || !list->IsReady)
            return false;
        var value = new AtkValue { Type = AtkValueType.Int, Int = -1 };
        list->FireCallback(1, &value, true);
        return true;
    }

    private void UpdateLineProgress(
        RetainerListingLineStatus[] statuses,
        RetainerListingMove move,
        ulong retainerId,
        uint unitPrice,
        int remaining)
    {
        for (var i = 0; i < statuses.Length; i++)
        {
            var status = statuses[i];
            if (status.Line.ItemId != move.ItemId || status.Line.Hq != move.Hq || status.Line.RetainerId != retainerId)
                continue;
            statuses[i] = status with
            {
                Listed = status.Listed + move.Quantity,
                Remaining = remaining,
                UnitPrice = unitPrice,
                State = remaining == 0 ? "已上架" : "部分上架",
            };
            return;
        }
    }

    private static void SetLineState(
        RetainerListingLineStatus[] statuses,
        uint itemId,
        bool hq,
        ulong retainerId,
        string state)
    {
        for (var i = 0; i < statuses.Length; i++)
        {
            if (statuses[i].Line.ItemId == itemId && statuses[i].Line.Hq == hq && statuses[i].Line.RetainerId == retainerId)
            {
                statuses[i] = statuses[i] with { State = state };
                return;
            }
        }
    }

    private void SetStatus(
        RetainerListingState state,
        string message,
        string? retainerName,
        IReadOnlyList<RetainerListingLineStatus> lines,
        DailyRoutinesRetainerBridgeStatus? bridge = null)
    {
        // Status changes are made only at real listing transitions, never per poll.
        Ruri.Core.Execution.OperationProgress.Report($"雇员上架：{message}");
        var current = GetStatus();
        var dependency = bridge ?? new DailyRoutinesRetainerBridgeStatus(
            current.DailyRoutinesReady,
            false,
            null,
            current.DailyRoutinesDetail);
        Volatile.Write(ref _status, new RetainerListingStatusSnapshot(
            state,
            message,
            retainerName,
            dependency.Available && !dependency.Busy,
            dependency.Detail,
            lines.ToArray()));
    }

    private RetainerListingResult Fail(
        string message,
        IReadOnlyList<RetainerListingLineStatus> lines,
        DailyRoutinesRetainerBridgeStatus? bridge = null)
    {
        SetStatus(RetainerListingState.Failed, message, null, lines, bridge);
        return new RetainerListingResult(false, RetainerListingState.Failed, message, lines.ToArray());
    }

    private void ThrowIfDisposed()
    {
        lock (_sync)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(DalamudRetainerListingService));
        }
    }
}
