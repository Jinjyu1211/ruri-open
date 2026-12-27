using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Progression;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// The delivery window of the 中庸工艺馆 (HugeCraftworksSupply, agent 342). Read offline from the CN client of
/// 2026-11-24: callback 0 delivers, -1 closes, (2, slot) opens the item choice of an empty slot and empties a
/// filled one. A stack for two or more slots asks for the number (InputNumeric; values 2, 3 = step and most) and
/// then fills the slots after it too. The result window (HugeCraftworksSupplyResult, agent 343) closes with -1.
/// Agent data at +0x30: facet, rank, delivered, open slots (bytes 0-3), item +0x20, per slot +0x24, scrip
/// +0x28, scrips for the filled slots +0x2C, slots of 12 bytes from +0x40 (container 9999 = empty). The window's
/// values 2, 4, 8, 9 (facet, rank, delivered, item) have to agree. Framework thread only, fails closed.
/// Pending Manual Validation.
/// </summary>
public sealed class CrystariumDriver
{
    public const string SupplyAddon = "HugeCraftworksSupply";
    public const string ResultAddon = "HugeCraftworksSupplyResult";
    public const string NumberAddon = "InputNumeric";

    private const string ChoiceAddon = "ContextIconMenu";
    private const uint SupplyAgent = 342;
    private const int AgentData = 0x30;
    private const int ItemOffset = 0x20;
    private const int QuantityOffset = 0x24;
    private const int CurrencyOffset = 0x28;
    private const int RewardOffset = 0x2C;
    private const int SlotsOffset = 0x40;
    private const int SlotSize = 0x0C;
    private const uint NoContainer = 9999;
    private const uint HighQualityOffset = 1_000_000;
    private const int MaxFacet = 4;

    private static readonly (int Index, int Byte)[] CheckedBytes = [(2, 0), (4, 1), (8, 2)];
    private const int ItemValue = 9;

    // Icon menu of the item choice: icon of a row, distance to the next row.
    private const int ChoiceFirstIcon = 12;

    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;

