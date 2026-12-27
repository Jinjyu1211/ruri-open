using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Ruri.Core.Automation;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Uses the game's RepairManager rather than clicking arbitrary screen coordinates.  NPC
/// repair is accepted only when the Repair addon is already open; opening an event is left to
/// the user/Lifestream so a stale target can never be repaired by accident.
/// </summary>
public sealed class DalamudRepairService : IRepairService
{
    private readonly IFramework _framework;
    private readonly ICondition _condition;
    private readonly IGameGui _gameGui;
    private readonly IDataManager _dataManager;
    private readonly IPluginLog _log;

    public DalamudRepairService(
        IFramework framework,
        ICondition condition,
        IGameGui gameGui,
        IDataManager dataManager,
        IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _dataManager = dataManager ?? throw new ArgumentNullException(nameof(dataManager));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public RepairStatusSnapshot GetStatus()
        => FrameworkThreadGate.Read(_framework, ReadStatus, reason => RepairStatusSnapshot.Unavailable(reason));

    public async Task<AutomationResult> RepairAsync(
        int thresholdPercent = 20,
        bool preferNpc = false,
        CancellationToken cancellationToken = default)
    {
        thresholdPercent = Math.Clamp(thresholdPercent, 1, 99);
        var before = GetStatus();
        if (before.MinimumDurabilityPercent < 0)
            return AutomationResult.Indeterminate(before.Detail ?? "装备耐久度不可用。");
        if (before.MinimumDurabilityPercent > thresholdPercent)
            return AutomationResult.Completed($"最低耐久 {before.MinimumDurabilityPercent}%，无需修理。");
        if (_condition[ConditionFlag.Crafting]
            || _condition[ConditionFlag.ExecutingCraftingAction]
            || _condition[ConditionFlag.InCombat]
            || _condition[ConditionFlag.BoundByDuty])
            return AutomationResult.Rejected("战斗、制作或副本中不能修理。");
        if (!await MountGuard.EnsureDismountedAsync(_framework, _condition, _log, "Repair", cancellationToken).ConfigureAwait(false))
            return AutomationResult.Rejected("无法下坐骑，修理没有进行。");

        cancellationToken.ThrowIfCancellationRequested();
        var accepted = await _framework.Run(() =>
        {
            unsafe
            {
                var manager = RepairManager.Instance();
                if (manager == null)
                    return false;

                // RepairEquipped(false) consumes dark matter.  If NPC repair is preferred,
                // use it only while the game's own Repair addon is visible and ready.
                var addon = _gameGui.GetAddonByName<AtkUnitBase>("Repair", 1);
                var useNpc = preferNpc && addon != null && addon->IsVisible && addon->IsReady;
                return manager->RepairEquipped(useNpc);
            }
        }, cancellationToken).ConfigureAwait(false);

        // RepairManager.RepairEquipped is refused on the CN client (2026-11-23: rejected with 1871
        // grade 8 dark matter in the bag): fall back to the self-repair window like a player does.
        string? windowProblem = null;
        if (!accepted && !preferNpc)
        {
            windowProblem = await RepairThroughWindowAsync(thresholdPercent, cancellationToken).ConfigureAwait(false);
            accepted = windowProblem is null;
        }

        if (!accepted)
            return AutomationResult.Rejected(
                preferNpc
                    ? "修理请求被拒绝；请先打开游戏原生修理窗口，或准备足够的暗物质。"
                    : $"修理请求被拒绝；请检查暗物质数量和当前状态。{windowProblem}");

        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(8);
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = GetStatus();
            if (current.MinimumDurabilityPercent > thresholdPercent)
            {
                // The repair animation keeps the player occupied for a moment after durability
                // updates; crafting straight away was blocked as "Character is occupied" (2026-10-22).
                await WaitForOccupiedToClearAsync(cancellationToken).ConfigureAwait(false);
                return AutomationResult.Completed(
                    $"已修理装备，最低耐久 {before.MinimumDurabilityPercent}% → {current.MinimumDurabilityPercent}%。");
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        var after = GetStatus();
        _log.Warning($"[Repair] Repair call was accepted but durability did not settle: {after.MinimumDurabilityPercent}%.");
        return AutomationResult.Indeterminate("修理调用已发送，但装备耐久度未在限定时间内确认。");
    }

    /// <summary>
    /// Opens 修理 (general action 6), presses repair-all (callback 1) and confirms the dark matter
    /// prompt (<see cref="RepairPrompt"/>), waits for the durability and closes the window again.
    /// Null when the prompt was confirmed, otherwise why not. Any other yes/no window is left alone.
    /// </summary>
    private async Task<string?> RepairThroughWindowAsync(int thresholdPercent, CancellationToken cancellationToken)
    {
        var sheetTexts = ReadRepairPromptTexts();
        var opened = false;
        try
        {
            var problem = await _framework.Run(() =>
            {
                if (IsAddonVisible("SelectYesno"))
                    return "有别的确认框开着，修理没有进行。";
                if (IsRepairAddonReady())
                    return null;
                unsafe
                {
                    var actions = ActionManager.Instance();
                    if (actions == null || !actions->UseAction(ActionType.GeneralAction, 6))
                        return "没能打开修理窗口（现在不能用「修理」）。";
                }

                opened = true;
                return null;
            }, cancellationToken).ConfigureAwait(false);
            if (problem is not null)
                return problem;

            var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(4);
            while (!await _framework.Run(IsRepairAddonReady, cancellationToken).ConfigureAwait(false))
            {
                if (MonotonicClock.UtcNow >= deadline)
                    return "修理窗口没有打开。";
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            problem = await _framework.Run(() =>
            {
                if (IsAddonVisible("SelectYesno"))
                    return "有别的确认框开着，修理没有进行。";
                return FireAddon("Repair", 1) ? null : "没能按下「全部修理」。";
            }, cancellationToken).ConfigureAwait(false);
            if (problem is not null)
                return problem;

            string? confirmed = null;
            string? otherPrompt = null;
            deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(4);
            while (confirmed is null && MonotonicClock.UtcNow < deadline)
            {
                var npcPrice = false;
                // Read and answer in the same frame, so the prompt cannot change in between.
                confirmed = await _framework.Run(() =>
                {
                    if (ReadYesnoPrompt() is not { } prompt)
                        return null;
                    switch (RepairPrompt.Classify(prompt, sheetTexts))
                    {
                        case RepairPromptKind.SelfRepair:
                            return FireAddon("SelectYesno", 0) ? prompt : null;
                        case RepairPromptKind.NpcRepair:
                            npcPrice = true;
                            FireAddon("SelectYesno", 1);
                            return null;
                        default:
                            otherPrompt = prompt;
                            return null;
                    }
                }, cancellationToken).ConfigureAwait(false);
                if (npcPrice)
                    return "开着的是 NPC 修理窗口（要花金币），没有确认。";
                if (confirmed is null)
                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }

            if (confirmed is null)
            {
                _log.Warning($"[Repair] No repair confirmation appeared (other prompt: {otherPrompt ?? "none"}).");
                return otherPrompt is null
                    ? "没有出现修理确认框（没有可修理的装备，或暗物质、职业等级不够）。"
                    : "没有出现修理确认框，开着的是别的确认框，没有点。";
            }

            _log.Information($"[Repair] Repair-all confirmed through the repair window: {confirmed.ReplaceLineEndings(" ")}");
            // The window stays open until the repair is through.
            deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(8);
            while (MonotonicClock.UtcNow < deadline && GetStatus().MinimumDurabilityPercent <= thresholdPercent)
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            return null;
        }
        finally
        {
            if (opened)
                await CloseRepairWindowAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Closes the repair window this service opened; bounded, also after a stop.</summary>
    private async Task CloseRepairWindowAsync()
    {
        using var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _framework.Run(() =>
            {
                unsafe
                {
                    var addon = _gameGui.GetAddonByName<AtkUnitBase>("Repair", 1);
                    if (addon != null && addon->IsVisible)
                        addon->Close(true);
                }
            }, bounded.Token).WaitAsync(bounded.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Repair] The repair window could not be closed.");
        }
    }

    /// <summary>The client's own repair-all prompts (runtime truth); empty when unreadable.</summary>
    private List<string> ReadRepairPromptTexts()
    {
        try
        {
            var sheet = _dataManager.GetExcelSheet<Lumina.Excel.Sheets.Addon>();
            return RepairPrompt.AddonRows
                .Select(row => sheet.GetRowOrDefault(row)?.Text.ExtractText() ?? string.Empty)
                .Where(static text => text.Contains("修理", StringComparison.Ordinal))
                .ToList();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Repair] Repair prompt texts not readable from the sheet.");
            return [];
        }
    }

    private unsafe bool IsAddonVisible(string name)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
        return addon != null && addon->IsVisible;
    }

    /// <summary>Text of the open yes/no window, or null when none is ready.</summary>
    private unsafe string? ReadYesnoPrompt()
    {
        var addon = _gameGui.GetAddonByName<FFXIVClientStructs.FFXIV.Client.UI.AddonSelectYesno>("SelectYesno", 1);
        if (addon == null || !addon->AtkUnitBase.IsVisible || !addon->AtkUnitBase.IsReady || addon->PromptText == null)
            return null;
        return global::Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)addon->PromptText->NodeText.StringPtr.Value).TextValue;
    }

