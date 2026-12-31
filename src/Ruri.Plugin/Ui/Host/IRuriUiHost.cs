using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Ruri.Core.Catalog;
using Ruri.Core.Crafting;
using Ruri.Core.Integrations;
using Ruri.Core.Interfaces;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Planning;
using Ruri.Ui.Policy;

namespace Ruri.Ui.Host;

/// <summary>Item icon textures (game icons in game, generated tiles offline).</summary>
internal interface IItemIconSource : IDisposable
{
    /// <summary>Returns false while the icon is missing or still loading; callers draw a placeholder.</summary>
    bool TryGetIcon(uint iconId, bool hq, out ImTextureID texture);
}

/// <summary>
/// Everything the Ruri windows need from the plugin. Members mirror <c>RuriPlugin</c> one to
/// one (the in-game adapter only forwards), so business behaviour stays in the plugin and
/// the windows can be rendered offline by the preview harness with a fake host.
/// </summary>
internal interface IRuriUiHost
{
    // ---- Modules / identity ----
    /// <summary>
    /// Records gear-set stat estimates for crafting jobs with no live stats yet, so the plan
    /// check can simulate them. No-op in the offline preview.
    /// </summary>
    System.Threading.Tasks.Task RefreshGearsetCrafterStatsAsync(System.Threading.CancellationToken cancellationToken)
        => System.Threading.Tasks.Task.CompletedTask;

    /// <summary>练级 / 票据 services; null in the offline preview or when the hub failed to start.</summary>
    Ruri.ProgressionRuns.ProgressionHub? Progression => null;

    /// <summary>任务 page services; null when the hub failed to start.</summary>
    IQuestBoard? Quests => null;

    /// <summary>无人岛 page services; null when the hub failed to start.</summary>
    IIslandBoard? Island => null;

    /// <summary>NPC shop index for the source pickers; empty in the offline preview.</summary>
    IVendorCatalog VendorCatalog => Ruri.Core.Catalog.VendorCatalog.Empty;

    /// <summary>Opens ruri's own cosmic exploration window (src/Ruri.Cosmic).</summary>
    void OpenCosmicWindow() { }

    /// <summary>Opens the cosmic window on one of its pages ("missions", "misc", "deps", ...).</summary>
    void OpenCosmicPage(string page) => OpenCosmicWindow();

    /// <summary>Stops the cosmic engine if it is running.</summary>
    void StopCosmic() { }

    /// <summary>Snapshot of the cosmic module for the main window; null when the module did not load.</summary>
    CosmicUiStatus? CosmicStatus => null;

    /// <summary>Version of the running plugin.</summary>
    Version PluginVersion => typeof(IRuriUiHost).Assembly.GetName().Version ?? new Version(0, 0);

