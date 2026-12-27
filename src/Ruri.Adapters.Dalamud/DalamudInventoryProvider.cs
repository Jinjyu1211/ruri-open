using System;
using System.Collections.Generic;
using Dalamud.Game.Inventory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Ruri.Core.Inventory;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;

namespace Ruri.Adapters.Dalamud;

/// <summary>Creates exact snapshots of the four player inventory bags.</summary>
public sealed class DalamudInventoryProvider : IInventoryProvider, ILiveInventoryItemCounter, IInventoryItemTotalReader
{
    private static readonly GameInventoryType[] MainBags =
    [
        GameInventoryType.Inventory1,
        GameInventoryType.Inventory2,
        GameInventoryType.Inventory3,
        GameInventoryType.Inventory4,
    ];

    private static readonly GameInventoryType[] DiagnosticBags =
    [
        .. MainBags,
        GameInventoryType.SaddleBag1,
        GameInventoryType.SaddleBag2,
        GameInventoryType.PremiumSaddleBag1,
        GameInventoryType.PremiumSaddleBag2,
    ];

    private readonly IGameInventory _gameInventory;
    private readonly IFramework _framework;
    private readonly IPluginLog? _log;

    public DalamudInventoryProvider(IGameInventory gameInventory, IFramework framework, IPluginLog? log = null)
    {
        _gameInventory = gameInventory;
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _log = log;
    }

    /// <summary>
    /// Reads the current bags. Container access is marshaled to the framework update
    /// thread; when that thread cannot service the read the snapshot fails closed.
    /// </summary>
    public InventorySnapshot GetSnapshot()
        => FrameworkThreadGate.Read(_framework, GetSnapshotOnFrameworkThread, FailClosed);

    /// <summary>
    /// Equals <c>GetSnapshot().GetItemCount(itemId).Total</c> and the snapshot's availability, without
    /// building the full item dictionary (used by polling loops).
    /// </summary>
    InventoryItemTotal IInventoryItemTotalReader.ReadItemTotal(uint itemId)
        => FrameworkThreadGate.Read(
            _framework,
            () => ReadItemTotalOnFrameworkThread(itemId),
            reason =>
            {
                var closed = FailClosed(reason);
                return new InventoryItemTotal(closed.IsAvailable, closed.UnavailableReason, 0);
            });

    /// <summary>
    /// Uses the game's own item-count function. This mirrors the count used by fishing
    /// automation and remains authoritative when Dalamud's slot snapshot misses a stack.
    /// </summary>
    public bool TryGetLiveItemCount(uint itemId, out (int Total, int Hq) count)
    {
        try
        {
            var result = FrameworkThreadGate.Read(
                _framework,
                () => ReadLiveItemCountOnFrameworkThread(itemId),
                reason =>
                {
                    _log?.Warning($"[Inventory] Live count for item {itemId} unavailable ({reason}).");
                    return (Success: false, Count: (Total: 0, Hq: 0));
                });
            count = result.Count;
            return result.Success;
        }
        catch (Exception ex)
        {
            _log?.Warning(ex, $"[Inventory] Live count for item {itemId} failed; using the slot snapshot.");
            count = (0, 0);
            return false;
        }
    }

    /// <summary>
    /// Returns a read-only location summary for an item. This is intentionally broader than
    /// planning: saddlebag values are reported to explain why they cannot satisfy a recipe.
    /// </summary>
    public string DescribeItemLocations(uint itemId)
        => FrameworkThreadGate.Read(
            _framework,
            () => DescribeItemLocationsOnFrameworkThread(itemId),
            reason => $"物品 {itemId}：无法检查所在位置（{reason}）");

    private InventorySnapshot FailClosed(string reason)
    {
        _log?.Warning($"[Inventory] {reason}; failing closed.");
        return new InventorySnapshot
        {
            IsAvailable = false,
            UnavailableReason = reason,
            Items = new Dictionary<uint, (int Total, int Hq)>(),
            EmptySlots = 0,
        };
    }