    private unsafe bool FireAddon(string name, int value)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>(name, 1);
        if (addon == null || !addon->IsVisible)
            return false;
        var atk = new AtkValue { Type = FFXIVClientStructs.FFXIV.Component.GUI.AtkValueType.Int, Int = value };
        addon->FireCallback(1, &atk, true);
        return true;
    }

    private async Task WaitForOccupiedToClearAsync(CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(5);
        while (OccupiedConditions.IsAny(_condition))
        {
            if (MonotonicClock.UtcNow >= deadline)
            {
                _log.Warning($"[Repair] Still occupied after repair: {OccupiedConditions.Describe(_condition)}.");
                return;
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    private RepairStatusSnapshot ReadStatus()
    {
        try
        {
            unsafe
            {
                var manager = InventoryManager.Instance();
                var equipment = manager == null
                    ? null
                    : manager->GetInventoryContainer(InventoryType.EquippedItems);
                if (equipment == null || !equipment->IsLoaded)
                    return RepairStatusSnapshot.Unavailable("装备容器尚未加载。");

                ushort minimum = ushort.MaxValue;
                var found = false;
                for (var i = 0; i < equipment->Size; i++)
                {
                    var item = equipment->GetInventorySlot(i);
                    if (item == null || item->ItemId == 0)
                        continue;
                    found = true;
                    minimum = Math.Min(minimum, item->Condition);
                }

                var darkMatter = CountDarkMatter(manager);
                return new RepairStatusSnapshot(
                    found ? (int)Math.Floor(minimum / 300d) : -1,
                    darkMatter,
                    darkMatter > 0,
                    IsRepairAddonReady(),
                    found ? null : "没有读取到已装备物品。");
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[Repair] Failed to read repair state.");
            return RepairStatusSnapshot.Unavailable("读取修理状态失败。");
        }
    }

    private unsafe int CountDarkMatter(InventoryManager* manager)
    {
        var count = 0;
        var itemSheet = _dataManager.GetExcelSheet<Item>();
        foreach (var type in MainBags)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null || item->ItemId == 0)
                    continue;
                var row = itemSheet?.GetRowOrDefault(item->GetBaseItemId());
                var name = row?.Name.ToString() ?? string.Empty;
                if (name.Contains("暗物质", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Dark Matter", StringComparison.OrdinalIgnoreCase))
                    count += checked((int)item->Quantity);
            }
        }
        return count;
    }

    private bool IsRepairAddonReady()
    {
        unsafe
        {
            var addon = _gameGui.GetAddonByName<AtkUnitBase>("Repair", 1);
            return addon != null && addon->IsVisible && addon->IsReady;
        }
    }

    private static readonly InventoryType[] MainBags =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    ];
}

/// <summary>
/// Extracts materia from fully spiritbonded gear (equipped and armoury chest, the items the
/// native Materialize list shows) through the native Materialize UI.
/// The native list shows one "选择装备" category at a time and keeps every item of it, also
/// the ones below 100%, so each click goes to a row read from AgentMaterialize's sorted list
/// whose item is verified fully spiritbonded on that frame; when the displayed category has
/// none left, the next-category arrow is pressed until a category with a ready row shows up or
/// every category has been seen.  After each extraction the loop waits for the item to reset
/// and the animation to end before the next click (clicking during it interrupts the event).
/// This is deliberately not <c>MaterializeEntryId.Retrieve</c>: that separate event removes
/// already melded materia and opens MateriaRetrieveDialog.
/// </summary>
public sealed class DalamudMateriaExtractionService : IMateriaExtractionService
{
    private static readonly TimeSpan MenuTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan ExtractionTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan MaterializeCleanupTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ListRefreshTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SettleQuietPeriod = TimeSpan.FromMilliseconds(500);
    private const uint MaterializeNextCategoryNodeId = 6;
    private const int MaxStaleClicks = 5;

    /// <summary>
    /// Containers the native Materialize list draws from, equipped gear first.  Gear in the
    /// main bags is not listed by the game, so it is not a candidate either (otherwise the
    /// between-craft hook would reopen the window for items it can never extract).
    /// </summary>
    private static readonly InventoryType[] GearContainers =
    [
        InventoryType.EquippedItems,
        InventoryType.ArmoryMainHand,
        InventoryType.ArmoryOffHand,
        InventoryType.ArmoryHead,
        InventoryType.ArmoryBody,
        InventoryType.ArmoryHands,
        InventoryType.ArmoryLegs,
        InventoryType.ArmoryFeets,
        InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist,
        InventoryType.ArmoryRings,
    ];

    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly ICondition _condition;
    private readonly IDataManager _dataManager;
    private readonly DalamudInventoryProvider _inventoryProvider;
    private readonly IPluginLog _log;

    public DalamudMateriaExtractionService(
        IFramework framework,
        IGameGui gameGui,
        ICondition condition,
        IDataManager dataManager,
        DalamudInventoryProvider inventoryProvider,
        IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _dataManager = dataManager ?? throw new ArgumentNullException(nameof(dataManager));
        _inventoryProvider = inventoryProvider ?? throw new ArgumentNullException(nameof(inventoryProvider));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public MateriaExtractionStatusSnapshot GetStatus()
        => FrameworkThreadGate.Read(_framework, ReadStatus, reason => MateriaExtractionStatusSnapshot.Unavailable(reason));

    public async Task<AutomationResult> ExtractAsync(
        uint? itemId = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = GetStatus();
        if (!snapshot.IsUnlocked)
            return AutomationResult.Rejected(snapshot.Detail ?? "尚未解锁精炼装备。");
        if (snapshot.FreeInventorySlots < 0)
            return AutomationResult.Indeterminate(snapshot.Detail ?? "背包或装备容器尚未加载。");
        if (snapshot.FreeInventorySlots == 0)
            return AutomationResult.Rejected("背包没有空位，已停止提取魔晶石。");

        if (!HasRequestedCandidate(snapshot, itemId))
            return AutomationResult.Completed(itemId.HasValue ? "没有找到符合条件的装备。" : "没有找到可提取魔晶石的装备。");

        // A command filter targets one item; equipped first, like the native list.
        var target = itemId.HasValue
            ? snapshot.Candidates.Where(candidate => candidate.ItemId == itemId.Value).OrderBy(candidate => IsEquipped(candidate) ? 0 : 1).First()
            : null;

        var extracted = 0;
        var iterations = 0;
        var visitedWithoutReady = new HashSet<int>();
        var staleClicks = 0;
        var maxIterations = MateriaExtractionPolicy.MaxIterations(snapshot.Candidates.Count);
        _log.Information(
            $"[Materia] Starting native extraction for {snapshot.Candidates.Count} fully spiritbonded item(s)" +
            $" ({snapshot.Candidates.Count(IsEquipped)} equipped)" +
            (target is not null ? $", target {target.ItemId} at {target.Container}[{target.Slot}]." : "."));

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Each round extracts one item or switches the native category; the cap turns
                // any unexpected observation loop into a fail-closed result instead.
                if (++iterations > maxIterations)
                    return AutomationResult.Indeterminate(
                        $"魔晶石精制已尝试 {maxIterations} 轮仍有候选装备，已停止以避免循环。");
                var blocked = await _framework.Run(
                    IsBlockedByGameState,
                    cancellationToken).ConfigureAwait(false);
                if (blocked)
                    return AutomationResult.Rejected("当前处于事件或换区状态，已停止提取魔晶石。");

                snapshot = GetStatus();
                if (!snapshot.IsUnlocked)
                    return AutomationResult.Rejected(snapshot.Detail ?? "尚未解锁精炼装备。");
                if (snapshot.FreeInventorySlots < 0)
                    return AutomationResult.Indeterminate(snapshot.Detail ?? "背包或装备容器尚未加载。");
                if (snapshot.FreeInventorySlots == 0)
                    return AutomationResult.Rejected("背包没有空位，已停止提取魔晶石。");
                if (MateriaExtractionPolicy.NextStep(-1, [], snapshot.Candidates, target, []).Kind == MateriaExtractionStepKind.Done)
                    break;

                if (!await EnsureMaterializeMenuOpenAsync(cancellationToken).ConfigureAwait(false))
                    return AutomationResult.Indeterminate("无法打开游戏原生的魔晶石精制窗口。");

                var (step, category) = await WaitForNextStepAsync(target, visitedWithoutReady, cancellationToken).ConfigureAwait(false);
                switch (step.Kind)
                {
                    case MateriaExtractionStepKind.Done:
                        goto finished;
                    case MateriaExtractionStepKind.WaitForList:
                        return AutomationResult.Indeterminate("精制列表与装备的精炼度不一致，已停止以避免点到未满精炼度的装备。");
                    case MateriaExtractionStepKind.NextCategory:
                        visitedWithoutReady.Add(category);
                        if (!await StepCategoryAsync(category, cancellationToken).ConfigureAwait(false))
                            return AutomationResult.Indeterminate("无法切换精制窗口的装备分类。");
                        continue;
                }

                var row = step.Row!;
                var dispatched = await _framework.Run(
                    () => TriggerMaterializeRow(step.Value, row),
                    cancellationToken).ConfigureAwait(false);
                if (!dispatched)
                {
                    // The list was rebuilt between reading and clicking (typically the frame
                    // after a category change): nothing was sent, so read it again.
                    if (++staleClicks > MaxStaleClicks)
                        return AutomationResult.Indeterminate($"装备 {row.ItemId} 的精制请求未发送。");
                    _log.Information($"[Materia] Row {step.Value} changed before the click; re-reading the list.");
                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                staleClicks = 0;

                _log.Information($"[Materia] Triggered native Materialize row {step.Value} for item {row.ItemId} at {row.Container}[{row.Slot}].");

                if (!await WaitForExtractionToSettleAsync(row, cancellationToken).ConfigureAwait(false))
                {
                    var menuOpen = await _framework.Run(IsMaterializeMenuOpen, cancellationToken).ConfigureAwait(false);
                    var dialogOpen = await _framework.Run(IsMaterializeDialogOpen, cancellationToken).ConfigureAwait(false);
                    _log.Warning(
                        $"[Materia] Timed out (item {row.ItemId}): menuOpen={menuOpen}, " +
                        $"dialogOpen={dialogOpen}, occupied39={_condition[ConditionFlag.Occupied39]}.");
                    return AutomationResult.Indeterminate($"装备 {row.ItemId} 的精制结果未确认。");
                }
                extracted++;
                visitedWithoutReady.Clear();
                _log.Information($"[Materia] Extraction {extracted} completed.");
            }
            finished:;
        }
        finally
        {
            await CloseMaterializeMenuAsync().ConfigureAwait(false);
        }

        var left = GetStatus().Candidates.Count(candidate => target is null || MateriaExtractionPolicy.SameSlot(candidate, target));
        if (left > 0)
        {
            // Not Completed: the between-craft hook would otherwise reopen the window before
            // every craft for gear the native list never shows.
            _log.Warning($"[Materia] {left} fully spiritbonded item(s) were not listed in any native category.");
            return AutomationResult.Rejected($"已从 {extracted} 件满精炼度装备中精制魔晶石；另有 {left} 件未出现在游戏精制列表中，已跳过。");
        }
        return AutomationResult.Completed($"已从 {extracted} 件满精炼度装备中精制魔晶石。");
    }

    private MateriaExtractionStatusSnapshot ReadStatus()
    {
        try
        {
            var inventory = _inventoryProvider.GetSnapshot();
            var unlocked = QuestManager.IsQuestComplete(66174);
            if (!unlocked)
                return new MateriaExtractionStatusSnapshot(
                    Array.Empty<MateriaExtractionCandidate>(),
                    inventory.IsAvailable ? inventory.EmptySlots : -1,
                    false,
                    "尚未完成魔晶石精制解锁任务。");

            var candidates = new List<MateriaExtractionCandidate>();
            unsafe
            {
                var manager = InventoryManager.Instance();
                if (manager == null)
                    return new MateriaExtractionStatusSnapshot([], -1, true, "InventoryManager 不可用。");

                foreach (var type in GearContainers)
                {
                    var container = manager->GetInventoryContainer(type);
                    if (container == null || !container->IsLoaded)
                    {
                        if (type == InventoryType.EquippedItems)
                            return new MateriaExtractionStatusSnapshot([], -1, true, "装备容器尚未加载。");
                        continue;
                    }

                    for (var i = 0; i < container->Size; i++)
                    {
                        var item = container->GetInventorySlot(i);
                        if (item == null
                            || !MateriaExtractionPolicy.IsExtractableEquippedItem(
                                item->ItemId,
                                item->GetSpiritbondOrCollectability()))
                            continue;
                        var itemId = item->GetBaseItemId();
                        var row = _dataManager.GetExcelSheet<Item>()?.GetRowOrDefault(itemId);
                        if (row is null || row.Value.EquipSlotCategory.RowId == 0)
                            continue;
                        candidates.Add(new MateriaExtractionCandidate(
                            itemId,
                            row.Value.Name.ToString(),
                            type.ToString(),
                            checked((short)i),
                            (int)Math.Floor(item->GetSpiritbondOrCollectability() / 100d),
                            item->GetMateriaCount()));
                    }
                }
            }

            return new MateriaExtractionStatusSnapshot(
                candidates,
                inventory.IsAvailable ? inventory.EmptySlots : -1,
                true,
                inventory.IsAvailable ? null : inventory.UnavailableReason);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[Materia] Failed to read extractable equipment.");
            return MateriaExtractionStatusSnapshot.Unavailable("读取精炼装备失败。");
        }
    }

    /// <summary>
    /// Reads the native window and decides the next step.  Right after opening, switching
    /// category or extracting, the native list can lag the inventory for a few frames, so a
    /// "wait for list" verdict is re-read until it resolves or times out.
    /// </summary>
    private async Task<(MateriaExtractionStep Step, int Category)> WaitForNextStepAsync(
        MateriaExtractionCandidate? target,
        IReadOnlyCollection<int> visitedWithoutReady,
        CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + ListRefreshTimeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await _framework.Run(() =>
            {
                if (!IsMaterializeMenuOpen() || IsMaterializeDialogOpen() || _condition[ConditionFlag.Occupied39])
                    return (MateriaExtractionStep.WaitForList(), -1);
                var (category, rows) = ReadNativeList();
                if (category < 0)
                    return (MateriaExtractionStep.WaitForList(), -1);
                return (MateriaExtractionPolicy.NextStep(category, rows, ReadStatus().Candidates, target, visitedWithoutReady), category);
            }, cancellationToken).ConfigureAwait(false);
            if (result.Item1.Kind != MateriaExtractionStepKind.WaitForList || MonotonicClock.UtcNow >= deadline)
                return result;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Presses the native "next category" arrow and waits for the list to change.</summary>
    private async Task<bool> StepCategoryAsync(int from, CancellationToken cancellationToken)
    {
        var sent = await _framework.Run(PressNextCategory, cancellationToken).ConfigureAwait(false);
        if (!sent)
            return false;
        var deadline = MonotonicClock.UtcNow + ListRefreshTimeout;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (now, rows) = await _framework.Run(ReadNativeList, cancellationToken).ConfigureAwait(false);
            if (now >= 0 && now != from)
            {
                // The agent switches category before it rebuilds the sorted list; wait until
                // two reads a moment apart agree so rows are not clicked mid-rebuild.
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                var (again, rowsAgain) = await _framework.Run(ReadNativeList, cancellationToken).ConfigureAwait(false);
                if (again != now || !rows.SequenceEqual(rowsAgain))
                    continue;
                _log.Information($"[Materia] Native Materialize category {from} -> {now} ({rows.Count} row(s)).");
                return true;
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<bool> WaitForExtractionToSettleAsync(
        MaterializeListRow extracted,
        CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + ExtractionTimeout;
        var nextConfirmation = DateTime.MinValue;
        DateTime? settledSince = null;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (dialogOpen, settled) = await _framework.Run(() =>
            {
                var dialog = IsMaterializeDialogOpen();
                var occupied = _condition[ConditionFlag.Occupied39];
                var stillCandidate = ReadStatus().Candidates.Any(candidate => extracted.Is(candidate));
                var (_, rows) = ReadNativeList();
                var rowStillReady = rows.Any(row => row.Container == extracted.Container
                                                    && row.Slot == extracted.Slot
                                                    && MateriaExtractionPolicy.IsExtractableEquippedItem(row.ItemId, row.Spiritbond));
                return (dialog, MateriaExtractionPolicy.IsSettled(stillCandidate, rowStillReady, dialog, occupied)
                                && IsMaterializeMenuOpen());
            }, cancellationToken).ConfigureAwait(false);

            if (dialogOpen && MonotonicClock.UtcNow >= nextConfirmation)
            {
                var confirmationSent = await _framework.Run(
                    ConfirmMaterializeDialog,
                    cancellationToken).ConfigureAwait(false);
                nextConfirmation = MonotonicClock.UtcNow + TimeSpan.FromMilliseconds(500);
                if (confirmationSent)
                    _log.Information("[Materia] Confirmed MaterializeDialog.");
            }

            // The extraction animation ends a little after the item resets; the next click must
            // wait until the settled state has held for a moment or the game interrupts it.
            if (settled)
            {
                settledSince ??= MonotonicClock.UtcNow;
                if (MonotonicClock.UtcNow - settledSince.Value >= SettleQuietPeriod)
                    return true;
            }
            else
            {
                settledSince = null;
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }

    private async Task<bool> EnsureMaterializeMenuOpenAsync(CancellationToken cancellationToken)
    {
        if (await _framework.Run(IsMaterializeMenuOpen, cancellationToken).ConfigureAwait(false))
            return true;
        // On a mount the game answers 骑乘状态下无法进行该操作 to every extraction (2026-11-29: 12 s lost twice per order).
        if (!await MountGuard.EnsureDismountedAsync(_framework, _condition, _log, "Materia", cancellationToken).ConfigureAwait(false))
            return false;

        var opened = await _framework.Run(
            RequestMaterializeMenuToggle,
            cancellationToken).ConfigureAwait(false);
        if (!opened)
            return false;

        _log.Information("[Materia] Requested native Materialize window through GeneralAction 14.");
        var deadline = MonotonicClock.UtcNow + MenuTimeout;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await _framework.Run(IsMaterializeMenuOpen, cancellationToken).ConfigureAwait(false))
                return true;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }

    private async Task CloseMaterializeMenuAsync()
    {
        using var cleanupCancellation = new CancellationTokenSource(MaterializeCleanupTimeout);
        var cleanupToken = cleanupCancellation.Token;
        try
        {
            var requested = await _framework.Run(() =>
            {
                if (!IsMaterializeMenuOpen())
                    return false;
                return RequestMaterializeMenuToggle();
            }, cleanupToken).ConfigureAwait(false);
            if (!requested)
                return;

            var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(2);
            while (MonotonicClock.UtcNow < deadline)
            {
                if (!await _framework.Run(IsMaterializeMenuOpen, cleanupToken).ConfigureAwait(false))
                    return;
                await Task.Delay(100, cleanupToken).ConfigureAwait(false);
            }
            _log.Warning("[Materia] Materialize window remained open after close request.");
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Materia] Failed to close Materialize window during cleanup.");
        }
    }

    private bool IsBlockedByGameState()
    {
        if (_condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51])
            return true;

        // The native Materialize window is itself an event.  Once this service has opened it,
        // OccupiedInEvent and Occupied39 are expected and must not abort the next item.
        return !IsMaterializeMenuOpen()
               && (_condition[ConditionFlag.OccupiedInEvent]
                   || _condition[ConditionFlag.OccupiedInQuestEvent]);
    }

    private static bool IsEquipped(MateriaExtractionCandidate candidate)
        => string.Equals(candidate.Container, nameof(InventoryType.EquippedItems), StringComparison.Ordinal);

    private static bool HasRequestedCandidate(MateriaExtractionStatusSnapshot snapshot, uint? itemId)
        => snapshot.Candidates.Any(candidate => !itemId.HasValue || candidate.ItemId == itemId.Value);

    private unsafe bool IsMaterializeMenuOpen()
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>("Materialize", 1);
        return addon != null && addon->IsVisible && addon->IsReady;
    }

    private unsafe bool IsMaterializeDialogOpen()
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>("MaterializeDialog", 1);
        return addon != null && addon->IsVisible && addon->IsReady;
    }

    private static unsafe bool RequestMaterializeMenuToggle()
    {
        var manager = ActionManager.Instance();
        return manager != null && manager->UseAction(ActionType.GeneralAction, 14);
    }

    /// <summary>
    /// The native list as AgentMaterialize sorts it for display: row i of the window is
    /// ItemsSorted[i].  Spiritbond is read from the live inventory item, not the agent cache.
    /// </summary>
    private unsafe (int Category, IReadOnlyList<MaterializeListRow> Rows) ReadNativeList()
    {
        var agent = AgentMaterialize.Instance();
        if (agent == null || !IsMaterializeMenuOpen())
            return (-1, Array.Empty<MaterializeListRow>());

        // ItemsSorted spans the agent's whole buffer; only the first ItemCount rows are the
        // displayed list, the rest are leftovers from earlier categories.
        var sorted = agent->ItemsSorted;
        var count = Math.Clamp(agent->ItemCount, 0, sorted.Length);
        var rows = new List<MaterializeListRow>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = sorted[i];
            var item = entry.Value == null ? null : entry.Value->Item;
            if (item == null)
            {
                // Keep the row so indexes still match the window; it is never ready.
                rows.Add(new MaterializeListRow(string.Empty, -1, 0, 0));
                continue;
            }
            rows.Add(new MaterializeListRow(
                item->Container.ToString(),
                item->Slot,
                item->GetBaseItemId(),
                item->GetSpiritbondOrCollectability()));
        }
        return (agent->Category, rows);
    }

    /// <summary>
    /// Clicks a native row only after re-reading the list on this frame and checking that the
    /// row still holds the expected, fully spiritbonded item.
    /// </summary>
    private unsafe bool TriggerMaterializeRow(int rowIndex, MaterializeListRow expected)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>("Materialize", 1);
        if (addon == null || !addon->IsVisible || !addon->IsReady || rowIndex < 0)
            return false;
        if (IsMaterializeDialogOpen() || _condition[ConditionFlag.Occupied39])
            return false;
        var (_, rows) = ReadNativeList();
        if (rowIndex >= rows.Count)
            return false;
        var current = rows[rowIndex];
        if (current.Container != expected.Container
            || current.Slot != expected.Slot
            || current.ItemId != expected.ItemId
            || !MateriaExtractionPolicy.IsExtractableEquippedItem(current.ItemId, current.Spiritbond))
            return false;

        var values = stackalloc AtkValue[2];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = 2 };
        values[1] = new AtkValue { Type = AtkValueType.Int, Int = rowIndex };
        addon->FireCallback(2, values, true);
        return true;
    }

    /// <summary>
    /// The arrow right of the "选择装备" dropdown (node 6, ButtonClick param 6 on the current
    /// client) steps to the next category, wrapping at the end.  It is pressed through the
    /// button's own registered event, the same route a mouse click takes.
    /// </summary>
    private unsafe bool PressNextCategory()
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>("Materialize", 1);
        if (addon == null || !addon->IsVisible || !addon->IsReady)
            return false;
        if (IsMaterializeDialogOpen() || _condition[ConditionFlag.Occupied39])
            return false;
        var button = addon->GetComponentButtonById(MaterializeNextCategoryNodeId);
        if (button == null || !button->IsEnabled)
            return false;
        var owner = button->AtkComponentBase.OwnerNode;
        if (owner == null || !owner->AtkResNode.IsVisible())
            return false;
        var evt = owner->AtkResNode.AtkEventManager.Event;
        if (evt == null || evt->State.EventType != AtkEventType.ButtonClick)
            return false;
        var data = default(AtkEventData);
        addon->ReceiveEvent(evt->State.EventType, (int)evt->Param, evt, &data);
        return true;
    }

    private unsafe bool ConfirmMaterializeDialog()
    {
        var dialog = _gameGui.GetAddonByName<AtkUnitBase>("MaterializeDialog", 1);
        if (dialog == null || !dialog->IsVisible || !dialog->IsReady)
            return false;
        dialog->FireCallbackInt(0);
        return true;
    }

}