    /// <summary>Which of these quests the character has completed; null when that cannot be read now.</summary>
    Task<IReadOnlySet<uint>?> ReadCompletedQuestsAsync(IReadOnlyCollection<uint> quests, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlySet<uint>?>(null);

    // ---- Operation ownership ----
    bool IsOperationRunning { get; }
    string? ActiveOperationName { get; }
    PluginOperationKind? ActiveOperationKind { get; }
    bool TryStartOperation(string operationName, Func<CancellationToken, Task> operation);
    bool TryStartOperation(string operationName, PluginOperationKind kind, Func<CancellationToken, Task> operation);
    void CancelActiveOperation();
    void TriggerEmergencyStop(string reason);

    /// <summary>Watchdog snapshot of the active operation (phase, progress age, stopping, stalled); null when idle.</summary>
    PluginOperationStatus? ActiveOperationStatus { get; }

    /// <summary>Last operation force-released after ignoring a stop request, if any.</summary>
    AbandonedOperationInfo? LastAbandonedOperation { get; }

    /// <summary>Resets the emergency-stop latch unless an active or abandoned operation is still alive.</summary>
    bool TryAcknowledgeEmergencyStop(out string? blockedReason);

    /// <summary>How many of the eight crafting jobs have recorded stats for the current character.</summary>
    int KnownCrafterJobCount { get; }

    // ---- Game data ----
    bool IsRecipeDataReady { get; }
    bool IsItemCatalogReady { get; }
    PluginDataInitializationState DataInitializationState { get; }
    string? DataInitializationError { get; }
    bool TryRetryDataInitialization();
    ICraftStateObserver CraftStateObserver { get; }
    IInventoryProvider InventoryProvider { get; }

    // ---- Integrations ----
    IntegrationStatus GatherBuddyStatus { get; }

    /// <summary>Built-in gathering engine settings; null when GatherBuddyReborn is the provider.</summary>
    GatheringSettings? GatheringSettings { get; }

    void SaveGatheringSettings(GatheringSettings settings);

    /// <summary>Crafting food/medicine variants for the settings picker; null while loading.</summary>
    IReadOnlyList<CraftingConsumableCandidate>? CraftingConsumableCatalog => null;
    IntegrationStatus VnavmeshStatus { get; }
    IntegrationStatus FishingStatus { get; }
    IntegrationStatus OmniToolboxStatus { get; }
    QuestAutomationStatus QuestionableStatus { get; }

    /// <summary>Quest leveling can run (ruri's quest engine or Questionable).</summary>
    bool LevelingAvailable { get; }
    IntegrationStatus PromeRotationStatus => IntegrationStatus.Unavailable("PromeRotation", "未探测");
    IntegrationStatus LifestreamStatus => IntegrationStatus.Unavailable("Lifestream", "未探测");
    IntegrationStatus AutoRetainerStatus => IntegrationStatus.Unavailable("AutoRetainer", "未探测");
    /// <summary>Current ClassJob row of the local player (draw thread), 0 when unknown.</summary>
    uint CurrentClassJobId { get; }
    Task ProbeExternalIntegrationsAsync(CancellationToken cancellationToken = default);

    // ---- Orders / execution ----
    OrchestrationResult? LastOrderResult { get; }
    OrderExecutionMetricsSnapshot OrderMetrics { get; }
    IOperationModeRunnerRegistry OperationModeRunners { get; }
    /// <summary>Live plan-step executors the plan check probes; null in the offline preview.</summary>
    Ruri.Core.Execution.IPlanStepExecutorRegistry? StepExecutors => null;

    Task<PreparedOrderStrategy> PrepareOrderStrategyAsync(
        string json,
        InventorySnapshot? inventory = null,
        CancellationToken cancellationToken = default,
        bool forceMarketRefresh = false,
        bool allowStaleQuotes = true);

    Task<OperationModeResult> ExecutePreparedOrderStrategyAsync(PreparedOrderStrategy prepared, CancellationToken cancellationToken);

    Task<OperationModeResult> ExecutePerpetualOrderModeAsync(string json, CancellationToken cancellationToken);

    /// <summary>Profit page: material costs, product sale prices, profit and time for these orders.</summary>
    Task<Ruri.Planning.Market.ProfitAnalysis> AnalyzeProfitAsync(string json, bool forceRefresh, CancellationToken cancellationToken)
        => Task.FromResult(Ruri.Planning.Market.ProfitAnalysis.Failed("当前环境不能计算收益。"));

    QuickProductionStartResult TryStartQuickProduction(
        ItemCatalogEntry? item,
        int quantity,
        bool targetInventory,
        bool hq,
        bool collectable,
        uint? preferredRecipeId,
        Func<OrderImport, CancellationToken, Task> execute,
        OrderSourceIntent sourceIntent = OrderSourceIntent.Automatic,
        string? fishingPresetName = null);

    DirectPurchaseStartResult TryStartDirectPurchase(
        ItemCatalogEntry? item,
        int quantity,
        bool hq,
        int maxUnitPrice,
        Action<ExternalRunResult> completed);

    void SaveConfiguration();

    // ---- Presets ----
    List<LocalPreset> Presets { get; set; }
    void SavePresets();

    // ---- Solver macro cache ----
    IReadOnlyList<SolverMacroEntry> LoadSolverMacros() => Array.Empty<SolverMacroEntry>();
    void SaveSolverMacros(IReadOnlyList<SolverMacroEntry> macros) { }

    // ---- Craft outcome log (diagnostics) ----
    IReadOnlyList<CraftOutcomeRecord> LoadCraftOutcomes() => Array.Empty<CraftOutcomeRecord>();
    void SaveCraftOutcomes(IReadOnlyList<CraftOutcomeRecord> records) { }

    // ---- SirenCraft solver tuning ----
    void ApplySirenCraftTuning(SirenCraftTuningSettings settings) { }

    // ---- Delivery ----
    IPlayerDeliveryService PlayerDeliveryService { get; }
    IRetainerListingService RetainerListingService { get; }
    bool AutoTradeConfirmEnabled { get; set; }
    bool TryStartDelivery(PresetDocument preset, NearbyPlayer target, out string? error);
    bool TryStartRetainerListing(PresetDocument preset, out string? error);
    bool TryStartRetainerListing(IReadOnlyList<RetainerListingLine> lines, out string? error);
}
