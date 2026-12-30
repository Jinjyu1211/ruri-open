using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Inventory;
using Ruri.Core.Models;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>A retainer as the retainer list shows it.</summary>
public readonly record struct RetainerEntry(uint SortedIndex, ulong RetainerId, string Name, bool Available, int ItemCount = 0, int MarketItemCount = 0)
{
    /// <summary>Slots of a retainer's own inventory (crystals have their own).</summary>
    public const int Slots = 175;

    public int FreeSlots => Math.Max(0, Slots - ItemCount);
}

/// <summary>
/// The shared "go to the bell → pick a retainer → pick a menu entry → back out" steps for
/// retainer work (整理、取材料、改价). Same observed protocol as
/// <see cref="DalamudRetainerListingService"/> (bell interaction, RetainerList callback 2, closing
/// sequence); menu entries by their Addon text. Every step waits for the real window and fails
/// closed on timeout, naming the windows that are open instead. The listing service keeps its own
/// copy until this class has been validated in game.
/// </summary>
public sealed class RetainerBellSession
{
    private const float BellInteractionDistance = 4.8f;

    /// <summary>Addon rows of the retainer menu: 道具管理, 出售（玩家所持物品）, 让雇员返回.</summary>
    private const uint ItemManagementRow = 2378;
    private const uint SellListRow = 2380;
    private const uint QuitRow = 2383;

    private static readonly TimeSpan UiTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    private static readonly string[] QuitLabels = ["让雇员返回", "離開", "Quit", "終了", "그만두기", "Beenden", "Quitter"];
    private static readonly string[] ItemManagementFallbackLabels = ["道具管理", "Entrust or withdraw items", "アイテムの受け渡し"];
    private static readonly string[] SellListFallbackLabels = ["出售（玩家所持物品）", "Sell items in your inventory"];

    private readonly IClientState _clientState;
    private readonly IObjectTable _objectTable;
    private readonly ICondition _condition;
    private readonly IDataManager _data;
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly IPluginLog _log;
    private readonly LifestreamIpcNavigator _lifestream;
    private readonly VnavmeshIpcNavigator _vnavmesh;
    private readonly RetainerAutomationGuard _guard;
    private bool _held;
    private bool _ownsBell;
    private bool _inside;

    public RetainerBellSession(
        IClientState clientState, IObjectTable objectTable, ICondition condition, IDataManager data, IFramework framework,
        IGameGui gameGui, IPluginLog log, LifestreamIpcNavigator lifestream, VnavmeshIpcNavigator vnavmesh, RetainerAutomationGuard guard)
    {
        _clientState = clientState ?? throw new ArgumentNullException(nameof(clientState));
        _objectTable = objectTable ?? throw new ArgumentNullException(nameof(objectTable));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _lifestream = lifestream ?? throw new ArgumentNullException(nameof(lifestream));
        _vnavmesh = vnavmesh ?? throw new ArgumentNullException(nameof(vnavmesh));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
    }

    public IFramework Framework => _framework;

    /// <summary>Why the last step failed (Chinese), for the run's message.</summary>
    public string LastFailure { get; private set; } = string.Empty;

    public void StopNavigation()
    {
        _vnavmesh.Stop();
        _lifestream.Stop();
    }

    private bool Fail(string reason)
    {
        LastFailure = reason;
        _log.Warning($"[RetainerSession] {reason}");
        return false;
    }

    /// <summary>Retainers only answer on the character's home world.</summary>
    public async Task<bool> EnsureHomeWorldAsync(CancellationToken cancellationToken)
    {
        var worlds = await _framework.Run(() =>
        {
            var player = _objectTable.LocalPlayer;
            var current = player?.CurrentWorld.IsValid == true ? player.CurrentWorld.Value.Name.ToString() : null;
            var home = player?.HomeWorld.IsValid == true ? player.HomeWorld.Value.Name.ToString() : null;
            return (Current: current, Home: home);
        }, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(worlds.Home) || string.IsNullOrWhiteSpace(worlds.Current))
            return false;
        if (string.Equals(worlds.Current, worlds.Home, StringComparison.OrdinalIgnoreCase))
            return true;
        var result = await _lifestream.ChangeWorldAsync(worlds.Home, cancellationToken).ConfigureAwait(false);
        return result.Success;
    }

