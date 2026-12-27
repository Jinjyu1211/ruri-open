using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Catalog;
using Ruri.Core.Execution;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Leveling;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Core.Progression;

namespace Ruri.ProgressionRuns;

/// <summary>Start/stop of ruri's cosmic module for the leveling runner (framework-thread safe).</summary>
internal interface ICosmicLevelingControl
{
    /// <summary>Null when cosmic can start for the current job; otherwise the reason.</summary>
    Task<string?> CanStartAsync(CancellationToken cancellationToken);

    Task<bool> StartLevelingAsync(CancellationToken cancellationToken);

    Task<bool> IsRunningAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Stops cosmic. Graceful: lets the current mission finish (up to <paramref name="graceTimeout"/>)
    /// so no synthesis is left open; otherwise (emergency stop, cancel) stops right away.
    /// </summary>
    Task StopAsync(string reason, bool graceful, TimeSpan graceTimeout, CancellationToken cancellationToken);

    /// <summary>True while the player stands on a cosmic exploration planet.</summary>
    Task<bool> InCosmicTerritoryAsync(CancellationToken cancellationToken);

    /// <summary>True while a mission is accepted: leaving the planet gives it up and breaks the gold chain.</summary>
    Task<bool> HasMissionAsync(CancellationToken cancellationToken);

    /// <summary>Research state of all eleven jobs and what the engine is doing (null when cosmic is not loaded).</summary>
    /// <param name="onlyJob">Read research for this job only (0 = all eleven).</param>
    Task<CosmicRelicSnapshot?> ReadRelicAsync(byte onlyJob, CancellationToken cancellationToken);

    /// <summary>
    /// Starts cosmic in research mode for the current job with automatic research turn-in on and
    /// Stylist off (ruri equips the new tool itself); the owner's settings come back on stop.
    /// </summary>
    Task<bool> StartResearchAsync(CancellationToken cancellationToken);
}

/// <summary>One read of the cosmic tool state for the 肝武 page and runner.</summary>
internal sealed record CosmicRelicSnapshot(
    uint TerritoryId,
    string? PlanetName,
    byte PlanetCap,
    byte CurrentJob,
    IReadOnlyList<Ruri.Cosmic.Logic.RelicJob> Jobs,
    bool Running,
    string Status,
    string? Mission,
    string? LastStopReason);

/// <summary>
/// Shared services for the 练级 / 票据 pages: game reads, client catalogs (built once in the
/// background) and the order / gathering / purchase / quest / cosmic entry points the runners use.
/// </summary>
internal sealed partial class ProgressionHub
{
    private static readonly JsonSerializerOptions OrderJson = new() { WriteIndented = false };

    private readonly ProgressionGame _game;
    private readonly IDataManager _data;
    private readonly IPluginLog _log;
    private readonly Func<string, CancellationToken, Task<OperationModeResult>> _runOrders;
    private readonly Func<IExternalGatheringService?> _gathering;
    private readonly Func<IExternalPurchaseService?> _purchase;
    private readonly Func<INavigator?> _navigator;
    private readonly IOmniNpcPurchaseBridge? _npcShop;
    private readonly IQuestAutomationService _questionable;
    private readonly ILevelingGameService _jobs;
    private readonly ICosmicLevelingControl _cosmic;
    private readonly IVendorCatalog _vendors;
    private readonly ICrafterGearCatalog _gear;
    private readonly Task<ProgressionCatalogs> _catalogTask;

