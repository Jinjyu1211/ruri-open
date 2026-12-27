using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Dailies;

namespace Ruri.Adapters.Dalamud;

/// <summary>Grand company state for the supply run.</summary>
public sealed record GcState(byte GrandCompany, int Rank, int Seals, int SealCap, int BonusPercent);

/// <summary>A bag / armoury item as seen by the expert delivery tab (HQ flag, melds).</summary>
public sealed record GcItemDetail(uint ItemId, bool Hq, int MateriaCount);

/// <summary>
/// Window drivers for grand company supply / expert delivery and guildleves (GuildLeve,
/// JournalDetail, JournalResult). Facts (callback values, agent fields, AtkValue indices) were
/// checked in the client; no code copied. Every game access runs
/// on the framework thread and fails closed (false / empty when the window is not there).
/// </summary>
public sealed partial class DailiesDriver
{
    public const string SupplyListAddon = "GrandCompanySupplyList";
    public const string SupplyRewardAddon = "GrandCompanySupplyReward";
    public const string GuildLeveAddon = "GuildLeve";
    public const string JournalDetailAddon = "JournalDetail";
    public const string JournalResultAddon = "JournalResult";

    /// <summary>Seal bonus statuses (军票提升 from the company action / the priority seal allowance).</summary>
    private static readonly uint[] SealBonusStatuses = [414, 1078];

    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IObjectTable _objectTable;
    private readonly ICondition _condition;
    private readonly IPluginLog _log;

