using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Timing;
using Ruri.Quests;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;
using Ruri.Quests.Offers;
using QuestRewardItem = Ruri.Quests.Engine.QuestRewardItem;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using TargetSystem = FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>
/// Quest engine access to the running CN client. Every call marshals to the framework thread; a command
/// the game does not take returns false, and a read that is not possible throws (the step fails).
/// Pending Manual Validation.
/// </summary>
public sealed partial class DalamudQuestGame : IQuestGame
{
    private const uint NoTarget = 0xE0000000;
    private const uint JumpGeneralAction = 2;
    private const uint MountRouletteGeneralAction = 9;
    private const uint FirstKeyItem = 2_000_000;
    private const uint HighQualityOffset = 1_000_000;
    private const uint ChocoboMount = 1;

    // TargetSystem.InteractWithObject: 0 = nothing, 7 = refused.
    private const ulong InteractRefused = 7;

    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);

    private static readonly string[] LoadingAddons = ["FadeMiddle", "FadeBack", "NowLoading"];

    private static readonly ConditionFlag[] OccupiedFlags =
    [
        ConditionFlag.Occupied, ConditionFlag.Occupied30, ConditionFlag.Occupied33, ConditionFlag.Occupied38, ConditionFlag.Occupied39,
        ConditionFlag.OccupiedInEvent, ConditionFlag.OccupiedInQuestEvent, ConditionFlag.OccupiedInCutSceneEvent,
        ConditionFlag.OccupiedSummoningBell, ConditionFlag.MountOrOrnamentTransition, ConditionFlag.Mounting, ConditionFlag.Mounting71,
        ConditionFlag.ExecutingGatheringAction, ConditionFlag.Gathering, ConditionFlag.Crafting, ConditionFlag.ExecutingCraftingAction,
        ConditionFlag.TradeOpen,
    ];

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly IObjectTable _objects;
    private readonly IGameGui _gameGui;
    private readonly IDataManager _data;
    private readonly IUnlockState _unlocks;
    private readonly IPluginLog _log;
    private readonly QuestNameTable _names;
    private readonly Func<QuestPathLibrary?> _library;
    private readonly Lazy<ClientQuestSheets> _sheets;
    private readonly Lazy<QuestOfferBook> _offers = new(QuestOfferBook.Load);
    private int _completed;

    private readonly ICallGateSubscriber<bool> _lifestreamBusy;
    private readonly ICallGateSubscriber<uint, bool> _lifestreamAethernet;
    private readonly ICallGateSubscriber<uint, bool> _lifestreamAethernetByPlace;
    private readonly ICallGateSubscriber<bool> _lifestreamFirmament;

    /// <param name="library">The quest paths once loaded (crystals a quest needs are checked before it is accepted).</param>
    public DalamudQuestGame(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IClientState clientState,
        ICondition condition,
        IObjectTable objects,
        IGameGui gameGui,
        IDataManager data,
        IUnlockState unlocks,
        IPluginLog log,
        QuestNameTable names,
        Func<QuestPathLibrary?> library)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _clientState = clientState ?? throw new ArgumentNullException(nameof(clientState));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _objects = objects ?? throw new ArgumentNullException(nameof(objects));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _unlocks = unlocks ?? throw new ArgumentNullException(nameof(unlocks));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _names = names ?? throw new ArgumentNullException(nameof(names));
        _library = library ?? throw new ArgumentNullException(nameof(library));
        _sheets = new Lazy<ClientQuestSheets>(() => new ClientQuestSheets(data.Excel));

        _lifestreamBusy = pluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy");
        _lifestreamAethernet = pluginInterface.GetIpcSubscriber<uint, bool>("Lifestream.AethernetTeleportById");
        _lifestreamAethernetByPlace = pluginInterface.GetIpcSubscriber<uint, bool>("Lifestream.AethernetTeleportByPlaceNameId");
        _lifestreamFirmament = pluginInterface.GetIpcSubscriber<bool>("Lifestream.AethernetTeleportToFirmament");
    }

    // ---------------- player ----------------

    public Task<QuestPlayerState> StateAsync(CancellationToken ct) => Run(ReadState, ct);

    public Task<Vector3?> PositionAsync(CancellationToken ct) => Run(() => _objects.LocalPlayer?.Position, ct);

    public Task<uint> TerritoryAsync(CancellationToken ct) => Run(() => _clientState.TerritoryType, ct);

    public Task<(uint ClassJob, int Level)> JobAsync(CancellationToken ct)
        => Run(() =>
        {
            unsafe
            {
                var player = PlayerState.Instance();
                if (player == null || !_clientState.IsLoggedIn)
                    throw new InvalidOperationException("角色数据还没读到");
                return ((uint)player->CurrentClassJobId, (int)player->GetClassJobLevel(-1, false));
            }
        }, ct);

    public Task<bool> HasStatusAsync(uint statusId, CancellationToken ct)
        => Run(() => _objects.LocalPlayer?.StatusList.Any(status => status.StatusId == statusId) ?? throw NoPlayer(), ct);

    public Task<bool> RemoveStatusAsync(uint statusId, CancellationToken ct)
        => Run(() => StatusManager.ExecuteStatusOff(statusId), ct);

    // ---------------- quests ----------------

    /// <summary>Sheet facts of this client (read once).</summary>
    public ClientQuestSheets Sheets => _sheets.Value;

    /// <summary>Reads the sheets now; not for the game thread.</summary>
    public void Warm()
    {
        _sheets.Value.Warm();
        _ = _offers.Value;
    }

    public Task<QuestProgress> ProgressAsync(QuestElementId quest, CancellationToken ct)
    {
        // The first use reads the sheets: here, not on the game thread.
        _ = _sheets.Value;
        return Run(() => ReadProgress(quest), ct);
    }

    public Task<string> QuestNameAsync(QuestElementId quest, CancellationToken ct)
        => Task.FromResult(_sheets.Value.NameOf(quest));

    public Task<QuestWorld> WorldAsync(
        QuestElementId quest, IReadOnlyCollection<uint> itemIds, IReadOnlyCollection<uint> objectIds, CancellationToken ct)
    {
        var sheets = _sheets.Value;
        return Run(() => ReadWorld(quest, itemIds, sheets), ct);
    }

    private QuestProgress ReadProgress(QuestElementId quest)
    {
        // The quest journal is empty while logged out, which would look like a quest that was handed in.
        RequireLogin();
        unsafe
        {
            if (quest.Kind == QuestElementKind.UnlockLink)
            {
                var ui = UIState.Instance();
                return new QuestProgress(false, ui != null && ui->IsUnlockLinkUnlocked(quest.Value), 0, [], 0);
            }

            var manager = QuestManager.Instance();
            if (quest.Kind != QuestElementKind.Quest)
                return new QuestProgress(false, false, 0, [], 0);
            if (manager == null)
                throw new InvalidOperationException("任务数据还没读到");
            var accepted = manager->IsQuestAccepted(quest.Value);
            var completed = _sheets.Value.IsAlliedDaily(quest.Value)
                ? !accepted && manager->IsDailyQuestCompleted(quest.Value)
                : QuestManager.IsQuestComplete(quest.Value);
            var work = accepted ? manager->GetQuestById(quest.Value) : null;
            return work == null
                ? new QuestProgress(accepted, completed, accepted ? QuestManager.GetQuestSequence(quest.Value) : (byte)0, [], 0)
                : new QuestProgress(accepted, completed, work->Sequence, work->Variables.ToArray(), work->AcceptClassJob);
        }
    }

    private QuestWorld ReadWorld(QuestElementId quest, IReadOnlyCollection<uint> itemIds, ClientQuestSheets sheets)
    {
        var progress = ReadProgress(quest);
        unsafe
        {
            var manager = QuestManager.Instance();
            var player = PlayerState.Instance();
            var ui = UIState.Instance();
            if (manager == null || player == null || ui == null)
                throw new InvalidOperationException("游戏状态还没读到");
            var objects = new Dictionary<uint, QuestObjectState>();
            foreach (var entry in _objects)
            {
                if (IsCandidate(entry) && (!objects.TryGetValue(entry.BaseId, out var known) || !known.Targetable))
                    objects[entry.BaseId] = new QuestObjectState(entry.IsTargetable, Struct(entry)->NamePlateIconId);
            }

            return new QuestWorld
            {
                Territory = _clientState.TerritoryType is var territory and not 0 ? territory : null,
                Position = _objects.LocalPlayer?.Position,
                QuestVariables = progress is { Accepted: true, Variables.Count: > 0 } ? progress.Variables : null,
                Items = itemIds.Distinct().ToDictionary(static id => id, ReadStock),
                FlyingTerritories = sheets.FlightSets.Where(entry => player->IsAetherCurrentZoneComplete(entry.Set)).Select(static entry => entry.Territory).ToHashSet(),
                UnlockedAetherytes = sheets.Aetherytes.Keys.Concat(_names.FirmamentPlaces.Keys).Append(QuestNameTable.FirmamentEntrance).Where(IsAttuned).ToHashSet(),
                UnlockedAetherCurrents = sheets.AetherCurrents.Where(id => player->IsAetherCurrentUnlocked(id)).ToHashSet(),
                UnlockedTaxiStands = sheets.TaxiStands.Where(id => ui->IsChocoboTaxiStandUnlocked(id)).ToHashSet(),
                CanRegisterAetheryte = CanRegister(player),
                AcceptedQuests = ReadAccepted(manager),
                CompletedQuests = ReadCompleted(sheets),
                UnlockedDuties = sheets.Duties.Where(static duty => UIState.IsInstanceContentUnlocked(duty.Content)).Select(static duty => duty.Condition).ToHashSet(),
                CompletedDuties = sheets.Duties.Where(static duty => UIState.IsInstanceContentCompleted(duty.Content)).Select(static duty => duty.Condition).ToHashSet(),
                ChocoboUnlocked = player->IsMountUnlocked(ChocoboMount),
                IsDiving = _condition[ConditionFlag.Diving],
                IsNewGamePlus = ReadNewGamePlus(),
                CurrentClassJob = player->CurrentClassJobId,
                AcceptedClassJob = progress.Accepted ? progress.AcceptedClassJob : null,
                Objects = _objects.LocalPlayer is null ? null : objects,
            };
        }
    }

    /// <summary>The journal holds 30 quests; asking the game for each of the thousands costs far more.</summary>
    private static unsafe HashSet<uint> ReadAccepted(QuestManager* manager)
    {
        var result = new HashSet<uint>();
        foreach (var quest in manager->NormalQuests)
        {
            if (quest.QuestId != 0)
                result.Add(quest.QuestId);
        }

        foreach (var quest in manager->DailyQuests)
        {
            if (quest.QuestId != 0 && manager->IsQuestAccepted(quest.QuestId))
                result.Add(quest.QuestId);
        }

        return result;
    }

    private HashSet<uint> ReadCompleted(ClientQuestSheets sheets)
    {
        // As many as last time, so that the set does not grow in steps.
        var result = new HashSet<uint>(_completed);
        foreach (var id in sheets.QuestIds)
        {
            if (QuestManager.IsQuestComplete(id))
                result.Add(id);
        }

        _completed = result.Count;
        return result;
    }

    /// <summary>A free or a favoured place is left (the aetheryte itself is not looked at).</summary>
    private static unsafe bool CanRegister(PlayerState* player)
    {
        foreach (var favourite in player->FavouriteAetherytes)
        {
            if (favourite == 0)
                return true;
        }

        return player->FreeAetheryteIds[0] == 0 && player->IsPlayerStateFlagSet(PlayerStateFlag.IsLoginSecurityToken);
    }

    /// <summary>The replay's own quest display is up (the game has it only while a chapter is replayed).</summary>
    private unsafe bool ReadNewGamePlus()
    {
        var agents = AgentModule.Instance();
        var agent = agents == null ? null : agents->GetAgentByInternalId(AgentId.QuestRedoHud);
        return agent != null && agent->IsAgentActive() && IsVisible("QuestRedoHud");
    }

    // ---------------- items ----------------

    public Task<bool> CanBeHighQualityAsync(uint itemId, CancellationToken ct)
        => Task.FromResult(_data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(itemId)?.CanBeHq == true);

    public Task<QuestItemStock> ItemStockAsync(uint itemId, CancellationToken ct) => Run(() => ReadStock(itemId), ct);

    public Task<int> CollectableStockAsync(uint itemId, int minimumCollectability, CancellationToken ct)
        => Run(() => ReadStacks(itemId).Where(stack => stack.Collectability >= minimumCollectability).Sum(static stack => stack.Count), ct);

    public Task<int> FreeBagSlotsAsync(CancellationToken ct)
        => Run(() =>
        {
            unsafe
            {
                RequireBags();
                return (int)InventoryManager.Instance()->GetEmptySlotsInBag();
            }
        }, ct);

    public Task<IReadOnlyList<QuestRewardItem>> RewardItemsAsync(QuestElementId quest, CancellationToken ct)
    {
        // Only the quest's own rewards: anything else in the bags is the player's to use.
        var rewards = quest.QuestRowId is { } row ? _sheets.Value.RewardItems(row) : [];
        return rewards.Count == 0
            ? Task.FromResult<IReadOnlyList<QuestRewardItem>>([])
            : Run<IReadOnlyList<QuestRewardItem>>(() =>
            {
                var items = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
                var result = new List<QuestRewardItem>();
                foreach (var id in rewards)
                {
                    if (items.GetRowOrDefault(id) is not { IsUntradable: true } item)
                        continue;
                    var coffer = ClientQuestSheets.IsCoffer(item);
                    if (!coffer && (!_unlocks.IsItemUnlockable(item) || _unlocks.IsItemUnlocked(item)))
                        continue;
                    var count = ReadStacks(id).Sum(static stack => stack.Count);
                    if (count > 0)
                        result.Add(new QuestRewardItem(id, count, TimeSpan.FromSeconds(item.CastTimeSeconds), coffer));
                }

                return result;
            }, ct);
    }

    private readonly record struct ItemStack(int Count, bool HighQuality, int Collectability);

    private QuestItemStock ReadStock(uint itemId)
    {
        var stacks = ReadStacks(itemId);
        return new QuestItemStock(stacks.Sum(static s => s.Count), stacks.Where(static s => s.HighQuality).Sum(static s => s.Count));
    }

    private static readonly InventoryType[] Bags =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    private static readonly InventoryType[] Armoury =
    [
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead, InventoryType.ArmoryBody, InventoryType.ArmoryHands,
        InventoryType.ArmoryWaist, InventoryType.ArmoryLegs, InventoryType.ArmoryFeets, InventoryType.ArmoryEar, InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist, InventoryType.ArmoryRings, InventoryType.ArmorySoulCrystal,
    ];

    private static readonly InventoryType[] Owned =
    [
        .. Bags, .. Armoury, InventoryType.EquippedItems, InventoryType.KeyItems, InventoryType.Crystals, InventoryType.Currency,
    ];

    /// <summary>Stacks in the bags, armoury, key items, crystals, currencies and on the body.</summary>
    private List<ItemStack> ReadStacks(uint itemId)
    {
        RequireBags();
        var result = new List<ItemStack>();
        unsafe
        {
            var inventory = InventoryManager.Instance();
            foreach (var type in Owned)
            {
                var container = inventory->GetInventoryContainer(type);
                if (container == null || !container->IsLoaded)
                    continue;
                for (var index = 0; index < container->Size; index++)
                {
                    var item = container->GetInventorySlot(index);
                    if (item == null || item->ItemId != itemId || item->Quantity == 0)
                        continue;
                    var collectable = item->Flags.HasFlag(InventoryItem.ItemFlags.Collectable);
                    result.Add(new ItemStack(
                        (int)item->Quantity, item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), collectable ? item->SpiritbondOrCollectability : 0));
                }
            }
        }

        return result;
    }

    private unsafe void RequireBags()
    {
        RequireLogin();
        var inventory = InventoryManager.Instance();
        if (inventory == null)
            throw new InvalidOperationException("背包还没读到");
        foreach (var type in Bags)
        {
            var container = inventory->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                throw new InvalidOperationException("背包还没读到");
        }
    }

    // ---------------- objects ----------------

    public Task<QuestObject?> FindObjectAsync(uint baseId, CancellationToken ct)
        => Run(() =>
        {
            var player = _objects.LocalPlayer;
            var found = player is null
                ? null
                : _objects.Where(entry => entry.BaseId == baseId && IsCandidate(entry))
                    .MinBy(entry => Vector3.DistanceSquared(entry.Position, player.Position));
            return found is null ? null : Describe(found);
        }, ct);

    public Task<IReadOnlyList<QuestObject>> ObjectsAsync(float range, CancellationToken ct)
        => Run<IReadOnlyList<QuestObject>>(() =>
        {
            if (_objects.LocalPlayer is not { } player)
                return [];
            return _objects.Where(entry => entry.BaseId != 0 && IsCandidate(entry) && Vector3.Distance(entry.Position, player.Position) <= range)
                .OrderBy(entry => Vector3.DistanceSquared(entry.Position, player.Position))
                .Select(Describe)
                .ToList();
        }, ct);

    public async Task<bool> InteractAsync(QuestObject target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        // Nodes only open on foot; npcs and objects may have to be talked to from a quest mount.
        if (target.Kind == QuestObjectKind.GatheringPoint
            && !await MountGuard.EnsureDismountedAsync(_framework, _condition, _log, "Quest node", ct).ConfigureAwait(false))
            return false;
        return await Run(() =>
        {
            var found = Resolve(target);
            if (found is null || !found.IsTargetable || IsBusy())
                return false;
            unsafe
            {
                var system = TargetSystem.Instance();
                var address = Struct(found);
                if (system == null || address == null)
                    return false;
                system->Target = null;
                system->Target = address;
                if (found.ObjectKind == ObjectKind.GatheringPoint)
                {
                    system->OpenObjectInteraction(address);
                    return true;
                }

                var result = system->InteractWithObject(address, false);
                return result is not 0 and not InteractRefused;
            }
        }, ct).ConfigureAwait(false);
    }

    public Task<uint> MountIdAsync(CancellationToken ct)
        => Run(() =>
        {
            unsafe
            {
                return _objects.LocalPlayer is { } player && _condition[ConditionFlag.Mounted]
                    ? (uint)((FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara*)player.Address)->Mount.MountId
                    : 0u;
            }
        }, ct);

    // The collectable window closes first; the node's own window comes back after it.
    private static readonly string[] GatheringAddons = ["GatheringMasterpiece", "Gathering"];

    public Task<bool> CloseGatheringAsync(CancellationToken ct)
        => Run(() =>
        {
            unsafe
            {
                foreach (var name in GatheringAddons)
                {
                    if (!IsReady(name))
                        continue;
                    var value = new AtkValue { Type = AtkValueType.Int, Int = -1 };
                    _gameGui.GetAddonByName<AtkUnitBase>(name, 1)->FireCallback(1, &value, true);
                    return true;
                }

                return false;
            }
        }, ct);

    public Task<bool> SetTargetAsync(QuestObject? target, CancellationToken ct)
        => Run(() => SetTarget(target), ct);

    private unsafe bool SetTarget(QuestObject? target)
    {
        var system = TargetSystem.Instance();
        if (system == null)
            return false;
        if (target is null)
        {
            system->Target = null;
            return true;
        }

        if (Resolve(target) is not { IsTargetable: true } found)
            return false;
        system->Target = Struct(found);
        return true;
    }

    private IGameObject? Resolve(QuestObject target)
        => _objects.FirstOrDefault(entry => entry.GameObjectId == target.GameObjectId && entry.BaseId == target.BaseId);

    private static bool IsCandidate(IGameObject entry)
        => entry.ObjectKind is not (ObjectKind.Pc or ObjectKind.Companion or ObjectKind.Mount or ObjectKind.Retainer or ObjectKind.HousingEventObject)
           && (entry.ObjectKind != ObjectKind.GatheringPoint || entry.IsTargetable);

    private static unsafe QuestObject Describe(IGameObject entry)
        => new(entry.GameObjectId, entry.BaseId, KindOf(entry.ObjectKind), entry.Position, entry.HitboxRadius, entry.IsTargetable,
            Struct(entry)->NamePlateIconId, entry.Name.TextValue);

    private static QuestObjectKind KindOf(ObjectKind kind) => kind switch
    {
        ObjectKind.EventNpc => QuestObjectKind.Npc,
        ObjectKind.EventObj => QuestObjectKind.EventObject,
        ObjectKind.BattleNpc => QuestObjectKind.Enemy,
        ObjectKind.GatheringPoint => QuestObjectKind.GatheringPoint,
        ObjectKind.Aetheryte => QuestObjectKind.Aetheryte,
        _ => QuestObjectKind.Other,
    };

    private static unsafe GameObjectStruct* Struct(IGameObject entry) => (GameObjectStruct*)entry.Address;

    // ---------------- actions ----------------

    public Task<bool> UseItemAsync(uint itemId, QuestObject? target, Vector3? ground, CancellationToken ct)
        => Run(() =>
        {
            if (_objects.LocalPlayer is null || IsBusy())
                return false;
            unsafe
            {
                var actions = ActionManager.Instance();
                if (actions == null)
                    return false;
                if (ground is { } place)
                {
                    var at = place;
                    return actions->UseActionLocation(KindOfItem(itemId), itemId, NoTarget, &at);
                }

                if (target is not null && !SetTarget(target))
                    return false;
                var agent = AgentInventoryContext.Instance();
                if (agent == null)
                    return false;
                var result = agent->UseItem(UsableId(itemId));
                // On a target the game also answers 1 when it took the item.
                return result == 0 || (target is not null && result == 1);
            }
        }, ct);

    private static ActionType KindOfItem(uint itemId) => itemId >= FirstKeyItem ? ActionType.EventItem : ActionType.Item;

    /// <summary>The high quality id when only that is owned.</summary>
    private uint UsableId(uint itemId)
    {
        if (itemId >= FirstKeyItem)
            return itemId;
        var stock = ReadStock(itemId);
        return stock.Total > 0 && stock.HighQuality == stock.Total ? itemId + HighQualityOffset : itemId;
    }

    public Task<bool> UseActionAsync(uint actionId, bool generalAction, QuestObject? target, Vector3? ground, CancellationToken ct)
    {
        var (id, flagged) = QuestActionId.Decode(actionId);
        return Run(() => UseAction(id, generalAction || flagged, target, ground), ct);
    }

    private unsafe bool UseAction(uint id, bool general, QuestObject? target, Vector3? ground)
    {
        var actions = ActionManager.Instance();
        if (actions == null || _objects.LocalPlayer is null)
            return false;
        if (general)
        {
            // General actions have no target.
            return target is null && ground is null
                && actions->GetActionStatus(ActionType.GeneralAction, id) == 0 && actions->UseAction(ActionType.GeneralAction, id);
        }

        id = actions->GetAdjustedActionId(id);
        if (ground is { } place)
            return actions->GetActionStatus(ActionType.Action, id) == 0 && UseAt(actions, id, place);
        if (target is null)
        {
            if (actions->GetActionStatus(ActionType.Action, id) != 0)
                return false;
            // The return value of untargeted quest actions says nothing (the game reports a refusal by status).
            actions->UseAction(ActionType.Action, id);
            return true;
        }

        if (Resolve(target) is not { IsTargetable: true } found
            || !ActionManager.CanUseActionOnTarget(id, Struct(found))
            || !SetTarget(target)
            || actions->GetActionStatus(ActionType.Action, id, found.GameObjectId) != 0)
            return false;
        return _data.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(id) is { TargetArea: true }
            ? UseAt(actions, id, found.Position)
            : actions->UseAction(ActionType.Action, id, found.GameObjectId);
    }

    private static unsafe bool UseAt(ActionManager* actions, uint id, Vector3 place)
    {
        var at = place;
        return actions->UseActionLocation(ActionType.Action, id, NoTarget, &at);
    }

    public Task<bool> EmoteAsync(uint emoteId, QuestObject? target, CancellationToken ct)
        => Run(() =>
        {
            unsafe
            {
                var agent = AgentEmote.Instance();
                var ui = UIState.Instance();
                if (agent == null || ui == null || emoteId is 0 or > ushort.MaxValue || _objects.LocalPlayer is null || IsBusy())
                    return false;
                if (!ui->IsEmoteUnlocked((ushort)emoteId))
                {
                    _log.Warning($"[Quest] Emote {emoteId} is not unlocked.");
                    return false;
                }

                if (target is not null && !SetTarget(target))
                    return false;
                if (!agent->CanUseEmote((ushort)emoteId))
                    return false;
                agent->ExecuteEmote((ushort)emoteId, null, false, false);
                return true;
            }
        }, ct);

    public Task<bool> SayAsync(string message, CancellationToken ct)
    {
        var text = QuestChatText.Clean(message);
        return text is null ? Task.FromResult(false) : Run(() => !IsBusy() && NativeChatCommand.Send($"/say {text}"), ct);
    }

    public Task<bool> JumpAsync(CancellationToken ct)
        => Run(() => UseAction(JumpGeneralAction, true, null, null), ct);

    public async Task<bool> MountAsync(bool mount, CancellationToken ct)
    {
        if (!mount)
            return await MountGuard.EnsureDismountedAsync(_framework, _condition, _log, "Quest", ct).ConfigureAwait(false);
        if (await Run(() => _condition[ConditionFlag.Mounted], ct).ConfigureAwait(false))
            return true;
        var preferred = Ruri.Core.Models.GatheringSettings.Load(_pluginInterface.ConfigDirectory).MountId;
        var sent = await Run(() =>
        {
            unsafe
            {
                var actions = ActionManager.Instance();
                if (actions == null || IsBusy())
                    return false;
                return preferred != 0 && actions->GetActionStatus(ActionType.Mount, preferred) == 0
                    ? actions->UseAction(ActionType.Mount, preferred)
                    : UseAction(MountRouletteGeneralAction, true, null, null);
            }
        }, ct).ConfigureAwait(false);
        return sent && await UntilAsync(() => _condition[ConditionFlag.Mounted], TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
    }

    // Addon 111: "陷入无法战斗状态。要传送到返回点吗？当前返回点：…" (CN client 2026-11-23).
    public Task<bool> AcceptReviveAsync(CancellationToken ct)
        => Run(() =>
        {
            if (_objects.LocalPlayer is not { IsDead: true } && !_condition[ConditionFlag.Unconscious])
                return false;
            unsafe
            {
                var addon = _gameGui.GetAddonByName<FFXIVClientStructs.FFXIV.Client.UI.AddonSelectYesno>("SelectYesno", 1);
                if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady || addon->PromptText == null)
                    return false;
                if (!QuestPrompts.IsReturnToHomePoint(addon->PromptText->NodeText.ToString()))
                    return false;
                var value = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                addon->AtkUnitBase.FireCallback(1, &value, true);
                return true;
            }
        }, ct);

    // ---------------- helpers ----------------

    private QuestPlayerState ReadState()
    {
        var state = QuestPlayerState.None;
        void Add(QuestPlayerState flag, bool set)
        {
            if (set)
                state |= flag;
        }

        var player = _objects.LocalPlayer;
        var loading = !_clientState.IsLoggedIn || player is null || _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51]
            || LoadingAddons.Any(IsVisible);
        Add(QuestPlayerState.Loading, loading);
        Add(QuestPlayerState.Occupied, loading || OccupiedFlags.Any(flag => _condition[flag]));
        Add(QuestPlayerState.Mounted, _condition[ConditionFlag.Mounted]);
        Add(QuestPlayerState.InFlight, _condition[ConditionFlag.InFlight]);
        Add(QuestPlayerState.Diving, _condition[ConditionFlag.Diving]);
        Add(QuestPlayerState.Swimming, _condition[ConditionFlag.Swimming]);
        Add(QuestPlayerState.InCombat, _condition[ConditionFlag.InCombat]);
        Add(QuestPlayerState.Casting, _condition[ConditionFlag.Casting] || _condition[ConditionFlag.Casting87]);
        Add(QuestPlayerState.Jumping, _condition[ConditionFlag.Jumping] || _condition[ConditionFlag.Jumping61]);
        Add(QuestPlayerState.Cutscene, _condition[ConditionFlag.OccupiedInCutSceneEvent] || _condition[ConditionFlag.WatchingCutscene]
            || _condition[ConditionFlag.WatchingCutscene78]);
        Add(QuestPlayerState.InDuty, _condition[ConditionFlag.BoundByDuty] || _condition[ConditionFlag.BoundByDuty56] || _condition[ConditionFlag.BoundByDuty95]);
        Add(QuestPlayerState.Gathering, _condition[ConditionFlag.Gathering]);
        Add(QuestPlayerState.Crafting, _condition[ConditionFlag.Crafting]);
        Add(QuestPlayerState.Fishing, _condition[ConditionFlag.Fishing]);
        Add(QuestPlayerState.Dead, player is { IsDead: true } || _condition[ConditionFlag.Unconscious]);
        return state;
    }

    /// <summary>The game takes no commands now.</summary>
    private bool IsBusy()
        => _objects.LocalPlayer is null
           || _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51]
           || _condition[ConditionFlag.Casting] || _condition[ConditionFlag.Casting87]
           || _condition[ConditionFlag.Unconscious]
           || OccupiedFlags.Any(flag => _condition[flag]);

    private unsafe bool IsVisible(string addonName)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
        return addon != null && addon->IsVisible;
    }

    private unsafe bool IsReady(string addonName)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>(addonName, 1);
        return addon != null && addon->IsVisible && addon->IsReady;
    }

    private void RequireLogin()
    {
        if (!_clientState.IsLoggedIn)
            throw new InvalidOperationException("角色没有登录");
    }

    private static InvalidOperationException NoPlayer() => new("角色数据还没读到");

    private async Task<bool> UntilAsync(Func<bool> condition, TimeSpan limit, CancellationToken ct)
    {
        var deadline = MonotonicClock.UtcNow + limit;
        while (true)
        {
            if (await Run(condition, ct).ConfigureAwait(false))
                return true;
            if (MonotonicClock.UtcNow >= deadline)
                return false;
            await Task.Delay(Poll, ct).ConfigureAwait(false);
        }
    }

    private Task<T> Run<T>(Func<T> read, CancellationToken ct)
    {
        if (FrameworkThreadGate.IsShuttingDown(_framework))
            throw new OperationCanceledException("The plugin is unloading.");
        return _framework.Run(read, ct);
    }
}
