using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Ruri.Adapters.Dalamud;

/// <summary>A quest objective area the game marks on the map (Map.QuestMarkers).</summary>
public sealed record QuestMarkerArea(uint TerritoryId, Vector3 Position, float Radius, uint LevelId);

/// <summary>An object in the world (event object, gathering point, NPC) ruri may walk to and use.</summary>
public sealed record FieldObject(ulong GameObjectId, uint BaseId, ObjectKind Kind, Vector3 Position, float Distance, bool Targetable);

/// <summary>
/// The field part of repeatable quests: quest map markers, event objects and quest-only gathering
/// points (allied society gathering dailies spawn their own nodes in the quest area). Gathering
/// window layout as ruri's gathering engine reads it (AtkValues: 8 slots of 11 values from index
/// 5, item id at +1; gather = callback (slot, 0)). Framework thread only, fails closed.
/// Pending Manual Validation.
/// </summary>
public sealed class QuestFieldDriver
{
    public const string GatheringAddon = "Gathering";
    private const int SlotStart = 5;
    private const int SlotStride = 11;
    private const int SlotCount = 8;

    private static readonly TimeSpan SwingPoll = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan SwingStart = TimeSpan.FromMilliseconds(1200);
    private static readonly TimeSpan SwingLimit = TimeSpan.FromSeconds(6);

    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IObjectTable _objectTable;
    private readonly ICondition _condition;
    private readonly IPluginLog _log;

    public QuestFieldDriver(IFramework framework, IGameGui gameGui, IObjectTable objectTable, ICondition condition, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _objectTable = objectTable ?? throw new ArgumentNullException(nameof(objectTable));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>Map markers of an accepted quest (matched by full id or the low 16 bits).</summary>
    public Task<IReadOnlyList<QuestMarkerArea>> ReadQuestMarkersAsync(uint questId, CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<QuestMarkerArea>>(() =>
        {
            var result = new List<QuestMarkerArea>();
            unsafe
            {
                var map = Map.Instance();
                if (map == null)
                    return result;
                foreach (var marker in map->QuestMarkers)
                {
                    if (marker.ObjectiveId != questId && marker.ObjectiveId != (questId & 0xFFFF))
                        continue;
                    foreach (var data in marker.MarkerData)
                        result.Add(new QuestMarkerArea(data.TerritoryTypeId, data.Position, data.Radius, data.LevelId));
                }
            }

            return result;
        }, cancellationToken);

    /// <summary>Objects with one of <paramref name="baseIds"/> within <paramref name="range"/> y of <paramref name="center"/> (player when null), nearest first.</summary>
    public Task<IReadOnlyList<FieldObject>> FindAsync(IReadOnlyCollection<uint> baseIds, Vector3? center, float range, CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<FieldObject>>(() =>
        {
            var player = _objectTable.LocalPlayer;
            if (player is null)
                return [];
            var origin = center ?? player.Position;
            return _objectTable
                .Where(obj => baseIds.Contains(obj.BaseId) && Vector3.Distance(obj.Position, origin) <= range)
                .Select(obj => new FieldObject(obj.GameObjectId, obj.BaseId, obj.ObjectKind, obj.Position, Vector3.Distance(obj.Position, player.Position), obj.IsTargetable))
                .OrderBy(static o => o.Distance)
                .ToList();
        }, cancellationToken);

    /// <summary>Interacts with an object by its game object id when it is within 4 y and targetable.</summary>
    public async Task<bool> InteractAsync(ulong gameObjectId, CancellationToken cancellationToken)
    {
        if (!await MountGuard.EnsureDismountedAsync(_framework, _condition, _log, "Quest object", cancellationToken).ConfigureAwait(false))
            return false;
        await MountGuard.WaitLandedAsync(_framework, _condition, cancellationToken).ConfigureAwait(false);
        return await _framework.Run(() =>
        {
            var player = _objectTable.LocalPlayer;
            var target = player is null ? null : _objectTable.FirstOrDefault(obj => obj.GameObjectId == gameObjectId);
            if (target is null || !target.IsTargetable || Vector3.Distance(target.Position, player!.Position) > 4.5f)
                return false;
            unsafe
            {
                MountGuard.Interact(target);
            }

            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> IsGatheringAsync(CancellationToken cancellationToken)
        => FrameworkThreadGate.IsShuttingDown(_framework)
            ? Task.FromResult(false)
            : _framework.Run(() => _condition[ConditionFlag.Gathering] || IsReady(GatheringAddon), cancellationToken);

    /// <summary>
    /// Waits until the swing just sent is over and the window takes the next one (or the node is gone). A swing the
    /// game refused never starts, which ends the wait early.
    /// </summary>
    public async Task WaitSwingAsync(CancellationToken cancellationToken)
    {
        var started = false;
        for (var waited = TimeSpan.Zero; waited < SwingLimit; waited += SwingPoll)
        {
            await Task.Delay(SwingPoll, cancellationToken).ConfigureAwait(false);
            var (swinging, over) = await _framework.Run(
                () => (_condition[ConditionFlag.ExecutingGatheringAction], !_condition[ConditionFlag.Gathering] || IsReady(GatheringAddon)),
                cancellationToken).ConfigureAwait(false);
            started |= swinging;
            if (!swinging && (started ? over : waited >= SwingStart))
                return;
        }
    }

    /// <summary>Item ids of the open gathering window's slots (empty when it is not open).</summary>
    public Task<IReadOnlyList<uint>> ReadGatheringSlotsAsync(CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<uint>>(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(GatheringAddon, 1).Address;
                if (addon == null || !addon->IsVisible || !addon->IsReady || addon->AtkValuesCount <= SlotStart + SlotCount * SlotStride)
                    return [];
                var slots = new uint[SlotCount];
                for (var i = 0; i < SlotCount; i++)
                {
                    var value = addon->AtkValues[SlotStart + i * SlotStride + 1];
                    slots[i] = value.Type is AtkValueType.UInt or AtkValueType.Int ? value.UInt : 0;
                }

                return slots;
            }
        }, cancellationToken);

    /// <summary>Gathers the item in a slot once (callback slot, 0).</summary>
    public Task<bool> GatherSlotAsync(int slot, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(GatheringAddon, 1).Address;
                if (addon == null || !addon->IsVisible || !addon->IsReady)
                    return false;
                var values = stackalloc AtkValue[2];
                values[0] = new AtkValue { Type = AtkValueType.Int, Int = slot };
                values[1] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                addon->FireCallback(2, values, true);
                return true;
            }
        }, cancellationToken);

    /// <summary>Closes the gathering window (callback -1).</summary>
    public Task<bool> CloseGatheringAsync(CancellationToken cancellationToken)
        => FrameworkThreadGate.IsShuttingDown(_framework) ? Task.FromResult(false) : _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(GatheringAddon, 1).Address;
                if (addon == null || !addon->IsVisible)
                    return false;
                var value = new AtkValue { Type = AtkValueType.Int, Int = -1 };
                addon->FireCallback(1, &value, true);
                return true;
            }
        }, cancellationToken);

