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

/// <summary>
/// In-game <see cref="IRuriUiHost"/>: forwards every member to <see cref="RuriPlugin"/>
/// unchanged. (Excluded from the offline preview harness, which supplies a fake host.)
/// </summary>
internal sealed class RuriPluginUiHost(RuriPlugin plugin) : IRuriUiHost
{
    public Ruri.ProgressionRuns.ProgressionHub? Progression => plugin.Progression;

    public IQuestBoard? Quests => plugin.Quests;

    public IIslandBoard? Island => plugin.Island;

    public System.Threading.Tasks.Task RefreshGearsetCrafterStatsAsync(System.Threading.CancellationToken cancellationToken)
        => plugin.RefreshGearsetCrafterStatsAsync(cancellationToken);

    public async Task<IReadOnlySet<uint>?> ReadCompletedQuestsAsync(IReadOnlyCollection<uint> quests, CancellationToken cancellationToken)
        => plugin.Progression is { } hub ? await hub.Game.ReadCompletedQuestsAsync(quests, cancellationToken).ConfigureAwait(false) : null;

    public IVendorCatalog VendorCatalog => plugin.VendorCatalog;

    public void OpenCosmicWindow() => plugin.OpenCosmicWindow();
    public void OpenCosmicPage(string page) => plugin.OpenCosmicPage(page);
    public void StopCosmic() => plugin.StopCosmic("用户在主窗口停止了宇宙探索");
    public CosmicUiStatus? CosmicStatus => plugin.CosmicStatus;

    public bool IsOperationRunning => plugin.IsOperationRunning;
    public string? ActiveOperationName => plugin.ActiveOperationName;
    public PluginOperationKind? ActiveOperationKind => plugin.ActiveOperationKind;

    public bool TryStartOperation(string operationName, Func<CancellationToken, Task> operation)
        => plugin.TryStartOperation(operationName, operation);

    public bool TryStartOperation(string operationName, PluginOperationKind kind, Func<CancellationToken, Task> operation)
        => plugin.TryStartOperation(operationName, kind, operation);

    public void CancelActiveOperation() => plugin.CancelActiveOperation();
    public void TriggerEmergencyStop(string reason) => plugin.TriggerEmergencyStop(reason);
    public PluginOperationStatus? ActiveOperationStatus => plugin.ActiveOperationStatus;
    public AbandonedOperationInfo? LastAbandonedOperation => plugin.LastAbandonedOperation;

    public bool TryAcknowledgeEmergencyStop(out string? blockedReason)
        => plugin.TryAcknowledgeEmergencyStop(out blockedReason);

    public int KnownCrafterJobCount => plugin.KnownCrafterJobCount;

    public bool IsRecipeDataReady => plugin.IsRecipeDataReady;
    public bool IsItemCatalogReady => plugin.IsItemCatalogReady;
    public PluginDataInitializationState DataInitializationState => plugin.DataInitializationState;
    public string? DataInitializationError => plugin.DataInitializationError;
    public bool TryRetryDataInitialization() => plugin.TryRetryDataInitialization();
    public ICraftStateObserver CraftStateObserver => plugin.CraftStateObserver;
    public IInventoryProvider InventoryProvider => plugin.InventoryProvider;

    public IntegrationStatus GatherBuddyStatus => plugin.GatherBuddyStatus;
    public GatheringSettings? GatheringSettings => plugin.GatheringSettings;
    public void SaveGatheringSettings(GatheringSettings settings) => plugin.SaveGatheringSettings(settings);
    public IReadOnlyList<CraftingConsumableCandidate>? CraftingConsumableCatalog => plugin.CraftingConsumableCatalog;
    public IntegrationStatus VnavmeshStatus => plugin.VnavmeshStatus;
    public IntegrationStatus FishingStatus => plugin.FishingStatus;
    public IntegrationStatus OmniToolboxStatus => plugin.OmniToolboxStatus;
    public QuestAutomationStatus QuestionableStatus => plugin.QuestionableStatus;

    public bool LevelingAvailable => plugin.LevelingAvailable;
    public Task<Ruri.Planning.Market.ProfitAnalysis> AnalyzeProfitAsync(string json, bool forceRefresh, CancellationToken cancellationToken)
        => plugin.AnalyzeProfitAsync(json, forceRefresh, cancellationToken);
    public IntegrationStatus PromeRotationStatus => plugin.PromeRotationStatus;
    public IntegrationStatus LifestreamStatus => plugin.LifestreamStatus;
    public IntegrationStatus AutoRetainerStatus => plugin.AutoRetainerStatus;
    public uint CurrentClassJobId => plugin.CurrentClassJobId;