    /// <summary>Walks to the nearest bell (or the known bell route), opens the retainer list and waits until nobody else drives it.</summary>
    /// <param name="cityBell">Goes to a city bell even when another one is near (market access is needed there).</param>
    public async Task<bool> EnsureBellOpenAsync(CancellationToken cancellationToken, bool cityBell = false)
    {
        LastFailure = string.Empty;
        if (!_held)
        {
            // Let go in CleanupAsync, which every run ends with.
            await _framework.Run(_guard.Hold, cancellationToken).ConfigureAwait(false);
            _held = true;
        }

        if (await _framework.Run(IsRetainerListOpen, cancellationToken).ConfigureAwait(false))
            return await WaitListFreeAsync(cancellationToken).ConfigureAwait(false);
        // Anything still open (a shop, a talk, a retainer) makes the bell refuse, often without a word.
        if (!await WaitForAsync(() => BusyReason() is null, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))
        {
            var reason = await _framework.Run(BusyReason, cancellationToken).ConfigureAwait(false);
            return Fail($"角色正忙（{reason}），先关掉打开的窗口再试。窗口：{await DescribeWindowsAsync(cancellationToken).ConfigureAwait(false)}");
        }

        var bell = cityBell ? null : await _framework.Run(FindNearestBell, cancellationToken).ConfigureAwait(false);
        if (bell is { } found)
        {
            var distance = await _framework.Run(
                () => Vector3.Distance(_objectTable.LocalPlayer?.Position ?? Vector3.Zero, found.Position), cancellationToken).ConfigureAwait(false);
            if (distance > BellInteractionDistance
                && !await _vnavmesh.TravelTo(found.Position, cancellationToken: cancellationToken).ConfigureAwait(false))
                return Fail("走不到传唤铃。");
        }
        else
        {
            var territory = await _framework.Run(() => _clientState.TerritoryType, cancellationToken).ConfigureAwait(false);
            var route = RetainerBellRouteCatalog.FindForTerritory(territory);
            var arrived = route is { } current
                ? await _vnavmesh.TravelTo(current.Position, cancellationToken: cancellationToken).ConfigureAwait(false)
                : await _lifestream.TravelToArea(
                    RetainerBellRouteCatalog.Fallback.Name,
                    RetainerBellRouteCatalog.Fallback.Position,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!arrived)
                return Fail("附近没有传唤铃，也没能去到有传唤铃的地方。");
        }

        if (!await MountGuard.EnsureDismountedAsync(_framework, _condition, _log, "Summoning bell", cancellationToken).ConfigureAwait(false))
            return Fail("没能下坐骑。");
        await MountGuard.WaitLandedAsync(_framework, _condition, cancellationToken).ConfigureAwait(false);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var interacted = await _framework.Run(() =>
            {
                unsafe
                {
                    var target = FindNearestBell();
                    if (target is null || Vector3.Distance(_objectTable.LocalPlayer?.Position ?? Vector3.Zero, target.Value.Position) > BellInteractionDistance + 1f)
                        return false;
                    var wasOccupied = _condition[ConditionFlag.OccupiedSummoningBell];
                    TargetSystem.Instance()->OpenObjectInteraction((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)target.Value.Address);
                    _ownsBell = !wasOccupied;
                    return true;
                }
            }, cancellationToken).ConfigureAwait(false);
            if (!interacted)
                return Fail("够不到传唤铃。");
            // Another plugin may take the list over the moment it opens (to collect finished ventures).
            if (await WaitForAsync(() =>
                {
                    DismissTalkIfOpen();
                    return _condition[ConditionFlag.OccupiedSummoningBell] && (IsRetainerListOpen() || _guard.IsBusy);
                }, UiTimeout, cancellationToken).ConfigureAwait(false))
                return await WaitListFreeAsync(cancellationToken).ConfigureAwait(false);
            // Only pressed again when the bell did not react at all.
            if (await _framework.Run(() => _condition[ConditionFlag.OccupiedSummoningBell], cancellationToken).ConfigureAwait(false))
                break;
            _log.Information($"[RetainerSession] The bell did not react (try {attempt}).");
            await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
        }