    private InventorySnapshot GetSnapshotOnFrameworkThread()
    {
        var items = new Dictionary<uint, (int Total, int Hq)>();
        var emptySlots = 0;
        var observedSlots = 0;
        var isAvailable = true;
        string? unavailableReason = null;

        try
        {
            foreach (var bag in MainBags)
            {
                var bagItems = _gameInventory.GetInventoryItems(bag);
                observedSlots += bagItems.Length;

                foreach (var item in bagItems)
                {
                    if (item.IsEmpty)
                    {
                        emptySlots++;
                        continue;
                    }

                    var itemId = item.BaseItemId;
                    if (itemId == 0 || item.Quantity == 0)
                        continue;

                    items.TryGetValue(itemId, out var count);
                    var quantity = checked((int)item.Quantity);
                    items[itemId] = (
                        checked(count.Total + quantity),
                        checked(count.Hq + (item.IsHq ? quantity : 0)));
                }
            }

            // Recipe crystals live in a separate container. They contribute material counts,
            // but their fixed slots are not player-bag space and must not affect EmptySlots.
            var crystalItems = _gameInventory.GetInventoryItems(GameInventoryType.Crystals);
            foreach (var item in crystalItems)
            {
                var itemId = item.BaseItemId;
                if (item.IsEmpty || itemId == 0 || item.Quantity == 0)
                    continue;

                items.TryGetValue(itemId, out var count);
                var quantity = checked((int)item.Quantity);
                items[itemId] = (
                    checked(count.Total + quantity),
                    checked(count.Hq + (item.IsHq ? quantity : 0)));
            }

            if (crystalItems.Length != 18)
            {
                isAvailable = false;
                unavailableReason = $"水晶栏格数异常（应为 18，读到 {crystalItems.Length}）";
                _log?.Warning($"[Inventory] {unavailableReason}; failing closed.");
            }

            // Scrip exchanges expose their balances through the currency container. Including
            // those rows lets purchase preflight reject an unaffordable exchange before Omni
            // teleports or starts vnavmesh navigation.
            foreach (var item in _gameInventory.GetInventoryItems(GameInventoryType.Currency))
            {
                var itemId = item.BaseItemId;
                if (item.IsEmpty || itemId == 0 || item.Quantity == 0)
                    continue;

                items.TryGetValue(itemId, out var count);
                var quantity = checked((int)item.Quantity);
                items[itemId] = (
                    checked(count.Total + quantity),
                    checked(count.Hq + (item.IsHq ? quantity : 0)));
            }

            // The four standard bags contain 140 slots. Anything else is an
            // incomplete observation and must block the safety guard.
            if (observedSlots != 140)
            {
                _log?.Warning(
                    $"[Inventory] Expected 140 main-bag slots but observed {observedSlots}; failing closed.");
                emptySlots = 0;
                isAvailable = false;
                unavailableReason = $"背包格数异常（应为 140，读到 {observedSlots}）";
            }
        }
        catch (Exception ex)
        {
            _log?.Error(ex, "[Inventory] Failed to read the main inventory bags; failing closed.");
            items.Clear();
            emptySlots = 0;
            isAvailable = false;
            unavailableReason = "读取背包失败";
        }

        return new InventorySnapshot
        {
            IsAvailable = isAvailable,
            UnavailableReason = unavailableReason,
            Items = items,
            EmptySlots = emptySlots,
        };
    }

    /// <summary>Mirrors <see cref="GetSnapshotOnFrameworkThread"/> (same containers, rules and logs) for one item.</summary>
    private InventoryItemTotal ReadItemTotalOnFrameworkThread(uint itemId)
    {
        var total = 0;
        var observedSlots = 0;
        var isAvailable = true;
        string? unavailableReason = null;

        try
        {
            foreach (var bag in MainBags)
            {
                var bagItems = _gameInventory.GetInventoryItems(bag);
                observedSlots += bagItems.Length;
                foreach (var item in bagItems)
                {
                    if (item.IsEmpty || item.BaseItemId != itemId || itemId == 0 || item.Quantity == 0)
                        continue;
                    total = checked(total + checked((int)item.Quantity));
                }
            }

            var crystalItems = _gameInventory.GetInventoryItems(GameInventoryType.Crystals);
            foreach (var item in crystalItems)
            {
                if (item.IsEmpty || item.BaseItemId != itemId || itemId == 0 || item.Quantity == 0)
                    continue;
                total = checked(total + checked((int)item.Quantity));
            }

            if (crystalItems.Length != 18)
            {
                isAvailable = false;
                unavailableReason = $"水晶栏格数异常（应为 18，读到 {crystalItems.Length}）";
                _log?.Warning($"[Inventory] {unavailableReason}; failing closed.");
            }

            foreach (var item in _gameInventory.GetInventoryItems(GameInventoryType.Currency))
            {
                if (item.IsEmpty || item.BaseItemId != itemId || itemId == 0 || item.Quantity == 0)
                    continue;
                total = checked(total + checked((int)item.Quantity));
            }

            if (observedSlots != 140)
            {
                _log?.Warning(
                    $"[Inventory] Expected 140 main-bag slots but observed {observedSlots}; failing closed.");
                isAvailable = false;
                unavailableReason = $"背包格数异常（应为 140，读到 {observedSlots}）";
            }
        }
        catch (Exception ex)
        {
            _log?.Error(ex, "[Inventory] Failed to read the main inventory bags; failing closed.");
            total = 0;
            isAvailable = false;
            unavailableReason = "读取背包失败";
        }

        return new InventoryItemTotal(isAvailable, unavailableReason, total);
    }

    private static unsafe (bool Success, (int Total, int Hq) Count) ReadLiveItemCountOnFrameworkThread(uint itemId)
    {
        if (itemId == 0)
            return (false, (0, 0));

        var inventoryManager = InventoryManager.Instance();
        if (inventoryManager == null)
            return (false, (0, 0));

        // Bait cannot live in equipped or armory containers. Excluding both keeps this
        // count aligned with items that the game can consume directly from the main bags.
        var nq = inventoryManager->GetInventoryItemCount(
            itemId, isHq: false, checkEquipped: false, checkArmory: false, minCollectability: 0);
        var hq = inventoryManager->GetInventoryItemCount(
            itemId, isHq: true, checkEquipped: false, checkArmory: false, minCollectability: 0);
        return (true, (checked(nq + hq), hq));
    }

    private string DescribeItemLocationsOnFrameworkThread(uint itemId)
    {
        try
        {
            var observations = new List<InventoryContainerObservation>();
            foreach (var container in DiagnosticBags)
            {
                foreach (var item in _gameInventory.GetInventoryItems(container))
                {
                    if (item.IsEmpty || item.Quantity <= 0)
                        continue;

                    observations.Add(new InventoryContainerObservation(
                        container.ToString(),
                        item.ItemId,
                        item.BaseItemId,
                        item.Quantity));
                }
            }

            return InventoryLocationSummary.Format(itemId, observations);
        }
        catch (Exception ex)
        {
            _log?.Error(ex, $"[Inventory] Failed to inspect item {itemId} locations.");
            return $"物品 {itemId}：检查所在位置失败（{ex.GetType().Name}）";
        }
    }
}