    public ProgressionHub(
        ProgressionGame game,
        IDataManager data,
        IPluginLog log,
        Func<string, CancellationToken, Task<OperationModeResult>> runOrders,
        Func<IExternalGatheringService?> gathering,
        Func<IExternalPurchaseService?> purchase,
        Func<INavigator?> navigator,
        IQuestAutomationService questionable,
        ILevelingGameService jobs,
        ICosmicLevelingControl cosmic,
        IVendorCatalog vendors,
        ICrafterGearCatalog gear,
        IOmniNpcPurchaseBridge? npcShop = null)
    {
        _npcShop = npcShop;
        _game = game;
        _data = data;
        _log = log;
        _runOrders = runOrders;
        _gathering = gathering;
        _purchase = purchase;
        _navigator = navigator;
        _questionable = questionable;
        _jobs = jobs;
        _cosmic = cosmic;
        _vendors = vendors;
        _gear = gear;
        Book = ClassQuestBook.LoadEmbedded();
        var questIds = Book.All.Select(static quest => quest.QuestId).ToArray();
        _catalogTask = Task.Run(() =>
        {
            try
            {
                var built = ProgressionCatalogBuilder.Build(data.Excel, questIds);
                _log.Information($"[Progression] Catalogs: {built.Exchanges.Offers.Count} exchanges, "
                                 + $"{built.Collectables.Entries.Count} collectables, {built.GatheringLog.Count} log entries.");
                return built;
            }
            catch (Exception ex)
            {
                _log.Error(ex, "[Progression] Catalog build failed.");
                CatalogError = $"读取游戏数据失败：{ex.Message}";
                return ProgressionCatalogs.Empty;
            }
        });
    }

    public ClassQuestBook Book { get; }

    public ProgressionGame Game => _game;

    public string? CatalogError { get; private set; }

    /// <summary>Empty until the background build finished.</summary>
    public ProgressionCatalogs Catalogs => _catalogTask.IsCompletedSuccessfully ? _catalogTask.Result : ProgressionCatalogs.Empty;

    public bool CatalogsReady => _catalogTask.IsCompleted;

    public Task<ProgressionCatalogs> CatalogsAsync() => _catalogTask;

    // ---- UI-visible run state (written by runners, read by the UI) ----

    private volatile string _status = "空闲";
    public string Status => _status;

    private volatile IReadOnlyList<CurrencyBalance> _balances = [];
    public IReadOnlyList<CurrencyBalance> Balances => _balances;

    public DateTimeOffset? BalancesReadAt { get; private set; }

    internal void Report(string text)
    {
        _status = text;
        OperationProgress.Report(text);
        _log.Information($"[Progression] {text}");
    }

    // ---- currencies ----

    /// <summary>Scrips plus every tomestone the tomestone exchange still uses.</summary>
    public IReadOnlyList<(uint ItemId, string Name, CurrencyKind Kind, int Cap, bool WeeklyLimited)> CurrencyDefinitions()
    {
        var list = new List<(uint, string, CurrencyKind, int, bool)>
        {
            (ScripIds.PurpleCrafter, ScripIds.Name(ScripIds.PurpleCrafter), CurrencyKind.Scrip, ScripIds.Cap, false),
            (ScripIds.OrangeCrafter, ScripIds.Name(ScripIds.OrangeCrafter), CurrencyKind.Scrip, ScripIds.Cap, false),
            (ScripIds.PurpleGatherer, ScripIds.Name(ScripIds.PurpleGatherer), CurrencyKind.Scrip, ScripIds.Cap, false),
            (ScripIds.OrangeGatherer, ScripIds.Name(ScripIds.OrangeGatherer), CurrencyKind.Scrip, ScripIds.Cap, false),
        };
        var items = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        foreach (var row in _data.GetExcelSheet<Lumina.Excel.Sheets.TomestonesItem>())
        {
            // Tomestones index 1 = poetics, 2 = the weekly-capped current one, 3+ = the
            // uncapped current one(s); 0 = retired.
            var index = row.Tomestones.RowId;
            if (index == 0 || row.Item.RowId == 0)
                continue;
            var name = items.GetRowOrDefault(row.Item.RowId)?.Name.ExtractText() ?? row.Item.RowId.ToString();
            list.Add((row.Item.RowId, name, CurrencyKind.Tomestone, 2000, index == 2));
        }

        return list;
    }

