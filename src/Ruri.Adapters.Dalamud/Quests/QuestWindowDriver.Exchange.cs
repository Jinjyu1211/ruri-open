using System;
using System.Collections.Generic;
using System.Linq;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Ruri.Quests.Dialogue;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>
/// Exchanges (seals, tomestones, items), the delivery window of the crafter and gatherer institutions, and text input.
/// Pending Manual Validation.
/// </summary>
public sealed partial class QuestWindowDriver
{
    public const string SealShopAddon = "GrandCompanyExchange";
    public const string ItemExchangeAddon = "ShopExchangeItem";
    public const string CurrencyExchangeAddon = "ShopExchangeCurrency";
    public const string ExchangeDialogAddon = "ShopExchangeItemDialog";
    public const string AmountDialogAddon = "ShopExchangeCurrencyDialog";
    public const string CraftworksAddon = "BankaCraftworksSupply";

    /// <summary>The Studium's delivery window: same values and nodes (seen live 2026-11-24).</summary>
    public const string StudiumCraftworksAddon = "SharlayanCraftworksSupply";
    public const string InputAddon = "InputString";

    private const string IconMenuAddon = "ContextIconMenu";

    // Window values and nodes of the delivery window (ECommons, MIT; facts only).
    private const int CraftworksItem = 8;
    private const int CraftworksSlots = 6;
    private const uint CraftworksFirstSlotNode = 36;
    private const uint CraftworksDeliverNode = 71;
    private const int CraftworksFill = 2;

    // First row of the icon menu and the distance to the next one.
    private const int IconMenuFirstValue = 12;

    private IReadOnlyDictionary<(uint Item, byte Company), QuestSealShopEntry>? _sealShop;
    private HashSet<(uint Item, uint Amount)>? _exchangeCosts;

    // ---------------- grand company shop ----------------

    /// <summary>The player's company and rank.</summary>
    public unsafe (byte Company, int Rank, long Seals) SealPurse
    {
        get
        {
            var player = PlayerState.Instance();
            var inventory = InventoryManager.Instance();
            if (player == null || inventory == null)
                return (0, 0, 0);
            var company = player->GrandCompany;
            return company == 0 ? (company, 0, 0) : (company, player->GetGrandCompanyRank(), inventory->GetCompanySeals(company));
        }
    }

    public QuestSealShopEntry? FindInSealShop(uint itemId, byte company)
    {
        _sealShop ??= ReadSealShop();
        return _sealShop.TryGetValue((itemId, company), out var entry) ? entry : null;
    }

    private Dictionary<(uint Item, byte Company), QuestSealShopEntry> ReadSealShop()
    {
        var categories = _data.GetExcelSheet<GCScripShopCategory>();
        var result = new Dictionary<(uint, byte), QuestSealShopEntry>();
        foreach (var rows in _data.GetSubrowExcelSheet<GCScripShopItem>())
        {
            foreach (var row in rows)
            {
                if (row.Item.RowId == 0 || categories.GetRowOrDefault(row.RowId) is not { } category)
                    continue;
                var company = (byte)category.GrandCompany.RowId;
                result.TryAdd((row.Item.RowId, company), new QuestSealShopEntry(
                    company, category.Tier, category.SubCategory, row.SubrowId, row.CostGCSeals, (int)row.RequiredGrandCompanyRank.RowId));
            }
        }

        return result;
    }

    /// <summary>Shows the materiel list of the open shop.</summary>
    public bool ShowSealShopMateriel() => SendSealShop(2, QuestSealShop.KnownCategory);

    /// <summary>Orders from the shown list; the game asks to confirm with the item's name and price.</summary>
    public bool BuyWithSeals(QuestSealShopEntry entry, int count) => count > 0 && SendSealShop(0, entry.Slot, count);

    private unsafe bool SendSealShop(params ReadOnlySpan<int> values)
    {
        if (Ready(SealShopAddon) == null)
            return false;
        var agents = AgentModule.Instance();
        var agent = agents == null ? null : agents->GetAgentByInternalId(AgentId.GrandCompanyExchange);
        if (agent == null || !agent->IsAgentActive())
            return false;
        var atk = stackalloc AtkValue[values.Length];
        for (var i = 0; i < values.Length; i++)
            atk[i] = new AtkValue { Type = AtkValueType.Int, Int = values[i] };
        var result = default(AtkValue);
        agent->ReceiveEvent(&result, atk, (uint)values.Length, 0);
        return true;
    }

    // ---------------- exchanges ----------------

