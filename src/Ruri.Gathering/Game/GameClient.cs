using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Ruri.Gathering.Game;

/// <summary>
/// The engine's only window into the running client: player state, conditions, actions,
/// teleport, gearsets, interaction and addon callbacks. Framework thread only. Every call is a
/// direct read or a single command; no polling or queues live here.
/// </summary>
internal sealed unsafe class GameClient
{
    public const uint MountRouletteAction = 9;
    public const uint DismountAction      = 23;

    private readonly IClientState  _clientState;
    private readonly IObjectTable  _objects;
    private readonly ICondition    _condition;
    private readonly IGameGui      _gameGui;
    private readonly ITargetManager _targets;

    public GameClient(IClientState clientState, IObjectTable objects, ICondition condition, IGameGui gameGui, ITargetManager targets)
    {
        _clientState = clientState;
        _objects     = objects;
        _condition   = condition;
        _gameGui     = gameGui;
        _targets     = targets;
    }

    public IObjectTable Objects => _objects;

    public bool LoggedIn => _objects.LocalPlayer != null;

    public uint TerritoryId => _clientState.TerritoryType;

    public Vector3 Position => _objects.LocalPlayer?.Position ?? Vector3.Zero;

    public uint JobId => _objects.LocalPlayer?.ClassJob.RowId ?? 0;

    public int Level => _objects.LocalPlayer?.Level ?? 0;

    public int CurrentGp => (int)(_objects.LocalPlayer?.CurrentGp ?? 0);

    public int MaxGp => (int)(_objects.LocalPlayer?.MaxGp ?? 0);

    public bool HasStatus(uint statusId)
    {
        var player = _objects.LocalPlayer;
        if (player == null || statusId == 0)
            return false;
        foreach (var status in player.StatusList)
            if (status.StatusId == statusId)
                return true;
        return false;
    }

    /// <summary>Replaces <paramref name="into"/> with the player's current status IDs (same rules as <see cref="HasStatus"/>).</summary>
    public void ReadStatuses(HashSet<uint> into)
    {
        into.Clear();
        var player = _objects.LocalPlayer;
        if (player == null)
            return;
        foreach (var status in player.StatusList)
            if (status.StatusId != 0)
                into.Add(status.StatusId);
    }

    public bool this[ConditionFlag flag] => _condition[flag];

    public bool Mounted  => _condition[ConditionFlag.Mounted];
    public bool InFlight => _condition[ConditionFlag.InFlight] || _condition[ConditionFlag.Diving];
    public bool Gathering => _condition[ConditionFlag.Gathering];

    private static readonly ConditionFlag[] ActBlockers =
    [
        ConditionFlag.BetweenAreas,
        ConditionFlag.BetweenAreas51,
        ConditionFlag.Casting,
        ConditionFlag.Casting87,
        ConditionFlag.Jumping,
        ConditionFlag.Jumping61,
        ConditionFlag.Mounting,
        ConditionFlag.Mounting71,
        ConditionFlag.Occupied,
        ConditionFlag.Occupied30,
        ConditionFlag.Occupied33,
        ConditionFlag.Occupied38,
        ConditionFlag.Occupied39,
        ConditionFlag.OccupiedInCutSceneEvent,
        ConditionFlag.OccupiedInQuestEvent,
        ConditionFlag.ExecutingGatheringAction,
        ConditionFlag.WatchingCutscene,
        ConditionFlag.BoundByDuty95,
    ];

    /// <summary>States in which the game refuses a gearset change.</summary>
    private static readonly ConditionFlag[] GearsetBlockers =
    [
        ConditionFlag.BetweenAreas,
        ConditionFlag.BetweenAreas51,
        ConditionFlag.Casting,
        ConditionFlag.Casting87,
        ConditionFlag.Mounting,
        ConditionFlag.Mounting71,
        ConditionFlag.InCombat,
        ConditionFlag.Gathering,
        ConditionFlag.ExecutingGatheringAction,
        ConditionFlag.Crafting,
        ConditionFlag.ExecutingCraftingAction,
        ConditionFlag.OccupiedInCutSceneEvent,
        ConditionFlag.WatchingCutscene,
    ];

