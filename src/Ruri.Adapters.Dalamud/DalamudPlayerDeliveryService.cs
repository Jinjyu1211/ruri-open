using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.Inventory;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Framework-thread-only player delivery adapter. It uses the game's own trade request,
/// inventory and addon callbacks; it never fabricates a successful result and always
/// revalidates the selected player immediately before opening a trade.
/// </summary>
public sealed class DalamudPlayerDeliveryService : IPlayerDeliveryService
{
    private const float DefaultNearbyDistance = 30f;
    private const byte MaximumInteractDistance = 5;
    private const int TradeSlots = 5;

    private readonly IObjectTable _objectTable;
    private readonly ICondition _condition;
    private readonly IGameInventory _gameInventory;
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;
    private readonly DalamudInventoryProvider _inventoryProvider;
    private readonly IProductionHistoryStore? _historyStore;
    private readonly Func<uint, string>? _itemName;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly CancellationTokenSource _unloadCancellation = new();
    private readonly object _sync = new();

    private IReadOnlyList<NearbyPlayer> _nearbyPlayers = Array.Empty<NearbyPlayer>();
    private DateTime _nearbyPlayersUpdatedUtc;
    private DeliveryStatusSnapshot _status = DeliveryStatusSnapshot.Idle;
    private CancellationTokenSource? _activeCancellation;
    private bool _disposed;

    private readonly record struct TradeStack(
        GameInventoryType Container,
        ushort Slot,
        uint ItemId,
        bool Hq,
        int Available,
        int Quantity);

    public DalamudPlayerDeliveryService(
        IObjectTable objectTable,
        ICondition condition,
        IGameInventory gameInventory,
        IFramework framework,
        IGameGui gameGui,
        IPluginLog log,
        DalamudInventoryProvider inventoryProvider,
        IProductionHistoryStore? historyStore = null,
        Func<uint, string>? itemName = null)
    {
        _objectTable = objectTable ?? throw new ArgumentNullException(nameof(objectTable));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _gameInventory = gameInventory ?? throw new ArgumentNullException(nameof(gameInventory));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _inventoryProvider = inventoryProvider ?? throw new ArgumentNullException(nameof(inventoryProvider));
        _historyStore = historyStore;
        _itemName = itemName;
    }

    public IReadOnlyList<NearbyPlayer> GetNearbyPlayers(float maxDistance = DefaultNearbyDistance)
    {
        ThrowIfDisposed();
        maxDistance = Math.Clamp(maxDistance, MaximumInteractDistance, 100f);
        var now = MonotonicClock.UtcNow;
        if (now - _nearbyPlayersUpdatedUtc < TimeSpan.FromMilliseconds(500))
            return _nearbyPlayers;

        var result = FrameworkThreadGate.Read(
            _framework,
            () => ReadNearbyPlayers(maxDistance),
            reason =>
            {
                _log.Warning($"[Delivery] Could not enumerate players: {reason}");
                return Array.Empty<NearbyPlayer>();
            });
        _nearbyPlayers = result;
        _nearbyPlayersUpdatedUtc = now;
        return result;
    }

    public DeliveryStatusSnapshot GetStatus()
        => Volatile.Read(ref _status);

