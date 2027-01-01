using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Inventory;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using Ruri.Core.Crafting;
using Ruri.Core.Interfaces;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Selects crafting food and medicine from the player's main bags, uses them on the
/// framework thread, and verifies the corresponding status before crafting continues.
/// </summary>
public sealed class DalamudCraftingConsumableService : ICraftingConsumableService, ICraftingConsumableProjector
{
    private const uint FoodCategoryId = 46;
    private const uint MedicineCategoryId = 44;
    private const uint FoodStatusId = 48;
    private const uint MedicineStatusId = 49;
    private const uint HqItemActionOffset = 1_000_000;
    private static readonly TimeSpan ActiveStatusMinimum = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StatusConfirmationTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly int StatusConfirmationPollLimit = PollCount(StatusConfirmationTimeout);
    private static readonly GameInventoryType[] MainBags =
    [
        GameInventoryType.Inventory1,
        GameInventoryType.Inventory2,
        GameInventoryType.Inventory3,
        GameInventoryType.Inventory4,
    ];

    private readonly IDataManager _dataManager;
    private readonly IGameInventory _gameInventory;
    private readonly IObjectTable _objectTable;
    private readonly ICondition _condition;
    private readonly IFramework _framework;
    private readonly IPluginLog _log;
    private CraftingConsumablePurchaseService? _purchaseService;
    private Func<CraftingConsumablePreference?> _foodPreference = static () => null;
    private Func<CraftingConsumablePreference?> _medicinePreference = static () => null;
    private IReadOnlyList<CraftingConsumableCandidate>? _catalog;
    private int _catalogLoading;

    public DalamudCraftingConsumableService(
        IDataManager dataManager,
        IGameInventory gameInventory,
        IObjectTable objectTable,
        ICondition condition,
        IFramework framework,
        IPluginLog log)
    {
        _dataManager = dataManager ?? throw new ArgumentNullException(nameof(dataManager));
        _gameInventory = gameInventory ?? throw new ArgumentNullException(nameof(gameInventory));
        _objectTable = objectTable ?? throw new ArgumentNullException(nameof(objectTable));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _log = log ?? throw new ArgumentNullException(nameof(log));
    }

    /// <summary>
    /// Enables automatic restocking: when no applicable food or medicine is in the main
    /// bags, the service tries to buy one from a known NPC vendor before giving up.
    /// Call this once during plugin wiring; passing null disables restocking.
    /// </summary>
    public void EnablePurchase(CraftingConsumablePurchaseService? purchaseService)
        => _purchaseService = purchaseService;

    /// <summary>
    /// Supplies the player's food/medicine choice; read once per preparation. A null
    /// preference means automatic best selection.
    /// </summary>
    public void SetPreferences(
        Func<CraftingConsumablePreference?> food,
        Func<CraftingConsumablePreference?> medicine)
    {
        _foodPreference = food ?? throw new ArgumentNullException(nameof(food));
        _medicinePreference = medicine ?? throw new ArgumentNullException(nameof(medicine));
    }

    /// <summary>
    /// Supplies what the plan check assumes: whether consumables are used at all, and the
    /// food/medicine choice. Unlike <see cref="SetPreferences"/> this is the configured choice
    /// even before the first-start prompt, which asks for it before anything runs.
    /// </summary>
    public void SetPlanCheckPreferences(
        Func<bool> enabled,
        Func<CraftingConsumablePreference?> food,
        Func<CraftingConsumablePreference?> medicine)
    {
        _planCheckEnabled = enabled ?? throw new ArgumentNullException(nameof(enabled));
        _planCheckFood = food ?? throw new ArgumentNullException(nameof(food));
        _planCheckMedicine = medicine ?? throw new ArgumentNullException(nameof(medicine));
    }

    private Func<bool> _planCheckEnabled = static () => false;
    private Func<CraftingConsumablePreference?> _planCheckFood = static () => null;
    private Func<CraftingConsumablePreference?> _planCheckMedicine = static () => null;

