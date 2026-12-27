using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.MJI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Island;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Ruri.Adapters.Dalamud.Island;

public sealed record IslandPresence(uint Territory, bool InSanctuary, bool OwnIsland, int Rank);

/// <summary>One item of the open exporter window.</summary>
public sealed record IslandShopItem(int PouchId, int Tab, int Row, int ItemIndex, int Count, int UnitValue, bool Islander);

public sealed record IslandShop(int SelectedTab, int SeafarerCount, int SeafarerCap, int IslanderCount, int IslanderCap, IReadOnlyList<IslandShopItem> Items);

/// <param name="Mode">MJIHudMode row.</param>
public sealed record IslandMode(uint Mode, uint ItemId);

/// <summary>
/// Island windows and calls. Only FFXIVClientStructs members of the Hooks folder are used; every one of
/// their signatures has exactly one match in the CN 2026.11 executable, and the window protocols below were
/// read from the same executable: MJIDisposeShop (11, tab) shows a tab,
/// (12, row) asks for the number, MJIDisposeShopShipping (11, number) exports; MJIHud (11) lists the modes,
/// (12) the items of the mode, the list answers (0, row). Every call checks the state it needs on the same
/// frame and changes nothing when anything is not as expected; callers read back what happened.
/// Framework thread only. Pending Manual Validation.
/// </summary>
public sealed class IslandDriver
{
    public const string AgendaAddon = "MJICraftSchedule";
    public const string GranaryAddon = "MJIGatheringHouse";
    public const string FarmAddon = "MJIFarmManagement";
    public const string PastureAddon = "MJIAnimalManagement";
    public const string ShopAddon = "MJIDisposeShop";
    public const string ShippingAddon = "MJIDisposeShopShipping";
    public const string PouchAddon = "MJIPouch";
    public const string HudAddon = "MJIHud";
    public const string ListAddon = "ContextIconMenu";
    public const string TutorialAddon = "Description";

    public static readonly IReadOnlyList<string> Panels =
        [ShippingAddon, ShopAddon, AgendaAddon, GranaryAddon, FarmAddon, PastureAddon, PouchAddon, "MJICraftSales", "MJICraftDemandResearch"];

    public const uint ModeFree = 0;
    public const uint ModeHarvest = 1;
    public const uint ModeSow = 2;

    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IObjectTable _objects;
    private readonly ICondition _condition;
    private readonly IPluginLog _log;

    public IslandDriver(IFramework framework, IGameGui gameGui, IObjectTable objects, ICondition condition, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _objects = objects ?? throw new ArgumentNullException(nameof(objects));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    // ---------------- presence, data that loads on demand ----------------

    public Task<IslandPresence> PresenceAsync(CancellationToken cancellationToken) => _framework.Run(Presence, cancellationToken);

    private unsafe IslandPresence Presence()
    {
        var main = GameMain.Instance();
        var territory = main == null ? 0 : main->CurrentTerritoryTypeId;
        var manager = MJIManager.Instance();
        return manager == null
            ? new IslandPresence(territory, false, false, 0)
            : new IslandPresence(territory, manager->IsPlayerInSanctuary, manager->IslandState.CanEditIsland, manager->IslandState.CurrentRank);
    }

    // On the own island, loaded, not changing zones.
    private unsafe MJIManager* Manager()
    {
        var manager = MJIManager.Instance();
        if (manager == null || Presence() is not { Territory: IslandObserver.Territory, InSanctuary: true, OwnIsland: true, Rank: > 0 }
            || _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51])
        {
            return null;
        }

        return manager;
    }

    /// <summary>青船币 / 绿岛币 on hand; null when the client has no count.</summary>
    public Task<int?> CowriesAsync(uint itemId, CancellationToken cancellationToken)
        => _framework.Run<int?>(() =>
        {
            unsafe
            {
                var currencies = CurrencyManager.Instance();
                return currencies == null || !currencies->HasItem(itemId) ? null : (int)currencies->GetItemCount(itemId);
            }
        }, cancellationToken);