/// <summary>
/// Chooses the most complete/highest-item-level saved gearset for the current job.  The
/// native gearset module remains the authority for the actual equip operation.
/// </summary>
public sealed class DalamudEquipmentAdvisor : IEquipmentService
{
    private readonly IFramework _framework;
    private readonly IPlayerState _playerState;
    private readonly ICondition _condition;
    private readonly IPluginLog _log;

    public DalamudEquipmentAdvisor(IFramework framework, IPlayerState playerState, ICondition condition, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _playerState = playerState ?? throw new ArgumentNullException(nameof(playerState));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public Task EquipOptimalGearAsync() => EquipOptimalGearAsync(CancellationToken.None);
    public Task OptimizeEquipmentAsync() => EquipOptimalGearAsync(CancellationToken.None);

    public Task<AutomationResult> EquipOptimalAsync(CancellationToken cancellationToken = default)
        => EquipOptimalGearAsync(cancellationToken);

    public async Task<AutomationResult> EquipOptimalGearAsync(CancellationToken cancellationToken)
    {
        if (_condition[ConditionFlag.Crafting]
            || _condition[ConditionFlag.ExecutingCraftingAction]
            || _condition[ConditionFlag.InCombat]
            || _condition[ConditionFlag.BoundByDuty])
            return AutomationResult.Rejected("战斗、制作或副本中不能切换装备。");

        // Player state is read on the framework thread together with the gearsets: operations
        // now start on the thread pool, where direct PlayerState access would race the game.
        uint jobId = 0;
        var selected = await _framework.Run(() =>
        {
            jobId = _playerState.ClassJob.RowId;
            return GearsetSelector.FindBest(jobId);
        }, cancellationToken).ConfigureAwait(false);

        if (selected.Id < 0 || selected.Missing)
            return AutomationResult.Rejected($"没有找到职业 {jobId} 的完整已保存装备套装。");

        var accepted = await _framework.Run(() => GearsetSelector.Equip(selected.Id), cancellationToken).ConfigureAwait(false);
        if (!accepted)
            return AutomationResult.Rejected($"装备套装 {selected.Id + 1} 未被游戏接受。");

        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(8);
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = await _framework.Run(() => _playerState.ClassJob.RowId, cancellationToken).ConfigureAwait(false);
            if (current == jobId)
                return AutomationResult.Completed($"已装备职业 {jobId} 的最优套装 #{selected.Id + 1}（装等 {selected.ItemLevel}）。");
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        _log.Warning($"[Gear] Gearset {selected.Id} equip did not settle for job {jobId}.");
        return AutomationResult.Indeterminate("装备套装请求已发送，但职业状态未确认。");
    }

    public Task OptimizeEquipmentAsync(CancellationToken cancellationToken)
        => EquipOptimalGearAsync(cancellationToken);
}

/// <summary>Picks the most complete saved gearset of a job. Must run on the framework thread.</summary>
internal static class GearsetSelector
{
    public static (int Id, int Score, int ItemLevel, bool Missing) FindBest(uint jobId)
    {
        unsafe
        {
            var module = RaptureGearsetModule.Instance();
            if (module == null)
                return (Id: -1, Score: 0, ItemLevel: 0, Missing: true);

            var sets = new List<Ruri.Core.Progression.GearsetCandidate>();
            for (var id = 0; id < 100; id++)
            {
                if (!module->IsValidGearset(id))
                    continue;
                var entry = module->GetGearset(id);
                if (entry == null || entry->ClassJob != jobId)
                    continue;
                // Waist (slot 5) no longer exists and many sets are saved without the soul
                // crystal (slot 13), so only the 12 real gear slots count; a set is usable as long
                // as its main hand is there (2026-11-22: gatherer sets with 12/12 were rejected).
                var complete = 0;
                var index = 0;
                var hasMainHand = false;
                foreach (var item in entry->Items)
                {
                    if (item.ItemId != 0 && index != 5 && index != 13)
                        complete++;
                    if (index == 0)
                        hasMainHand = item.ItemId != 0;
                    index++;
                }

                var missing = entry->Flags.HasFlag(RaptureGearsetModule.GearsetFlag.MainHandMissing)
                              || !hasMainHand;
                var score = complete * 100000 + entry->ItemLevel;
                // A set whose main hand item is gone (a cosmic tool upgraded into a new item,
                // 2026-11-23) is still the job's set: keep it as a fallback so the job can be
                // switched to and the new tool equipped afterwards.
                if (!missing || entry->ItemLevel >= 0)
                    sets.Add(new(id, score, entry->ItemLevel, missing));
            }

            var best = Ruri.Core.Progression.GearsetSavePolicy.BestSet(sets);
            return (best.Id, best.Score, best.ItemLevel, best.Missing);
        }
    }