    /// <summary>
    /// Same selection as <see cref="PrepareAsync"/> without using anything: the buff of
    /// each kind that satisfies the configured preference, else the chosen item from the
    /// main bags. NPC restocking is not assumed.
    /// </summary>
    public async Task<CraftingConsumableProjection> ProjectAsync(
        PlayerCraftingStats baseStats,
        CancellationToken cancellationToken = default)
    {
        if (!_planCheckEnabled())
            return CraftingConsumableProjection.None;

        if (Volatile.Read(ref _catalog) is null)
        {
            var catalog = await Task.Run(BuildCatalog, cancellationToken).ConfigureAwait(false);
            Interlocked.CompareExchange(ref _catalog, catalog, null);
        }

        var food = _planCheckFood() ?? CraftingConsumablePreference.Default;
        var medicine = _planCheckMedicine() ?? CraftingConsumablePreference.Default;
        return await _framework.Run(
            () =>
            {
                var available = ReadAvailableCandidates(_catalog!);
                return new CraftingConsumableProjection(
                    ProjectedCandidate(ResolveKind(
                        CraftingConsumableKind.Food, available, baseStats, food)),
                    ProjectedCandidate(ResolveKind(
                        CraftingConsumableKind.Medicine, available, baseStats, medicine)));
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The food/medicine catalog for the settings picker. Returns null while it is still
    /// being built on the thread pool (the first call starts the build).
    /// </summary>
    public IReadOnlyList<CraftingConsumableCandidate>? TryGetCatalog()
    {
        var catalog = Volatile.Read(ref _catalog);
        if (catalog is not null)
            return catalog;

        if (Interlocked.Exchange(ref _catalogLoading, 1) == 0)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    Interlocked.CompareExchange(ref _catalog, BuildCatalog(), null);
                }
                catch (Exception ex)
                {
                    // The loading flag stays set: the picker is drawn every frame and must not
                    // retry (and log) a broken sheet sixty times a second.
                    _log.Error(ex, "[Consumables] Failed to build the consumable catalog.");
                }
            });
        }