    /// <summary>The open exchange's row of an item with its costs, or null.</summary>
    public unsafe (QuestExchangeRow Row, IReadOnlyList<QuestExchangeCost> Costs)? FindInExchange(string addonName, uint itemId)
    {
        var addon = Ready(addonName);
        if (addon == null)
            return null;
        var currency = addonName == CurrencyExchangeAddon;
        // The lambda must not capture a pointer.
        var address = (nint)addon;
        if (QuestExchangeWindow.Find(index => Number(address, index), itemId, currency) is not { } row)
            return null;
        _exchangeCosts ??= ReadExchangeCosts();
        var costs = new List<QuestExchangeCost>();
        foreach (var (item, amount) in row.Costs)
        {
            // The sheets have to know this price: a window read wrongly is not bought from.
            if (!_exchangeCosts.Contains((itemId, amount)))
                return null;
            costs.Add(item == 0
                ? new QuestExchangeCost("兑换用的货币", amount, Number(address, QuestExchangeWindow.OwnedCurrency) ?? 0)
                : new QuestExchangeCost(ItemName(item), amount, Owned(item)));
        }

        return (row, costs);
    }

    private HashSet<(uint Item, uint Amount)> ReadExchangeCosts()
    {
        var result = new HashSet<(uint, uint)>();
        foreach (var shop in _data.GetExcelSheet<SpecialShop>())
        {
            foreach (var entry in shop.Item)
            {
                foreach (var received in entry.ReceiveItems)
                {
                    if (received.Item.RowId == 0)
                        continue;
                    foreach (var cost in entry.ItemCosts)
                    {
                        if (cost.CurrencyCost > 0)
                            result.Add((received.Item.RowId, cost.CurrencyCost));
                    }
                }
            }
        }

        return result;
    }

    /// <summary>The window's values that tell its layout, for the log.</summary>
    public unsafe string DescribeExchange(string addonName, uint itemId)
    {
        var addon = Ready(addonName);
        if (addon == null)
            return "not open";
        var address = (nint)addon;
        var text = $"{addon->AtkValuesCount} values; first {string.Join(",", Enumerable.Range(0, 12).Select(i => Number(address, i)?.ToString() ?? "-"))}; "
            + $"item at {string.Join(",", Enumerable.Range(0, addon->AtkValuesCount).Where(i => Number(address, i) == itemId))}";
        foreach (var start in (int[])[80, 456, 1066, 1310, 2775, 3141])
            text += $"; {start}: {string.Join(",", Enumerable.Range(start, 8).Select(i => Number(address, i)?.ToString() ?? "-"))}";
        return text;
    }

    /// <summary>Orders from an exchange; a dialog asks to confirm.</summary>
    public unsafe bool Exchange(string addonName, QuestExchangeRow row, int count)
    {
        var addon = Ready(addonName);
        if (addon == null || count <= 0)
            return false;
        var values = stackalloc AtkValue[3];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        values[1] = new AtkValue { Type = AtkValueType.UInt, UInt = row.Index };
        values[2] = new AtkValue { Type = AtkValueType.Int, Int = count };
        addon->FireCallback(3, values, true);
        return true;
    }

    public bool ConfirmExchange() => Callback(ExchangeDialogAddon, true, 0);

    public bool CloseExchange(string addonName) => Callback(addonName, true, -1);

    /// <summary>Copies that fit into the bags.</summary>
    public unsafe int RoomFor(uint itemId)
    {
        var inventory = InventoryManager.Instance();
        return inventory == null ? 0 : Room(inventory, itemId);
    }

    public string ItemName(uint itemId)
        => _data.GetExcelSheet<Item>().GetRowOrDefault(itemId) is { } item && GameTextReader.SheetText(item.Name) is { Length: > 0 } name
            ? name
            : itemId.ToString();

    // ---------------- deliveries ----------------

    public unsafe QuestCraftworksWindow? ReadCraftworks()
    {
        var addon = ReadyCraftworks();
        if (addon == null)
            return null;
        var item = Number((nint)addon, CraftworksItem) ?? 0;
        var filled = new List<bool>();
        for (uint slot = 0; slot < CraftworksSlots; slot++)
        {
            var node = addon->GetComponentNodeById(CraftworksFirstSlotNode + slot);
            if (node == null || node->Component == null || node->Component->UldManager.NodeListCount < 2
                || node->Component->UldManager.NodeList[1] == null)
                return new QuestCraftworksWindow(item, [], 0, false);
            filled.Add(node->Component->UldManager.NodeList[1]->IsVisible());
        }

        var deliver = addon->GetComponentButtonById(CraftworksDeliverNode);
        return new QuestCraftworksWindow(item, filled, CountForDelivery(item), deliver != null && deliver->IsEnabled);
    }

