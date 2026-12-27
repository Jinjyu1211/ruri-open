using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Dailies;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Window drivers for hand-ins: the shared 上交 window (<c>Request</c>) used by custom deliveries,
/// leves and supply missions, and the custom delivery windows. Facts (agent events, callback
/// values) were checked in the client; no code copied. Everything runs on the
/// framework thread and fails closed.
/// </summary>
public sealed class NpcTradeDriver
{
    public const string RequestAddon = "Request";
    public const string SatisfactionSupplyAddon = "SatisfactionSupply";
    public const string SatisfactionResultAddon = "SatisfactionSupplyResult";

    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;

    public NpcTradeDriver(IFramework framework, IGameGui gameGui, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    // ---------------- custom deliveries ----------------

    /// <summary>Weekly allowances left, deliveries used per client (12) and client ranks (12; 0 = locked).</summary>
    public Task<(int Remaining, int[] Used, int[] Ranks)> ReadCustomDeliveryStateAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var manager = SatisfactionSupplyManager.Instance();
                if (manager == null)
                    return (0, new int[12], new int[12]);
                var used = new int[12];
                var ranks = new int[12];
                for (var i = 0; i < 12; i++)
                {
                    used[i] = manager->UsedAllowances[i];
                    ranks[i] = manager->SatisfactionRanks[i];
                }

                return ((int)manager->GetRemainingAllowances(), used, ranks);
            }
        }, cancellationToken);

    /// <summary>A client's rank and its satisfaction within that rank; (0, -1) when unreadable.</summary>
    public Task<(int Rank, int Satisfaction)> ReadSatisfactionAsync(int row, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var manager = SatisfactionSupplyManager.Instance();
                return manager == null || row is < 1 or > 12
                    ? (0, -1)
                    : ((int)manager->SatisfactionRanks[row - 1], (int)manager->Satisfaction[row - 1]);
            }
        }, cancellationToken);

    /// <summary>The three requests of the open delivery window (empty when it is not open).</summary>
    public Task<IReadOnlyList<CustomDeliveryRequest>> ReadCustomDeliveryRequestsAsync(Func<uint, string> itemName, CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<CustomDeliveryRequest>>(() =>
        {
            unsafe
            {
                var agent = AgentSatisfactionSupply.Instance();
                if (agent == null || !IsVisible(SatisfactionSupplyAddon))
                    return [];
                var result = new List<CustomDeliveryRequest>();
                for (var slot = 0; slot < 3; slot++)
                {
                    var item = agent->Items[slot];
                    if (item.Id == 0)
                        continue;
                    var high = item.Reward1Quantity.Length > 2 ? item.Reward1Quantity[2] : 0;
                    result.Add(new CustomDeliveryRequest(slot, item.Id, itemName(item.Id), item.Collectability1, item.Collectability2,
                        item.Collectability3, item.IsBonus, item.Reward1Id, high)
                    {
                        Satisfaction = item.SatisfactionQuantity.Length > 2 ? (int)item.SatisfactionQuantity[2] : 0,
                    });
                }

                return result;
            }
        }, cancellationToken);

    /// <summary>Starts the delivery of a slot (agent event 1, slot): the 上交 window follows.</summary>
    public Task<bool> StartCustomDeliveryAsync(int slot, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var agent = AgentSatisfactionSupply.Instance();
                if (agent == null || !IsVisible(SatisfactionSupplyAddon))
                    return false;
                return SendEvent(&agent->AgentInterface, 0, 1, slot);
            }
        }, cancellationToken);

    /// <summary>Closes the delivery result (callback 1).</summary>
    public Task<bool> CloseCustomDeliveryResultAsync(CancellationToken cancellationToken)
        => FireCallbackAsync(SatisfactionResultAddon, cancellationToken, 1);

    // ---------------- 上交 window ----------------

    public Task<bool> IsVisibleAsync(string addon, CancellationToken cancellationToken)
        => _framework.Run(() => IsVisible(addon), cancellationToken);

    /// <summary>Number of slots the 上交 window asks for (0 when closed).</summary>
    public Task<int> RequestSlotCountAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AddonRequest*)_gameGui.GetAddonByName(RequestAddon, 1).Address;
                return addon == null || !addon->AtkUnitBase.IsVisible ? 0 : addon->EntryCount;
            }
        }, cancellationToken);

    /// <summary>Opens the item choice for one 上交 slot (AgentNpcTrade event 2, slot, 0, 0).</summary>
    public Task<bool> OpenRequestSlotAsync(int slot, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var agent = AgentNpcTrade.Instance();
                return agent != null && IsVisible(RequestAddon) && SendEvent(&agent->AgentInterface, 0, 2, slot, 0, 0);
            }
        }, cancellationToken);

    /// <summary>
    /// Picks the first candidate the choice allows in the item choice menu by replaying its list
    /// click (a bare callback only changes the label, seen with the recipe note's equipment picker).
    /// The bag items behind the rows come from the agent; false (nothing picked) when no row is
    /// allowed, or when several are offered and they cannot be told apart.
    /// </summary>
    public Task<bool> PickCandidateAsync(HandInChoice choice, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName("ContextIconMenu", 1).Address;
                if (addon == null || !addon->IsVisible)
                    return false;
                for (var i = 0; i < addon->UldManager.NodeListCount; i++)
                {
                    var node = addon->UldManager.NodeList[i];
                    if (node == null || (int)node->Type < 1000)
                        continue;
                    AtkEvent* click = null;
                    for (var evt = node->AtkEventManager.Event; evt != null; evt = evt->NextEvent)
                    {
                        if (evt->State.EventType == AtkEventType.ListItemClick)
                        {
                            click = evt;
                            break;
                        }
                    }

                    var component = node->GetAsAtkComponentNode();
                    if (click == null || component == null || component->Component == null)
                        continue;
                    var list = (AtkComponentList*)component->Component;
                    if (list->ListLength <= 0 || list->ItemRendererList == null)
                        return false;
                    var candidates = ReadCandidates();
                    var index = choice.Pick(candidates, list->ListLength);
                    if (index < 0)
                    {
                        _log.Warning($"[NpcTrade] No candidate taken ({choice.Quality}, offered {list->ListLength}): "
                                     + (candidates is null ? "rows not readable" : string.Join(" | ", candidates)));
                        return false;
                    }

                    var data = default(AtkEventData);
                    data.ListItemData.ListItemRenderer = list->ItemRendererList[index].AtkComponentListItemRenderer;
                    data.ListItemData.SelectedIndex = index;
                    addon->ReceiveEvent(AtkEventType.ListItemClick, (int)click->Param, click, &data);
                    return true;
                }

                return false;
            }
        }, cancellationToken);

    /// <summary>The bag items behind the open item choice menu, in its order; null when not readable.</summary>
    private static unsafe List<HandInCandidate>? ReadCandidates()
    {
        var agent = AgentNpcTrade.Instance();
        if (agent == null)
            return null;
        var count = agent->SelectedTurnInSlotItemOptions;
        var options = agent->SelectedTurnInSlotItemOptionValues;
        if (count <= 0 || count > options.Length)
            return null;
        var result = new List<HandInCandidate>(count);
        for (var i = 0; i < count; i++)
        {
            var item = options[i].Value;
            if (item == null || item->ItemId == 0)
                return null;
            result.Add(new HandInCandidate(item->ItemId, item->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality), item->GetMateriaCount()));
        }

        return result;
    }

    /// <summary>Presses 交出 when it is enabled (every slot filled).</summary>
    public Task<bool> HandOverAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AddonRequest*)_gameGui.GetAddonByName(RequestAddon, 1).Address;
                if (addon == null || !addon->AtkUnitBase.IsVisible || addon->HandOverButton == null || !addon->HandOverButton->IsEnabled)
                    return false;
                return PressButton(&addon->AtkUnitBase, addon->HandOverButton);
            }
        }, cancellationToken);

    /// <summary>Fills every slot of the open 上交 window and hands over; false when it could not.</summary>
    public Task<bool> FillAndHandOverAsync(CancellationToken cancellationToken)
        => FillAndHandOverAsync(HandInChoice.Any, cancellationToken);

    /// <summary>As above, with only the items the choice allows (melded pieces never, unless it says so).</summary>
    public async Task<bool> FillAndHandOverAsync(HandInChoice choice, CancellationToken cancellationToken)
    {
        var slots = await RequestSlotCountAsync(cancellationToken).ConfigureAwait(false);
        if (slots <= 0)
            return false;
        for (var slot = 0; slot < slots; slot++)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (!await OpenRequestSlotAsync(slot, cancellationToken).ConfigureAwait(false))
                    break;
                await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                if (await PickCandidateAsync(choice, cancellationToken).ConfigureAwait(false))
                {
                    await Task.Delay(400, cancellationToken).ConfigureAwait(false);
                    break;
                }
            }
        }

        for (var i = 0; i < 10; i++)
        {
            if (await HandOverAsync(cancellationToken).ConfigureAwait(false))
                return true;
            await Task.Delay(300, cancellationToken).ConfigureAwait(false);
        }

        _log.Warning("[NpcTrade] The 上交 window did not accept the items (交出 stayed disabled).");
        return false;
    }

    /// <summary>Picks the last row (取消) of an open SelectString menu; false when none is open.</summary>
    public Task<bool> CancelSelectStringAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AddonSelectString*)_gameGui.GetAddonByName("SelectString", 1).Address;
                if (addon == null || !addon->AtkUnitBase.IsVisible)
                    return false;
                var count = addon->PopupMenu.PopupMenu.EntryCount;
                if (count <= 0)
                    return false;
                var value = new AtkValue { Type = AtkValueType.Int, Int = count - 1 };
                addon->AtkUnitBase.FireCallback(1, &value, true);
                return true;
            }
        }, cancellationToken);

    // ---------------- helpers ----------------

    public Task<bool> FireCallbackAsync(string addonName, CancellationToken cancellationToken, params int[] values)
        => _framework.Run(() =>
        {
            unsafe
            {
                var addon = (AtkUnitBase*)_gameGui.GetAddonByName(addonName, 1).Address;
                if (addon == null || !addon->IsVisible)
                    return false;
                var atk = stackalloc AtkValue[Math.Max(1, values.Length)];
                for (var i = 0; i < values.Length; i++)
                    atk[i] = new AtkValue { Type = AtkValueType.Int, Int = values[i] };
                addon->FireCallback((uint)values.Length, atk, true);
                return true;
            }
        }, cancellationToken);

    private unsafe bool IsVisible(string name)
    {
        var addon = (AtkUnitBase*)_gameGui.GetAddonByName(name, 1).Address;
        return addon != null && addon->IsVisible && addon->IsReady;
    }

    private static unsafe bool SendEvent(AgentInterface* agent, ulong kind, params int[] values)
    {
        if (agent == null)
            return false;
        var atk = stackalloc AtkValue[values.Length];
        for (var i = 0; i < values.Length; i++)
            atk[i] = new AtkValue { Type = AtkValueType.Int, Int = values[i] };
        var result = new AtkValue();
        agent->ReceiveEvent(&result, atk, (uint)values.Length, kind);
        return true;
    }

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