    public async Task<DeliveryResult> DeliverAsync(
        PresetDocument preset,
        NearbyPlayer target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ThrowIfDisposed();

        if (!DeliveryPlanBuilder.TryBuild(preset, out var lines, out var planError))
            return Fail(DeliveryState.Failed, planError ?? "方案无法发货。", target.Name, Array.Empty<DeliveryLineStatus>());

        _log.Information(
            $"[Delivery] Plan built: {lines.Count} line(s): "
            + string.Join(", ", lines.Select(static l => $"{l.Name}[{l.ItemId}] x{l.Quantity}{(l.Hq ? " HQ" : " NQ")}")));

        if (!await _runGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            return Fail(DeliveryState.Failed, "已有发货任务正在运行。", target.Name, Array.Empty<DeliveryLineStatus>());

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            _unloadCancellation.Token);
        lock (_sync)
            _activeCancellation = linked;

        try
        {
            var statuses = lines
                .Select(static line => new DeliveryLineStatus(line, 0, line.Quantity, "待发货"))
                .ToArray();
            SetStatus(DeliveryState.Preparing, "正在校验目标与背包…", target.Name, statuses);

            var targetResult = await _framework.Run(
                () => ValidateTarget(target), linked.Token).ConfigureAwait(false);
            if (!targetResult.Success)
                return Fail(DeliveryState.Failed, targetResult.Error!, target.Name, statuses);

            var inventory = _inventoryProvider.GetSnapshot();
            if (!inventory.IsAvailable)
                return Fail(DeliveryState.Failed, inventory.UnavailableReason ?? "背包数据不可用。", target.Name, statuses);

            var deficits = lines
                .Select(line => (line, count: inventory.GetItemCount(line.ItemId)))
                .Where(static pair => pair.line.Hq
                    ? pair.count.Hq < pair.line.Quantity
                    : pair.count.Total - pair.count.Hq < pair.line.Quantity)
                .Select(static pair =>
                {
                    var available = pair.line.Hq
                        ? pair.count.Hq
                        : pair.count.Total - pair.count.Hq;
                    return $"{pair.line.Name}（{(pair.line.Hq ? "HQ" : "NQ")}）缺少 {pair.line.Quantity - available} 个";
                })
                .ToArray();
            if (deficits.Length > 0)
                return Fail(DeliveryState.Failed, "背包数量不足：" + string.Join("；", deficits), target.Name, statuses);

            var remaining = lines.ToDictionary(static line => (line.ItemId, line.Hq), static line => line.Quantity);
            while (remaining.Values.Any(static value => value > 0))
            {
                linked.Token.ThrowIfCancellationRequested();
                var currentTarget = await _framework.Run(
                    () => ValidateTarget(target), linked.Token).ConfigureAwait(false);
                if (!currentTarget.Success)
                    return Fail(DeliveryState.Failed, currentTarget.Error!, target.Name, statuses);

                SetStatus(DeliveryState.OpeningTrade, "正在发起交易请求…", target.Name, statuses);
                if (!await _framework.Run(() =>
                    {
                        unsafe { return SendTradeRequestFor(target.EntityId); }
                    }, linked.Token).ConfigureAwait(false))
                    return Fail(DeliveryState.Failed, "无法发起交易请求。", target.Name, statuses);

                if (!await WaitForAsync(IsTradeOpen, TimeSpan.FromSeconds(8), linked.Token).ConfigureAwait(false))
                    return Fail(DeliveryState.Failed, "交易窗口未打开，已停止发货。", target.Name, statuses);

                var before = _inventoryProvider.GetSnapshot();
                var batch = await _framework.Run(
                    () => BuildBatch(lines, remaining), linked.Token).ConfigureAwait(false);
                if (batch.Count == 0)
                    return Fail(DeliveryState.Failed, "找不到可交易的背包物品，已停止发货。", target.Name, statuses);

                SetStatus(DeliveryState.AddingItems, "正在加入交易物品…", target.Name, statuses);
                var slotsPlaced = 0;
                foreach (var stack in batch)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (!await AddTradeItemAsync(stack, linked.Token).ConfigureAwait(false))
                        return Fail(DeliveryState.Failed, $"无法加入 {stack.ItemId} 的背包栏位。", target.Name, statuses);

                    // Wait for the item to actually appear in a trade slot before moving on.
                    // The CN client's Trade addon updates its slot list one frame after the
                    // context-menu FireCallback returns; without this wait the next item's
                    // context open can collide with the previous item's placement, causing
                    // the second item to be silently skipped.
                    slotsPlaced++;
                    if (!await WaitForTradeSlotFilledAsync(slotsPlaced, stack, linked.Token).ConfigureAwait(false))
                    {
                        _log.Warning(
                            $"[Delivery] Trade slot {slotsPlaced} did not confirm item {stack.ItemId} "
                            + "within timeout; continuing anyway but the trade may be incomplete.");
                    }

                    // Extra inter-item breathing room so the inventory context menu fully closes
                    // before we open it again for the next stack.
                    await Task.Delay(300, linked.Token).ConfigureAwait(false);

                    var quantityRequired = TradeContextMenuPolicy.NeedsQuantityInput(
                        stack.Quantity,
                        stack.Available);
                    // XSZToolbox observes the dialog after every context-menu trade:
                    // the CN client may show it for a one-item request or a full stack.
                    // Keep the optional path short so direct full-stack placement is fast.
                    var quantityWindowTimeout = quantityRequired
                        ? TimeSpan.FromSeconds(3)
                        : TimeSpan.FromMilliseconds(1500);
                    var quantityWindowOpened = await WaitForAsync(
                        IsInputNumericOpen,
                        quantityWindowTimeout,
                        linked.Token).ConfigureAwait(false);
                    _log.Information(
                        $"[Delivery] Quantity dialog for item {stack.ItemId}: "
                        + $"requested={stack.Quantity}, available={stack.Available}, "
                        + $"required={quantityRequired}, opened={quantityWindowOpened}.");

                    if (!quantityWindowOpened)
                    {
                        if (quantityRequired)
                        {
                            _log.Error(
                                $"[Delivery] Expected InputNumeric for partial stack item {stack.ItemId}, "
                                + "but it did not appear.");
                            return Fail(DeliveryState.Failed, "数量输入窗口未出现，已停止发货。", target.Name, statuses);
                        }

                        continue;
                    }

                    var quantityConfirmed = await _framework.Run(
                        () =>
                        {
                            unsafe { return ConfirmInputNumeric(stack.Quantity); }
                        }, linked.Token).ConfigureAwait(false);
                    _log.Information(
                        $"[Delivery] Quantity dialog confirmation for item {stack.ItemId}: "
                        + $"confirmed={quantityConfirmed}, quantity={stack.Quantity}.");
                    if (!quantityConfirmed)
                        return Fail(DeliveryState.Failed, "数量输入窗口未能确认，已停止发货。", target.Name, statuses);

                    var quantityWindowClosed = await WaitForAsync(
                        () => !IsInputNumericOpen(),
                        TimeSpan.FromSeconds(3),
                        linked.Token).ConfigureAwait(false);
                    _log.Information(
                        $"[Delivery] Quantity dialog close for item {stack.ItemId}: "
                        + $"closed={quantityWindowClosed}.");
                    if (!quantityWindowClosed)
                        return Fail(DeliveryState.Failed, "数量输入窗口确认后未关闭，已停止发货。", target.Name, statuses);
                }

                // Wait for all items to fully appear in the trade window before locking
                _log.Information("[Delivery] All items added, waiting before locking trade...");
                await Task.Delay(1000, linked.Token).ConfigureAwait(false);

                SetStatus(DeliveryState.WaitingForPartner, "等待对方确认交易…", target.Name, statuses);
                if (!await _framework.Run(() =>
                    {
                        unsafe { return LockTradeWindow(); }
                    }, linked.Token).ConfigureAwait(false))
                    return Fail(DeliveryState.Failed, "无法锁定交易窗口。", target.Name, statuses);

                if (!await WaitForAsync(IsPartnerAccepted, TimeSpan.FromSeconds(30), linked.Token)
                        .ConfigureAwait(false))
                    return Fail(DeliveryState.Failed, "对方未在限定时间内确认交易。", target.Name, statuses);

                SetStatus(DeliveryState.Confirming, "正在确认最终交易…", target.Name, statuses);
                if (!await WaitForAsync(IsYesNoOpen, TimeSpan.FromSeconds(8), linked.Token).ConfigureAwait(false)
                    || !await _framework.Run(() =>
                        {
                            unsafe { return ConfirmYesNo(); }
                        }, linked.Token).ConfigureAwait(false))
                    return Fail(DeliveryState.Failed, "交易最终确认窗口未出现。", target.Name, statuses);

                if (!await WaitForAsync(() => !IsTradeOpen(), TimeSpan.FromSeconds(30), linked.Token)
                        .ConfigureAwait(false))
                    return Fail(DeliveryState.Failed, "交易结果未确认，已停止发货。", target.Name, statuses);

                await Task.Delay(1000, linked.Token).ConfigureAwait(false);
                var after = _inventoryProvider.GetSnapshot();
                foreach (var stack in batch)
                {
                    var key = (stack.ItemId, stack.Hq);
                    if (!remaining.TryGetValue(key, out var outstanding))
                        continue;
                    var beforeCount = before.GetItemCount(stack.ItemId);
                    var afterCount = after.GetItemCount(stack.ItemId);
                    var beforeQuality = stack.Hq ? beforeCount.Hq : beforeCount.Total - beforeCount.Hq;
                    var afterQuality = stack.Hq ? afterCount.Hq : afterCount.Total - afterCount.Hq;
                    if (beforeQuality - afterQuality < stack.Quantity)
                        return Fail(DeliveryState.Failed, $"{stack.ItemId} 的背包数量未按预期减少，未报告为成功。", target.Name, statuses);

                    remaining[key] = Math.Max(0, outstanding - stack.Quantity);
                    _historyStore?.Append(new ProductionHistoryEntry
                    {
                        EventType = ProductionHistoryEventType.Trade,
                        ItemId = stack.ItemId,
                        ItemName = _itemName?.Invoke(stack.ItemId) ?? stack.ItemId.ToString(),
                        Quantity = stack.Quantity,
                        Quality = stack.Hq ? ProductionHistoryQuality.Hq : ProductionHistoryQuality.Nq,
                        TradePartner = target.Name,
                        WorldName = target.World,
                    });
                    var index = Array.FindIndex(statuses, status => status.Line.ItemId == stack.ItemId && status.Line.Hq == stack.Hq);
                    if (index >= 0)
                    {
                        var sent = statuses[index].Sent + stack.Quantity;
                        statuses[index] = statuses[index] with
                        {
                            Sent = sent,
                            Remaining = Math.Max(0, statuses[index].Line.Quantity - sent),
                            State = Math.Max(0, statuses[index].Line.Quantity - sent) == 0 ? "已完成" : "进行中",
                        };
                    }
                }
                SetStatus(DeliveryState.AddingItems, "已完成一轮交易，准备下一轮…", target.Name, statuses);
            }

            SetStatus(DeliveryState.Completed, "发货完成。", target.Name, statuses);
            return new DeliveryResult(true, DeliveryState.Completed, "发货完成。", statuses);
        }
        catch (OperationCanceledException)
        {
            SetStatus(DeliveryState.Cancelled, "发货已取消。", target.Name, Array.Empty<DeliveryLineStatus>());
            return new DeliveryResult(false, DeliveryState.Cancelled, "发货已取消。", Array.Empty<DeliveryLineStatus>());
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[Delivery] Unhandled delivery failure.");
            return Fail(DeliveryState.Failed, $"发货失败：{ex.Message}", target.Name, Array.Empty<DeliveryLineStatus>());
        }
        finally
        {
            lock (_sync)
                _activeCancellation = null;
            _runGate.Release();
        }
    }

    public void Cancel()
    {
        lock (_sync)
            _activeCancellation?.Cancel();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _unloadCancellation.Cancel();
        lock (_sync)
            _activeCancellation?.Cancel();
        // The run gate and the unload token source are deliberately not disposed: a run that is
        // still unwinding after unload must be able to Release() the gate and observe the
        // cancelled token (OperationCanceledException), not hit ObjectDisposedException. Neither
        // holds an unmanaged handle here (no AvailableWaitHandle, no CancelAfter timer).
    }

    private IReadOnlyList<NearbyPlayer> ReadNearbyPlayers(float maxDistance)
    {
        var local = _objectTable.LocalPlayer;
        if (local is null)
            return Array.Empty<NearbyPlayer>();

        return _objectTable
            .OfType<IPlayerCharacter>()
            .Where(player => player.GameObjectId != local.GameObjectId
                && player.ObjectKind == ObjectKind.Pc
                && player.IsTargetable
                && !player.IsDead
                && player.CurrentDistance <= maxDistance)
            .OrderBy(player => player.CurrentDistance)
            .Select(player => new NearbyPlayer(
                player.GameObjectId,
                player.EntityId,
                player.Name.ToString(),
                ReadWorldName(player),
                player.CurrentDistance,
                player.IsTargetable))
            .ToArray();
    }

    private static string ReadWorldName(IPlayerCharacter player)
    {
        try
        {
            return player.CurrentWorld.IsValid ? player.CurrentWorld.Value.Name.ToString() : "未知世界";
        }
        catch
        {
            return "未知世界";
        }
    }

    private (bool Success, string? Error) ValidateTarget(NearbyPlayer target)
    {
        var local = _objectTable.LocalPlayer;
        var current = _objectTable.SearchById(target.GameObjectId) as IPlayerCharacter;
        if (local is null || current is null)
            return (false, "本地玩家或目标玩家已不可用。");
        if (current.GameObjectId == local.GameObjectId || current.EntityId != target.EntityId)
            return (false, "目标玩家已发生变化，请重新选择。");
        if (current.ObjectKind != ObjectKind.Pc || !current.IsTargetable || current.IsDead)
            return (false, "目标不是可交易的真实玩家。");
        if (current.CurrentDistance > MaximumInteractDistance)
            return (false, $"目标距离过远（{current.CurrentDistance} yalms），请靠近后重试。");
        if (_condition[ConditionFlag.InCombat] || _condition[ConditionFlag.BetweenAreas]
            || _condition[ConditionFlag.BetweenAreas51])
            return (false, "当前处于战斗或区域切换状态，不能发货。");
        return (true, null);
    }

    private unsafe bool SendTradeRequestFor(uint entityId)
    {
        var manager = InventoryManager.Instance();
        if (manager == null || entityId == 0)
            return false;
        manager->SendTradeRequest(entityId);
        return true;
    }

    private enum TradeContextAttempt
    {
        Waiting,
        ContextRequested,
        Completed,
        Failed,
    }

    private async Task<bool> AddTradeItemAsync(TradeStack stack, CancellationToken cancellationToken)
    {
        var contextRequested = false;
        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(5);
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = await _framework.Run(
                () => TryOpenAndSelectTradeContext(stack, contextRequested),
                cancellationToken).ConfigureAwait(false);
            switch (attempt)
            {
                case TradeContextAttempt.Completed:
                    return true;
                case TradeContextAttempt.Failed:
                    return false;
                case TradeContextAttempt.ContextRequested:
                    contextRequested = true;
                    break;
            }

            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        _log.Error($"[Delivery] Timed out waiting for the inventory trade menu for item {stack.ItemId}.");
        return false;
    }

    private unsafe TradeContextAttempt TryOpenAndSelectTradeContext(TradeStack stack, bool contextRequested)
    {
        var trade = _gameGui.GetAddonByName<AtkUnitBase>("Trade", 1);
        if (trade == null || !trade->IsVisible || !trade->IsReady)
        {
            // Trade is created before its nodes become ready. This is a normal
            // transition immediately after SendTradeRequest, not a terminal error.
            return TradeContextAttempt.Waiting;
        }

        var contextAgent = AgentInventoryContext.Instance();
        var agentModule = AgentModule.Instance();
        if (contextAgent == null || agentModule == null)
        {
            return TradeContextAttempt.Waiting;
        }

        if (!contextRequested)
        {
            var inventoryAgent = agentModule->GetAgentByInternalId(AgentId.Inventory);
            if (inventoryAgent == null)
            {
                return TradeContextAttempt.Waiting;
            }

            contextAgent->OpenForItemSlot(
                (InventoryType)stack.Container,
                stack.Slot,
                0,
                inventoryAgent->GetAddonId());
            _log.Information(
                $"[Delivery] Opened inventory context for item {stack.ItemId} "
                + $"(container={stack.Container}, slot={stack.Slot}, qty={stack.Quantity}).");
            return TradeContextAttempt.ContextRequested;
        }

        var contextMenu = _gameGui.GetAddonByName<AtkUnitBase>("ContextMenu", 1);
        if (contextMenu == null || !contextMenu->IsVisible || !contextMenu->IsReady)
            return TradeContextAttempt.Waiting;

        var labels = new List<string>();
        foreach (var value in contextAgent->EventParams)
        {
            if (value.Type != AtkValueType.String || !value.String.HasValue)
                continue;
            labels.Add(MemoryHelper.ReadSeStringNullTerminated((nint)value.String.Value).TextValue);
        }

        var tradeIndex = TradeContextMenuPolicy.FindTradeEntryIndex(labels);
        if (tradeIndex < 0)
            return TradeContextAttempt.Waiting;

        var values = stackalloc AtkValue[5];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        values[1] = new AtkValue { Type = AtkValueType.Int, Int = tradeIndex };
        values[2] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        values[3] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        values[4] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        contextMenu->FireCallback(5, values, true);
        _log.Information($"[Delivery] Selected inventory trade action for item {stack.ItemId} at menu index {tradeIndex}.");
        return TradeContextAttempt.Completed;
    }

    private IReadOnlyList<TradeStack> BuildBatch(
        IReadOnlyList<DeliveryLine> lines,
        IReadOnlyDictionary<(uint ItemId, bool Hq), int> remaining)
    {
        var batch = new List<TradeStack>(TradeSlots);
        foreach (var line in lines)
        {
            if (!remaining.TryGetValue((line.ItemId, line.Hq), out var left) || left <= 0)
                continue;

            var foundForLine = false;
            foreach (var container in MainBags)
            {
                foreach (var item in _gameInventory.GetInventoryItems(container))
                {
                    if (batch.Count >= TradeSlots)
                    {
                        // Trade window is full — stop building the entire batch.
                        _log.Information(
                            $"[Delivery] BuildBatch: trade slots full ({TradeSlots}), "
                            + "stopping batch construction.");
                        goto batchDone;
                    }
                    if (left <= 0)
                        break; // this line is fully allocated; move to the next line

                    if (item.IsEmpty || item.Quantity <= 0)
                        continue;
                    if (item.BaseItemId != line.ItemId || item.IsHq != line.Hq)
                        continue;

                    // Log why an item that matches ItemId/Hq might still be skipped.
                    if (item.IsCollectable)
                    {
                        _log.Warning(
                            $"[Delivery] BuildBatch: skipping item {line.ItemId} ({line.Name}) "
                            + "because IsCollectable=true — collectables cannot be traded.");
                        continue;
                    }
                    if (item.SpiritbondOrCollectability != 0)
                    {
                        _log.Warning(
                            $"[Delivery] BuildBatch: skipping item {line.ItemId} ({line.Name}) "
                            + $"because SpiritbondOrCollectability={item.SpiritbondOrCollectability} != 0 "
                            + "(spiritbound items cannot be traded).");
                        continue;
                    }

                    foundForLine = true;
                    var quantity = Math.Min(left, item.Quantity);
                    batch.Add(new TradeStack(
                        container,
                        checked((ushort)item.InventorySlot),
                        line.ItemId,
                        line.Hq,
                        item.Quantity,
                        quantity));
                    left -= quantity;
                }

                if (left <= 0)
                    break; // move to next line
            }
            if (!foundForLine)
                _log.Warning(
                    $"[Delivery] BuildBatch: no matching inventory slot found for "
                    + $"item {line.ItemId} ({line.Name}), HQ={line.Hq}, remaining={left}.");
        }
        batchDone:
        _log.Information(
            $"[Delivery] BuildBatch result: {batch.Count} stack(s) — "
            + string.Join(", ", batch.Select(static s => $"{s.ItemId} x{s.Quantity}")));
        return batch;
    }

    private unsafe bool LockTradeWindow()
    {
        var trade = _gameGui.GetAddonByName<AtkUnitBase>("Trade", 1);
        if (trade == null || !trade->IsVisible || !trade->IsReady)
            return false;
        var values = stackalloc AtkValue[2];
        // Trade.Callback(0, 0) is the game's pre-confirm action. Action 3 is
        // not a lock operation on the CN client and can remove the placed stack.
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        values[1] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        trade->FireCallback(2, values, true);
        _log.Information("[Delivery] Sent trade pre-confirm callback (0, 0).");
        return true;
    }

    private unsafe bool ConfirmInputNumeric(int quantity)
    {
        var input = _gameGui.GetAddonByName<AtkUnitBase>("InputNumeric", 1);
        if (input == null || !input->IsVisible || !input->IsReady)
            return false;
        var value = new AtkValue { Type = AtkValueType.Int, Int = quantity };
        input->FireCallback(1, &value, true);
        return true;
    }

    private unsafe bool ConfirmYesNo()
    {
        var yesNo = _gameGui.GetAddonByName<AtkUnitBase>("SelectYesno", 1);
        if (yesNo == null || !yesNo->IsVisible || !yesNo->IsReady)
            return false;
        var value = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        yesNo->FireCallback(1, &value, true);
        return true;
    }

    private bool IsTradeOpen()
        => _condition[ConditionFlag.TradeOpen];

    /// <summary>
    /// Waits until the context menu has closed after placing an item, confirming the
    /// game has finished processing the placement. This mirrors XSZToolbox's approach
    /// of ensuring each item is fully placed before opening the context for the next.
    /// </summary>
    private async Task<bool> WaitForTradeSlotFilledAsync(
        int expectedSlots,
        TradeStack stack,
        CancellationToken cancellationToken)
    {
        // Wait for ContextMenu to close — the CN client keeps it open while processing
        // the trade placement; once it disappears the item is either in the trade window
        // or the InputNumeric dialog has taken over.
        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(3);
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var menuClosed = await _framework.Run(
                () =>
                {
                    unsafe
                    {
                        var menu = _gameGui.GetAddonByName<AtkUnitBase>("ContextMenu", 1);
                        return menu == null || !menu->IsVisible;
                    }
                },
                cancellationToken).ConfigureAwait(false);
            if (menuClosed)
            {
                _log.Information(
                    $"[Delivery] Context menu closed after placing item {stack.ItemId} "
                    + $"(slot {expectedSlots}).");
                return true;
            }
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }
        _log.Warning(
            $"[Delivery] Context menu did not close within 3s for item {stack.ItemId}; "
            + "continuing but placement may be incomplete.");
        return false;
    }

    private bool IsPartnerAccepted()
        => FrameworkThreadGate.Read(
            _framework,
            () =>
            {
                unsafe { return ReadPartnerAccepted(); }
            },
            static _ => false);

    private unsafe bool ReadPartnerAccepted()
    {
        var manager = InventoryManager.Instance();
        if (manager == null || !_condition[ConditionFlag.TradeOpen])
            return false;
        return manager->TradeRemoteState is TradeState.LockedIn or TradeState.WaitingForConfirmation
            or TradeState.Confirmed;
    }

    private bool IsInputNumericOpen()
        => FrameworkThreadGate.Read(
            _framework,
            () =>
            {
                unsafe { return ReadInputNumericOpen(); }
            },
            static _ => false);

    private unsafe bool ReadInputNumericOpen()
    {
        var input = _gameGui.GetAddonByName<AtkUnitBase>("InputNumeric", 1);
        return input != null && input->IsVisible && input->IsReady;
    }

    private bool IsYesNoOpen()
        => FrameworkThreadGate.Read(
            _framework,
            () =>
            {
                unsafe { return ReadYesNoOpen(); }
            },
            static _ => false);

    private unsafe bool ReadYesNoOpen()
    {
        var yesNo = _gameGui.GetAddonByName<AtkUnitBase>("SelectYesno", 1);
        return yesNo != null && yesNo->IsVisible && yesNo->IsReady;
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
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }

    private void SetStatus(
        DeliveryState state,
        string message,
        string? targetName,
        IReadOnlyList<DeliveryLineStatus> lines)
    {
        Volatile.Write(ref _status, new DeliveryStatusSnapshot(state, message, targetName, lines.ToArray()));
        // Status changes are made only at real delivery transitions, never per poll.
        Ruri.Core.Execution.OperationProgress.Report($"发货：{message}");
    }

    private DeliveryResult Fail(
        DeliveryState state,
        string message,
        string? targetName,
        IReadOnlyList<DeliveryLineStatus> lines)
    {
        SetStatus(state, message, targetName, lines);
        return new DeliveryResult(false, state, message, lines);
    }

    private static readonly GameInventoryType[] MainBags =
    [
        GameInventoryType.Inventory1,
        GameInventoryType.Inventory2,
        GameInventoryType.Inventory3,
        GameInventoryType.Inventory4,
    ];

    private void ThrowIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(DalamudPlayerDeliveryService));
    }
}