    private unsafe AtkUnitBase* ReadyCraftworks()
    {
        var addon = Ready(CraftworksAddon);
        return addon != null ? addon : Ready(StudiumCraftworksAddon);
    }

    private static unsafe int CountForDelivery(uint itemId)
    {
        var inventory = InventoryManager.Instance();
        if (inventory == null || itemId == 0)
            return 0;
        var plain = QuestCraftworksPlan.BaseItem(itemId);
        var asShown = inventory->GetInventoryItemCount(itemId, false, false, true);
        return plain == itemId ? asShown : Math.Max(asShown, inventory->GetInventoryItemCount(plain, false, false, true));
    }

    /// <summary>Opens the item choice of a slot.</summary>
    public bool OpenCraftworksSlot(int slot) => slot is >= 0 and < CraftworksSlots && (Callback(CraftworksAddon, true, CraftworksFill, slot) || Callback(StudiumCraftworksAddon, true, CraftworksFill, slot));

    /// <summary>The item choice is open and belongs to the delivery window.</summary>
    public unsafe bool IsCraftworksChoiceOpen
    {
        get
        {
            var window = ReadyCraftworks();
            var menu = Ready(IconMenuAddon);
            return window != null && menu != null && menu->BlockedParentId == window->Id;
        }
    }

    /// <summary>Takes the first row of the item choice (it only lists what the slot takes).</summary>
    /// <param name="byCallback">The window's own callback instead of a click on the row.</param>
    public unsafe bool PickCraftworksItem(bool byCallback)
    {
        if (!IsCraftworksChoiceOpen)
            return false;
        var menu = Ready(IconMenuAddon);
        if (!byCallback)
            return ClickFirstRow(menu);
        var values = stackalloc AtkValue[5];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        values[1] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        values[2] = new AtkValue { Type = AtkValueType.UInt, UInt = Number((nint)menu, IconMenuFirstValue) ?? 0 };
        values[3] = new AtkValue { Type = AtkValueType.UInt, UInt = 0 };
        values[4] = default;
        menu->FireCallback(5, values, true);
        return true;
    }

    private static unsafe bool ClickFirstRow(AtkUnitBase* menu)
    {
        for (var i = 0; i < menu->UldManager.NodeListCount; i++)
        {
            var node = menu->UldManager.NodeList[i];
            if (node == null || (int)node->Type < 1000)
                continue;
            AtkEvent* click = null;
            for (var evt = node->AtkEventManager.Event; evt != null && click == null; evt = evt->NextEvent)
            {
                if (evt->State.EventType == AtkEventType.ListItemClick)
                    click = evt;
            }

            var component = node->GetAsAtkComponentNode();
            if (click == null || component == null || component->Component == null)
                continue;
            var list = (AtkComponentList*)component->Component;
            if (list->ListLength <= 0 || list->ItemRendererList == null)
                return false;
            var data = default(AtkEventData);
            data.ListItemData.ListItemRenderer = list->ItemRendererList[0].AtkComponentListItemRenderer;
            data.ListItemData.SelectedIndex = 0;
            menu->ReceiveEvent(AtkEventType.ListItemClick, (int)click->Param, click, &data);
            return true;
        }

        return false;
    }

    public unsafe bool PressDeliver()
    {
        var addon = ReadyCraftworks();
        return addon != null && PressButton(addon, addon->GetComponentButtonById(CraftworksDeliverNode));
    }

    // ---------------- text ----------------

    /// <summary>Confirms the text input window with a text (callback 0, text, "").</summary>
    public unsafe bool EnterText(string text)
    {
        var addon = Ready(InputAddon);
        if (addon == null || text.Length == 0)
            return false;
        var values = stackalloc AtkValue[3];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        values[1] = default;
        values[2] = default;
        try
        {
            values[1].SetManagedString(text);
            values[2].SetManagedString(string.Empty);
            addon->FireCallback(3, values, true);
        }
        finally
        {
            values[1].ReleaseManagedMemory();
            values[2].ReleaseManagedMemory();
        }

        return true;
    }

    private static unsafe uint? Number(nint address, int index)
    {
        var addon = (AtkUnitBase*)address;
        if (index < 0 || index >= addon->AtkValuesCount || addon->AtkValues == null)
            return null;
        var value = addon->AtkValues[index];
        return value.Type switch
        {
            AtkValueType.UInt => value.UInt,
            AtkValueType.Int when value.Int >= 0 => (uint)value.Int,
            _ => null,
        };
    }
}