    private static unsafe bool CanSpend(int cost, int reserve)
    {
        var currencies = CurrencyManager.Instance();
        return cost == 0 || (currencies != null && currencies->HasItem(IslandCosts.SeafarerCowry)
            && (long)currencies->GetItemCount(IslandCosts.SeafarerCowry) - Math.Max(0, reserve) >= cost);
    }

    /// <summary>Asks the server for the supply board when the client's copy is out of date (what the workshop window does). True when the board is current.</summary>
    public async Task<bool> RefreshDemandAsync(CancellationToken cancellationToken)
    {
        var state = await _framework.Run(() =>
        {
            unsafe
            {
                var manager = Manager();
                if (manager == null)
                    return (Current: false, Asked: false);
                if (!manager->DemandDirty)
                    return (Current: true, Asked: false);
                manager->RequestDemandFull();
                return (Current: false, Asked: true);
            }
        }, cancellationToken).ConfigureAwait(false);
        if (!state.Asked)
            return state.Current;
        return await PollAsync(() =>
        {
            unsafe
            {
                var manager = Manager();
                return manager != null && !manager->DemandDirty;
            }
        }, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens the pouch window for a moment so its counts are loaded. True when the counts are there.</summary>
    public async Task<bool> LoadPouchAsync(CancellationToken cancellationToken)
    {
        bool Loaded()
        {
            unsafe
            {
                var agent = AgentMJIPouch.Instance();
                return agent != null && agent->InventoryData != null && agent->InventoryData->Inventory.First != null
                    && agent->InventoryData->Inventory.LongCount > 0;
            }
        }

        var opened = await _framework.Run(() =>
        {
            unsafe
            {
                var agent = AgentMJIPouch.Instance();
                if (Manager() == null || agent == null || agent->AgentInterface.IsAgentActive())
                    return false;
                agent->AgentInterface.Show();
                return true;
            }
        }, cancellationToken).ConfigureAwait(false);
        var loaded = await PollAsync(Loaded, TimeSpan.FromSeconds(4), cancellationToken).ConfigureAwait(false);
        if (opened)
        {
            await PollAsync(() => IsReady(PouchAddon), TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            await _framework.Run(() =>
            {
                unsafe
                {
                    var agent = AgentMJIPouch.Instance();
                    if (agent != null && agent->AgentInterface.IsAgentActive())
                        agent->AgentInterface.Hide();
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        return loaded;
    }

    // ---------------- workshop agenda ----------------

    /// <summary>Shows a cycle (0-13) in the open workshop window and reads its agenda; null when that did not work.</summary>
    /// <param name="known">Products of the catalog; an unknown one refuses the whole agenda.</param>
    public async Task<IslandAgenda?> ReadAgendaAsync(int cycle, IReadOnlySet<int> known, CancellationToken cancellationToken)
    {
        if (cycle is < 0 or > 13 || !await WaitAgendaAsync(cancellationToken).ConfigureAwait(false))
            return null;
        var asked = await _framework.Run(() =>
        {
            unsafe
            {
                var agent = Agenda();
                if (agent == null)
                    return false;
                agent->SetDisplayedCycle(cycle);
                return true;
            }
        }, cancellationToken).ConfigureAwait(false);
        if (!asked || !await WaitAgendaAsync(cancellationToken).ConfigureAwait(false))
            return null;
        return await _framework.Run(() =>
        {
            unsafe
            {
                var agent = Agenda();
                if (agent == null || agent->Data->CycleDisplayed != cycle || agent->Data->CycleInProgress > 6)
                    return null;
                var entries = new List<IslandAgendaEntry>();
                for (var w = 0; w < agent->Data->WorkshopSchedules.Length; w++)
                {
                    ref var workshop = ref agent->Data->WorkshopSchedules[w];
                    if (workshop.NumScheduleEntries > workshop.EntryData.Length)
                        return null;
                    for (var k = 0; k < workshop.NumScheduleEntries; k++)
                    {
                        ref var entry = ref workshop.EntryData[k];
                        if (!known.Contains((int)entry.CraftObjectId) || entry.StartingSlot >= IslandSchedule.HoursPerDay
                            || entry.Duration is 0 or > IslandSchedule.HoursPerDay)
                        {
                            _log.Warning($"[Island] Agenda entry not as expected: cycle {cycle} workshop {w} craft {entry.CraftObjectId} slot {entry.StartingSlot} hours {entry.Duration}.");
                            return null;
                        }

                        entries.Add(new IslandAgendaEntry(w, entry.StartingSlot, (int)entry.CraftObjectId, entry.Duration,
                            entry.Started || (entry.Flags & (AgentMJICraftSchedule.EntryFlags.InPresent | AgentMJICraftSchedule.EntryFlags.InPast)) != 0));
                    }
                }

                return new IslandAgenda(cycle, agent->Data->CycleInProgress, entries);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Puts one craft into the cycle the open window shows. Only an empty stretch of a cycle that has not begun is used.</summary>
    public Task<bool> ScheduleAsync(IslandCraft craft, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var manager = Manager();
                var agent = Agenda();
                if (manager == null || agent == null || !DataReady(agent))
                    return false;
                var data = agent->Data;
                if (craft.Day is < 1 or > 6 || data->CycleDisplayed != craft.Day || craft.Day <= data->CycleInProgress || craft.Day <= manager->CurrentCycleDay
                    || craft.Workshop is < 0 or > 3 || craft.Hours <= 0 || craft.StartSlot < 0 || craft.StartSlot + craft.Hours > IslandSchedule.HoursPerDay)
                {
                    return false;
                }

                if (IslandStateChecks.RestDays(manager->CraftworksRestDays) is not { } rest || rest.Contains(craft.Day))
                    return false;

                ref var workshop = ref data->WorkshopSchedules[craft.Workshop];
                if (workshop.NumScheduleEntries >= workshop.EntryData.Length)
                    return false;
                for (var hour = craft.StartSlot; hour < craft.StartSlot + craft.Hours; hour++)
                {
                    if ((workshop.UsedTimeSlots & (1u << hour)) != 0)
                        return false;
                }

                // The game's own list says what is unlocked and how long it takes.
                var listed = false;
                var crafts = data->Crafts;
                for (var i = 0; i < crafts.LongCount && !listed; i++)
                    listed = crafts.First[i].CraftObjectId == craft.ProductId && crafts.First[i].CraftingTime == craft.Hours && crafts.First[i].LevelReq <= data->IslandLevel;
                if (!listed)
                    return false;
                manager->ScheduleCraft((ushort)craft.ProductId, IslandSchedule.StartHour(craft.StartSlot), (byte)craft.Day, (byte)craft.Workshop);
                return true;
            }
        }, cancellationToken);

    private Task<bool> WaitAgendaAsync(CancellationToken cancellationToken)
        => PollAsync(() =>
        {
            unsafe
            {
                var agent = Agenda();
                return agent != null && DataReady(agent);
            }
        }, TimeSpan.FromSeconds(6), cancellationToken);

    private unsafe AgentMJICraftSchedule* Agenda()
    {
        var agent = AgentMJICraftSchedule.Instance();
        return Manager() != null && agent != null && agent->Data != null && agent->Data->UpdateState == 2 && IsReady(AgendaAddon)
            && (agent->Data->Flags2 & AgentMJICraftSchedule.DataFlags2.ReviewMaterialsOnly) == 0
            ? agent
            : null;
    }

    private static unsafe bool DataReady(AgentMJICraftSchedule* agent)
        => (agent->Data->Flags2 & AgentMJICraftSchedule.DataFlags2.ScheduleDataAvailable) != 0
            && (agent->Data->Flags2 & AgentMJICraftSchedule.DataFlags2.DisableInteraction) == 0;

    // ---------------- granaries ----------------

    public Task<bool> CollectGranaryAsync(int granary, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var state = Granaries();
                if (state == null || granary is < 0 or > 1 || !HasResources(state, granary))
                    return false;
                state->CollectResources((byte)granary);
                return true;
            }
        }, cancellationToken);

    /// <summary>Sends a granary out. The price (50 青船币 for every added day) has to be there beside the reserve.</summary>
    public Task<bool> SendExpeditionAsync(IslandExpeditionStep step, int reserve, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var state = Granaries();
                var manager = Manager();
                var agent = AgentMJIGatheringHouse.Instance();
                if (state == null || manager == null || agent == null || step.Granary is < 0 or > 1 || step.Area.Id is < 0 or > 5
                    || step.Days is < 1 or > IslandCosts.ExpeditionDays || HasResources(state, step.Granary))
                {
                    return false;
                }

                if (IslandObserver.Building(manager, granary: true, step.Granary).Level <= 0)
                    return false;
                var run = state->Granary[step.Granary];
                var cost = (step.Days - run.RemainingDays) * IslandCosts.ExpeditionPerDay;
                if (cost < 0 || cost > step.Cost || (cost == 0 && run.ActiveExpeditionId == step.Area.Id) || !CanSpend(cost, reserve))
                {
                    return false;
                }

                var unlocked = false;
                var expeditions = agent->Data->Expeditions;
                for (var i = 0; i < expeditions.LongCount && !unlocked; i++)
                {
                    if (expeditions.First[i].ExpeditionId == step.Area.Id)
                        unlocked = agent->IsExpeditionUnlocked(&expeditions.First[i]);
                }

                if (!unlocked)
                    return false;
                // The client function takes a fourth number (1 = part of an order for both granaries) that the
                // generated wrapper leaves out; without it the game would send whatever lies on the stack.
                ((delegate* unmanaged<MJIGranariesState*, byte, byte, byte, byte, void>)MJIGranariesState.MemberFunctionPointers.SelectExpeditionCommit)(
                    state, (byte)step.Granary, (byte)step.Area.Id, (byte)step.Days, 0);
                return true;
            }
        }, cancellationToken);

    /// <summary>The granary window is open and has its data.</summary>
    public Task<bool> WaitGranariesAsync(CancellationToken cancellationToken)
        => PollAsync(() =>
        {
            unsafe
            {
                return Granaries() != null;
            }
        }, TimeSpan.FromSeconds(6), cancellationToken);

    private unsafe MJIGranariesState* Granaries()
    {
        var agent = AgentMJIGatheringHouse.Instance();
        var manager = Manager();
        return manager != null && agent != null && agent->Data != null && agent->Data->Initialized && agent->GranariesState != null
            && agent->GranariesState == manager->GranariesState && IsReady(GranaryAddon)
            ? manager->GranariesState
            : null;
    }

    private static unsafe bool HasResources(MJIGranariesState* state, int granary)
    {
        var run = (byte*)state + (granary * sizeof(MJIGranaryState));
        if (*(short*)(run + 4) != 0)
            return true;
        for (var k = 0; k < 20; k++)
        {
            if (((ushort*)(run + 0x1A))[k] != 0)
                return true;
        }

        return false;
    }

    // ---------------- pasture and cropland ----------------

    public Task<bool> CollectPastureAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var manager = Manager();
                var agent = AgentMJIAnimalManagement.Instance();
                if (manager == null || manager->PastureHandler == null || agent == null || !agent->DataInitialized || !IsReady(PastureAddon))
                    return false;
                manager->PastureHandler->CollectLeavingsAll();
                return true;
            }
        }, cancellationToken);

    /// <summary>Collects the mammets' harvest; the game refuses when something would go over the cap.</summary>
    public Task<bool> CollectFarmAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var farm = Farm();
                if (farm == null || !IsReady(FarmAddon))
                    return false;
                farm->UpdateExpectedTotalYield();
                return farm->ExpectedTotalYield > 0 && farm->CollectAll(false);
            }
        }, cancellationToken);

    /// <summary>Hands an empty plot to the mammets with a seed (5 青船币 a day).</summary>
    public Task<bool> EntrustAsync(int slot, uint seedItemId, int reserve, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var farm = Farm();
                var manager = Manager();
                var currencies = CurrencyManager.Instance();
                if (farm == null || currencies == null || !IsReady(FarmAddon) || slot < 0 || slot >= manager->GetFarmSlotCount()
                    || farm->SeedType[slot] != 0 || (farm->FarmSlotFlags[slot] & FarmSlotFlags.UnderCare) != 0
                    || currencies->GetItemCount(seedItemId) == 0 || !CanSpend(IslandCosts.CarePerDay, reserve))
                {
                    return false;
                }

                var listed = false;
                var seeds = farm->SeedItemIds;
                for (var i = 1; i < seeds.LongCount && !listed; i++)
                    listed = seeds.First[i] == seedItemId;
                if (!listed)
                    return false;
                farm->Entrust((uint)slot, seedItemId);
                return true;
            }
        }, cancellationToken);

    private unsafe MJIFarmState* Farm()
    {
        var manager = Manager();
        return manager != null && manager->FarmState != null && manager->FarmState->LayoutInitialized && !manager->FarmState->SlotUpdatePending
            ? manager->FarmState
            : null;
    }

    /// <summary>Where the plot of a slot is and whether it can be targeted now; null when it is not in sight.</summary>
    public Task<(Vector3 Position, bool Targetable, float Distance)?> PlotAsync(int slot, CancellationToken cancellationToken)
        => _framework.Run<(Vector3, bool, float)?>(() =>
        {
            if (Plot(slot) is not { } plot || _objects.LocalPlayer is not { } player)
                return null;
            return (plot.Position, plot.IsTargetable, Vector3.Distance(plot.Position, player.Position));
        }, cancellationToken);

    /// <summary>Uses the plot (what it does depends on the HUD mode, which has to be <paramref name="mode"/>).</summary>
    public Task<bool> UsePlotAsync(int slot, uint mode, uint itemId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var manager = Manager();
                var farm = Farm();
                if (manager == null || farm == null || manager->CurrentMode != mode || (itemId != 0 && manager->CurrentModeItem != itemId)
                    || (farm->FarmSlotFlags[slot] & FarmSlotFlags.UnderCare) != 0 || (mode == ModeHarvest) != (farm->SeedType[slot] != 0)
                    || Plot(slot) is not { IsTargetable: true } plot || _objects.LocalPlayer is not { } player
                    || Vector3.Distance(plot.Position, player.Position) > 5f || _condition[ConditionFlag.Occupied] || _condition[ConditionFlag.Mounted])
                {
                    return false;
                }

                MountGuard.Interact(plot);
                return true;
            }
        }, cancellationToken);

    private unsafe global::Dalamud.Game.ClientState.Objects.Types.IGameObject? Plot(int slot)
    {
        var farm = Farm();
        if (farm == null || slot is < 0 or > 19 || farm->LayoutId[slot] == 0)
            return null;
        var layout = farm->LayoutId[slot];
        return _objects.FirstOrDefault(o => ((GameObjectStruct*)o.Address)->LayoutId == layout);
    }

    // ---------------- HUD mode ----------------

    public Task<IslandMode?> ModeAsync(CancellationToken cancellationToken)
        => _framework.Run<IslandMode?>(() =>
        {
            unsafe
            {
                var manager = Manager();
                return manager == null ? null : new IslandMode(manager->CurrentMode, manager->CurrentModeItem);
            }
        }, cancellationToken);

    /// <summary>Presses the mode button (or the item button) of the island HUD; its list opens.</summary>
    public Task<bool> OpenModeListAsync(bool items, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                return Manager() != null && Ready(ListAddon) == null && Callback(HudAddon, items ? 12 : 11);
            }
        }, cancellationToken);

    /// <summary>Picks the row of the open list that holds this text or number; false when no row or more than one does.</summary>
    /// <param name="rows">Rows the list can have.</param>
    public Task<bool> PickFromListAsync(string? text, uint itemId, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var list = Ready(ListAddon);
                if (list == null || Ready(HudAddon) == null || list->AtkValues == null)
                    return false;
                // Rows are eight values wide and begin at value 11 (icon, item, name, …).
                const int first = 11;
                const int width = 8;
                var found = -1;
                for (var row = 0; first + ((row + 1) * width) <= list->AtkValuesCount; row++)
                {
                    var hit = false;
                    for (var k = 0; k < width; k++)
                    {
                        ref var value = ref list->AtkValues[first + (row * width) + k];
                        hit |= text is { Length: > 0 }
                            ? value.Type is AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString && value.String.ToString() is var shown && (shown == text || shown == text + "模式")
                            : value.Type is AtkValueType.UInt or AtkValueType.Int && value.UInt == itemId;
                    }

                    if (!hit)
                        continue;
                    if (found >= 0)
                        return false;
                    found = row;
                }

                if (found < 0)
                    return false;
                var values = stackalloc AtkValue[5];
                values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                values[1] = new AtkValue { Type = AtkValueType.Int, Int = found };
                values[2] = new AtkValue { Type = AtkValueType.UInt, UInt = 0 };
                values[3] = new AtkValue { Type = AtkValueType.UInt, UInt = 0 };
                values[4] = default;
                list->FireCallback(5, values, true);
                return true;
            }
        }, cancellationToken);

    // ---------------- exporter ----------------

    public Task<IslandShop?> ShopAsync(CancellationToken cancellationToken) => _framework.Run(Shop, cancellationToken);

    private unsafe IslandShop? Shop()
    {
        var agent = AgentMJIDisposeShop.Instance();
        if (Manager() == null || agent == null || agent->Data == null || !agent->Data->DataInitialized || !IsReady(ShopAddon))
            return null;
        var data = agent->Data;
        // Island coins first in the client: index 0 = 青船币, 1 = 绿岛币 (ItemData.UseIslanderCowries).
        if (data->CurrencyItemIds[0] != IslandCosts.SeafarerCowry || data->CurrencyItemIds[1] != IslandCosts.IslanderCowry)
            return null;
        var items = new List<IslandShopItem>();
        for (var tab = 0; tab < data->PerCategoryItems.Length; tab++)
        {
            ref var list = ref data->PerCategoryItems[tab];
            for (var row = 0; row < list.LongCount; row++)
            {
                var item = list.First[row].Value;
                if (item == null || item->UICategory != tab)
                    return null;
                items.Add(new IslandShopItem(item->PouchItemRowId, tab, row, item->ItemIndex, (int)item->CountInInventory, item->CowriesPerItem, item->UseIslanderCowries));
            }
        }

        return new IslandShop(data->CurSelectedCategory, data->CurrencyCounts[0], data->CurrencyStackSizes[0], data->CurrencyCounts[1], data->CurrencyStackSizes[1], items);
    }

    public Task<bool> SelectShopTabAsync(int tab, CancellationToken cancellationToken)
        => _framework.Run(() => Shop() is not null && tab is >= 0 and <= 3 && Callback(ShopAddon, 11, tab), cancellationToken);

    /// <summary>Opens the number window of one item of the selected tab.</summary>
    public Task<bool> OpenShippingAsync(IslandShopItem item, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                return Shop() is { } shop && shop.SelectedTab == item.Tab && shop.Items.Contains(item) && Ready(ShippingAddon) == null
                    && Callback(ShopAddon, 12, item.Row);
            }
        }, cancellationToken);

    /// <summary>Exports this many of the item the number window is open for. Not when it is another item or more than there are.</summary>
    public Task<bool> ShipAsync(IslandShopItem item, int amount, CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var agent = AgentMJIDisposeShop.Instance();
                if (Shop() is null || Ready(ShippingAddon) == null || agent->Data->CurShipItemIndex != item.ItemIndex
                    || amount <= 0 || amount >= item.Count || agent->AgentInterface.OpenerEventInterface == null)
                {
                    return false;
                }

                return Callback(ShippingAddon, 11, amount);
            }
        }, cancellationToken);

    // ---------------- windows ----------------

    public Task<bool> IsPanelOpenAsync(string name, CancellationToken cancellationToken) => _framework.Run(() => IsReady(name), cancellationToken);

    /// <summary>Text of an open yes/no question, null when there is none.</summary>
    public Task<string?> QuestionAsync(CancellationToken cancellationToken)
        => _framework.Run<string?>(() =>
        {
            unsafe
            {
                var addon = (AddonSelectYesno*)Ready("SelectYesno");
                return addon == null ? null : addon->PromptText == null ? string.Empty : addon->PromptText->NodeText.ToString();
            }
        }, cancellationToken);

    /// <summary>Answers an open question with no.</summary>
    public Task<bool> RefuseAsync(CancellationToken cancellationToken) => _framework.Run(() => Callback("SelectYesno", 1), cancellationToken);

    /// <summary>Closes a tutorial window (Description) that came up over the others.</summary>
    public Task<bool> CloseTutorialAsync(CancellationToken cancellationToken) => _framework.Run(() => Callback(TutorialAddon, -1), cancellationToken);

    /// <summary>Whether the mammet stands within reach and can be targeted; unbuilt ones are there but invisible.</summary>
    public Task<bool> CanTalkAsync(uint npcId, CancellationToken cancellationToken)
        => _framework.Run(() => _objects.LocalPlayer is { } player
            && _objects.Any(o => o.BaseId == npcId && o.IsTargetable && Vector3.Distance(o.Position, player.Position) <= 8f), cancellationToken);

    /// <summary>Closes the island windows that are open.</summary>
    public Task<bool> ClosePanelsAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var any = false;
                foreach (var name in Panels)
                {
                    var addon = Ready(name);
                    if (addon == null)
                        continue;
                    addon->Close(true);
                    any = true;
                }

                return any;
            }
        }, cancellationToken);

    /// <summary>Everything a failed step needs in the log: presence, agents, windows, their values.</summary>
    public Task<string> DumpAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var text = new StringBuilder();
                text.Append(Presence());
                var manager = MJIManager.Instance();
                if (manager != null)
                {
                    text.Append($" mode {manager->CurrentMode}/{manager->CurrentModeItem} dirty {manager->DemandDirty} day {manager->CurrentCycleDay} groove {IslandObserver.Groove(manager)}")
                        .Append($" workshops {string.Join(' ', Enumerable.Range(0, 4).Select(i => Describe(IslandObserver.Building(manager, false, i))))}")
                        .Append($" granaries {string.Join(' ', Enumerable.Range(0, 2).Select(i => Describe(IslandObserver.Building(manager, true, i))))}")
                        .Append($" rest {string.Join(',', manager->CraftworksRestDays.ToArray())}")
                        .Append($" pasture {manager->PastureHandler != null} farm {manager->FarmState != null} granary {manager->GranariesState != null} favor {manager->FavorState != null}");
                    if (manager->FarmState != null)
                    {
                        text.Append($" layout {manager->FarmState->LayoutInitialized} seeds [{string.Join(',', manager->FarmState->SeedType.ToArray())}]")
                            .Append($" growth [{string.Join(',', manager->FarmState->GrowthLevel.ToArray())}] water [{string.Join(',', manager->FarmState->WaterLevel.ToArray())}]")
                            .Append($" yield [{string.Join(',', manager->FarmState->GardenerYield.ToArray())}] flags [{string.Join(',', manager->FarmState->FarmSlotFlags.ToArray().Select(static f => (int)f))}]")
                            .Append($" plots [{string.Join(',', Enumerable.Range(0, 20).Select(i => Plot(i) is { } p ? $"{p.ObjectIndex}:{(p.IsTargetable ? 1 : 0)}" : "-"))}]");
                    }

                    if (manager->GranariesState != null)
                    {
                        foreach (ref var run in manager->GranariesState->Granary)
                            text.Append($" run {run.ActiveExpeditionId}/{run.RemainingDays}d rare {run.RareResourcePouchId}x{run.RareResourceCount} until {run.FinishTime}");
                    }
                }

                var agenda = AgentMJICraftSchedule.Instance();
                if (agenda != null && agenda->Data != null)
                {
                    text.Append($" agenda state {agenda->Data->UpdateState} cycle {agenda->Data->CycleDisplayed}/{agenda->Data->CycleInProgress} hour {agenda->Data->HourSinceCycleStart}")
                        .Append($" flags {agenda->Data->Flags1}|{agenda->Data->Flags2} rest {agenda->Data->RestCycles:X} groove {agenda->Data->Groove}")
                        .Append($" entries {string.Join('/', agenda->Data->WorkshopSchedules.ToArray().Select(static w => $"{w.NumScheduleEntries}:{w.UsedTimeSlots:X}"))}");
                }

                var house = AgentMJIGatheringHouse.Instance();
                if (house != null && house->Data != null)
                    text.Append($" house init {house->Data->Initialized} areas {house->Data->Expeditions.LongCount}");
                var shop = AgentMJIDisposeShop.Instance();
                if (shop != null && shop->Data != null)
                {
                    text.Append($" shop init {shop->Data->DataInitialized} tab {shop->Data->CurSelectedCategory} item {shop->Data->CurShipItemIndex} number {shop->Data->CurShipQuantity}")
                        .Append($" handles {shop->Data->SelectCountAddonHandle}/{shop->Data->ConfirmAddonHandle}");
                }

                foreach (var name in Panels.Append(HudAddon).Append(ListAddon).Append(TutorialAddon).Append("SelectYesno"))
                {
                    var addon = Ready(name);
                    if (addon == null)
                        continue;
                    text.Append($"\n{name}:");
                    for (var i = 0; i < addon->AtkValuesCount && i < 60; i++)
                    {
                        ref var v = ref addon->AtkValues[i];
                        text.Append(' ').Append(i).Append('=').Append(v.Type switch
                        {
                            AtkValueType.Int => v.Int.ToString(),
                            AtkValueType.UInt => v.UInt.ToString(),
                            AtkValueType.Bool => v.Byte.ToString(),
                            AtkValueType.String or AtkValueType.ManagedString or AtkValueType.ConstString => v.String.ToString(),
                            _ => "-",
                        });
                    }
                }

                return text.ToString();
            }
        }, cancellationToken);

    private static string Describe(IslandBuilding b) => $"{b.PlaceId}/{b.Level}/{(b.UnderConstruction ? $"{b.HoursLeft}h" : "-")}";

    private unsafe AtkUnitBase* Ready(string name)
    {
        var addon = (AtkUnitBase*)_gameGui.GetAddonByName(name, 1).Address;
        return addon != null && addon->IsVisible && addon->IsReady ? addon : null;
    }

    private unsafe bool IsReady(string name) => Ready(name) != null;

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

    private async Task<bool> PollAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            if (await _framework.Run(condition, cancellationToken).ConfigureAwait(false))
                return true;
            if (DateTime.UtcNow >= deadline)
                return false;
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }
    }
}
