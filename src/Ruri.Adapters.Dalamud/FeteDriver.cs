using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Fate;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Fete;
using CharacterStruct = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Ruri.Adapters.Dalamud;

/// <summary>A FATE as FateManager shows it.</summary>
public sealed record FeteFate(uint FateId, string State, Vector3 Location, float Radius, int Progress, int HandInCount, long StartEpoch, int Duration);

/// <summary>
/// Game reads and actions for the 天穹同庆 mini games: FATE list, objects in sight, event items,
/// interacting, 以太剃刀 and the mascots' emotes (data recording). Facts from
/// FFXIVClientStructs (MIT). Framework thread.
/// </summary>
public sealed class FeteDriver
{
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IObjectTable _objectTable;
    private readonly ICondition _condition;

    public FeteDriver(IFramework framework, IGameGui gameGui, IObjectTable objectTable, ICondition condition)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _objectTable = objectTable ?? throw new ArgumentNullException(nameof(objectTable));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
    }

    /// <summary>The fête FATEs (1712–1716) currently known to the client.</summary>
    public Task<IReadOnlyList<FeteFate>> ReadFetesAsync(CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<FeteFate>>(() =>
        {
            unsafe
            {
                var manager = FateManager.Instance();
                var list = new List<FeteFate>();
                if (manager == null)
                    return list;
                foreach (var pointer in manager->Fates)
                {
                    var fate = pointer.Value;
                    if (fate == null || FetePlanner.GameForFate(fate->FateId) == FeteGame.None)
                        continue;
                    list.Add(new FeteFate(fate->FateId, fate->State.ToString(), fate->Location, fate->Radius, fate->Progress,
                        fate->HandInCount, fate->StartTimeEpoch, fate->Duration));
                }

                return list;
            }
        }, cancellationToken);

    /// <summary>Watched EObjs (by DataId) and battle NPCs (by BNpcName id) in sight.</summary>
    public Task<(IReadOnlyList<FeteObject> Objects, Vector3 Player)> ReadObjectsAsync(
        IReadOnlyCollection<uint> eobjs, IReadOnlyCollection<uint> bnpcs, CancellationToken cancellationToken)
        => _framework.Run<(IReadOnlyList<FeteObject>, Vector3)>(() =>
        {
            var player = _objectTable.LocalPlayer?.Position ?? default;
            var list = new List<FeteObject>();
            foreach (var obj in _objectTable)
            {
                if (obj.ObjectKind == ObjectKind.EventObj && eobjs.Contains(obj.BaseId))
                    list.Add(new FeteObject(obj.GameObjectId, obj.BaseId, 0, false, obj.Position, obj.IsTargetable));
                else if (obj is IBattleNpc npc && bnpcs.Contains(npc.NameId))
                    list.Add(new FeteObject(obj.GameObjectId, obj.BaseId, npc.NameId, true, obj.Position, obj.IsTargetable));
            }

            return (list, player);
        }, cancellationToken);

    /// <summary>Count of an event item (key items container).</summary>
    public Task<int> EventItemCountAsync(uint itemId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var manager = InventoryManager.Instance();
                var box = manager == null ? null : manager->GetInventoryContainer(InventoryType.KeyItems);
                if (box == null)
                    return 0;
                var count = 0;
                for (var i = 0; i < box->Size; i++)
                {
                    var item = box->GetInventorySlot(i);
                    if (item != null && item->ItemId == itemId)
                        count += item->Quantity;
                }

                return count;
            }
        }, cancellationToken);

    /// <summary>Interacts with an object by its game object id (must be in range).</summary>
    public Task<bool> InteractAsync(ulong gameObjectId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            var target = _objectTable.FirstOrDefault(o => o.GameObjectId == gameObjectId);
            if (target is null || !target.IsTargetable)
                return false;
            unsafe
            {
                // Interacting does nothing while mounted: get off first, interact on a later tick.
                if (MountGuard.IsMounted(_condition))
                {
                    var actions = ActionManager.Instance();
                    if (actions != null && !_condition[ConditionFlag.Mounting] && !_condition[ConditionFlag.Mounting71])
                        actions->UseAction(ActionType.GeneralAction, 23);
                    return false;
                }

                TargetSystem.Instance()->InteractWithObject((GameObjectStruct*)target.Address, false);
            }

            return true;
        }, cancellationToken);

    /// <summary>Uses an action (以太剃刀) on an object.</summary>
    public Task<bool> UseActionOnAsync(uint actionId, ulong gameObjectId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var actions = ActionManager.Instance();
                return actions != null && actions->UseAction(ActionType.Action, actionId, gameObjectId);
            }
        }, cancellationToken);

    /// <summary>Casting / occupied (assembling a doll, opening a box).</summary>
    public Task<bool> IsBusyAsync(CancellationToken cancellationToken)
        => _framework.Run(() => _condition[ConditionFlag.Casting] || _condition[ConditionFlag.OccupiedInQuestEvent]
                                || _condition[ConditionFlag.OccupiedInEvent] || _condition[ConditionFlag.Occupied], cancellationToken);

    /// <summary>Status ids on the player (transformations like the pig curse show up here).</summary>
    public Task<IReadOnlyList<uint>> PlayerStatusesAsync(CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<uint>>(() =>
            _objectTable.LocalPlayer?.StatusList.Where(static s => s.StatusId != 0).Select(static s => s.StatusId).ToArray() ?? [], cancellationToken);

    /// <summary>Presses 参加 in the duty list (the FATE's level sync); tells what it found.</summary>
    public Task<string> JoinAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var manager = FateManager.Instance();
                if (manager == null || manager->CurrentFate == null)
                    return "没有所在的 FATE";
                if (manager->SyncedFateId == manager->CurrentFate->FateId)
                    return "已参加";
                // The level sync of other FATEs does nothing here: the button of the duty list has to be pressed.
                var list = (AtkUnitBase*)_gameGui.GetAddonByName("_ToDoList", 1).Address;
                if (list == null || !list->IsVisible)
                    return "任务列表没有显示";
                return Press(&list->UldManager, null, 0) is { } pressed ? $"按了参加 {manager->CurrentFate->FateId}（{pressed}）" : "任务列表里没有参加按钮";
            }
        }, cancellationToken);

    private static unsafe string? Press(AtkUldManager* manager, AtkComponentNode* owner, int depth)
    {
        if (manager == null || depth > 6)
            return null;
        for (var i = 0; i < manager->NodeListCount; i++)
        {
            var node = manager->NodeList[i];
            if (node == null || !node->IsVisible())
                continue;
            if (node->Type == NodeType.Text && owner != null && ((AtkTextNode*)node)->NodeText.ToString().Contains("参加", StringComparison.Ordinal))
            {
                for (var evt = owner->AtkResNode.AtkEventManager.Event; evt != null; evt = evt->NextEvent)
                {
                    if (evt->State.EventType != AtkEventType.ButtonClick || evt->Listener == null)
                        continue;
                    var data = default(AtkEventData);
                    evt->Listener->ReceiveEvent(AtkEventType.ButtonClick, (int)evt->Param, evt, &data);
                    return $"node {owner->AtkResNode.NodeId} param {evt->Param}";
                }
            }

            if ((int)node->Type >= 1000 && node->GetAsAtkComponentNode() is var component && component != null && component->Component != null
                && Press(&component->Component->UldManager, component, depth + 1) is { } done)
                return done;
        }

        return null;
    }

    /// <summary>The mascots in sight with the animation each plays.</summary>
    public Task<IReadOnlyList<(ulong Id, uint NameId, Vector3 Position, ushort Timeline)>> ReadMascotsAsync(CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<(ulong, uint, Vector3, ushort)>>(() =>
        {
            var list = new List<(ulong, uint, Vector3, ushort)>();
            foreach (var obj in _objectTable)
            {
                if (obj is not IBattleNpc npc || !npc.IsTargetable || npc.NameId is not (FetePlanner.Moogle or FetePlanner.Chocobo or FetePlanner.Porxie))
                    continue;
                unsafe
                {
                    list.Add((obj.GameObjectId, npc.NameId, obj.Position, ((CharacterStruct*)obj.Address)->Timeline.TimelineSequencer.GetSlotTimeline(0)));
                }
            }

            return list;
        }, cancellationToken);

    /// <summary>Targets an object and does an emote at it.</summary>
    public Task<bool> EmoteAtAsync(ulong gameObjectId, ushort emoteId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            var target = _objectTable.FirstOrDefault(o => o.GameObjectId == gameObjectId);
            if (target is null)
                return false;
            unsafe
            {
                var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentEmote.Instance();
                if (agent == null || !agent->CanUseEmote(emoteId))
                    return false;
                TargetSystem.Instance()->Target = (GameObjectStruct*)target.Address;
                agent->ExecuteEmote(emoteId, null, false, false);
                return true;
            }
        }, cancellationToken);

    /// <summary>Emote id each mascot is playing (data recording for the emote game).</summary>
    public Task<string> ReadMascotEmotesAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            var parts = new List<string>();
            foreach (var obj in _objectTable)
            {
                if (obj is not IBattleNpc npc || npc.NameId is not (FetePlanner.Moogle or FetePlanner.Chocobo or FetePlanner.Porxie))
                    continue;
                unsafe
                {
                    var character = (CharacterStruct*)obj.Address;
                    parts.Add($"{npc.NameId}:emote={character->EmoteController.EmoteId},timeline={character->Timeline.TimelineSequencer.GetSlotTimeline(0)}");
                }
            }

            return string.Join(" ", parts);
        }, cancellationToken);
}