    public async Task<IReadOnlyList<CurrencyBalance>> RefreshBalancesAsync(CancellationToken cancellationToken)
    {
        var balances = await _game.ReadCurrenciesAsync(CurrencyDefinitions(), cancellationToken).ConfigureAwait(false);
        _balances = balances;
        BalancesReadAt = DateTimeOffset.UtcNow;
        return balances;
    }

    public int Balance(uint itemId) => _balances.FirstOrDefault(balance => balance.ItemId == itemId)?.Count ?? 0;

    // ---- shared steps ----

    private async Task SwitchJobAsync(uint jobId, CancellationToken cancellationToken)
    {
        if (await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false) == jobId)
            return;
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        Report($"切换到{JobNames.Name(jobId)}");
        // The job's set may have lost its main hand (a cosmic tool upgraded into a new item): the game
        // then offers to replace it, which GearsetReplacePromptHandler accepts.
        var (setId, mainHandMissing) = await _game.FindGearsetAsync(jobId, cancellationToken).ConfigureAwait(false);
        var savedTool = await ReadSavedToolAsync(setId, cancellationToken).ConfigureAwait(false);
        var result = await _jobs.SwitchJobAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (setId >= 0 && mainHandMissing
            && await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false) == jobId
            && (await _game.ReadMainHandsAsync(cancellationToken).ConfigureAwait(false)).Item1 != 0)
        {
            // The game offered the job's other main hand and ruri accepted it: wear the right one,
            // and keep it in the set when it is the saved tool's upgrade.
            await PutOnToolAsync(jobId, savedTool, cancellationToken).ConfigureAwait(false);
            await KeepToolUpgradeAsync(jobId, setId, savedTool, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (result.Disposition != Ruri.Core.Automation.AutomationDisposition.Completed
            && setId >= 0 && JobNames.IsCrafter(jobId) | JobNames.IsGatherer(jobId)
            && await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false) != jobId)
        {
            // The game refused the set (its main hand item may be gone without the flag being set
            // yet): fall back to putting the tool on directly.
            _log.Warning($"[Progression] Gear set {setId + 1} did not switch to {JobNames.Name(jobId)} ({result.Detail}); equipping the tool directly.");
            if (await RepairSetMainHandAsync(jobId, setId, savedTool, cancellationToken).ConfigureAwait(false))
                return;
        }

        if (result.Disposition != Ruri.Core.Automation.AutomationDisposition.Completed
            && await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false) != jobId)
            throw new ProgressionException(result.Detail ?? $"切换到{JobNames.Name(jobId)}失败：请为该职业保存一个套装。");
        var (mainHand, _) = await _game.ReadMainHandsAsync(cancellationToken).ConfigureAwait(false);
        if (mainHand == 0 && (JobNames.IsCrafter(jobId) || JobNames.IsGatherer(jobId)))
        {
            await PutOnToolAsync(jobId, savedTool, cancellationToken).ConfigureAwait(false);
            await KeepToolUpgradeAsync(jobId, setId, savedTool, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Puts the job's tool on directly (switching the job) and wears the rest of the set; saves only a tool upgrade.</summary>
    private async Task<bool> RepairSetMainHandAsync(uint jobId, int setId, uint savedTool, CancellationToken cancellationToken)
    {
        if (!await PutOnToolAsync(jobId, savedTool, cancellationToken).ConfigureAwait(false))
            return false;
        await _game.EquipGearsetAsync(setId, cancellationToken).ConfigureAwait(false);
        await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
        var (worn, _) = await _game.ReadMainHandsAsync(cancellationToken).ConfigureAwait(false);
        // The replacement the game chose itself is not necessarily the upgraded tool.
        if (worn == 0 || worn != savedTool)
            await PutOnToolAsync(jobId, savedTool, cancellationToken).ConfigureAwait(false);
        await KeepToolUpgradeAsync(jobId, setId, savedTool, cancellationToken).ConfigureAwait(false);
        return true;
    }

    // ---- a gear set's lost main hand ----

    /// <summary>The item a gear set (0-based) has saved as its main hand, 0 = unknown.</summary>
    public Func<int, CancellationToken, Task<uint>>? GearsetMainHand { get; set; }

    private IReadOnlyList<IReadOnlyList<uint>>? _cosmicToolChains;

    private async Task<uint> ReadSavedToolAsync(int setId, CancellationToken cancellationToken)
    {
        if (setId < 0 || GearsetMainHand is not { } read)
            return 0;
        try
        {
            return await read(setId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _log.Warning($"[Progression] Gear set {setId + 1} not readable: {ex.Message}");
            return 0;
        }
    }

    /// <summary>The tools that are the saved one's upgraded form (none while the saved one still exists).</summary>
    private async Task<IReadOnlyList<uint>> ToolUpgradesAsync(uint jobId, uint savedTool, IReadOnlyList<uint> tools, CancellationToken cancellationToken)
    {
        if (savedTool == 0 || tools.Count == 0)
            return [];
        try
        {
            var owned = (await _game.ReadOwnedAsync(cancellationToken).ConfigureAwait(false)).Select(static s => s.ItemId).ToHashSet();
            if (owned.Contains(savedTool))
                return [];
            _cosmicToolChains ??= _data.GetExcelSheet<Lumina.Excel.Sheets.WKSCosmoToolClass>()
                .Select(static row => (IReadOnlyList<uint>)row.Stages.Select(static s => s.Item.RowId).Where(static id => id != 0).ToArray())
                .Where(static chain => chain.Count > 1).ToArray();
            IReadOnlyList<uint> Matching(IEnumerable<IReadOnlyList<uint>> chains)
                => tools.Where(id => ToolLinePolicy.IsUpgrade(savedTool, ItemName(savedTool), id, ItemName(id), owned, chains)).ToArray();
            var found = Matching(_cosmicToolChains);
            foreach (var line in Enum.GetValues<Ruri.Core.Relic.RelicLine>())
            {
                if (found.Count > 0)
                    break;
                var catalog = await RelicCatalogAsync(line).ConfigureAwait(false);
                found = Matching([catalog.StagesFor(jobId).SelectMany(static s => new[] { s.FromTool, s.ToTool }).Where(static id => id != 0).Distinct().ToArray()]);
            }

            return found;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _log.Warning($"[Progression] Tool upgrade check failed, nothing is saved: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Wears the upgraded form of the set's tool, or the best tool the job can use; the set is not
    /// touched. True when the job wears a tool of its own afterwards.
    /// </summary>
    private async Task<bool> PutOnToolAsync(uint jobId, uint savedTool, CancellationToken cancellationToken)
    {
        var level = (await _game.ReadJobLevelsAsync([jobId], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(jobId);
        var (worn, candidates) = await _game.ReadMainHandsAsync(cancellationToken).ConfigureAwait(false);
        var items = _data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        int ItemLevel(uint id) => items.GetRowOrDefault(id) is { } row ? (int)row.LevelItem.RowId : 0;
        var usable = candidates.Append(worn).Distinct()
            .Where(id => items.GetRowOrDefault(id) is { } row && row.EquipSlotCategory.ValueNullable?.MainHand == 1
                         && row.LevelEquip <= level && row.ClassJobCategory.ValueNullable is { } category && Allows(category, (byte)jobId))
            .ToArray();
        var upgrades = await ToolUpgradesAsync(jobId, savedTool, usable, cancellationToken).ConfigureAwait(false);
        var best = (upgrades.Count > 0 ? upgrades : usable).OrderByDescending(ItemLevel).ThenByDescending(id => id == worn).FirstOrDefault();
        if (best == 0)
            return false;
        if (best != worn && !await _game.EquipAsync(best, Ruri.Core.Catalog.GearSlot.MainHand, 0, cancellationToken).ConfigureAwait(false))
        {
            _log.Warning($"[Progression] Could not equip {ItemName(best)} for {JobNames.Name(jobId)}.");
            return false;
        }

        // The job changes a moment after its tool is on.
        for (var i = 0; i < 20 && await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false) != jobId; i++)
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        return await _game.ReadCurrentJobAsync(cancellationToken).ConfigureAwait(false) == jobId;
    }

    /// <summary>Saves the worn tool into the set when it is the saved tool's upgrade; otherwise only tells the player.</summary>
    private async Task KeepToolUpgradeAsync(uint jobId, int setId, uint savedTool, CancellationToken cancellationToken)
    {
        var (worn, _) = await _game.ReadMainHandsAsync(cancellationToken).ConfigureAwait(false);
        if (setId < 0 || worn == 0 || worn == savedTool)
            return;
        var name = JobNames.Name(jobId);
        if ((await ToolUpgradesAsync(jobId, savedTool, [worn], cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            Report($"{name} 先用 {ItemName(worn)}；套装 {setId + 1} 存的是{(savedTool == 0 ? "空的主手" : $" {ItemName(savedTool)}")}，没有改套装（要换就自己保存一次套装）");
            return;
        }

        var kept = await _game.SaveGearsetAsync(setId, cancellationToken).ConfigureAwait(false);
        Report($"{name} 的套装 {setId + 1} 主手 {ItemName(savedTool)} 已升级成 {ItemName(worn)}{(kept ? "，套装已保存" : "，但套装没存（有其他部件没穿上）")}");
    }

    /// <summary>Wears the job's tool (see <see cref="PutOnToolAsync"/>) and keeps it in the job's set only when it is an upgrade of the saved one.</summary>
    internal async Task<bool> WearJobToolAsync(uint jobId, CancellationToken cancellationToken)
    {
        var (setId, _) = await _game.FindGearsetAsync(jobId, cancellationToken).ConfigureAwait(false);
        var savedTool = await ReadSavedToolAsync(setId, cancellationToken).ConfigureAwait(false);
        if (!await PutOnToolAsync(jobId, savedTool, cancellationToken).ConfigureAwait(false))
            return false;
        await KeepToolUpgradeAsync(jobId, setId, savedTool, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// An open recipe notebook keeps the crafting stance, and the game refuses gear set changes
    /// in it (the order pipeline equips the job's gear set first).
    /// </summary>
    private async Task LeaveCraftingStanceAsync(CancellationToken cancellationToken)
    {
        if (!await _game.IsCraftingStanceAsync(cancellationToken).ConfigureAwait(false))
            return;
        await _game.CloseAddonAsync("RecipeNote", cancellationToken).ConfigureAwait(false);
        await _game.WaitIdleAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < 25 && await _game.IsCraftingStanceAsync(cancellationToken).ConfigureAwait(false); i++)
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Crafts through ruri's normal order pipeline (materials bought / gathered as configured).</summary>
    private async Task CraftAsync(uint itemId, uint recipeId, uint jobId, int quantity, bool hq, bool collectable, CancellationToken cancellationToken,
        IReadOnlyDictionary<uint, MaterialSourceType>? materialSources = null)
    {
        // Before anything is bought for it.
        if (await EnsureRecipeBookAsync(recipeId, cancellationToken).ConfigureAwait(false) is { } problem)
            throw new ProgressionException($"{ItemName(itemId)}：{problem}。");
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        var order = BuildOrder(itemId, recipeId, jobId, quantity, hq, collectable);
        if (materialSources is { Count: > 0 })
            order["MaterialSources"] = materialSources.ToDictionary(static pair => pair.Key, static pair => pair.Value);
        var json = JsonSerializer.Serialize(new[] { order }, OrderJson);
        var result = await _runOrders(json, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
            throw new ProgressionException($"制作 {ItemName(itemId)} ×{quantity} 失败：{result.Detail}");
    }

    /// <summary>
    /// Several crafts in one order run, so the planner buys all their materials in one
    /// purchase batch (one round of vendor trips) and then crafts them back to back.
    /// </summary>
    private async Task<(bool Success, string? Detail)> CraftManyAsync(
        IReadOnlyList<(uint ItemId, uint RecipeId, bool Collectable)> crafts, uint jobId, CancellationToken cancellationToken)
    {
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        var orders = crafts.Select(craft => BuildOrder(craft.ItemId, craft.RecipeId, jobId, 1, hq: false, craft.Collectable)).ToArray();
        var result = await _runOrders(JsonSerializer.Serialize(orders, OrderJson), cancellationToken).ConfigureAwait(false);
        return (result.Success, result.Detail);
    }

    private Dictionary<string, object?> BuildOrder(uint itemId, uint recipeId, uint jobId, int quantity, bool hq, bool collectable)
    {
        // Items that only exist as collectables (Studium / Wachumeqimeqi deliveries) are never an ordinary
        // order: without the flag the solver has no quality target and the copies come out worthless.
        collectable = collectable || IsAlwaysCollectable(itemId);
        var order = new Dictionary<string, object?>
        {
            ["Name"] = ItemName(itemId),
            ["ItemId"] = itemId,
            ["Quantity"] = quantity,
            ["HQ"] = hq && !collectable,
            ["Collectable"] = collectable,
            ["QuickSynth"] = false,
            ["SkipIfEnough"] = false,
            ["AmountMode"] = nameof(AmountMode.Absolute),
        };
        if (recipeId != 0)
            order["RecipeId"] = recipeId;
        if (jobId != 0)
        {
            // A job pin is only valid on an explicit craft order.
            order["ClassJobId"] = jobId;
            order["SourceIntent"] = nameof(OrderSourceIntent.Craft);
        }

        return order;
    }

    private bool IsAlwaysCollectable(uint itemId)
        => _data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(itemId)?.AlwaysCollectable ?? false;

    /// <summary>Debug: crafts an item as cheaply as possible.</summary>
    public async Task MakePlainAsync(uint itemId, int quantity, CancellationToken cancellationToken)
    {
        await LeaveCraftingStanceAsync(cancellationToken).ConfigureAwait(false);
        using var asIs = CraftInPlace.BeginAsIs();
        await CraftAsync(itemId, 0, 0, quantity, hq: false, collectable: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Debug: gathers collectables of one item where the game has them.</summary>
    public Task GatherCollectablesAsync(uint itemId, int quantity, int minimumCollectability, CancellationToken cancellationToken)
        => GatherAsync(itemId, quantity, true, minimumCollectability, cancellationToken);

    private async Task GatherAsync(uint itemId, int quantity, bool collectable, int minimumCollectability, CancellationToken cancellationToken)
    {
        var gathering = _gathering() ?? throw new ProgressionException("采集引擎不可用。");
        var result = await gathering.ExecuteGatherAsync(new GatherExecutionRequest(itemId, quantity)
        {
            Collectable = collectable,
            MinimumCollectability = minimumCollectability,
            // The runner decides where to go next (appraiser, next batch); no trip home in between.
            ReturnWhenDone = false,
        }, cancellationToken).ConfigureAwait(false);
        if (result.Disposition != ExternalRunDisposition.Completed)
            throw new ProgressionException($"采集 {ItemName(itemId)} ×{quantity} 失败：{result.Detail}", result.Deferred);
    }

    private async Task BuyAsync(uint itemId, int quantity, CancellationToken cancellationToken)
    {
        var purchase = _purchase() ?? throw new ProgressionException("Omni Toolbox 购买不可用。");
        var result = await purchase.ExecutePurchaseAsync(itemId, quantity, MaterialSourceType.Vendor, false, 0, cancellationToken)
            .ConfigureAwait(false);
        if (result.Disposition != ExternalRunDisposition.Completed)
            throw new ProgressionException($"从 NPC 购买 {ItemName(itemId)} ×{quantity} 失败：{result.Detail}");
    }

    internal string ItemName(uint itemId)
        => _data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(itemId)?.Name.ExtractText() ?? itemId.ToString();
}

/// <summary>A step of a progression run failed; the message is shown to the player.</summary>
internal sealed class ProgressionException(string message, bool deferred = false) : Exception(message)
{
    public bool Deferred { get; } = deferred;
}
