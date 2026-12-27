using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;
using Lumina.Excel.Sheets;
using Ruri.Quests.Dialogue;
using Framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>An open shop that sells an item.</summary>
/// <param name="Index">Index in the shop's item table.</param>
public readonly record struct QuestShopRow(int Index, long UnitPrice);

/// <summary>
/// Reads and presses the windows of quests. Every member must run on the framework thread; reads
/// return null when the window is not ready. Window layouts from
/// FFXIVClientStructs. Pending Manual Validation on the CN client.
/// </summary>
public sealed partial class QuestWindowDriver
{
    public const string TalkAddon = "Talk";
    public const string YesNoAddon = "SelectYesno";
    public const string DifficultyAddon = "DifficultySelectYesNo";
    public const string PointMenuAddon = "PointMenu";
    public const string ShopAddon = "Shop";
    public const string HousingBlockAddon = "HousingSelectBlock";
    public const string RewardItemAddon = "JournalRewardItem";

    private const int MaximumEntries = 32;
    private const int MaximumNodeDepth = 8;
    private const uint MaximumRewards = 5;

    // Game command that starts a solo battle with a difficulty.
    private const int StartSoloBattleCommand = 823;

    private const uint EscapeKey = 0x1B;
    private const uint KeyDownMessage = 0x0100;
    private const uint KeyUpMessage = 0x0101;

    private static readonly string[] LoadingAddons = ["FadeMiddle", "FadeBack", "NowLoading"];
    private static readonly InventoryType[] Bags =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    private readonly IGameGui _gameGui;
    private readonly ICondition _condition;
    private readonly IDataManager _data;

    public QuestWindowDriver(IGameGui gameGui, ICondition condition, IDataManager data)
    {
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _data = data ?? throw new ArgumentNullException(nameof(data));
    }

    // ---------------- state ----------------

    public unsafe bool IsReady(string addonName) => Ready(addonName) != null;

    public bool InCutscene => _condition[ConditionFlag.OccupiedInCutSceneEvent]
                              || _condition[ConditionFlag.WatchingCutscene]
                              || _condition[ConditionFlag.WatchingCutscene78];