    public Task ProbeExternalIntegrationsAsync(CancellationToken cancellationToken = default)
        => plugin.ProbeExternalIntegrationsAsync(cancellationToken);

    public OrchestrationResult? LastOrderResult => plugin.LastOrderResult;
    public OrderExecutionMetricsSnapshot OrderMetrics => plugin.OrderMetrics;
    public IOperationModeRunnerRegistry OperationModeRunners => plugin.OperationModeRunners;
    public Ruri.Core.Execution.IPlanStepExecutorRegistry? StepExecutors => plugin.StepExecutorRegistry;

    public Task<PreparedOrderStrategy> PrepareOrderStrategyAsync(
        string json,
        InventorySnapshot? inventory = null,
        CancellationToken cancellationToken = default,
        bool forceMarketRefresh = false,
        bool allowStaleQuotes = true)
        => plugin.PrepareOrderStrategyAsync(json, inventory, cancellationToken, forceMarketRefresh, allowStaleQuotes);

    public Task<OperationModeResult> ExecutePreparedOrderStrategyAsync(PreparedOrderStrategy prepared, CancellationToken cancellationToken)
        => plugin.ExecutePreparedOrderStrategyAsync(prepared, cancellationToken);

    public Task<OperationModeResult> ExecutePerpetualOrderModeAsync(string json, CancellationToken cancellationToken)
        => plugin.ExecutePerpetualOrderModeAsync(json, cancellationToken);

    public QuickProductionStartResult TryStartQuickProduction(
        ItemCatalogEntry? item,
        int quantity,
        bool targetInventory,
        bool hq,
        bool collectable,
        uint? preferredRecipeId,
        Func<OrderImport, CancellationToken, Task> execute,
        OrderSourceIntent sourceIntent = OrderSourceIntent.Automatic,
        string? fishingPresetName = null)
        => plugin.TryStartQuickProduction(
            item, quantity, targetInventory, hq, collectable, preferredRecipeId, execute, sourceIntent, fishingPresetName);

    public DirectPurchaseStartResult TryStartDirectPurchase(
        ItemCatalogEntry? item,
        int quantity,
        bool hq,
        int maxUnitPrice,
        Action<ExternalRunResult> completed)
        => plugin.TryStartDirectPurchase(item, quantity, hq, maxUnitPrice, completed);

    public void SaveConfiguration() => plugin.SaveConfiguration();

    public List<LocalPreset> Presets
    {
        get => plugin.Presets;
        set => plugin.Presets = value;
    }

    public void SavePresets() => plugin.SavePresets();

    public IReadOnlyList<SolverMacroEntry> LoadSolverMacros() => plugin.LoadSolverMacros();
    public void SaveSolverMacros(IReadOnlyList<SolverMacroEntry> macros) => plugin.SaveSolverMacros(macros);

    public IReadOnlyList<CraftOutcomeRecord> LoadCraftOutcomes() => plugin.LoadCraftOutcomes();
    public void SaveCraftOutcomes(IReadOnlyList<CraftOutcomeRecord> records) => plugin.SaveCraftOutcomes(records);

    public void ApplySirenCraftTuning(SirenCraftTuningSettings settings) => plugin.ApplySirenCraftTuning(settings);

    public IPlayerDeliveryService PlayerDeliveryService => plugin.PlayerDeliveryService;
    public IRetainerListingService RetainerListingService => plugin.RetainerListingService;

    public bool AutoTradeConfirmEnabled
    {
        get => plugin.AutoTradeAssistant.AutoConfirmEnabled;
        set => plugin.AutoTradeAssistant.AutoConfirmEnabled = value;
    }

    public bool TryStartDelivery(PresetDocument preset, NearbyPlayer target, out string? error)
        => plugin.TryStartDelivery(preset, target, out error);

    public bool TryStartRetainerListing(PresetDocument preset, out string? error)
        => plugin.TryStartRetainerListing(preset, out error);
    public bool TryStartRetainerListing(IReadOnlyList<RetainerListingLine> lines, out string? error)
        => plugin.TryStartRetainerListing(lines, out error);
}

/// <summary><see cref="IItemIconSource"/> over the shared <see cref="IconCache"/>.</summary>
internal sealed class IconCacheSource(IconCache cache) : IItemIconSource
{
    public bool TryGetIcon(uint iconId, bool hq, out ImTextureID texture)
    {
        var wrap = cache.TryGetWrap(iconId, hq);
        texture = wrap?.Handle ?? default;
        return wrap is not null;
    }

    public void Dispose() => cache.Dispose();
}