    /// <summary>Asks the game to equip gearset <paramref name="id"/>. Must run on the framework thread.</summary>
    public static bool Equip(int id)
    {
        unsafe
        {
            var module = RaptureGearsetModule.Instance();
            if (module == null)
                return false;
            Ruri.Core.Automation.GearsetReplacePrompt.MarkRequested();
            return module->EquipGearset(id, 0) >= 0;
        }
    }
}

/// <summary>Generic addon-list exchange route compatible with NPC, GC and tomestone shops.</summary>
public sealed class DalamudExchangeService : IExchangeService
{
    private readonly IFramework _framework;
    private readonly IGameGui _gameGui;
    private readonly DalamudInventoryProvider _inventoryProvider;
    private readonly IPluginLog _log;
    private ExchangeStatusSnapshot _status = ExchangeStatusSnapshot.Idle;

    public DalamudExchangeService(IFramework framework, IGameGui gameGui, DalamudInventoryProvider inventoryProvider, IPluginLog log)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _inventoryProvider = inventoryProvider ?? throw new ArgumentNullException(nameof(inventoryProvider));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    public ExchangeStatusSnapshot GetStatus() => Volatile.Read(ref _status);

    public async Task<AutomationResult> ExchangeAsync(ExchangeTarget target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (string.IsNullOrWhiteSpace(target.AddonName) || target.ListNodeId == 0)
            return AutomationResult.Rejected("兑换目标必须指定已打开的 Addon 和列表节点。");
        if (target.ListIndex < 0 || target.Quantity <= 0 || target.OutputItemId == 0)
            return AutomationResult.Rejected("兑换目标的索引、数量和产出物品必须有效。");

        var before = _inventoryProvider.GetSnapshot();
        if (!before.IsAvailable)
            return AutomationResult.Indeterminate(before.UnavailableReason ?? "背包不可用。");
        _status = new ExchangeStatusSnapshot(target.AddonName, 0, target.Quantity, true, target.Description);
        try
        {
            for (var i = 0; i < target.Quantity; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var dispatched = await _framework.Run(() => Dispatch(target), cancellationToken).ConfigureAwait(false);
                if (!dispatched)
                    return AutomationResult.Rejected($"兑换窗口 {target.AddonName} 或列表节点 {target.ListNodeId} 不可用。");

                if (target.ConfirmYesNo)
                    await WaitAndConfirmYesNoAsync(cancellationToken).ConfigureAwait(false);
                _status = _status with { Completed = i + 1 };
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }

            var after = _inventoryProvider.GetSnapshot();
            var beforeCount = before.GetItemCount(target.OutputItemId).Total;
            var afterCount = after.GetItemCount(target.OutputItemId).Total;
            var expected = checked(target.Quantity * Math.Max(1, target.ExpectedOutputPerExchange));
            if (afterCount - beforeCount < expected)
                return AutomationResult.Indeterminate(
                    $"兑换操作已发送，但产出物品 {target.OutputItemId} 只增加了 {afterCount - beforeCount}/{expected}。");
            return AutomationResult.Completed($"已兑换 {target.Quantity} 次，产出物品 {target.OutputItemId} +{afterCount - beforeCount}。");
        }
        catch (OperationCanceledException)
        {
            return AutomationResult.Cancelled("兑换已取消。");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[Exchange] Exchange route failed.");
            return AutomationResult.Indeterminate($"兑换失败：{ex.Message}");
        }
        finally
        {
            _status = ExchangeStatusSnapshot.Idle;
        }
    }

    private unsafe bool Dispatch(ExchangeTarget target)
    {
        var addon = _gameGui.GetAddonByName<AtkUnitBase>(target.AddonName, 1);
        if (addon == null || !addon->IsVisible || !addon->IsReady)
            return false;
        var list = addon->GetComponentListById(target.ListNodeId);
        if (list == null || target.ListIndex >= list->ListLength)
            return false;
        list->DispatchItemEvent(target.ListIndex, (AtkEventType)35);
        return true;
    }

    private async Task WaitAndConfirmYesNoAsync(CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(5);
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var handled = await _framework.Run(() =>
            {
                unsafe
                {
                    var yesNo = _gameGui.GetAddonByName<AtkUnitBase>("SelectYesno", 1);
                    if (yesNo == null || !yesNo->IsVisible || !yesNo->IsReady)
                        return false;
                    var value = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                    yesNo->FireCallback(1, &value, true);
                    return true;
                }
            }, cancellationToken).ConfigureAwait(false);
            if (handled)
                return;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }
}