        return null;
    }

    public async Task<CraftingConsumablePreparationResult> PrepareAsync(
        CraftingConsumablePreparationRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var foodPreference = _foodPreference() ?? CraftingConsumablePreference.Default;
        var medicinePreference = _medicinePreference() ?? CraftingConsumablePreference.Default;
        PreparationSelection selection;
        try
        {
            // The catalog scans the whole Item sheet (tens of thousands of rows). It is pure
            // Lumina data, so build it on the thread pool instead of inside the framework
            // callback, where it used to freeze the first crafting frame.
            if (Volatile.Read(ref _catalog) is null)
            {
                var catalog = await Task.Run(BuildCatalog, cancellationToken).ConfigureAwait(false);
                Interlocked.CompareExchange(ref _catalog, catalog, null);
            }

            selection = await _framework.Run(
                () => SelectOnFrameworkThread(request.CurrentStats, foodPreference, medicinePreference),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "[Consumables] Failed to inspect crafting consumables.");
            return CraftingConsumablePreparationResult.Failed(
                $"读不到背包或状态：{ex.Message}");
        }

        // Restock path: when an enabled kind is neither satisfied by an active buff nor
        // available in the main bags, try buying it from a known NPC vendor. A failed
        // purchase never blocks the craft — the missing-kind check below does.
        if (_purchaseService is not null)
        {
            var missingKinds = new (CraftingConsumableKind Kind, CraftingConsumablePreference Preference, bool Missing)[]
            {
                (CraftingConsumableKind.Food, foodPreference, selection.Food.Enabled && selection.Food.ToUse is null && !selection.Food.Satisfied),
                (CraftingConsumableKind.Medicine, medicinePreference, selection.Medicine.Enabled && selection.Medicine.ToUse is null && !selection.Medicine.Satisfied),
            };

            foreach (var entry in missingKinds)
            {
                if (!entry.Missing || !CanRestock(entry.Preference))
                    continue;

                var kind = entry.Kind;
                try
                {
                    _log.Information(
                        $"[Consumables] No usable {(kind == CraftingConsumableKind.Food ? "food" : "medicine")} "
                        + "in the main bags; attempting NPC restock.");
                    var outcome = await _purchaseService
                        .TryRestockAsync(
                            kind,
                            entry.Preference.Mode == CraftingConsumableChoiceMode.Specific ? entry.Preference.ItemId : 0,
                            cancellationToken)
                        .ConfigureAwait(false);
                    _log.Information($"[Consumables] Restock outcome: {outcome.Detail}");

                    if (outcome.Status == ConsumablePurchaseStatus.Purchased)
                    {
                        // Re-run the selection so the freshly bought item is considered.
                        selection = await _framework.Run(
                                () => SelectOnFrameworkThread(request.CurrentStats, foodPreference, medicinePreference),
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.Warning(
                        $"[Consumables] Restock attempt for {kind} failed non-fatally: {ex.Message}");
                }
            }
        }

        // A configured kind that can be neither confirmed on the player nor used from the
        // bags must stop the craft here: silently starting unbuffed would produce the
        // "started right after the food, never drank the medicine" behaviour (user report
        // 2026-12-31) and quality shortfalls the plan check did not see.
        var missing = new List<string>(2);
        if (selection.Food.Enabled && selection.Food.ToUse is null && !selection.Food.Satisfied)
            missing.Add("食物");
        if (selection.Medicine.Enabled && selection.Medicine.ToUse is null && !selection.Medicine.Satisfied)
            missing.Add("药水");
        if (missing.Count > 0)
        {
            return CraftingConsumablePreparationResult.Failed(
                $"按当前设置需要使用{string.Join("和", missing)}，但身上没有生效中的对应效果，"
                + "背包里也没有可用的一项，制作不启动。");
        }

        var used = new List<string>(2);
        foreach (var candidate in new[] { selection.Food.ToUse, selection.Medicine.ToUse })
        {
            if (candidate is null)
                continue;

            var useResult = await UseAndConfirmAsync(candidate, cancellationToken).ConfigureAwait(false);
            if (!useResult.Success)
                return useResult;

            used.Add(FormatCandidate(candidate));
        }

        if (used.Count == 0)
        {
            if (!selection.Food.Enabled && !selection.Medicine.Enabled)
                return CraftingConsumablePreparationResult.Ready("食物/药水自动使用均已关闭，保持当前属性。");
            return CraftingConsumablePreparationResult.Ready(
                selection.Food.Satisfied || selection.Medicine.Satisfied
                    ? "制作用食物/药水效果已在身上，保持当前属性。"
                    : "背包里没有可用的制作食物或药水。");
        }

        // Status confirmation happens on a framework frame. Give PlayerState one further
        // update before NativeCraftStepExecutor reads the buffed attributes.
        await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        return CraftingConsumablePreparationResult.Ready(
            $"已使用 {string.Join(" + ", used)}，将重新读取制作属性。",
            changed: true);
    }

    // Vendors only sell NQ; an HQ-only or disabled choice must not trigger a purchase.
    private static bool CanRestock(CraftingConsumablePreference preference)
        => !preference.IsDisabled && preference.Quality != CraftingConsumableQuality.HqOnly;

    private PreparationSelection SelectOnFrameworkThread(
        PlayerCraftingStats stats,
        CraftingConsumablePreference foodPreference,
        CraftingConsumablePreference medicinePreference)
    {
        _catalog ??= BuildCatalog();
        var available = ReadAvailableCandidates(_catalog);

        return new PreparationSelection(
            ResolveKind(CraftingConsumableKind.Food, available, stats, foodPreference),
            ResolveKind(CraftingConsumableKind.Medicine, available, stats, medicinePreference));
    }

    /// <summary>Instance wrapper: reads the player's statuses, then applies the Core rule.</summary>
    private CraftingConsumableDecision ResolveKind(
        CraftingConsumableKind kind,
        IReadOnlyList<CraftingConsumableCandidate> available,
        PlayerCraftingStats stats,
        CraftingConsumablePreference preference)
        => CraftingConsumableRequirement.Resolve(
            kind,
            preference,
            FindActiveCandidate(_catalog!, kind, ActiveStatusMinimum),
            available,
            stats);

    private static CraftingConsumableCandidate? ProjectedCandidate(CraftingConsumableDecision decision)
        => decision.Satisfied ? decision.ActiveCandidate : decision.ToUse;

    private IReadOnlyList<CraftingConsumableCandidate> BuildCatalog()
    {
        var itemSheet = _dataManager.GetExcelSheet<Item>()
            ?? throw new InvalidOperationException("读不到游戏物品数据表（Item）。");
        var foodSheet = _dataManager.GetExcelSheet<ItemFood>()
            ?? throw new InvalidOperationException("读不到游戏食物数据表（ItemFood）。");
        var candidates = new List<CraftingConsumableCandidate>();

        foreach (var item in itemSheet)
        {
            var kind = item.ItemUICategory.RowId switch
            {
                FoodCategoryId => CraftingConsumableKind.Food,
                MedicineCategoryId => CraftingConsumableKind.Medicine,
                _ => (CraftingConsumableKind?)null,
            };
            if (kind is null || !item.ItemAction.IsValid)
                continue;

            AddCandidate(item, kind.Value, isHq: false, foodSheet, candidates);
            if (item.CanBeHq)
                AddCandidate(item, kind.Value, isHq: true, foodSheet, candidates);
        }

        _log.Information($"[Consumables] Loaded {candidates.Count} production food/medicine variants from Lumina.");
        return candidates;
    }

    private static void AddCandidate(
        Item item,
        CraftingConsumableKind kind,
        bool isHq,
        Lumina.Excel.ExcelSheet<ItemFood> foodSheet,
        ICollection<CraftingConsumableCandidate> candidates)
    {
        var action = item.ItemAction.Value;
        var actionData = isHq ? action.DataHQ : action.Data;
        var expectedStatus = kind == CraftingConsumableKind.Food ? FoodStatusId : MedicineStatusId;
        if (actionData[0] != expectedStatus || actionData[1] == 0)
            return;

        var itemFood = foodSheet.GetRowOrDefault(actionData[1]);
        if (itemFood is null)
            return;

        var bonuses = ReadBonuses(itemFood.Value, isHq);
        if (bonuses.Count == 0)
            return;

        var rawStatusParam = checked((uint)actionData[1] + (isHq ? 10_000u : 0u));
        candidates.Add(new CraftingConsumableCandidate(
            item.RowId,
            item.Name.ToString(),
            kind,
            isHq,
            bonuses,
            checked((ushort)rawStatusParam)));
    }

    /// <summary>Craftsmanship/control/CP bonuses of one ItemFood row (NQ or HQ values).</summary>
    internal static List<CraftingStatBonus> ReadBonuses(ItemFood itemFood, bool isHq)
    {
        var bonuses = new List<CraftingStatBonus>();
        foreach (var parameter in itemFood.Params)
        {
            var stat = parameter.BaseParam.RowId switch
            {
                70 => CraftingStat.Craftsmanship,
                71 => CraftingStat.Control,
                11 => CraftingStat.CraftingPoints,
                _ => (CraftingStat?)null,
            };
            if (stat is null)
                continue;

            var value = isHq ? parameter.ValueHQ : parameter.Value;
            var maximum = isHq ? parameter.MaxHQ : parameter.Max;
            bonuses.Add(new CraftingStatBonus(
                stat.Value,
                parameter.IsRelative ? value : 0,
                parameter.IsRelative ? maximum : value));
        }

        return bonuses;
    }

    /// <summary>
    /// Bonuses of the food (status 48) and medicine (status 49) buffs on the local player. The
    /// status param is the ItemFood row, plus 10 000 for HQ. Returns false when a buff is active
    /// whose row cannot be read. Must run on the framework thread.
    /// </summary>
    internal static bool TryReadActiveBonuses(
        IObjectTable objectTable,
        Lumina.Excel.ExcelSheet<ItemFood>? foodSheet,
        out List<CraftingStatBonus> bonuses)
    {
        bonuses = [];
        var player = objectTable.LocalPlayer;
        if (player is null)
            return true;

        var resolved = true;
        foreach (var status in player.StatusList)
        {
            if (status.StatusId is not (FoodStatusId or MedicineStatusId) || status.RemainingTime <= 0)
                continue;

            var isHq = status.Param >= 10_000;
            var row = foodSheet?.GetRowOrDefault((uint)(status.Param % 10_000));
            if (row is null)
            {
                resolved = false;
                continue;
            }

            bonuses.AddRange(ReadBonuses(row.Value, isHq));
        }

        return resolved;
    }

    private IReadOnlyList<CraftingConsumableCandidate> ReadAvailableCandidates(
        IReadOnlyList<CraftingConsumableCandidate> catalog)
    {
        var inventoryKeys = new HashSet<(uint ItemId, bool IsHq)>();
        foreach (var bag in MainBags)
        {
            foreach (var item in _gameInventory.GetInventoryItems(bag))
            {
                if (!item.IsEmpty && item.Quantity > 0 && item.BaseItemId != 0)
                    inventoryKeys.Add((item.BaseItemId, item.IsHq));
            }
        }

        return catalog
            .Where(candidate => inventoryKeys.Contains((candidate.ItemId, candidate.IsHq)))
            .ToArray();
    }

    private CraftingConsumableCandidate? FindActiveCandidate(
        IReadOnlyList<CraftingConsumableCandidate> catalog,
        CraftingConsumableKind kind,
        TimeSpan minimumRemaining)
    {
        var statusId = kind == CraftingConsumableKind.Food ? FoodStatusId : MedicineStatusId;
        var status = _objectTable.LocalPlayer?.StatusList.FirstOrDefault(entry =>
            entry.StatusId == statusId && entry.RemainingTime >= minimumRemaining.TotalSeconds);
        if (status is null)
            return null;

        return catalog.FirstOrDefault(candidate =>
            candidate.Kind == kind && candidate.StatusParam == status.Param);
    }

    /// <summary>Apply the mission's exact selections without global auto-selection or restocking.</summary>
    public async Task<string?> PrepareMissionAsync(uint food, bool foodHq, uint medicine, bool medicineHq,
        CancellationToken ct)
    {
        if (food == 0 && medicine == 0)
            return null;

        var selected = new List<CraftingConsumableCandidate>();
        foreach (var (id, hq, kind) in new[]
        {
            (food, foodHq, CraftingConsumableKind.Food),
            (medicine, medicineHq, CraftingConsumableKind.Medicine),
        })
        {
            if (id == 0)
                continue;
            var item = _dataManager.GetExcelSheet<Item>().GetRowOrDefault(id);
            if (item == null || item.Value.ItemAction.ValueNullable is not { } action)
                return $"无法读取食药物品 {id}。";
            var values = hq ? action.DataHQ : action.Data;
            if (values[0] != StatusId(kind) || values[1] == 0 || (hq && !item.Value.CanBeHq))
                return $"物品 {id} 的类型或 HQ 设置不匹配。";
            selected.Add(new CraftingConsumableCandidate(id, item.Value.Name.ToString(), kind, hq, [],
                checked((ushort)(values[1] + (hq ? 10000 : 0)))));
        }

        // Check the entire pair before spending even the first item.
        var missing = await _framework.Run(() =>
        {
            var available = ReadAvailableCandidates(selected);
            return selected.FirstOrDefault(c => !HasConfirmedStatus(c) && !available.Contains(c));
        }, ct).ConfigureAwait(false);
        if (missing != null)
            return $"背包中缺少 {FormatCandidate(missing)}，请补充或修改宇宙制作设置。";

        foreach (var candidate in selected)
        {
            ct.ThrowIfCancellationRequested();
            if (await _framework.Run(() => HasConfirmedStatus(candidate), ct).ConfigureAwait(false))
                continue;
            var result = await UseAndConfirmAsync(candidate, ct).ConfigureAwait(false);
            if (!result.Success)
                return result.Detail;
        }

        // Let the final item animation and the following PlayerState update settle.
        await CraftActionThrottle.WaitForAnimationLockAsync(ct).ConfigureAwait(false);
        await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        // The first buff could expire while waiting for a medicine cooldown.
        var lost = await _framework.Run(() => selected.FirstOrDefault(c => !HasConfirmedStatus(c)), ct)
            .ConfigureAwait(false);
        return lost == null ? null : $"开工前未检测到 {FormatCandidate(lost)} 的对应效果。";
    }

    private async Task<CraftingConsumablePreparationResult> UseAndConfirmAsync(
        CraftingConsumableCandidate candidate,
        CancellationToken cancellationToken)
    {
        var actionItemId = candidate.ItemId + (candidate.IsHq ? HqItemActionOffset : 0);
        var readyTimeout = CraftingConsumableUsePolicy.GetReadyTimeout(candidate.Kind);
        // Food and medicine are refused on a mount.
        await MountGuard.EnsureDismountedAsync(_framework, _condition, _log, $"Consumable {candidate.ItemId}", cancellationToken).ConfigureAwait(false);
        CraftingConsumableUseResult result;
        try
        {
            result = await CraftingConsumableUseCoordinator.ExecuteAsync(
                    readState: ct => _framework.Run(
                        () => ReadActionState(candidate, actionItemId), ct),
                    tryUse: async ct =>
                    {
                        var accepted = await _framework.Run(() => UseItem(actionItemId), ct)
                            .ConfigureAwait(false);
                        if (!accepted)
                        {
                            _log.Debug(
                                $"[Consumables] UseAction temporarily refused {FormatCandidate(candidate)}; "
                                + "waiting for the next usable state.");
                        }

                        return accepted;
                    },
                    delay: static (duration, ct) => Task.Delay(duration, ct),
                    pollInterval: PollInterval,
                    maxUsePolls: CraftingConsumableUsePolicy.GetReadyPollLimit(
                        candidate.Kind,
                        PollInterval),
                    maxConfirmationPolls: StatusConfirmationPollLimit,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error(ex, $"[Consumables] UseAction outcome is unknown for item {candidate.ItemId}.");
            return CraftingConsumablePreparationResult.Failed(
                $"无法确认 {FormatCandidate(candidate)} 是否用上：{ex.Message}");
        }

        if (result.Success)
        {
            _log.Information(
                $"[Consumables] Confirmed {FormatCandidate(candidate)} status "
                + $"after {result.UseAttempts} use attempt(s).");
            return CraftingConsumablePreparationResult.Ready(
                $"已确认 {FormatCandidate(candidate)} 生效",
                changed: result.Accepted);
        }

        if (!result.Accepted)
        {
            var reason = result.UseAttempts == 0
                ? $"{readyTimeout.TotalSeconds:0} 秒内一直不能使用"
                : $"{readyTimeout.TotalSeconds:0} 秒内被游戏拒绝 {result.UseAttempts} 次";
            return CraftingConsumablePreparationResult.Failed(
                $"{FormatCandidate(candidate)} {reason}；最后状态：{result.Detail}");
        }

        return CraftingConsumablePreparationResult.Failed(
            $"{FormatCandidate(candidate)} 已使用，但没看到对应的状态效果 "
            + $"{StatusId(candidate.Kind)}/{candidate.StatusParam}；"
            + $"最后状态：{result.Detail}");
    }

    private unsafe CraftingConsumableActionState ReadActionState(
        CraftingConsumableCandidate candidate,
        uint actionItemId)
    {
        var confirmed = HasConfirmedStatus(candidate);
        var player = _objectTable.LocalPlayer;
        var manager = ActionManager.Instance();
        var betweenAreas = _condition[ConditionFlag.BetweenAreas]
            || _condition[ConditionFlag.BetweenAreas51];
        var occupied = IsOccupied();
        var crafting = _condition[ConditionFlag.Crafting]
            && !_condition[ConditionFlag.PreparingToCraft];
        var inCombat = _condition[ConditionFlag.InCombat];
        var animationLock = manager == null ? float.PositiveInfinity : manager->AnimationLock;
        var actionStatus = manager == null
            ? uint.MaxValue
            : manager->GetActionStatus(ActionType.Item, actionItemId);
        var recastRemaining = manager == null
            ? float.PositiveInfinity
            : Math.Max(
                0f,
                manager->GetRecastTime(ActionType.Item, actionItemId)
                - manager->GetRecastTimeElapsed(ActionType.Item, actionItemId));
        var playerReady = player is { IsTargetable: true };
        var canUse = !confirmed
            && playerReady
            && !betweenAreas
            && !occupied
            && !crafting
            && !inCombat
            && animationLock <= 0f
            && actionStatus == 0;

        return new CraftingConsumableActionState(
            canUse,
            confirmed,
            $"PlayerReady={playerReady}, BetweenAreas={betweenAreas}, Occupied={occupied}, "
            + $"Crafting={crafting}, InCombat={inCombat}, AnimationLock={animationLock:0.000}, "
            + $"ActionStatus={actionStatus}, RecastRemaining={recastRemaining:0.000}s");
    }

    private static unsafe bool UseItem(uint actionItemId)
    {
        var manager = ActionManager.Instance();
        return manager != null
            && manager->UseAction(ActionType.Item, actionItemId, extraParam: 65535);
    }

    private bool HasConfirmedStatus(CraftingConsumableCandidate candidate)
        => _objectTable.LocalPlayer?.StatusList.Any(status =>
            status.StatusId == StatusId(candidate.Kind)
            && status.Param == candidate.StatusParam
            && status.RemainingTime > 0) == true;

    private bool IsOccupied()
        => _condition[ConditionFlag.Occupied]
        || _condition[ConditionFlag.Occupied30]
        || _condition[ConditionFlag.Occupied33]
        || _condition[ConditionFlag.Occupied38]
        || _condition[ConditionFlag.Occupied39]
        || _condition[ConditionFlag.OccupiedInCutSceneEvent]
        || _condition[ConditionFlag.OccupiedInQuestEvent]
        || _condition[ConditionFlag.OccupiedInEvent]
        || _condition[ConditionFlag.OccupiedSummoningBell];

    private static int PollCount(TimeSpan timeout)
        => Math.Max(1, checked((int)Math.Ceiling(timeout.TotalMilliseconds / PollInterval.TotalMilliseconds)));

    private static uint StatusId(CraftingConsumableKind kind)
        => kind == CraftingConsumableKind.Food ? FoodStatusId : MedicineStatusId;

    private static string FormatCandidate(CraftingConsumableCandidate candidate)
        => $"{candidate.Name}{(candidate.IsHq ? " HQ" : string.Empty)} （物品 {candidate.ItemId}）";

    private sealed record PreparationSelection(
        CraftingConsumableDecision Food,
        CraftingConsumableDecision Medicine);
}