    public bool IsLoading
    {
        get
        {
            if (_condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51])
                return true;
            foreach (var name in LoadingAddons)
            {
                if (IsReady(name))
                    return true;
            }

            return false;
        }
    }

    public bool BoundByDuty => _condition[ConditionFlag.BoundByDuty];

    public unsafe uint TargetBaseId
    {
        get
        {
            var targets = TargetSystem.Instance();
            return targets == null || targets->Target == null ? 0 : targets->Target->BaseId;
        }
    }

    public unsafe bool? DutyActions
    {
        get
        {
            var hotbars = RaptureHotbarModule.Instance();
            return hotbars == null ? null : hotbars->DutyActionsPresent;
        }
    }

    public byte QuestSequence(uint questRow) => QuestManager.GetQuestSequence(questRow);

    /// <summary>Free or favourite slot for an aetheryte.</summary>
    public unsafe QuestAetheryteSlot AetheryteSlot(uint aetheryteId)
    {
        var player = PlayerState.Instance();
        if (player == null || aetheryteId == 0)
            return QuestAetheryteSlot.None;
        var free = player->FreeAetheryteIds;
        if (free[0] == aetheryteId || free[1] == aetheryteId)
            return QuestAetheryteSlot.None;
        var favourites = player->FavouriteAetherytes;
        var limit = Math.Min((int)player->FavouriteAetheryteCount, favourites.Length);
        var room = false;
        for (var i = 0; i < limit; i++)
        {
            if (favourites[i] == aetheryteId)
                return QuestAetheryteSlot.None;
            room |= favourites[i] == 0;
        }

        if (free[0] == 0 && player->IsPlayerStateFlagSet(PlayerStateFlag.IsLoginSecurityToken))
            return QuestAetheryteSlot.FreeWithToken;
        return room ? QuestAetheryteSlot.Favourite : QuestAetheryteSlot.None;
    }

    // ---------------- lists and questions ----------------

    public unsafe QuestListWindow? ReadList(QuestListKind kind)
    {
        var addon = Ready(AddonName(kind));
        if (addon == null)
            return null;
        switch (kind)
        {
            case QuestListKind.SelectString:
            {
                var menu = &((AddonSelectString*)addon)->PopupMenu.PopupMenu;
                return new QuestListWindow(kind, Value(addon, 2), Entries(menu->EntryNames, menu->EntryCount));
            }

            case QuestListKind.SelectIconString:
            {
                var menu = &((AddonSelectIconString*)addon)->PopupMenu.PopupMenu;
                return new QuestListWindow(kind, Value(addon, 3), Entries(menu->EntryNames, menu->EntryCount), Value(addon, 0));
            }

            default:
            {
                // The index of a list callback counts every value from 5 on, so gaps stay in the list.
                var entries = new List<string>();
                for (var i = 5; i < addon->AtkValuesCount && entries.Count < MaximumEntries; i++)
                    entries.Add(Value(addon, i) ?? string.Empty);
                return new QuestListWindow(kind, Value(addon, 2), entries);
            }
        }
    }

    public static string AddonName(QuestListKind kind) => kind.ToString();

    public bool PickList(QuestListKind kind, int index) => index >= 0 && Callback(AddonName(kind), true, index);

    public unsafe string? ReadYesNo()
    {
        var addon = Ready(YesNoAddon);
        return addon == null ? null : Value(addon, 0) ?? string.Empty;
    }

    public bool AnswerYesNo(bool yes) => Callback(YesNoAddon, true, yes ? 0 : 1);

    public bool AnswerDifficulty(int difficulty) => Callback(DifficultyAddon, true, 0, difficulty);

    /// <summary>Starts a solo battle with a difficulty past the yes/no window; false when the game refused.</summary>
    public static bool StartSoloBattle(int difficulty) => GameMain.ExecuteCommand(StartSoloBattleCommand, difficulty);

    public unsafe bool PickPoint(int choice)
    {
        var addon = Ready(PointMenuAddon);
        if (addon == null || choice < 0)
            return false;
        var values = stackalloc AtkValue[2];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = 13 };
        values[1] = new AtkValue { Type = AtkValueType.UInt, UInt = (uint)choice };
        addon->FireCallback(2, values, true);
        return true;
    }

    // ---------------- talk and cutscenes ----------------

    /// <summary>Text of the open talk window (empty while it is being written), or null.</summary>
    public unsafe string? ReadTalk()
    {
        var addon = Ready(TalkAddon);
        return addon == null ? null : string.Join('\n', Strings(addon));
    }

    /// <summary>One click on the talk window (same events as <see cref="ProgressionGame.AdvanceTalkAsync"/>).</summary>
    public unsafe bool AdvanceTalk()
    {
        var addon = Ready(TalkAddon);
        if (addon == null)
            return false;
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

    /// <summary>Presses Escape in the game window during a cutscene, which opens the skip question.</summary>
    public unsafe bool PressEscapeInCutscene()
    {
        if (!InCutscene || IsLoading)
            return false;
        var framework = Framework.Instance();
        var window = framework == null || framework->GameWindow == null ? 0 : framework->GameWindow->WindowHandle;
        if (window == 0)
            return false;
        return PostMessage(window, KeyDownMessage, EscapeKey, 0) && PostMessage(window, KeyUpMessage, EscapeKey, 0);
    }

    // ---------------- journal windows ----------------

    /// <summary>Texts of the accept window (title first), or null.</summary>
    public unsafe IReadOnlyList<string>? ReadAccept()
    {
        var addon = (AddonJournalAccept*)Ready(QuestJournalDriver.JournalAcceptAddon);
        if (addon == null)
            return null;
        var texts = new List<string>();
        AddText(texts, addon->QuestTitleText);
        texts.AddRange(Strings((AtkUnitBase*)addon));
        return texts;
    }

    /// <summary>Whether the accept button can be pressed; null = button not found.</summary>
    public unsafe bool? AcceptEnabled
    {
        get
        {
            var addon = (AddonJournalAccept*)Ready(QuestJournalDriver.JournalAcceptAddon);
            return addon == null || addon->AcceptButton == null ? null : addon->AcceptButton->IsEnabled;
        }
    }

    public unsafe bool PressAccept()
    {
        var addon = (AddonJournalAccept*)Ready(QuestJournalDriver.JournalAcceptAddon);
        return addon != null && PressButton((AtkUnitBase*)addon, addon->AcceptButton);
    }

    /// <summary>Texts of the result window, or null.</summary>
    public unsafe IReadOnlyList<string>? ReadResult()
    {
        var addon = (AddonJournalResult*)Ready(QuestJournalDriver.JournalResultAddon);
        if (addon == null)
            return null;
        var texts = new List<string>();
        AddText(texts, addon->AtkTextNode250);
        AddText(texts, addon->AtkTextNode258);
        texts.AddRange(Strings((AtkUnitBase*)addon));
        return texts;
    }

    /// <summary>Whether the complete button can be pressed; null = button not found.</summary>
    public unsafe bool? CompleteEnabled
    {
        get
        {
            var addon = (AddonJournalResult*)Ready(QuestJournalDriver.JournalResultAddon);
            return addon == null || addon->CompleteButton == null ? null : addon->CompleteButton->IsEnabled;
        }
    }

    public unsafe bool PressComplete()
    {
        var addon = (AddonJournalResult*)Ready(QuestJournalDriver.JournalResultAddon);
        return addon != null && PressButton((AtkUnitBase*)addon, addon->CompleteButton);
    }

    /// <summary>
    /// Clicks an optional reward by its icon; false when the icon is not shown exactly once or takes
    /// no click (<see cref="CompleteWithReward"/> is the way left then).
    /// </summary>
    public unsafe bool ClickReward(uint itemId, bool highQuality)
    {
        var addon = (AddonJournalResult*)Ready(QuestJournalDriver.JournalResultAddon);
        if (addon == null || addon->AtkComponentJournalCanvas268 == null
            || _data.GetExcelSheet<Item>().GetRowOrDefault(itemId) is not { Icon: > 0 } item)
            return false;
        var icon = item.Icon + (highQuality ? 1_000_000u : 0u);
        var found = new List<nint>();
        FindIconClicks(&addon->AtkComponentJournalCanvas268->AtkComponentBase.UldManager, icon, null, found, 0);
        if (found.Count != 1)
            return false;
        var evt = (AtkEvent*)found[0];
        if (evt->Listener == null)
            return false;
        var data = default(AtkEventData);
        evt->Listener->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, &data);
        return true;
    }

    /// <summary>
    /// Item ids of the open "choose one reward" window (it opens over JournalResult after 完成; values 1.. are
    /// the items, 0 their number; seen on the CN client 2026-11-24), or null when it is not open.
    /// </summary>
    public unsafe IReadOnlyList<uint>? RewardItems()
    {
        var addon = Ready(RewardItemAddon);
        if (addon == null)
            return null;
        var result = new List<uint>();
        var count = Math.Min(Number((nint)addon, 0) ?? 0, MaximumRewards);
        for (var i = 0; i < count; i++)
        {
            // Every place counts: the index picks the icon.
            result.Add(Number((nint)addon, 1 + i) ?? 0);
        }

        return result;
    }

    /// <summary>Marks one reward in that window (its icons are nodes 6, 60001, 60002 …).</summary>
    public unsafe bool PickRewardItem(int index)
    {
        var addon = Ready(RewardItemAddon);
        var node = addon == null ? null : addon->GetNodeById(index == 0 ? 6u : 60000u + (uint)index);
        var component = node == null ? null : node->GetAsAtkComponentNode();
        if (component == null || component->Component == null)
            return false;
        var child = component->Component->UldManager.SearchNodeById(3);
        var evt = child == null ? null : ClickOf(child);
        if (evt == null)
            return false;
        var data = default(AtkEventData);
        addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, &data);
        return true;
    }

    /// <summary>Whether 完成 of that window can be pressed (a reward is marked).</summary>
    public unsafe bool RewardCompleteEnabled()
    {
        var addon = Ready(RewardItemAddon);
        var button = addon == null ? null : addon->GetComponentButtonById(9);
        return button != null && button->IsEnabled;
    }

    public unsafe bool PressRewardComplete()
    {
        var addon = Ready(RewardItemAddon);
        var button = addon == null ? null : addon->GetComponentButtonById(9);
        return button != null && PressButton(addon, button);
    }

    /// <summary>Completes with a reward item (callback 0, item id).</summary>
    public bool CompleteWithReward(uint itemId, bool highQuality)
        => Callback(QuestJournalDriver.JournalResultAddon, true, 0, (int)(itemId + (highQuality ? 1_000_000u : 0u)));

    /// <summary>The items a quest lets the player choose from, with what each is worth to the current job.</summary>
    public unsafe IReadOnlyList<QuestRewardOption> OptionalRewards(uint questRow)
    {
        var result = new List<QuestRewardOption>();
        if (_data.GetExcelSheet<Quest>().GetRowOrDefault(questRow) is not { } quest)
            return result;
        for (var i = 0; i < quest.OptionalItemReward.Count; i++)
        {
            if (quest.OptionalItemReward[i].ValueNullable is not { RowId: > 0 } item)
                continue;
            result.Add(new QuestRewardOption(item.RowId, quest.OptionalItemCountReward[i], quest.OptionalItemIsHQReward[i], item.PriceLow, Upgrade(item)));
        }

        return result;
    }

    // ---------------- shop ----------------

    /// <summary>Row of an item in the open gil shop, or null.</summary>
    public unsafe QuestShopRow? FindInShop(uint itemId)
    {
        var shop = OpenShop();
        if (shop == null)
            return null;
        var items = shop->Items;
        var visible = shop->VisibleItems;
        for (var i = 0; i < shop->VisibleItemsCount && i < visible.Length; i++)
        {
            var index = visible[i];
            if (index >= 0 && index < items.Length && items[index].ItemId == itemId)
                return new QuestShopRow(index, items[index].PriceBuy);
        }

        return null;
    }

    /// <summary>Buys from the open gil shop (ShopEventHandler.ExecuteBuy); false when it is busy or not available.</summary>
    public unsafe bool Buy(uint itemId, int count)
    {
        var shop = OpenShop();
        if (shop == null || count <= 0 || shop->WaitingForTransactionToFinish
            || ShopEventHandler.MemberFunctionPointers.ExecuteBuy == null
            || FindInShop(itemId) is not { } row)
            return false;
        shop->BuyItemIndex = row.Index;
        shop->ExecuteBuy(count);
        return true;
    }

    public bool CloseShop() => Callback(ShopAddon, true, -1);

    /// <summary>Shop purchase state for an item.</summary>
    public unsafe QuestShopState ShopState(uint itemId, int wanted, long unitPrice)
    {
        var inventory = InventoryManager.Instance();
        if (inventory == null)
            return new QuestShopState(wanted, 0, 0, unitPrice, 0);
        return new QuestShopState(wanted, Owned(itemId), inventory->GetGil(), unitPrice, Room(inventory, itemId));
    }

    /// <summary>Copies in bags and armoury, both qualities.</summary>
    public unsafe int Owned(uint itemId)
    {
        var inventory = InventoryManager.Instance();
        return inventory == null
            ? 0
            : inventory->GetInventoryItemCount(itemId, false, false, true) + inventory->GetInventoryItemCount(itemId, true, false, true);
    }

    // ---------------- other windows ----------------

    /// <summary>Sends the values of a help window, or closes it when there are none.</summary>
    public unsafe bool CloseHelp(QuestHelpWindow window)
    {
        var addon = Ready(window.Addon);
        if (addon == null)
            return false;
        if (window.Callbacks.Count == 0)
        {
            addon->Close(true);
            return true;
        }

        foreach (var value in window.Callbacks)
        {
            if (!Callback(window.Addon, true, value))
                break;
        }

        return true;
    }

    /// <summary>A focused window while an event holds the character without talk or cutscene, or null.</summary>
    public unsafe string? StrayWindow()
    {
        if (InCutscene || !(_condition[ConditionFlag.OccupiedInQuestEvent] || _condition[ConditionFlag.OccupiedInEvent])
            || _condition[ConditionFlag.Crafting] || _condition[ConditionFlag.Gathering] || _condition[ConditionFlag.Fishing]
            || _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.OccupiedSummoningBell])
            return null;
        var stage = AtkStage.Instance();
        if (stage == null || stage->RaptureAtkUnitManager == null || Ready(TalkAddon) != null)
            return null;
        ref var focused = ref stage->RaptureAtkUnitManager->AtkUnitManager.FocusedUnitsList;
        for (var i = 0; i < focused.Count && i < focused.Entries.Length; i++)
        {
            var addon = focused.Entries[i].Value;
            if (addon != null && addon->IsVisible && addon->IsReady && addon->RootNode != null)
                return addon->NameString;
        }

        return null;
    }

    public bool ConfirmHousingBlock() => Callback(HousingBlockAddon, true, 0);

    // ---------------- helpers ----------------

    private unsafe AtkUnitBase* Ready(string name)
    {
        var addon = (AtkUnitBase*)_gameGui.GetAddonByName(name, 1).Address;
        return addon != null && addon->IsVisible && addon->IsReady ? addon : null;
    }

    private unsafe bool Callback(string name, bool updateState, params ReadOnlySpan<int> values)
    {
        var addon = Ready(name);
        if (addon == null)
            return false;
        var atk = stackalloc AtkValue[values.Length];
        for (var i = 0; i < values.Length; i++)
            atk[i] = new AtkValue { Type = AtkValueType.Int, Int = values[i] };
        addon->FireCallback((uint)values.Length, atk, updateState);
        return true;
    }

    private unsafe ShopEventHandler* OpenShop()
    {
        if (Ready(ShopAddon) == null || ShopEventHandler.AgentProxy.Addresses.Instance.Value == 0)
            return null;
        var proxy = ShopEventHandler.AgentProxy.Instance();
        return proxy == null ? null : proxy->Handler;
    }

    private static unsafe string? Value(AtkUnitBase* addon, int index)
    {
        if (index < 0 || index >= addon->AtkValuesCount || addon->AtkValues == null)
            return null;
        var value = addon->AtkValues[index];
        return IsString(value.Type) && value.String.Value != null ? GameTextReader.WindowText(value.String.Value) : null;
    }

    private static unsafe List<string> Strings(AtkUnitBase* addon)
    {
        var result = new List<string>();
        for (var i = 0; i < addon->AtkValuesCount && i < 64; i++)
        {
            if (Value(addon, i) is { Length: > 0 } text)
                result.Add(text);
        }

        return result;
    }

    private static bool IsString(AtkValueType type)
        => type is AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString;

    private static unsafe List<string> Entries(CStringPointer* names, int count)
    {
        var result = new List<string>();
        for (var i = 0; names != null && i < count && i < MaximumEntries; i++)
            result.Add(GameTextReader.WindowText(names[i].Value));
        return result;
    }

    private static unsafe void AddText(List<string> texts, AtkTextNode* node)
    {
        if (node != null && GameTextReader.WindowText(node->NodeText.StringPtr.Value) is { Length: > 0 } text)
            texts.Add(text);
    }

    private static unsafe bool PressButton(AtkUnitBase* addon, AtkComponentButton* button)
    {
        if (button == null || !button->IsEnabled)
            return false;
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

    /// <summary>Click events of the components that show an icon (the nearest component around it that takes clicks).</summary>
    private static unsafe void FindIconClicks(AtkUldManager* manager, uint icon, AtkEvent* around, List<nint> found, int depth)
    {
        if (manager == null || depth > MaximumNodeDepth)
            return;
        for (var i = 0; i < manager->NodeListCount; i++)
        {
            var node = manager->NodeList[i];
            if (node == null || (int)node->Type < 1000 || !node->IsVisible())
                continue;
            var component = node->GetAsAtkComponentNode();
            if (component == null || component->Component == null)
                continue;
            var click = ClickOf(node);
            if (click == null)
                click = around;
            var info = (AtkUldComponentInfo*)component->Component->UldManager.Objects;
            if (info != null && info->ComponentType == ComponentType.Icon)
            {
                if (((AtkComponentIcon*)component->Component)->IconId == icon && click != null && !found.Contains((nint)click))
                    found.Add((nint)click);
                continue;
            }

            FindIconClicks(&component->Component->UldManager, icon, click, found, depth + 1);
        }
    }

    private static unsafe AtkEvent* ClickOf(AtkResNode* node)
    {
        for (var evt = node->AtkEventManager.Event; evt != null; evt = evt->NextEvent)
        {
            if (evt->State.EventType is AtkEventType.MouseClick or AtkEventType.DragDropClick or AtkEventType.ButtonClick or AtkEventType.IconTextClick)
                return evt;
        }

        return null;
    }

    private unsafe int Room(InventoryManager* inventory, uint itemId)
    {
        var room = 0;
        var stack = _data.GetExcelSheet<Item>().GetRowOrDefault(itemId) is { StackSize: > 0 } item ? (int)item.StackSize : 1;
        foreach (var bag in Bags)
        {
            var container = inventory->GetInventoryContainer(bag);
            if (container == null || !container->IsLoaded)
                continue;
            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null)
                    continue;
                if (slot->ItemId == 0)
                    room += stack;
                else if (slot->ItemId == itemId && !slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality))
                    room += Math.Max(0, stack - (int)slot->Quantity);
            }
        }

        return Math.Min(room, QuestShopPlan.MaximumPerPurchase);
    }

    /// <summary>Item levels gained over the worn piece, or null when the current job cannot wear the item.</summary>
    private unsafe int? Upgrade(Item item)
    {
        var player = PlayerState.Instance();
        var inventory = InventoryManager.Instance();
        if (player == null || inventory == null
            || item.EquipSlotCategory.ValueNullable is not { RowId: > 0 } slots
            || item.ClassJobCategory.ValueNullable is not { } jobs
            || _data.GetExcelSheet<ClassJob>().GetRowOrDefault(player->CurrentClassJobId) is not { } job
            || player->CurrentLevel < item.LevelEquip
            || !ClientQuestSheets.Allows(jobs, job.RowId))
            return null;
        ReadOnlySpan<(sbyte Fits, int Slot)> worn =
        [
            (slots.MainHand, 0), (slots.OffHand, 1), (slots.Head, 2), (slots.Body, 3), (slots.Gloves, 4), (slots.Legs, 6),
            (slots.Feet, 7), (slots.Ears, 8), (slots.Neck, 9), (slots.Wrists, 10), (slots.FingerR, 11), (slots.FingerL, 12),
        ];
        var equipped = inventory->GetInventoryContainer(InventoryType.EquippedItems);
        if (equipped == null || !equipped->IsLoaded)
            return null;
        int? lowest = null;
        foreach (var (fits, slot) in worn)
        {
            if (fits != 1)
                continue;
            var piece = equipped->GetInventorySlot(slot);
            var level = piece == null || piece->ItemId == 0
                ? 0
                : (int)(_data.GetExcelSheet<Item>().GetRowOrDefault(piece->ItemId)?.LevelItem.RowId ?? 0);
            lowest = lowest is { } known ? Math.Min(known, level) : level;
        }

        return lowest is { } before ? (int)item.LevelItem.RowId - before : null;
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
}