        return Fail($"传唤铃没有打开雇员列表，现在打开的窗口：{await DescribeWindowsAsync(cancellationToken).ConfigureAwait(false)}");
    }

    /// <summary>
    /// Waits until the retainer list has stayed open for 2 s with no other automation running.
    /// Another plugin's venture collection (and its price pass after it) may start on its own as soon as
    /// the list opens and can take minutes.
    /// </summary>
    private async Task<bool> WaitListFreeAsync(CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + TimeSpan.FromMinutes(6);
        var quietUntil = MonotonicClock.UtcNow + TimeSpan.FromSeconds(20);
        var since = DateTime.MinValue;
        var announced = false;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (open, busy) = await _framework.Run(() => (IsRetainerListOpen(), _guard.IsBusy), cancellationToken).ConfigureAwait(false);
            if (busy)
            {
                quietUntil = MonotonicClock.UtcNow + TimeSpan.FromSeconds(20);
                if (!announced)
                    _log.Information("[RetainerSession] 其他插件正在处理雇员（收探险/改价），等它结束。");
                announced = true;
            }

            if (open && !busy)
            {
                if (since == DateTime.MinValue)
                    since = MonotonicClock.UtcNow;
                if (MonotonicClock.UtcNow - since >= TimeSpan.FromSeconds(2))
                    return true;
            }
            else
            {
                since = DateTime.MinValue;
                // Nobody is working and the list is not there either.
                if (!busy && MonotonicClock.UtcNow > quietUntil)
                    return Fail($"雇员列表没有留在屏幕上，现在打开的窗口：{await DescribeWindowsAsync(cancellationToken).ConfigureAwait(false)}");
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return Fail("其他插件一直在处理雇员，没有等到它结束。");
    }

    /// <summary>What keeps the character from using the bell, or null. Framework thread.</summary>
    private string? BusyReason()
    {
        if (_condition[ConditionFlag.OccupiedSummoningBell])
            return "雇员窗口已经打开";
        if (_condition[ConditionFlag.InCombat])
            return "战斗中";
        if (_condition[ConditionFlag.Crafting] || _condition[ConditionFlag.PreparingToCraft])
            return "制作中";
        if (_condition[ConditionFlag.Gathering])
            return "采集中";
        if (_condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51])
            return "切换地图中";
        if (_condition[ConditionFlag.OccupiedInQuestEvent] || _condition[ConditionFlag.OccupiedInEvent] || _condition[ConditionFlag.Occupied]
            || _condition[ConditionFlag.OccupiedInCutSceneEvent] || _condition[ConditionFlag.Occupied39])
            return "对话或窗口没关";
        return null;
    }

    /// <summary>Retainers of the character in list order (empty when the manager is not ready).</summary>
    public Task<IReadOnlyList<RetainerEntry>> ReadRetainersAsync(CancellationToken cancellationToken)
        => _framework.Run<IReadOnlyList<RetainerEntry>>(ReadRetainers, cancellationToken);

    /// <summary>Same, framework thread.</summary>
    public unsafe IReadOnlyList<RetainerEntry> ReadRetainers()
    {
        var manager = RetainerManager.Instance();
        var result = new List<RetainerEntry>();
        if (manager == null || !manager->IsReady)
            return result;
        for (uint i = 0; i < manager->GetRetainerCount(); i++)
        {
            var retainer = manager->GetRetainerBySortedIndex(i);
            if (retainer == null || retainer->RetainerId == 0)
                continue;
            result.Add(new RetainerEntry(i, retainer->RetainerId, retainer->NameString, retainer->Available, retainer->ItemCount, retainer->MarketItemCount));
        }

        return result;
    }

    /// <summary>Selects the retainer in the list and waits for its menu; false when another retainer opened.</summary>
    public async Task<bool> EnterRetainerAsync(RetainerEntry retainer, CancellationToken cancellationToken)
    {
        if (!await WaitListFreeAsync(cancellationToken).ConfigureAwait(false))
            return false;
        var selected = await _framework.Run(() => FireRetainerListSelection(retainer.SortedIndex, retainer.RetainerId), cancellationToken).ConfigureAwait(false);
        if (!selected)
            return Fail($"雇员列表变了，没有选 {retainer.Name}。");
        _inside = true;
        if (!await WaitForAsync(() =>
            {
                DismissTalkIfOpen();
                return IsSelectStringOpen() && ReadActiveRetainerId() == retainer.RetainerId;
            }, UiTimeout, cancellationToken).ConfigureAwait(false))
            return Fail($"雇员 {retainer.Name} 的菜单没有出现，现在打开的窗口：{await DescribeWindowsAsync(cancellationToken).ConfigureAwait(false)}");
        return true;
    }

    /// <summary>
    /// Picks 「道具管理」 (matched by its text before the slot counter) and waits until
    /// the retainer's pages are loaded and its inventory window is up.
    /// </summary>
    public async Task<bool> OpenItemManagementAsync(CancellationToken cancellationToken)
    {
        if (!await _framework.Run(() => SelectMenuEntry(ItemManagementRow, ItemManagementFallbackLabels, prefix: true), cancellationToken).ConfigureAwait(false))
            return Fail("雇员菜单里没有「道具管理」。");
        if (await WaitForAsync(() =>
            {
                DismissTalkIfOpen();
                return RetainerPagesLoaded() && RetainerInventoryAddonName() is not null;
            }, UiTimeout, cancellationToken).ConfigureAwait(false))
            return true;
        return Fail($"「道具管理」窗口没有出现，现在打开的窗口：{await DescribeWindowsAsync(cancellationToken).ConfigureAwait(false)}");
    }

    /// <summary>Picks 「出售（玩家所持物品）」 and waits for the sell list and the 20 market slots.</summary>
    public async Task<bool> OpenSellListAsync(CancellationToken cancellationToken)
    {
        if (!await _framework.Run(() => SelectMenuEntry(SellListRow, SellListFallbackLabels, prefix: false), cancellationToken).ConfigureAwait(false))
            return Fail("雇员菜单里没有「出售（玩家所持物品）」。");
        if (await WaitForAsync(SellListReady, UiTimeout, cancellationToken).ConfigureAwait(false))
            return true;
        return Fail($"出售列表没有出现，现在打开的窗口：{await DescribeWindowsAsync(cancellationToken).ConfigureAwait(false)}");
    }

    /// <summary>The sell list is up and the open retainer's 20 market slots are loaded. Framework thread.</summary>
    public unsafe bool SellListReady()
    {
        var agent = AgentRetainer.Instance();
        var manager = InventoryManager.Instance();
        var market = manager == null ? null : manager->GetInventoryContainer(InventoryType.RetainerMarket);
        var list = _gameGui.GetAddonByName<AtkUnitBase>("RetainerSellList", 1);
        return RetainerListingUiPolicy.IsSellInventoryReady(new RetainerSellUiSnapshot(
            agent != null && agent->IsAgentActive(),
            list != null && list->IsVisible,
            list != null && list->IsReady,
            market != null && market->IsLoaded,
            market == null ? 0 : market->Size));
    }

    /// <summary>Names of the visible windows (for the log when a step fails).</summary>
    public Task<string> DescribeWindowsAsync(CancellationToken cancellationToken)
        => _framework.Run(() =>
        {
            unsafe
            {
                var manager = RaptureAtkUnitManager.Instance();
                if (manager == null)
                    return "读不到";
                var names = new List<string>();
                var list = manager->AtkUnitManager.AllLoadedUnitsList;
                for (var i = 0; i < list.Count; i++)
                {
                    var unit = list.Entries[i].Value;
                    if (unit != null && unit->IsVisible && !unit->NameString.StartsWith('_'))
                        names.Add(unit->NameString);
                }

                return string.Join(" ", names);
            }
        }, cancellationToken);

    /// <summary>Entries of the open menu (empty when there is none). Framework thread.</summary>
    public unsafe IReadOnlyList<string> ReadMenuEntries()
    {
        var addon = _gameGui.GetAddonByName<AddonSelectString>("SelectString", 1);
        if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady)
            return [];
        var entries = new List<string>();
        var count = addon->PopupMenu.PopupMenu.EntryCount;
        for (var i = 0; i < count; i++)
            entries.Add(MemoryHelper.ReadSeStringNullTerminated((nint)addon->PopupMenu.PopupMenu.EntryNames[i].Value).TextValue);
        return entries;
    }

    /// <summary>The visible retainer inventory window ("InventoryRetainerLarge" or "InventoryRetainer"), or null.</summary>
    public unsafe string? RetainerInventoryAddonName()
    {
        foreach (var name in new[] { "InventoryRetainerLarge", "InventoryRetainer" })
        {
            var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
            if (addon != null && addon->IsVisible && addon->IsReady)
                return name;
        }

        return null;
    }

    public static unsafe bool RetainerPagesLoaded()
    {
        var manager = InventoryManager.Instance();
        if (manager == null)
            return false;
        foreach (var page in RetainerInventoryTracker.RetainerPages)
        {
            var container = manager->GetInventoryContainer(page);
            if (container == null || !container->IsLoaded)
                return false;
        }

        return true;
    }

    /// <summary>Closes the retainer's windows and leaves the retainer (back to the retainer list).</summary>
    public async Task<bool> LeaveRetainerAsync(CancellationToken cancellationToken)
    {
        if (!await BackOutAsync(closeList: false, UiTimeout, cancellationToken).ConfigureAwait(false))
            return Fail($"没能回到雇员列表，现在打开的窗口：{await DescribeWindowsAsync(cancellationToken).ConfigureAwait(false)}");
        _inside = false;
        return true;
    }

    /// <summary>Backs out of whatever retainer UI ruri opened (best effort, 12 s; also after a cancel).</summary>
    public async Task CleanupAsync()
    {
        if (_ownsBell || _inside)
            await CloseWindowsAsync().ConfigureAwait(false);
        if (!_held)
            return;
        _held = false;
        try
        {
            await _framework.Run(_guard.Release).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning($"[RetainerSession] Letting the other retainer plugins go on failed: {ex.Message}");
        }
    }

    private async Task CloseWindowsAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            // A list the player had opened stays open.
            if (!await BackOutAsync(closeList: _ownsBell, TimeSpan.FromSeconds(12), cts.Token).ConfigureAwait(false))
                _log.Warning($"[RetainerSession] 雇员窗口没能全部关掉：{await DescribeWindowsAsync(cts.Token).ConfigureAwait(false)}");
        }
        catch (Exception ex)
        {
            _log.Warning($"[RetainerSession] Cleanup failed: {ex.Message}");
        }
        finally
        {
            _ownsBell = false;
            _inside = false;
        }
    }

    /// <summary>
    /// One step back at a time, by what is really open: talk → retainer windows → menu (让雇员返回) →
    /// list. Each step is pressed at most once a second. True at the list, or with
    /// <paramref name="closeList"/> once the bell is let go.
    /// </summary>
    private async Task<bool> BackOutAsync(bool closeList, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var nextPress = DateTime.MinValue;
        return await WaitForAsync(() =>
        {
            DismissTalkIfOpen();
            if (IsRetainerListOpen())
            {
                if (!closeList)
                    return true;
                if (MonotonicClock.UtcNow >= nextPress)
                {
                    nextPress = MonotonicClock.UtcNow + TimeSpan.FromSeconds(1);
                    CloseRetainerList();
                }

                return false;
            }

            if (closeList && !_condition[ConditionFlag.OccupiedSummoningBell])
                return true;
            if (MonotonicClock.UtcNow < nextPress)
                return false;
            if (RetainerWindowOpen())
            {
                nextPress = MonotonicClock.UtcNow + TimeSpan.FromSeconds(1);
                CloseRetainerWindows();
            }
            else if (IsSelectStringOpen() && _condition[ConditionFlag.OccupiedSummoningBell])
            {
                nextPress = MonotonicClock.UtcNow + TimeSpan.FromSeconds(1);
                if (!SelectMenuEntry(QuitRow, QuitLabels, prefix: false))
                    _log.Warning($"[RetainerSession] 菜单里没有「让雇员返回」：{string.Join(" / ", ReadMenuEntries())}");
            }

            return false;
        }, timeout, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> WaitForAsync(Func<bool> predicate, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + timeout;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _framework.Run(predicate, cancellationToken).ConfigureAwait(false))
                return true;
            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    // ---- framework-thread helpers ----

    /// <summary>One of the windows of an open retainer (item management or sell list) is up.</summary>
    private unsafe bool RetainerWindowOpen()
    {
        if (RetainerInventoryAddonName() is not null)
            return true;
        foreach (var name in new[] { "RetainerSellList", "RetainerSell" })
        {
            var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
            if (addon != null && addon->IsVisible)
                return true;
        }

        return false;
    }

    /// <summary>
    /// The same close sequence the listing service uses (seen working 2026-11-23): sell list and bag by
    /// their own close callback, the agent's window closed, then the agent told to go back to the menu.
    /// </summary>
    private unsafe void CloseRetainerWindows()
    {
        var module = AgentModule.Instance();
        var agent = module == null ? null : module->GetAgentByInternalId(AgentId.Retainer);
        if (agent == null || !agent->IsAgentActive())
            return;
        var close = new AtkValue { Type = AtkValueType.Int, Int = -1 };
        var sellList = _gameGui.GetAddonByName<AtkUnitBase>("RetainerSellList", 1);
        if (sellList != null && sellList->IsVisible && sellList->IsReady)
            sellList->FireCallback(1, &close, true);
        var units = RaptureAtkUnitManager.Instance();
        if (units != null)
        {
            var window = units->GetAddonById(checked((ushort)agent->GetAddonId()));
            if (window != null)
                window->Close(true);
            var bagAgent = module->GetAgentByInternalId(AgentId.Inventory);
            var bag = bagAgent == null ? null : units->GetAddonById(checked((ushort)bagAgent->GetAddonId()));
            if (bag != null)
                bag->FireCallback(1, &close, true);
        }

        var result = default(AtkValue);
        var back = new AtkValue { Type = AtkValueType.Int, Int = -1 };
        agent->ReceiveEvent(&result, &back, 1, 0);
    }

    private unsafe void CloseRetainerList()
    {
        var list = _gameGui.GetAddonByName<AtkUnitBase>("RetainerList", 1);
        if (list == null || !list->IsVisible || !list->IsReady)
            return;
        var value = new AtkValue { Type = AtkValueType.Int, Int = -1 };
        list->FireCallback(1, &value, true);
    }

    private (nint Address, Vector3 Position)? FindNearestBell()
    {
        var local = _objectTable.LocalPlayer;
        if (local is null)
            return null;
        return _objectTable
            .Where(static o => o is not null && o.IsTargetable)
            .Where(o => RetainerBellRouteCatalog.IsKnownBellDataId(o.BaseId)
                        || o.Name.TextValue.Contains("传唤铃", StringComparison.OrdinalIgnoreCase)
                        || o.Name.TextValue.Contains("Summoning Bell", StringComparison.OrdinalIgnoreCase))
            .OrderBy(o => Vector3.DistanceSquared(local.Position, o.Position))
            .Select(static o => ((nint, Vector3)?)(o.Address, o.Position))
            .FirstOrDefault();
    }

    private unsafe bool FireRetainerListSelection(uint sortedIndex, ulong retainerId)
    {
        var retainers = RetainerManager.Instance();
        var row = retainers == null || !retainers->IsReady ? null : retainers->GetRetainerBySortedIndex(sortedIndex);
        if (row == null || row->RetainerId != retainerId || !row->Available)
            return false;
        var addon = _gameGui.GetAddonByName<AtkUnitBase>("RetainerList", 1);
        if (addon == null || !addon->IsVisible || !addon->IsReady)
            return false;
        var values = stackalloc AtkValue[4];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = 2 };
        values[1] = new AtkValue { Type = AtkValueType.UInt, UInt = sortedIndex };
        values[2] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        values[3] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
        addon->FireCallback(4, values, true);
        return true;
    }

    /// <summary>Picks a menu entry by its Addon text (the whole entry, or its part before the bracket).</summary>
    private unsafe bool SelectMenuEntry(uint addonRow, IReadOnlyList<string> fallbacks, bool prefix)
    {
        var addon = _gameGui.GetAddonByName<AddonSelectString>("SelectString", 1);
        if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady)
            return false;
        var text = _data.GetExcelSheet<Lumina.Excel.Sheets.Addon>()?.GetRowOrDefault(addonRow)?.Text.ExtractText();
        var entries = ReadMenuEntries();
        var index = prefix
            ? RetainerMenu.FindPrefix(entries, RetainerMenu.FixedPart(text), fallbacks)
            : RetainerMenu.FindExact(entries, text, fallbacks);
        if (index < 0)
            return false;
        var value = new AtkValue { Type = AtkValueType.Int, Int = index };
        addon->AtkUnitBase.FireCallback(1, &value, true);
        return true;
    }

    private unsafe bool IsRetainerListOpen()
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>("RetainerList", 1);
        return addon != null && addon->IsVisible && addon->IsReady;
    }

    private unsafe bool IsSelectStringOpen()
    {
        var addon = _gameGui.GetAddonByName<AddonSelectString>("SelectString", 1);
        return addon != null && addon->AtkUnitBase.IsVisible && addon->AtkUnitBase.IsReady;
    }

    private static unsafe ulong ReadActiveRetainerId()
    {
        var manager = RetainerManager.Instance();
        var retainer = manager == null ? null : manager->GetActiveRetainer();
        return retainer == null ? 0 : retainer->RetainerId;
    }

    private unsafe void DismissTalkIfOpen()
    {
        var talk = _gameGui.GetAddonByName<AddonTalk>("Talk", 1);
        if (talk == null || !talk->AtkUnitBase.IsVisible || !talk->AtkUnitBase.IsReady)
            return;
        var addon = &talk->AtkUnitBase;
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
    }
}