    /// <summary>True when the player can start a new action (not loading, casting, in a cutscene or menu).</summary>
    public bool CanAct
        => LoggedIn && FirstActive(ActBlockers) == null;

    /// <summary>The first condition that stops <see cref="CanAct"/>, for status and logs; null when free.</summary>
    public ConditionFlag? ActBlocker
        => LoggedIn ? FirstActive(ActBlockers) : null;

    /// <summary>
    /// Narrower than <see cref="CanAct"/>: menus and most "occupied" states do not stop a gearset
    /// change, so the job switch does not wait on them.
    /// </summary>
    public bool CanChangeGearset
        => LoggedIn && FirstActive(GearsetBlockers) == null;

    public ConditionFlag? GearsetBlocker
        => LoggedIn ? FirstActive(GearsetBlockers) : null;

    /// <summary>The crafting log keeps the player in crafting stance, which blocks gearset changes.</summary>
    public bool CraftingLogOpen
        => _condition[ConditionFlag.PreparingToCraft];

    public void CloseCraftingLog()
    {
        var note = Addon("RecipeNote");
        if (note != null)
            FireCallback(note, true, -1);
    }

    private ConditionFlag? FirstActive(ConditionFlag[] flags)
    {
        foreach (var flag in flags)
            if (_condition[flag])
                return flag;
        return null;
    }