    /// <summary>
    /// Gathers <paramref name="itemId"/> at the open node until the node closes. Returns the number
    /// of swings, or -1 when the node does not offer the item (the quest no longer wants it).
    /// </summary>
    public async Task<int> GatherItemAtOpenNodeAsync(uint itemId, CancellationToken cancellationToken)
    {
        var swings = 0;
        var lastCount = await ItemCountAsync(itemId, cancellationToken).ConfigureAwait(false);
        var fruitless = 0;
        try
        {
            for (var i = 0; i < 40; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var slots = await ReadGatheringSlotsAsync(cancellationToken).ConfigureAwait(false);
                if (slots.Count == 0)
                {
                    if (!await IsGatheringAsync(cancellationToken).ConfigureAwait(false))
                        return swings;
                    await Task.Delay(300, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var slot = slots.ToList().IndexOf(itemId);
                if (slot < 0)
                {
                    await CloseGatheringAsync(cancellationToken).ConfigureAwait(false);
                    return swings == 0 ? -1 : swings;
                }

                await GatherSlotAsync(slot, cancellationToken).ConfigureAwait(false);
                swings++;
                await WaitSwingAsync(cancellationToken).ConfigureAwait(false);
                // The item comes in with the end of the swing.
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                var count = await ItemCountAsync(itemId, cancellationToken).ConfigureAwait(false);
                fruitless = count > lastCount ? 0 : fruitless + 1;
                lastCount = count;
                // Misses happen; five in a row means the game refuses ("所持物品已达上限", 2026-11-23).
                if (fruitless >= 5)
                    throw new InvalidOperationException("采集点上一直采不到东西（背包满了，或持有数量到上限）。");
            }

            return swings;
        }
        finally
        {
            // An open window keeps the player busy and blocks every teleport afterwards.
            await CloseGatheringAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private Task<int> ItemCountAsync(uint itemId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var inventory = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager.Instance();
                return inventory == null ? 0 : inventory->GetInventoryItemCount(itemId);
            }
        }, cancellationToken);

    private unsafe bool IsReady(string name)
    {
        var addon = (AtkUnitBase*)_gameGui.GetAddonByName(name, 1).Address;
        return addon != null && addon->IsVisible && addon->IsReady;
    }
}