    public DailiesDriver(IFramework framework, IGameGui gameGui, IObjectTable objectTable, ICondition condition, IPluginLog log)
    {
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _objectTable = objectTable ?? throw new ArgumentNullException(nameof(objectTable));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    // ---------------- grand company ----------------

    public Task<GcState> ReadGcStateAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            var bonus = 0;
            if (_objectTable.LocalPlayer is { } player)
            {
                foreach (var status in player.StatusList)
                {
                    if (SealBonusStatuses.Contains(status.StatusId))
                        bonus = Math.Max(bonus, Math.Clamp((int)status.Param, 0, 100));
                }
            }

            unsafe
            {
                var state = PlayerState.Instance();
                var inventory = InventoryManager.Instance();
                if (state == null || inventory == null || state->GrandCompany == 0)
                    return new GcState(0, 0, 0, 0, bonus);
                var gc = state->GrandCompany;
                var rank = (int)state->GetGrandCompanyRank();
                var cap = (int)inventory->GetMaxCompanySeals(gc);
                return new GcState(gc, rank, (int)inventory->GetCompanySeals(gc), cap > 0 ? cap : GcSupply.SealCap(rank), bonus);
            }
        }, cancellationToken);

    /// <summary>Switches the supply list tab (callback 0, tab); the window stays open.</summary>
    public Task<bool> SelectSupplyTabAsync(GcSupplyTab tab, CancellationToken cancellationToken)
        => CallbackAsync(SupplyListAddon, false, cancellationToken, 0, (int)tab);

    /// <summary>The tab the agent shows and its rows (empty when the window is not open).</summary>
    public Task<(GcSupplyTab Tab, IReadOnlyList<GcSupplyRow> Rows)> ReadSupplyRowsAsync(CancellationToken cancellationToken)
        => _framework.Run<(GcSupplyTab, IReadOnlyList<GcSupplyRow>)>(() =>
        {
            unsafe
            {
                var agent = AgentGrandCompanySupply.Instance();
                if (agent == null || !IsReady(SupplyListAddon) || agent->ItemArray == null)
                    return (GcSupplyTab.Supply, []);
                var tab = (GcSupplyTab)Math.Clamp((int)agent->SelectedTab, 0, 2);
                var rows = new List<GcSupplyRow>();
                // ItemArray holds all three tabs at once (daily rows, then expert gear); NumItems
                // counts them all. Stop at the first empty row past the 11 daily ones.
                var count = Math.Clamp(agent->NumItems, 0, 200);
                for (var i = 0; i < count; i++)
                {
                    var item = agent->ItemArray + i;
                    if (item->ItemId == 0 && i >= 11)
                        break;
                    rows.Add(new GcSupplyRow(i, item->ItemId, PlainText(&item->ItemName), item->NumRequested, item->NumPossessed,
                        item->SealReward, item->ExpReward, item->IsBonusReward, item->IsTurnInAvailable, item->ItemLevel,
                        (int)item->Inventory, item->Slot));
                }

                return (tab, rows);
            }
        }, cancellationToken);

    /// <summary>HQ flag and meld count of the item in one bag / armoury slot (null when empty).</summary>
    public Task<GcItemDetail?> ReadItemDetailAsync(int inventoryType, int slot, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var inventory = InventoryManager.Instance();
                var container = inventory == null ? null : inventory->GetInventoryContainer((InventoryType)inventoryType);
                if (container == null || slot < 0 || slot >= container->Size)
                    return (GcItemDetail?)null;
                var item = container->GetInventorySlot(slot);
                if (item == null || item->ItemId == 0)
                    return null;
                return new GcItemDetail(item->ItemId, item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), item->GetMateriaCount());
            }
        }, cancellationToken);

    /// <summary>Starts the hand-in of a row (callback 1, row): the reward or 上交 window follows.</summary>
    public Task<bool> StartSupplyDeliveryAsync(int row, CancellationToken cancellationToken)
        => CallbackAsync(SupplyListAddon, false, cancellationToken, 1, row);

    /// <summary>
    /// Starts the hand-in of the expert delivery piece in one container slot: the row is looked up
    /// in what the window shows (container, slot and item id), and item, quality and
    /// materia are read again, all in the frame the callback is sent. Null when sent, else why not.
    /// </summary>
    public Task<string?> StartExpertDeliveryAsync(int inventoryType, int slot, uint itemId, bool allowHq, bool allowMateria, CancellationToken cancellationToken)
        => _framework.Run<string?>(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(SupplyListAddon, 1).Address;
                if (addon == null || !addon->IsVisible || !addon->IsReady)
                    return "军队筹备窗口没有打开";
                var agent = AgentGrandCompanySupply.Instance();
                if (agent == null || agent->SelectedTab != (int)GcSupplyTab.ExpertDelivery)
                    return "窗口不在专家筹备页";
                var inventory = InventoryManager.Instance();
                var container = inventory == null ? null : inventory->GetInventoryContainer((InventoryType)inventoryType);
                if (container == null || !container->IsLoaded || slot < 0 || slot >= container->Size)
                    return "读不到格子";
                var item = container->GetInventorySlot(slot);
                if (item == null)
                    return "读不到格子";
                if (GcDelivery.SendProblem(itemId, item->ItemId, item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), item->GetMateriaCount(),
                        allowHq, allowMateria) is { } problem)
                    return problem;

                var rows = new List<GcWindowRow>();
                for (var i = 0; i < ExpertWindowRows && ExpertItemIndex + i < addon->AtkValuesCount; i++)
                    rows.Add(new GcWindowRow(Number(addon->AtkValues[ExpertContainerIndex + i]), Number(addon->AtkValues[ExpertSlotIndex + i]),
                        (uint)Math.Max(0, Number(addon->AtkValues[ExpertItemIndex + i]))));
                var row = GcDelivery.FindRow(rows, inventoryType, slot, itemId);
                if (row < 0)
                    return "窗口里找不到这个格子的装备";
                var values = stackalloc AtkValue[2];
                values[0] = new AtkValue { Type = AtkValueType.Int, Int = 1 };
                values[1] = new AtkValue { Type = AtkValueType.Int, Int = row };
                addon->FireCallback(2, values, false);
                return null;
            }
        }, cancellationToken);

    /// <summary>Rows of the expert tab in the window's AtkValues.</summary>
    private const int ExpertWindowRows = 40;
    private const int ExpertContainerIndex = 345;
    private const int ExpertSlotIndex = 385;
    private const int ExpertItemIndex = 425;

    private static int Number(AtkValue value) => value.Type is AtkValueType.Int or AtkValueType.UInt ? value.Int : -1;

    /// <summary>Presses 交纳 on the reward window when it is enabled.</summary>
    public Task<bool> ConfirmSupplyRewardAsync(CancellationToken cancellationToken)
        => ConfirmSupplyRewardAsync(null, cancellationToken);

    /// <summary>True when the open reward window names the item (its AtkValues or text nodes).</summary>
    public Task<bool> RewardShowsItemAsync(string itemName, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(SupplyRewardAddon, 1).Address;
                if (addon == null || !addon->IsVisible || !addon->IsReady)
                    return false;
                for (var i = 0; i < addon->AtkValuesCount; i++)
                {
                    if (ReadString(addon->AtkValues[i]) is { Length: > 0 } text && text.Contains(itemName, StringComparison.Ordinal))
                        return true;
                }

                for (var i = 0; i < addon->UldManager.NodeListCount; i++)
                {
                    var node = addon->UldManager.NodeList[i];
                    if (node != null && node->Type == NodeType.Text
                        && ((AtkTextNode*)node)->NodeText.ToString().Contains(itemName, StringComparison.Ordinal))
                        return true;
                }

                return false;
            }
        }, cancellationToken);

    private Task<bool> ConfirmSupplyRewardAsync(string? _, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AddonGrandCompanySupplyReward*)_gameGui.GetAddonByName(SupplyRewardAddon, 1).Address;
                if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady
                    || addon->DeliverButton == null || !addon->DeliverButton->IsEnabled)
                    return false;
                // Replaying the button click does nothing on this window (2026-11-23); its callback 0
                // is the delivery (seals 20749 to 24469 confirmed in game).
                var value = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                addon->AtkUnitBase.FireCallback(1, &value, true);
                return true;
            }
        }, cancellationToken);

    /// <summary>Closes the supply list (callback -1).</summary>
    public Task<bool> CloseSupplyListAsync(CancellationToken cancellationToken)
        => CallbackAsync(SupplyListAddon, true, cancellationToken, -1);

    // ---------------- leves ----------------

    /// <summary>Allowances left and the leves in the journal.</summary>
    public Task<(int Allowances, IReadOnlyList<(uint LeveId, int Sequence)> Accepted)> ReadLeveStateAsync(CancellationToken cancellationToken)
        => _framework.Run<(int, IReadOnlyList<(uint, int)>)>(() =>
        {
            unsafe
            {
                var quests = QuestManager.Instance();
                if (quests == null)
                    return (0, []);
                var accepted = new List<(uint, int)>();
                foreach (ref var leve in quests->LeveQuests)
                {
                    if (leve.LeveId != 0)
                        accepted.Add((leve.LeveId, leve.Sequence));
                }

                return (quests->NumLeveAllowances, accepted);
            }
        }, cancellationToken);

    /// <summary>
    /// The rows of the open GuildLeve list: AtkValues[25] holds the count, names at
    /// 626 + 2i and levels at 627 + 2i.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReadGuildLeveListAsync(CancellationToken cancellationToken)
        => (await ReadGuildLevePageAsync(cancellationToken).ConfigureAwait(false) ?? []).Select(static row => row.Name).ToList();

    /// <summary>The rows of the open GuildLeve list with their levels; null when they cannot be read (an empty page is empty).</summary>
    public Task<IReadOnlyList<LeveListRow>?> ReadGuildLevePageAsync(CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<LeveListRow>?>(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(GuildLeveAddon, 1).Address;
                if (addon == null || !addon->IsVisible || !addon->IsReady || addon->AtkValuesCount <= 26
                    || addon->AtkValues[25].Type is not (AtkValueType.Int or AtkValueType.UInt))
                    return null;
                var count = addon->AtkValues[25].Int;
                if (count is < 0 or > 64)
                    return null;
                var rows = new List<LeveListRow>();
                for (var i = 0; i < count; i++)
                {
                    var index = 626 + i * 2;
                    if (index >= addon->AtkValuesCount)
                        return null;
                    var level = 0;
                    if (index + 1 < addon->AtkValuesCount)
                    {
                        var value = addon->AtkValues[index + 1];
                        level = value.Type is AtkValueType.Int or AtkValueType.UInt
                            ? (value.Int is > 0 and <= 200 ? value.Int : 0)
                            : LeveOffers.ParseLevel(ReadString(value));
                    }

                    rows.Add(new LeveListRow(i, ReadString(addon->AtkValues[index]), level));
                }

                return rows;
            }
        }, cancellationToken);

    /// <summary>
    /// Shows a job's page of the GuildLeve window by clicking its radio button (crafting window:
    /// 刻木匠…烹调师; gathering window: 采矿工 园艺工 捕鱼人).
    /// </summary>
    public Task<bool> SelectGuildLeveJobAsync(uint jobId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AddonGuildLeve*)_gameGui.GetAddonByName(GuildLeveAddon, 1).Address;
                if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady)
                    return false;
                AtkComponentRadioButton* button = jobId switch
                {
                    8 => addon->CarpenterButton,
                    9 => addon->BlacksmithButton,
                    10 => addon->ArmorerButton,
                    11 => addon->GoldsmithButton,
                    12 => addon->LeatherworkerButton,
                    13 => addon->WeaverButton,
                    14 => addon->AlchemistButton,
                    15 => addon->CulinarianButton,
                    16 => addon->MinerButton,
                    17 => addon->BotanistButton,
                    18 => addon->FisherButton,
                    _ => null,
                };
                return button != null && PressButton(&addon->AtkUnitBase, &button->AtkComponentButton);
            }
        }, cancellationToken);

    /// <summary>Selects a list row of the GuildLeve window (callback 13, row, leveId): the leve's detail opens.</summary>
    public Task<bool> SelectGuildLeveAsync(int row, uint leveId, CancellationToken cancellationToken)
        => CallbackAsync(GuildLeveAddon, false, cancellationToken, 13, row, (int)leveId);

    /// <summary>Accepts the leve shown in JournalDetail (callback 3, leveId).</summary>
    public Task<bool> AcceptLeveAsync(uint leveId, CancellationToken cancellationToken)
        => CallbackAsync(JournalDetailAddon, false, cancellationToken, 3, (int)leveId);

    public Task<bool> CloseGuildLeveAsync(CancellationToken cancellationToken)
        => CallbackAsync(GuildLeveAddon, true, cancellationToken, -1);

    // ---------------- field leves (mining / botany) ----------------

    public const string GatheringAddon = "Gathering";
    public const string GuildLeveDifficultyAddon = "GuildLeveDifficulty";

    /// <summary>True while a field leve runs (the game marks the player bound by duty).</summary>
    public Task<bool> IsBoundByDutyAsync(CancellationToken cancellationToken)
        => _framework.Run(() => _condition[ConditionFlag.BoundByDuty] || _condition[ConditionFlag.BoundByDuty56]
                                || _condition[ConditionFlag.BoundByDuty95], cancellationToken);

    /// <summary>True while the player is gathering (node window open or busy).</summary>
    public Task<bool> IsGatheringAsync(CancellationToken cancellationToken)
        => _framework.Run(() => _condition[ConditionFlag.Gathering] || _condition[ConditionFlag.ExecutingGatheringAction], cancellationToken);

    /// <summary>True while a gathering swing is being executed.</summary>
    public Task<bool> IsExecutingGatherAsync(CancellationToken cancellationToken)
        => _framework.Run(() => _condition[ConditionFlag.ExecutingGatheringAction], cancellationToken);

    /// <summary>Targetable gathering points with one of the leve's node ids, with positions.</summary>
    public Task<IReadOnlyList<(uint NodeId, Vector3 Position)>> FindLeveNodesAsync(IReadOnlyCollection<uint> nodeIds, CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<(uint, Vector3)>>(() => _objectTable
            .Where(obj => obj.ObjectKind == ObjectKind.GatheringPoint && obj.IsTargetable && nodeIds.Contains(obj.BaseId))
            .Select(static obj => (obj.BaseId, obj.Position))
            .ToList(), cancellationToken);

    public Task<Vector3?> PlayerPositionAsync(CancellationToken cancellationToken)
        => _framework.Run(() => _objectTable.LocalPlayer?.Position, cancellationToken);

    /// <summary>Gathers one slot (callback slot, 0).</summary>
    public Task<bool> GatherSlotAsync(int slot, CancellationToken cancellationToken)
        => CallbackAsync(GatheringAddon, true, cancellationToken, slot, 0);

    private static uint ReadUInt(AtkValue value) => value.Type switch
    {
        AtkValueType.UInt => value.UInt,
        AtkValueType.Int => (uint)Math.Max(0, value.Int),
        _ => 0,
    };

    // ---------------- menus ----------------

    /// <summary>Entries of the open SelectString / SelectIconString menu (empty when none is open).</summary>
    public Task<IReadOnlyList<string>> ReadMenuAsync(CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<string>>(() =>
        {
            unsafe
            {
                var menu = OpenMenu(out _);
                if (menu == null)
                    return [];
                var list = new List<string>();
                for (var i = 0; i < menu->EntryCount; i++)
                    list.Add(menu->EntryNames == null ? string.Empty : ReadCString(menu->EntryNames[i].Value));
                return list;
            }
        }, cancellationToken);

    /// <summary>Picks the menu row at <paramref name="index"/> of the open SelectString / SelectIconString.</summary>
    public Task<bool> PickMenuAsync(int index, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var menu = OpenMenu(out var owner);
                if (menu == null || index < 0 || index >= menu->EntryCount)
                    return false;
                var value = new AtkValue { Type = AtkValueType.Int, Int = index };
                owner->FireCallback(1, &value, true);
                return true;
            }
        }, cancellationToken);

    /// <summary>Picks the first menu row whose text contains one of the keywords; false when none does.</summary>
    public async Task<bool> PickMenuContainingAsync(IReadOnlyList<string> keywords, CancellationToken cancellationToken)
    {
        var entries = await ReadMenuAsync(cancellationToken).ConfigureAwait(false);
        var index = MenuText.Find(entries, keywords);
        if (index < 0)
        {
            if (entries.Count > 0)
                _log.Information($"[Dailies] Menu has no row with {string.Join("/", keywords)}: {string.Join(" | ", entries)}");
            return false;
        }

        return await PickMenuAsync(index, cancellationToken).ConfigureAwait(false);
    }

    // ---------------- helpers ----------------

    public Task<bool> IsReadyAsync(string addon, CancellationToken cancellationToken)
        => _framework.Run(() => IsReady(addon), cancellationToken);

    private Task<bool> CallbackAsync(string addonName, bool close, CancellationToken cancellationToken, params int[] values)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(addonName, 1).Address;
                if (addon == null || !addon->IsVisible || !addon->IsReady)
                    return false;
                var atk = stackalloc AtkValue[Math.Max(1, values.Length)];
                for (var i = 0; i < values.Length; i++)
                    atk[i] = new AtkValue { Type = AtkValueType.Int, Int = values[i] };
                addon->FireCallback((uint)values.Length, atk, close);
                return true;
            }
        }, cancellationToken);

    private unsafe PopupMenu* OpenMenu(out AtkUnitBase* owner)
    {
        owner = null;
        var icon = (AddonSelectIconString*)_gameGui.GetAddonByName("SelectIconString", 1).Address;
        if (icon != null && icon->AtkUnitBase.IsVisible && icon->AtkUnitBase.IsReady)
        {
            owner = &icon->AtkUnitBase;
            return &icon->PopupMenu.PopupMenu;
        }

        var plain = (AddonSelectString*)_gameGui.GetAddonByName("SelectString", 1).Address;
        if (plain != null && plain->AtkUnitBase.IsVisible && plain->AtkUnitBase.IsReady)
        {
            owner = &plain->AtkUnitBase;
            return &plain->PopupMenu.PopupMenu;
        }

        return null;
    }

    private unsafe bool IsReady(string name)
    {
        var addon = (AtkUnitBase*)_gameGui.GetAddonByName(name, 1).Address;
        return addon != null && addon->IsVisible && addon->IsReady;
    }

    private static unsafe string ReadString(AtkValue value)
        => value.Type is AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString && value.String.Value != null
            ? ReadCString(value.String.Value)
            : string.Empty;

    /// <summary>
    /// Readable text of a game string: ItemName holds SeString payloads (colour / link macros),
    /// so ToString() would show raw macro bytes.
    /// </summary>
    private static unsafe string PlainText(FFXIVClientStructs.FFXIV.Client.System.String.Utf8String* text)
        => text == null || text->StringPtr.Value == null ? string.Empty : MemoryHelper.ReadSeStringNullTerminated((nint)text->StringPtr.Value).TextValue;

    private static unsafe string ReadCString(byte* text)
        => text == null ? string.Empty : MemoryHelper.ReadSeStringNullTerminated((nint)text).TextValue;

    private static unsafe bool PressButton(AtkUnitBase* addon, AtkComponentButton* button)
    {
        var owner = (AtkResNode*)button->AtkComponentBase.OwnerNode;
        for (var evt = owner == null ? null : owner->AtkEventManager.Event; evt != null; evt = evt->NextEvent)
        {
            if (evt->State.EventType != AtkEventType.ButtonClick)
                continue;
            var data = default(AtkEventData);
            addon->ReceiveEvent(AtkEventType.ButtonClick, (int)evt->Param, evt, &data);
            return true;
        }

        return false;
    }
}