    public bool BetweenAreas
        => _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51];

    public bool BoundByDuty
        => _condition[ConditionFlag.BoundByDuty] || _condition[ConditionFlag.BoundByDuty56];

    public int FreeBagSlots
        => (int)InventoryManager.Instance()->GetEmptySlotsInBag();

    /// <summary>Bag count of an item, collectables included (they live in the high-quality slot range).</summary>
    public int BagCount(uint itemId, bool collectable)
    {
        var inventory = InventoryManager.Instance();
        var count = inventory->GetInventoryItemCount(itemId, false, false, false, 0);
        if (collectable)
            count += inventory->GetInventoryItemCount(itemId, false, false, false, 1);
        return count;
    }

    public string CharacterName
        => _objects.LocalPlayer?.Name.TextValue ?? string.Empty;

    public string HomeWorldName
        => _objects.LocalPlayer?.HomeWorld.ValueNullable?.Name.ExtractText() ?? string.Empty;

    public bool IsQuestComplete(uint questId)
        => QuestManager.IsQuestComplete(questId);

    /// <summary>Current weather id of the zone, 0 when unknown.</summary>
    public uint CurrentWeatherId
    {
        get
        {
            var manager = FFXIVClientStructs.FFXIV.Client.Game.WeatherManager.Instance();
            return manager == null ? 0u : manager->GetCurrentWeather();
        }
    }

    /// <summary>Equipped pieces at 100% spiritbond.</summary>
    public int FullySpiritboundPieces()
    {
        var container = InventoryManager.Instance()->GetInventoryContainer(InventoryType.EquippedItems);
        if (container == null)
            return 0;
        var count = 0;
        for (var i = 0; i < container->Size; i++)
        {
            var slot = container->GetInventorySlot(i);
            if (slot != null && slot->ItemId != 0 && slot->SpiritbondOrCollectability >= 10000)
                count++;
        }

        return count;
    }

    /// <summary>Whether the bags hold any collectable whose item id satisfies <paramref name="match"/>.</summary>
    public bool BagHasCollectable(Func<uint, bool> match)
    {
        var manager = InventoryManager.Instance();
        for (var type = InventoryType.Inventory1; type <= InventoryType.Inventory4; type++)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null)
                continue;
            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot != null && slot->ItemId != 0 && slot->Flags.HasFlag(InventoryItem.ItemFlags.Collectable) && match(slot->ItemId))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Advances an open dialogue box ("Talk") with a click, as the player would.</summary>
    public bool DismissTalk()
    {
        var addon = Addon("Talk");
        if (addon == null || !addon->IsReady)
            return false;
        var evt = new AtkEvent
        {
            Listener = (AtkEventListener*)addon,
            Target   = &AtkStage.Instance()->AtkEventTarget,
            State    = new AtkEventState { StateFlags = (AtkEventStateFlags)132 },
        };
        var data = default(AtkEventData);
        addon->ReceiveEvent(AtkEventType.MouseDown, 0, &evt, &data);
        addon->ReceiveEvent(AtkEventType.MouseClick, 0, &evt, &data);
        addon->ReceiveEvent(AtkEventType.MouseUp, 0, &evt, &data);
        return true;
    }

    /// <summary>Opens the duty menu so the player can be taken out of the current duty.</summary>
    /// <summary>Asks the game to leave the current duty; false when it does not allow that now.</summary>
    public bool LeaveDuty()
    {
        if (!FFXIVClientStructs.FFXIV.Client.Game.Event.EventFramework.CanLeaveCurrentContent())
            return false;
        FFXIVClientStructs.FFXIV.Client.Game.Event.EventFramework.LeaveCurrentContent(true);
        return true;
    }

    public void OpenDutyMenu()
    {
        var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentModule.Instance()
            ->GetAgentByInternalId(FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentId.ContentsFinderMenu);
        if (agent != null)
            agent->Show();
    }

    /// <summary>Lowest durability of equipped gear in percent (100 = full), or 100 when unreadable.</summary>
    public int LowestGearConditionPercent()
    {
        var container = InventoryManager.Instance()->GetInventoryContainer(InventoryType.EquippedItems);
        if (container == null)
            return 100;
        var lowest = 100;
        for (var i = 0; i < container->Size; i++)
        {
            var slot = container->GetInventorySlot(i);
            if (slot != null && slot->ItemId != 0)
                lowest = Math.Min(lowest, slot->Condition / 300);
        }

        return lowest;
    }

    public bool FlightUnlocked(uint aetherCurrentSet)
        => aetherCurrentSet != 0 && PlayerState.Instance()->IsAetherCurrentZoneComplete(aetherCurrentSet);

    public const uint AetherCannonAction = 19700;

    /// <summary>The Diadem aether gauge is full enough to fire the aethercannon.</summary>
    public bool AetherGaugeReady()
    {
        var addon = Addon("HWDAetherGauge");
        // Gauge value lives in the addon's own state (0..200+, full at 200).
        return addon != null && *(int*)((nint)addon + 0x268) >= 200;
    }

    /// <summary>Closest living, targetable hostile within <paramref name="radius"/> yalms.</summary>
    public IGameObject? NearestEnemy(float radius)
    {
        var player = _objects.LocalPlayer;
        if (player == null)
            return null;
        IGameObject? best = null;
        var bestDistance = radius * radius;
        foreach (var obj in _objects)
        {
            if (obj is not Dalamud.Game.ClientState.Objects.Types.IBattleNpc npc || npc.IsDead || !npc.IsTargetable
             || npc.SubKind is 2 or 9)
                continue;
            var distance = Vector3.DistanceSquared(player.Position, npc.Position);
            if (distance < bestDistance)
            {
                best         = npc;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>Targets <paramref name="enemy"/> and fires the aethercannon at it.</summary>
    public bool FireAetherCannon(IGameObject enemy)
    {
        _targets.Target = enemy;
        var manager = ActionManager.Instance();
        return manager->GetActionStatus(ActionType.Action, AetherCannonAction) == 0
         && manager->UseAction(ActionType.Action, AetherCannonAction, enemy.GameObjectId);
    }

    public bool IsActionReady(uint actionId)
        => ActionManager.Instance()->GetActionStatus(ActionType.Action, actionId) == 0;

    public bool UseAction(uint actionId)
    {
        var manager = ActionManager.Instance();
        return manager->GetActionStatus(ActionType.Action, actionId) == 0 && manager->UseAction(ActionType.Action, actionId);
    }

    public bool UseItem(uint itemId, bool highQuality)
    {
        var id = highQuality ? itemId + 1_000_000 : itemId;
        var manager = ActionManager.Instance();
        return manager->GetActionStatus(ActionType.Item, id) == 0 && manager->UseAction(ActionType.Item, id, extraParam: 65535);
    }

    public bool Mount(uint mountId)
    {
        var manager = ActionManager.Instance();
        if (mountId != 0 && manager->GetActionStatus(ActionType.Mount, mountId) == 0)
            return manager->UseAction(ActionType.Mount, mountId);
        return manager->GetActionStatus(ActionType.GeneralAction, MountRouletteAction) == 0
         && manager->UseAction(ActionType.GeneralAction, MountRouletteAction);
    }

    public bool Dismount()
        => ActionManager.Instance()->UseAction(ActionType.GeneralAction, DismountAction);

    public bool UseGeneralAction(uint id)
        => ActionManager.Instance()->UseAction(ActionType.GeneralAction, id);

    /// <summary>Pass <paramref name="refresh"/> false when the list was already refreshed this frame.</summary>
    public bool IsAttuned(uint aetheryteId, bool refresh = true)
    {
        var telepo = Telepo.Instance();
        if (telepo == null)
            return false;
        if (refresh)
            telepo->UpdateAetheryteList();
        foreach (var entry in telepo->TeleportList)
            if (entry.AetheryteId == aetheryteId)
                return true;
        return false;
    }

    public bool Teleport(uint aetheryteId)
    {
        var telepo = Telepo.Instance();
        return telepo != null && telepo->Teleport(aetheryteId, 0);
    }

    /// <summary>Equips the first saved gearset for the job, preferring one named <paramref name="preferredName"/>.</summary>
    public bool EquipGearset(uint jobId, string? preferredName, out string detail)
    {
        var module = RaptureGearsetModule.Instance();
        if (module == null)
        {
            detail = "无法读取套装列表。";
            return false;
        }

        var chosen = -1;
        for (var i = 0; i < 100; i++)
        {
            ref var entry = ref module->Entries[i];
            if ((entry.Flags & RaptureGearsetModule.GearsetFlag.Exists) == 0 || entry.ClassJob != jobId)
                continue;
            if (chosen < 0)
                chosen = i;
            if (!string.IsNullOrWhiteSpace(preferredName) && entry.NameString == preferredName)
            {
                chosen = i;
                break;
            }
        }

        if (chosen < 0)
        {
            detail = $"没有职业 {jobId} 的套装，请先保存采矿工/园艺工套装。";
            return false;
        }

        detail = $"切换到套装 {chosen + 1}";
        Ruri.Core.Automation.GearsetReplacePrompt.MarkRequested();
        return module->EquipGearset(chosen) == 0;
    }

    public void Interact(IGameObject target)
    {
        _targets.Target = target;
        var system = TargetSystem.Instance();
        if (system != null)
            system->OpenObjectInteraction((GameObjectStruct*)target.Address);
    }

    public AtkUnitBase* Addon(string name)
    {
        var addon = (AtkUnitBase*)(nint)_gameGui.GetAddonByName(name);
        return addon != null && addon->IsVisible ? addon : null;
    }

    public bool QuickGatheringEnabled
    {
        get
        {
            var module = RaptureAtkModule.Instance();
            return module != null && module->QuickGatheringEnabled;
        }
    }

    public void DisableQuickGathering()
    {
        var module = RaptureAtkModule.Instance();
        if (module != null)
            module->QuickGatheringEnabled = false;
    }

    /// <summary>Sends an addon callback with integer arguments.</summary>
    public static void FireCallback(AtkUnitBase* addon, bool close, params int[] values)
    {
        if (addon == null)
            return;
        var atkValues = stackalloc AtkValue[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            atkValues[i].Type = AtkValueType.Int;
            atkValues[i].Int  = values[i];
        }

        addon->FireCallback((uint)values.Length, atkValues, close);
    }

    /// <summary>Sends a callback with one untyped value (what some menus expect for their first entry).</summary>
    public static void FireEmptyCallback(AtkUnitBase* addon)
    {
        if (addon == null)
            return;
        var value = stackalloc AtkValue[1];
        value[0] = default;
        addon->FireCallback(1, value, false);
    }

    public static uint? ReadUInt(AtkUnitBase* addon, int index)
    {
        if (addon == null || index < 0 || index >= addon->AtkValuesCount)
            return null;
        var value = addon->AtkValues[index];
        return value.Type switch
        {
            AtkValueType.UInt => value.UInt,
            AtkValueType.Int  => (uint)value.Int,
            AtkValueType.Bool => value.Byte != 0 ? 1u : 0u,
            _ => null,
        };
    }
}