    public CrystariumDriver(IFramework framework, IGameGui gameGui, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>Story quests (short ids) the server has opened; null when not readable.</summary>
    public static unsafe IReadOnlySet<ushort>? OpenStories()
    {
        var player = PlayerState.Instance();
        if (player == null || !player->IsLoaded)
            return null;
        var result = new HashSet<ushort>();
        foreach (var quest in player->CompletedCrystariumDeliveryQuests.AsSpan())
            result.Add(quest);
        return result;
    }

    public Task<IReadOnlySet<ushort>?> ReadOpenStoriesAsync(CancellationToken cancellationToken)
        => _framework.Run(OpenStories, cancellationToken);

    /// <summary>The open delivery window; null when closed or not as expected.</summary>
    public Task<CrystariumWindow?> ReadAsync(CancellationToken cancellationToken) => _framework.Run(Read, cancellationToken);

    private unsafe CrystariumWindow? Read()
    {
        var addon = Ready(SupplyAddon);
        var agents = AgentModule.Instance();
        if (addon == null || agents == null)
            return null;
        var agent = agents->GetAgentByInternalId((AgentId)SupplyAgent);
        if (agent == null || !agent->IsAgentActive())
            return null;
        var data = *(byte**)((byte*)agent + AgentData);
        if (data == null)
            return null;
        var item = *(uint*)(data + ItemOffset) % HighQualityOffset;
        var open = data[3];
        if (data[0] > MaxFacet || data[1] is 0 or > CrystariumDeliveries.LastRank || open > CrystariumDeliveries.SlotsPerRank || item == 0)
            return Mismatch($"data {data[0]}/{data[1]}/{data[2]}/{open} item {item}");
        foreach (var (index, at) in CheckedBytes)
        {
            if (Value(addon, index) is { } shown && shown != data[at])
                return Mismatch($"value {index} is {shown}, not {data[at]}");
        }

        if (Value(addon, ItemValue) is { } shownItem && shownItem % HighQualityOffset != item)
            return Mismatch($"item {shownItem}, not {item}");
        var filled = new List<bool>();
        for (var slot = 0; slot < open; slot++)
            filled.Add(*(uint*)(data + SlotsOffset + (slot * SlotSize)) != NoContainer);
        var currency = *(uint*)(data + CurrencyOffset);
        var currencies = CurrencyManager.Instance();
        if (currencies == null)
            return null;
        return new CrystariumWindow(
            data[0], data[1], data[2], item, *(int*)(data + QuantityOffset), filled,
            currency, (int)currencies->GetItemCount(currency), (int)currencies->GetItemMaxCount(currency), *(int*)(data + RewardOffset));
    }

    private CrystariumWindow? Mismatch(string why)
    {
        _log.Warning($"[Crystarium] Delivery window not as expected: {why}");
        return null;
    }

    /// <summary>Opens the item choice of an empty slot (a filled one would be emptied).</summary>
    public Task<bool> OpenSlotAsync(int slot, CancellationToken cancellationToken)
        => _framework.Run(() => Read() is { } window && slot >= 0 && slot < window.Open && !window.Filled[slot] && Callback(SupplyAddon, 2, slot), cancellationToken);

    /// <summary>Takes the first row of the item choice (it only lists what the slot takes).</summary>
    /// <param name="byCallback">The menu's own callback instead of a click on the row.</param>
    public Task<bool> PickAsync(bool byCallback, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var supply = Ready(SupplyAddon);
                var menu = Ready(ChoiceAddon);
                if (supply == null || menu == null)
                    return false;
                if (!byCallback)
                    return ClickFirstRow(menu);
                var values = stackalloc AtkValue[5];
                values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                values[1] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                values[2] = new AtkValue { Type = AtkValueType.UInt, UInt = (uint)(Value(menu, ChoiceFirstIcon) ?? 0) };
                values[3] = new AtkValue { Type = AtkValueType.UInt, UInt = 0 };
                values[4] = default;
                menu->FireCallback(5, values, true);
                return true;
            }
        }, cancellationToken);

    /// <summary>Confirms the most the number window allows when it fits the slots; 0 = not open or not as expected.</summary>
    public Task<int> ConfirmNumberAsync(int perSlot, int openSlots, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = Ready(NumberAddon);
                if (addon == null || Ready(SupplyAddon) == null)
                    return 0;
                var most = Value(addon, 3) ?? 0;
                if (Value(addon, 2) != (uint)perSlot || most < perSlot || most > perSlot * openSlots || most % perSlot != 0)
                {
                    _log.Warning($"[Crystarium] Number window not as expected: step {Value(addon, 2)}, most {most}.");
                    return 0;
                }

                return Callback(NumberAddon, (int)most) ? (int)most : 0;
            }
        }, cancellationToken);

    public Task<bool> DeliverAsync(CancellationToken cancellationToken)
        => _framework.Run(() => Read() is { Open: > 0 } window && !System.Linq.Enumerable.Contains(window.Filled, false) && Callback(SupplyAddon, 0), cancellationToken);

    /// <summary>Closes the choice, the number window and the delivery window; nothing is handed in.</summary>
    public Task CloseAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var number = Ready(NumberAddon);
                if (number != null)
                    number->Close(true);
                var choice = Ready(ChoiceAddon);
                if (choice != null && Ready(SupplyAddon) != null)
                    choice->Close(true);
                Callback(SupplyAddon, -1);
            }
        }, cancellationToken);

    /// <summary>Closes the rank reward window (the rewards come either way); false when it is not open.</summary>
    public Task<bool> CloseResultAsync(CancellationToken cancellationToken)
        => _framework.Run(() => Callback(ResultAddon, -1), cancellationToken);

    // ---------------- helpers ----------------

    private unsafe AtkUnitBase* Ready(string name)
    {
        var addon = (AtkUnitBase*)_gameGui.GetAddonByName(name, 1).Address;
        return addon != null && addon->IsVisible && addon->IsReady ? addon : null;
    }

    private unsafe bool Callback(string name, params ReadOnlySpan<int> values)
    {
        var addon = Ready(name);
        if (addon == null)
            return false;
        var atk = stackalloc AtkValue[values.Length];
        for (var i = 0; i < values.Length; i++)
            atk[i] = new AtkValue { Type = AtkValueType.Int, Int = values[i] };
        addon->FireCallback((uint)values.Length, atk, true);
        return true;
    }

    private static unsafe uint? Value(AtkUnitBase* addon, int index)
    {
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
}
