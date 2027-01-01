using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Command;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Ruri.Core.Automation;
using Ruri.Core.Catalog;
using Ruri.Core.Execution;
using Ruri.Core.Crafting;
using Ruri.Core.Integrations;
using Ruri.Core.Leveling;
using Ruri.Core.Interfaces;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Core.Safety;
using Ruri.Core.Timing;
using Ruri.Adapters.Dalamud;
using Ruri.Crafting.Execution;
using Ruri.Crafting;
using Ruri.Crafting.Solvers;
using Ruri.Infrastructure.Market;
using Ruri.Infrastructure.History;
using Ruri.Planning;
using Ruri.Planning.Execution;
using Ruri.Planning.Market;
using Ruri.Modes;
using Ruri.Windows;

namespace Ruri;

/// <summary>
/// Main plugin entry point. Implements IDalamudPlugin.
/// Wires up all Core components with Dalamud adapter implementations.
/// </summary>
public sealed partial class RuriPlugin : IDalamudPlugin
{
    public string Name => "琉璃的宝石";
    public IProductionHistoryStore ProductionHistory => _productionHistoryStore;

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly ICommandManager _commandManager;
    private readonly RuriFileLog? _fileLog;
    private readonly QuestRuns.QuestEngineHost _questEngine;
    private readonly IPluginLog _log;
    private readonly IFramework _framework;

    // Core components (Dalamud-free)
    private readonly EmergencyStop _emergencyStop;
    private readonly SecurityGuard _securityGuard;
    private readonly OrderOrchestrator _orchestrator;

    // Adapter components (Dalamud-dependent)
    private readonly LuminaRecipeProvider _recipeProvider;
    private readonly DalamudInventoryProvider _inventoryProvider;
    private readonly IGameStateProvider _gameStateProvider;
    private CrafterStatsMemory? _crafterStats;
    private OmniToolboxWorldTravel? _omniWorldTravel;
    private Func<bool> _worldVisitActivitySync = static () => false;
    private int _crafterStatsSaveScheduled;
    private volatile bool _disposing;
    private readonly DalamudRepairService _repairService;
    private readonly DalamudMateriaExtractionService _materiaExtractionService;
    private volatile bool _materiaBetweenCraftsSuppressed;
    private readonly DalamudEquipmentAdvisor _equipmentAdvisor;
    private readonly DalamudExchangeService _exchangeService;
    private readonly PromeRotationIpcAdapter _promeRotationService;
    private readonly QuestionableIpcAdapter _questionableService;
    private readonly DalamudDesynthesisService _desynthesisService;
    private DalamudCraftingConsumableService? _craftingConsumables;
    private readonly AutoDutyIpcAdapter _expeditionService;
    private readonly LuminaItemCatalog _itemCatalog;
    private readonly DeferredVendorCatalog _vendorCatalog = new();
    private readonly DeferredCrafterGearCatalog _crafterGearCatalog = new();
    private readonly Dalamud.Plugin.Services.IDataManager _profitDataManager;
    private readonly LuminaCraftActionResolver _actionResolver;
    private readonly DalamudCraftStateObserver _craftStateObserver;
    private readonly DalamudCraftActionExecutor _craftActionExecutor;
    private readonly DalamudQuickSynthesisService _quickSynthesisService;
    private readonly PluginConfiguration _configuration;
    private PluginConfigStorage? _configStorage;
    private Dalamud.Plugin.Services.IClientState _clientState = null!;
    private readonly IObjectTable _objectTable;
    private readonly ICondition _condition;
    private readonly IUnloadAwareGatheringService _gatherBuddyService;
    private readonly VnavmeshIpcNavigator _vnavmeshNavigator;
    private readonly LifestreamIpcNavigator _lifestreamNavigator;
    private NativeWorldVisitUiExecutor? _worldVisitUiExecutor;
    private readonly Func<bool> _worldVisitReadySync;
    private readonly Func<uint, CancellationToken, Task<bool>> _worldVisitTeleport;
    private readonly IFishingDataProvider _fishingDataProvider;
    private readonly BuiltInFishingService _builtInFishingService;
    private Ruri.Cosmic.Hosting.CosmicHost? _cosmicHost;
    private Ruri.Adapters.Dalamud.GearsetReplacePromptHandler? _gearsetReplacePrompt;
    private readonly FishingAutomationService _fishingService;
    private readonly OmniToolboxPurchaseAdapter _omniToolboxService;
    private readonly SameDataCenterPurchaseService _sameDataCenterPurchaseService;
    private readonly DalamudPlayerDeliveryService _deliveryService;
    private readonly RetainerAutomationGuard _retainerGuard;
    private readonly DalamudRetainerListingService _retainerListingService;
    private DalamudRetainerInventoryService? _retainerInventoryService;
    private DalamudRetainerRepriceService? _retainerRepriceService;
    private readonly RetainerInventoryTracker _retainerInventoryTracker;
    private readonly AutoTradeAssistant _autoTradeAssistant;
    private readonly UniversalisMarketPriceService _marketPriceService;
    private readonly OrderStrategyCoordinator _orderStrategyCoordinator;
    private readonly HqMaterialFallbackPlanner _hqMaterialFallbackPlanner;
    private readonly OrderExecutionMetrics _orderExecutionMetrics;
    private readonly MarketPurchaseTracker _marketPurchaseTracker;
    private readonly DalamudMarketRequestObserver _marketRequestObserver;
    private readonly ProductionHistoryFileStore _productionHistoryStore;
    private readonly IPlanStepExecutorRegistry _executorRegistry;
    private readonly NativeCraftStepExecutor _nativeCraftStepExecutor;
    private readonly IOperationModeRunnerRegistry _operationModeRegistry;
    private OrchestrationResult? _lastOrderResult;

    // Dalamud logger adapter
    private readonly DalamudLogger _logger;
    private readonly PluginOperationController _operations;
    private readonly QuickProductionController _quickProductionController;
    private readonly DirectPurchaseController _directPurchaseController;
    private readonly PluginDataInitializer _dataInitializer;

    // UI
    private readonly WindowSystem _windowSystem = new("Ruri");
    private readonly MainWindow _mainWindow;
    private readonly CraftProgressWindow _craftProgressWindow;
    private readonly TaskOverlayWindow _taskOverlayWindow;
    private readonly PresetStorage _presetStorage;
    private readonly List<PresetDocument> _presets = [];

    private const string CommandName = "/ruri";
    private static readonly TimeSpan ShutdownWaitTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Shutdown wait when Dispose runs on the framework thread (the normal Dalamud unload path).
    /// Waiting there cannot help work that needs a framework callback, it only freezes the game;
    /// cancelled pure-async waits finish within milliseconds, so two seconds is ample.
    /// </summary>
    private static readonly TimeSpan FrameworkThreadShutdownWaitTimeout = TimeSpan.FromSeconds(2);
    private static readonly AutomationRetryPolicyOptions MaintenanceRetryOptions = new(
        TimeSpan.FromSeconds(15),
        TimeSpan.FromMilliseconds(250));
    private static readonly JsonSerializerOptions StrategyJsonOptions = new() { WriteIndented = true };

    // Dalamud hot-reload can leave the previous instance alive while the new one loads
    // (distinct plugin guids, same assembly name). Two live instances each open a progress
    // window and each drive the craft executor, double-consuming materials. The first
    // instance to claim this flag wins; later loads throw so Dalamud aborts them.
    private Mutex? _instanceMutex;
    private readonly object _configSaveSync = new();

    public RuriPlugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IContextMenu recipeMenus,
        IChatGui recipeChat,
        IPluginLog log,
        IClientState clientState,
        IObjectTable objectTable,
        IPlayerState playerState,
        ICondition condition,
        IDataManager dataManager,
        IGameInventory gameInventory,
        IGameGui gameGui,
        IMarketBoard marketBoard,
        IGameInteropProvider gameInteropProvider,
        IFramework framework,
        ITextureProvider textureProvider,
        IUnlockState unlockState,
        IAddonLifecycle addonLifecycle,
        ISeStringEvaluator seStringEvaluator,
        ISigScanner sigScanner)
    {
        _pluginInterface = pluginInterface;
        _commandManager = commandManager;
        _recipeMenus = recipeMenus;
        _recipeChat = recipeChat;
        _log = log;

        // A static field cannot guard across hot-reloads (each reload gets a fresh
        // assembly with fresh statics), which is exactly how two dev registrations
        // ended up drawing overlapping UI into the same ImGui window ids. A named
        // mutex is process-wide and survives assembly churn.
        _instanceMutex = new Mutex(false, @"Local\Ruri.KanoNoUta.SingleInstance");
        var mutexOwned = false;
        try
        {
            mutexOwned = _instanceMutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // The previous holder crashed without releasing; ownership transferred.
            mutexOwned = true;
        }
        if (!mutexOwned)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            _log.Error(
                "已有一个 Ruri 实例在本游戏进程中运行（重复的 dev 安装或热重载残留），"
                + "拒绝加载第二个实例。请在 /xlplugins 中卸载多余的一份后重试。");
            throw new InvalidOperationException(
                "本游戏进程里已有一个 Ruri 在运行，不再加载第二个。");
        }
        _framework = framework;
        _objectTable = objectTable;
        _condition = condition;
        log = _log = _fileLog = new RuriFileLog(log, pluginInterface.GetPluginConfigDirectory());

        // Wire up logger adapter (Dalamud → Core)
        _logger = new DalamudLogger(_log);
        _questEngine = new QuestRuns.QuestEngineHost(new QuestRuns.QuestEngineServices(
            pluginInterface, framework, clientState, condition, objectTable, gameGui, dataManager, unlockState, addonLifecycle, seStringEvaluator, sigScanner,
            commandManager, _log));
        _operations = new PluginOperationController(
            (operationName, ex) => _log.Error(ex, $"Unhandled error in {operationName}."),
            StopExternalAutomationOnCancel,
            new PluginOperationWatchdogOptions
            {
                StallWarningThreshold = ReadStallWarningThreshold,
                OnStalled = OnOperationStalled,
                OnAbandoned = OnOperationAbandoned,
                OnAbandonedExited = OnAbandonedOperationExited,
            });
        _quickProductionController = new QuickProductionController(_operations);

        var commandRegistered = false;
        var drawRegistered = false;
        var openUiRegistered = false;
        var configUiRegistered = false;
        MainWindow? mainWindow = null;
        DalamudCraftStateObserver? craftStateObserver = null;
        IUnloadAwareGatheringService? gatherBuddyService = null;
        VnavmeshIpcNavigator? vnavmeshNavigator = null;
        LifestreamIpcNavigator? lifestreamNavigator = null;
        IFishingDataProvider? fishingDataProvider = null;
        BuiltInFishingService? builtInFishingService = null;
        FishingAutomationService? fishingService = null;
        DalamudRepairService? repairService = null;
        DalamudMateriaExtractionService? materiaExtractionService = null;
        DalamudEquipmentAdvisor? equipmentAdvisor = null;
        DalamudExchangeService? exchangeService = null;
        PromeRotationIpcAdapter? promeRotationService = null;
        QuestionableIpcAdapter? questionableService = null;
        DalamudLevelingGameService? levelingGameService = null;
        DalamudDesynthesisService? desynthesisService = null;
        AutoDutyIpcAdapter? expeditionService = null;
        OmniToolboxPurchaseAdapter? omniToolboxService = null;
        SameDataCenterPurchaseService? sameDataCenterPurchaseService = null;
        DalamudPlayerDeliveryService? deliveryService = null;
        DalamudRetainerListingService? retainerListingService = null;
        RetainerInventoryTracker? retainerInventoryTracker = null;
        UniversalisMarketPriceService? marketPriceService = null;
        MarketPurchaseTracker? marketPurchaseTracker = null;
        DalamudMarketRequestObserver? marketRequestObserver = null;
        ProductionHistoryFileStore? productionHistoryStore = null;
        DalamudQuickSynthesisService? quickSynthesisService = null;

        try
        {
            // Load persisted configuration; missing/legacy fields fall back to defaults.
            _configStorage = pluginInterface.GetPluginConfig() as PluginConfigStorage;
            _configuration = _configStorage?.Data ?? new PluginConfiguration();
            // Modes removed from ruri (e.g. the old ICE coordination mode) fall back to orders.
            if (!Enum.IsDefined(_configuration.OperationMode))
                _configuration.OperationMode = OperationMode.Orders;
            if (PluginConfigurationMigration.Apply(_configuration))
                SaveConfiguration();
            ApplySirenCraftTuning(_configuration.SirenCraftTuning);
            // Theme first, so every window already uses the saved 夜间/日间 scheme.
            Ruri.Ui.Lumin.LuminPalette.Use(_configuration.UiTheme);

            _clientState = clientState;

            // Wire up adapters with real Dalamud services.
            _profitDataManager = dataManager;
            _recipeProvider = new LuminaRecipeProvider(dataManager);
            _inventoryProvider = new DalamudInventoryProvider(gameInventory, framework, _log);
            // Every state read also records the current crafting job's stats per character, so
            // planning can estimate recipes of jobs the player is not on right now.
            _crafterStats = new CrafterStatsMemory(_configuration.KnownCrafterStats);
            _gameStateProvider = new StatsRecordingGameStateProvider(
                new DalamudGameStateProvider(
                    clientState, objectTable, playerState, condition, dataManager, framework,
                    _inventoryProvider, _log),
                _crafterStats,
                ScheduleCrafterStatsSave);
            repairService = new DalamudRepairService(framework, condition, gameGui, dataManager, log);
            materiaExtractionService = new DalamudMateriaExtractionService(
                framework, gameGui, condition, dataManager, _inventoryProvider, log);
            equipmentAdvisor = new DalamudEquipmentAdvisor(framework, playerState, condition, log);
            exchangeService = new DalamudExchangeService(framework, gameGui, _inventoryProvider, log);
            _repairService = repairService;
            _materiaExtractionService = materiaExtractionService;
            _equipmentAdvisor = equipmentAdvisor;
            _exchangeService = exchangeService;
            promeRotationService = new PromeRotationIpcAdapter(pluginInterface, framework, log);
            levelingGameService = new DalamudLevelingGameService(
                framework, clientState, objectTable, playerState, condition, gameGui, log);
            questionableService = new QuestionableIpcAdapter(
                pluginInterface, framework, log, commandManager, levelingGameService.IsQuestCompleteAsync);
            desynthesisService = new DalamudDesynthesisService(framework, gameGui, condition, log);
            expeditionService = new AutoDutyIpcAdapter(pluginInterface, framework);
            _promeRotationService = promeRotationService;
            _questionableService = questionableService;
            _desynthesisService = desynthesisService;
            _expeditionService = expeditionService;
            var craftingConsumables = new DalamudCraftingConsumableService(
                dataManager,
                gameInventory,
                objectTable,
                condition,
                framework,
                log);
            // Nothing is eaten until the player has chosen once (the UI asks on first start).
            craftingConsumables.SetPreferences(
                () => _configuration.ConsumablesChosen ? _configuration.CraftFood : CraftingConsumablePreference.Off,
                () => _configuration.ConsumablesChosen ? _configuration.CraftMedicine : CraftingConsumablePreference.Off);
            // The plan check assumes the configured choice: a run cannot start before the
            // first-start prompt has confirmed it.
            craftingConsumables.SetPlanCheckPreferences(
                () => _configuration.UseConsumables,
                () => _configuration.CraftFood,
                () => _configuration.CraftMedicine);
            _craftingConsumables = craftingConsumables;
            _itemCatalog = new LuminaItemCatalog(dataManager, _recipeProvider);
            // Market purchase events append on the framework thread; a full history file is
            // several megabytes of JSON, so writes are coalesced onto a background thread.
            productionHistoryStore = new ProductionHistoryFileStore(
                Path.Combine(pluginInterface.GetPluginConfigDirectory(), "production-history.json"),
                message => log.Warning($"[ProductionHistory] {message}"),
                deferPersistence: true);
            _productionHistoryStore = productionHistoryStore;
            marketPriceService = new UniversalisMarketPriceService(new HttpClient
            {
                BaseAddress = UniversalisMarketPriceService.OfficialBaseAddress,
                Timeout = TimeSpan.FromSeconds(15),
            });
            _marketPriceService = marketPriceService;
            _orderStrategyCoordinator = new OrderStrategyCoordinator(
                new MaterialStrategyOptimizer(_recipeProvider, _itemCatalog, vendorCatalog: _vendorCatalog),
                _marketPriceService);
            // Preflight and live must share verified routes, even though their search budgets differ.
            var craftSolverRouter = new SolverRouter();
            var craftPreflightEvaluator = new CraftPreflightEvaluator(craftSolverRouter);
            _hqMaterialFallbackPlanner = new HqMaterialFallbackPlanner(
                _recipeProvider,
                _gameStateProvider,
                craftPreflightEvaluator,
                _crafterStats);
            _orderExecutionMetrics = new OrderExecutionMetrics();
            marketPurchaseTracker = new MarketPurchaseTracker(
                marketBoard,
                _orderExecutionMetrics,
                log,
                _productionHistoryStore,
                itemId => _itemCatalog.Find(itemId)?.Name ?? itemId.ToString(),
                () => _objectTable.LocalPlayer?.CurrentWorld.IsValid == true
                    ? _objectTable.LocalPlayer.CurrentWorld.Value.Name.ToString()
                    : null);
            _marketPurchaseTracker = marketPurchaseTracker;
            _actionResolver = new LuminaCraftActionResolver(dataManager);
            craftStateObserver = new DalamudCraftStateObserver(
                framework, clientState, objectTable, condition, gameGui, _log, _actionResolver);
            _craftStateObserver = craftStateObserver;
            _craftActionExecutor = new DalamudCraftActionExecutor(
                condition, _craftStateObserver, _actionResolver, framework, gameGui, log,
                _configuration.LiveCraftingEnabled,
                _configuration);
            quickSynthesisService = new DalamudQuickSynthesisService(
                framework,
                gameGui,
                condition,
                _craftActionExecutor,
                log,
                () => _configuration.LiveCraftingEnabled);
            _quickSynthesisService = quickSynthesisService;
            vnavmeshNavigator = new VnavmeshIpcNavigator(
                pluginInterface, framework, _logger,
                readPlayerPosition: () => objectTable.LocalPlayer?.Position);
            _worldVisitReadySync = () => objectTable.LocalPlayer != null
                && !condition[ConditionFlag.BetweenAreas]
                && !condition[ConditionFlag.BetweenAreas51]
                && !condition[ConditionFlag.WaitingToVisitOtherWorld]
                && !condition[ConditionFlag.ReadyingVisitOtherWorld];
            _worldVisitActivitySync = () => condition[ConditionFlag.Casting]
                || condition[ConditionFlag.BetweenAreas]
                || condition[ConditionFlag.BetweenAreas51]
                || condition[ConditionFlag.WaitingToVisitOtherWorld]
                || condition[ConditionFlag.ReadyingVisitOtherWorld];
            _worldVisitTeleport = (id, token) => NativeTelepo.TeleportAsync(framework, id, 0, token);
            _omniWorldTravel = new OmniToolboxWorldTravel(pluginInterface, log);
            lifestreamNavigator = new LifestreamIpcNavigator(
                pluginInterface, framework, vnavmeshNavigator, _logger,
                () => _objectTable.LocalPlayer?.CurrentWorld.IsValid == true
                    ? _objectTable.LocalPlayer.CurrentWorld.Value.Name.ToString()
                    : null,
                _worldVisitReadySync,
                () => DalamudLifestreamReturnLocationReader.Read(
                    clientState,
                    objectTable,
                    dataManager),
                dataManager,
                objectTable,
                uiWorldVisit: RunNativeWorldVisitUiChainAsync);
            _worldVisitUiExecutor = new NativeWorldVisitUiExecutor(
                framework,
                gameGui,
                objectTable,
                _logger,
                _worldVisitReadySync,
                _worldVisitTeleport,
                token => framework.Run(NativeTelepo.PickCheapestWorldVisitAetheryte, token));
            // Land gathering runs on Ruri's gathering engine; fish spots/bait and catch facts come
            // from the same engine's fish data.
            var builtInGathering = new BuiltInGatheringAdapter(
                pluginInterface,
                framework,
                _inventoryProvider,
                log,
                lifestreamNavigator,
                // Task runs go on where they are instead of home after every gathering or fishing step.
                () => Ruri.Core.Execution.CraftInPlace.Active ? GatherCompletionDestination.None : _configuration.GatherCompletionDestination,
                new GatheringUiCloser(framework, gameGui, condition, log));
            gatherBuddyService = builtInGathering;
            fishingDataProvider = builtInGathering.CreateFishingDataProvider();
            builtInFishingService = BuiltInFishingServiceFactory.Create(
                pluginInterface,
                framework,
                gameInteropProvider,
                log,
                _logger,
                builtInGathering.FishCatalog,
                () => new Ruri.Fishing.FishingActionSettings
                {
                    UsePatience = _configuration.FishingUsePatience,
                    UseThaliaksFavor = _configuration.FishingUseThaliaksFavor,
                    UseCordial = _configuration.FishingUseCordial,
                    UseChum = _configuration.FishingUseChum,
                    UsePrizeCatch = _configuration.FishingUsePrizeCatch,
                    UseIdenticalCast = _configuration.FishingUseIdenticalCast,
                    UseSurfaceSlap = _configuration.FishingUseSurfaceSlap,
                    UseDoubleHook = _configuration.FishingUseDoubleHook,
                    UseTripleHook = _configuration.FishingUseTripleHook,
                    UseNaturesBounty = _configuration.FishingUseNaturesBounty,
                    UseBiteTimers = _configuration.FishingUseBiteTimers,
                },
                lifestreamNavigator,
                movement: () => builtInGathering.GetSettings());
            marketRequestObserver = new DalamudMarketRequestObserver(gameInteropProvider,
                () => clientState.TerritoryType != 0 && _objectTable.LocalPlayer is { } player
                      && player.CurrentWorld.RowId != 0
                    ? ((ulong)clientState.TerritoryType << 32) | player.CurrentWorld.RowId
                    : 0, log);
            _marketRequestObserver = marketRequestObserver;
            omniToolboxService = new OmniToolboxPurchaseAdapter(
                pluginInterface, framework, _inventoryProvider, log,
                marketObserver: marketRequestObserver,
                vendorCatalog: _vendorCatalog,
                ensureInTerritory: EnsureInTerritoryAsync,
                walkToNpc: WalkToNpcAsync);
            // Crafting consumables auto-restock through Omni's NPC shop IPC when the
            // main bags run out of production food/medicine.
            craftingConsumables.EnablePurchase(new CraftingConsumablePurchaseService(
                new OmniToolboxIpcNpcBridge(pluginInterface, log),
                _inventoryProvider,
                _logger));
            sameDataCenterPurchaseService = new SameDataCenterPurchaseService(
                omniToolboxService,
                lifestreamNavigator,
                ReadCurrentWorldNameAsync,
                _logger,
                () => _configuration.MarketPurchaseScope,
                ReadHomeWorldNameAsync,
                // DailyRoutines market modules turned off while buying come back right after the
                // batch, not at unload.
                afterBatch: () => framework.Run(() => DailyRoutinesMarketBoardSilencer.RestoreAll(pluginInterface, log)));
            deliveryService = new DalamudPlayerDeliveryService(
                objectTable,
                condition,
                gameInventory,
                framework,
                gameGui,
                log,
                _inventoryProvider,
                _productionHistoryStore,
                itemId => _itemCatalog.Find(itemId)?.Name ?? itemId.ToString());
            _retainerGuard = new RetainerAutomationGuard(pluginInterface, log);
            var marketNoise = new DailyRoutinesMarketBoardSilencer(pluginInterface, log);
            var retainerPrices = new OmniMarketPriceLookup(
                pluginInterface, log,
                itemId => framework.Run(() => MarketBoardMannequins.Read(itemId)),
                // DailyRoutines' repeated searches keep the server's limit tripped; the guard turns them back on.
                () => framework.Run(() => { marketNoise.TrySilence(); }));
            retainerInventoryTracker = new RetainerInventoryTracker(
                framework,
                playerState,
                dataManager,
                log,
                Path.Combine(pluginInterface.GetPluginConfigDirectory(), "retainer-inventories.json"));
            retainerListingService = new DalamudRetainerListingService(
                clientState,
                objectTable,
                condition,
                dataManager,
                framework,
                gameGui,
                log,
                _inventoryProvider,
                lifestreamNavigator,
                vnavmeshNavigator,
                retainerPrices,
                _retainerGuard,
                retainerInventoryTracker,
                _productionHistoryStore);
            fishingService = new FishingAutomationService(
                fishingDataProvider,
                lifestreamNavigator,
                builtInFishingService,
                _inventoryProvider,
                omniToolboxService,
                _gameStateProvider,
                _logger,
                _craftActionExecutor,
                // Task runs go on where they are instead of home after every gathering or fishing step.
                () => Ruri.Core.Execution.CraftInPlace.Active ? GatherCompletionDestination.None : _configuration.GatherCompletionDestination,
                lifestreamNavigator.ReturnAfterGatherAsync,
                builtInFishingService.IsInOceanFishingAsync);
            _gatherBuddyService = gatherBuddyService;
            _vnavmeshNavigator = vnavmeshNavigator;
            _lifestreamNavigator = lifestreamNavigator;
            vnavmeshNavigator.City = lifestreamNavigator.City = _questEngine.City;
            _fishingDataProvider = fishingDataProvider;
            _builtInFishingService = builtInFishingService;
            _fishingService = fishingService;
            _omniToolboxService = omniToolboxService;
            _directPurchaseController = new DirectPurchaseController(
                _operations,
                _omniToolboxService);
            _sameDataCenterPurchaseService = sameDataCenterPurchaseService;
            _deliveryService = deliveryService;
            _retainerListingService = retainerListingService;
            _retainerInventoryTracker = retainerInventoryTracker;
            var retainerSession = new RetainerBellSession(clientState, objectTable, condition, dataManager, framework, gameGui, log,
                lifestreamNavigator, vnavmeshNavigator, _retainerGuard);
            _retainerInventoryService = new DalamudRetainerInventoryService(retainerSession, dataManager, log, retainerInventoryTracker);
            _retainerRepriceService = new DalamudRetainerRepriceService(retainerSession, dataManager, log, retainerPrices);
            _autoTradeAssistant = new AutoTradeAssistant(framework, condition, gameGui, log);

            // Wire up core safety and planning components.
            _emergencyStop = new EmergencyStop(_logger);
            _securityGuard = new SecurityGuard(_gameStateProvider, _logger);
            var expander = new OrderExpander(_recipeProvider, _itemCatalog);
            _orchestrator = new OrderOrchestrator(
                expander, _recipeProvider, _inventoryProvider,
                _gameStateProvider, _securityGuard, _emergencyStop, _logger,
                defaultAmountMode: _configuration.DefaultAmountMode,
                crafterStats: _crafterStats,
                consumableProjector: craftingConsumables);
            var nativeSessionRunner = new NativeCraftSessionRunner(craftSolverRouter, _logger, onOutcome: RecordCraftOutcome);
            _nativeCraftStepExecutor = new NativeCraftStepExecutor(
                    _recipeProvider,
                    _inventoryProvider,
                    _gameStateProvider,
                    _securityGuard,
                    _emergencyStop,
                    _craftActionExecutor,
                    nativeSessionRunner,
                    _logger,
                    consumableService: craftingConsumables,
                    useConsumables: () => _configuration.UseConsumables,
                    preflightEvaluator: craftPreflightEvaluator,
                    prepareCraftingLocation: PrepareCraftingLocationAsync,
                    historyStore: _productionHistoryStore,
                    itemName: itemId => _itemCatalog.Find(itemId)?.Name ?? itemId.ToString(),
                    collectableTierPreference: () => _configuration.CollectableTier,
                    gearNeedsRepair: state => GearNeedsRepairBetweenCrafts(state) || MateriaReadyBetweenCrafts(),
                    repairGear: MaintainGearBetweenCraftsAsync,
                    wearRequiredItem: (recipe, ct) => _progression is { } relicHub
                        ? relicHub.WearRequiredItemAsync(recipe.ClassJobId, recipe.RequiredItemId, ct)
                        : Task.FromResult<string?>(null),
                    onOutcome: RecordCraftOutcome);
            _gearsetReplacePrompt = new Ruri.Adapters.Dalamud.GearsetReplacePromptHandler(framework, gameGui, log);
            // Cosmic exploration: its own windows, /rcosmic command and frame tick (src/Ruri.Cosmic).
            _cosmicHost = new Ruri.Cosmic.Hosting.CosmicHost(
                pluginInterface, framework, clientState, objectTable, condition, gameGui, dataManager, textureProvider, log,
                commandManager, _windowSystem, _recipeProvider, _inventoryProvider, _gameStateProvider, _securityGuard,
                _emergencyStop, _craftActionExecutor, nativeSessionRunner, craftPreflightEvaluator, craftingConsumables, _logger,
                () => _configuration.CollectableTier, builtInFishingService, () => _configuration.UiTheme);
            var gatherStepExecutor = new GatherStepExecutor(
                () => _gatherBuddyService,
                _inventoryProvider,
                _productionHistoryStore,
                itemId => _itemCatalog.Find(itemId)?.Name ?? itemId.ToString());
            var fishingStepExecutor = new FishingStepExecutor(
                _fishingService,
                _inventoryProvider,
                _productionHistoryStore,
                itemId => _itemCatalog.Find(itemId)?.Name ?? itemId.ToString());
            _executorRegistry = new PlanStepExecutorRegistry(
            [
                _nativeCraftStepExecutor,
                new QuickSynthStepExecutor(
                    _recipeProvider,
                    _inventoryProvider,
                    _quickSynthesisService,
                    PrepareCraftingLocationAsync,
                    _productionHistoryStore,
                    itemId => _itemCatalog.Find(itemId)?.Name ?? itemId.ToString()),
                new MaintenanceStepExecutor(_repairService, _equipmentAdvisor, _desynthesisService),
                gatherStepExecutor,
                fishingStepExecutor,
                new PurchaseStepExecutor(
                    _sameDataCenterPurchaseService,
                    _inventoryProvider,
                    _productionHistoryStore,
                    itemId => _itemCatalog.Find(itemId)?.Name ?? itemId.ToString(),
                    gatheringFallbackExecutor: gatherStepExecutor,
                    fishingFallbackExecutor: fishingStepExecutor),
            ]);
            var assistModeRunner = new AssistModeRunner(
                _recipeProvider,
                _gameStateProvider,
                _craftActionExecutor,
                nativeSessionRunner,
                _emergencyStop);
            _operationModeRegistry = new OperationModeRunnerRegistry(
            [
                new OrdersModeRunner(ExecuteOrderCycleAsync),
                new PerpetualOrdersModeRunner(PrepareAndExecuteOrderCycleAsync),
                assistModeRunner,
                new DeveloperModeRunner(RunDeveloperProbeAsync),
                new QuestionableLevelingModeRunner(
                    _levelingQuests = CreateLevelingQuests(levelingGameService),
                    _promeRotationService,
                    levelingGameService,
                    () => _configuration.LevelingQuestId,
                    () => _configuration.LevelingQuestPriority,
                    ReadLevelingSettings),
            ]);

            CreateProgressionHub(framework, gameGui, objectTable, condition, dataManager, log, levelingGameService);

            _dataInitializer = new PluginDataInitializer(_operations, InitializeGameDataAsync);

            mainWindow = new MainWindow(
                _emergencyStop, _securityGuard, _gameStateProvider,
                _itemCatalog, _recipeProvider, _orchestrator, _logger, this,
                new IconCache(textureProvider),
                _craftActionExecutor,
                _configuration,
                _productionHistoryStore);
            _mainWindow = mainWindow;
            _windowSystem.AddWindow(_mainWindow);

            // Live crafting progress panel; visibility follows the observer.
            _craftProgressWindow = new CraftProgressWindow(
                this, _recipeProvider, _itemCatalog, () => _configuration!, SaveConfiguration);
            _windowSystem.AddWindow(_craftProgressWindow);

            // Small task overlay: current activity and item progress while a task runs.
            _taskOverlayWindow = new TaskOverlayWindow(
                _operations.GetStatus,
                () => _orchestrator.StepTracker.Current,
                _inventoryProvider,
                _itemCatalog,
                _recipeProvider,
                () => _configuration!);
            _windowSystem.AddWindow(_taskOverlayWindow);

            // Production presets (local JSON store).
            _presetStorage = new PresetStorage(pluginInterface);
            foreach (var preset in _presetStorage.Load())
                _presets.Add(preset);
            // Track initialization so cancellation, retry, and unload own every plugin task.
            if (!_dataInitializer.TryStartOrRetry())
            {
                throw new InvalidOperationException("无法开始读取游戏数据。");
            }

            _commandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
            {
                HelpMessage = "琉璃的宝石自动化插件。\n" +
                               "/ruri → 打开主窗口。\n" +
                               "/ruri simulate → 模拟制作笔记选中配方。\n" +
                               "/ruri takeover → 接管当前这一件制作。\n" +
                               "/ruri dryrun <json> → 仅模拟订单流程。\n" +
                               "/ruri run <json> → 执行原生混合订单流程。\n" +
                               "/ruri craft <json> → run 的别名。\n" +
                               "/ruri repair|equip|materia [ItemId] → 装备维护。\n" +
                               "/ruri exchange <addon> <node> <index> <times> <outputItemId> → 执行已打开商店的兑换路线。\n" +
                               "/ruri battle [rotation]|battlestop → PromeRotation 战斗循环。\n" +
                               "/ruri quest <QuestId>|questpriority <encoded>|queststop → Questionable 任务链。\n" +
                               "/ruri desynth <ItemId> [quantity] → 分解背包物品。\n" +
                               "/ruri expedition <TerritoryId> [loops]|expeditionstop → AutoDuty 自动循环。\n" +
                               "/ruri inventory <ItemId> → 查看物品所在位置（只读）。\n" +
                               "/ruri stop → 停止当前自动化。\n" +
                               "/ruri ack → 确认并解除紧急停止。\n" +
                               "/ruri theme [夜间|日间] → 切换界面主题（不带参数时在两者间切换）。\n" +
                               "/ruri status → 查看当前状态。",
                ShowInHelp = true,
            });
            commandRegistered = true;

            _pluginInterface.UiBuilder.Draw += OnUiBuilderDraw;
            drawRegistered = true;
            _pluginInterface.UiBuilder.OpenMainUi += OpenMainUi;
            openUiRegistered = true;
            _pluginInterface.UiBuilder.OpenConfigUi += OpenMainUi;
            configUiRegistered = true;
            _pluginInterface.ActivePluginsChanged += OnActivePluginsChanged;

            _recipeMenus.OnMenuOpened += OnRecipeMenu;
            _log.Information("琉璃的宝石 loaded.");
        }
        catch
        {
            _recipeMenus.OnMenuOpened -= OnRecipeMenu;
            if (openUiRegistered)
                _pluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;
            if (configUiRegistered)
                _pluginInterface.UiBuilder.OpenConfigUi -= OpenMainUi;
            if (drawRegistered)
                _pluginInterface.UiBuilder.Draw -= OnUiBuilderDraw;
            if (commandRegistered)
                _commandManager.RemoveHandler(CommandName);

            StopOperationsForUnload(gatherBuddyService);
            _gearsetReplacePrompt?.Dispose();
            _cosmicHost?.Dispose();
            vnavmeshNavigator?.Dispose();
            lifestreamNavigator?.Dispose();
            fishingService?.Dispose();
            fishingDataProvider?.Dispose();
            builtInFishingService?.Dispose();
            omniToolboxService?.Dispose();
            marketRequestObserver?.Dispose();
            sameDataCenterPurchaseService?.Dispose();
            retainerListingService?.Dispose();
            retainerInventoryTracker?.Dispose();
            deliveryService?.Dispose();
            // Maintenance adapters own no unmanaged handles; they are intentionally
            // omitted here and become unreachable with the failed constructor.
            marketPurchaseTracker?.Dispose();
            marketPriceService?.Dispose();
            gatherBuddyService?.Dispose();
            craftStateObserver?.Dispose();
            quickSynthesisService?.Dispose();
            _windowSystem.RemoveAllWindows();
            mainWindow?.Dispose();
            _questEngine.Dispose();
            _fileLog.Dispose();
            throw;
        }
    }

    private void OnUiBuilderDraw()
    {
        // The progress panel auto-opens while a craft session is live and auto-closes as
        // soon as the craft completes/fails — the synthesis result window keeps the
        // Crafting flag raised until dismissed, so completion must close it on its own.
        // The user toggle hides the panel entirely without touching the pacing logic.
        if (_configuration.ShowCraftProgressPanel)
        {
            var craft = _craftStateObserver.GetCurrentState();
            _craftProgressWindow.IsOpen = craft.IsPreparingToCraft
                || (craft.IsCrafting && !craft.IsComplete && !craft.IsFailed);
        }
        else
        {
            _craftProgressWindow.IsOpen = false;
        }
        _taskOverlayWindow.UpdateVisibility();
        _windowSystem.Draw();
    }

    /// <summary>
    /// Runs the native world-visit UI chain (no Lifestream): teleport next to a crystal,
    /// interact, pick 拜访其他世界服务器, select the world, confirm. Used as the fallback
    /// when the direct AgentWorldTravel fast path stalls without a loading transition.
    /// </summary>
    private async Task<bool> RunNativeWorldVisitUiChainAsync(string targetWorld, CancellationToken cancellationToken)
    {
        if (_configuration.UseOmniWorldTravel && _omniWorldTravel is { } fast)
        {
            var viaOmni = await TravelWithOmniAsync(fast, targetWorld, cancellationToken)
                .ConfigureAwait(false);
            if (viaOmni is { } done)
                return done;
            _log.Information("[WorldTravel] Omni Toolbox travel unavailable; using the native aetheryte menu.");
        }

        var executor = _worldVisitUiExecutor
            ?? throw new InvalidOperationException("世界拜访执行器未初始化。");
        return await executor.RunAsync(targetWorld, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Null when Omni Toolbox could not take the request (not installed, module refused): the
    /// caller falls back to the native chain. Otherwise waits until the player stands on the
    /// target world (Omni may first teleport to a city aetheryte), since the caller
    /// treats a true return as "the visit is under way" and then only watches for arrival.
    /// </summary>
    private async Task<bool?> TravelWithOmniAsync(
        OmniToolboxWorldTravel fast,
        string targetWorld,
        CancellationToken cancellationToken)
    {
        if (!fast.IsInstalled())
            return null;
        var worldId = NativeWorldTravel.ResolveWorldId(_profitDataManager, targetWorld);
        if (worldId == 0 || await fast.StartAsync(worldId, cancellationToken).ConfigureAwait(false) is not { } operation)
            return null;
        OperationProgress.Report($"跨服：已交给 Omni Toolbox 前往 {targetWorld}");
        var settled = false;
        try
        {
            var result = await WatchOmniTravelAsync(fast, operation, targetWorld, cancellationToken).ConfigureAwait(false);
            settled = result == true;
            return result;
        }
        finally
        {
            // Stopped, failed or replaced by the native way: Omni must not go on beside it.
            if (!settled)
                await fast.CancelAsync(operation).ConfigureAwait(false);
        }
    }

    private async Task<bool?> WatchOmniTravelAsync(
        OmniToolboxWorldTravel fast,
        string operation,
        string targetWorld,
        CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        var deadline = started + TimeSpan.FromMinutes(6);
        var startTerritory = await _framework.Run(() => _clientState.TerritoryType, cancellationToken).ConfigureAwait(false);
        var sawActivity = false;
        var ended = 0;
        DateTime? loadingSince = null;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            // A loading screen that never ends (2026-11-29, 白金幻象: 11 minutes) is no travel in progress.
            var loading = await _framework.Run(
                    () => _condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BetweenAreas]
                          || _condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BetweenAreas51],
                    cancellationToken)
                .ConfigureAwait(false);
            loadingSince = loading ? loadingSince ?? DateTime.UtcNow : null;
            if (loadingSince is { } since && DateTime.UtcNow - since > StuckLoadingLimit)
            {
                _log.Warning($"[WorldTravel] The loading screen toward {targetWorld} has not ended in {StuckLoadingLimit.TotalMinutes:0} minutes; the server does not answer.");
                OperationProgress.Report($"跨服：前往 {targetWorld} 的读图 {StuckLoadingLimit.TotalMinutes:0} 分钟没有结束，服务器没有响应");
                return false;
            }

            // Omni teleports to a city crystal and then queues the visit; when nothing
            // of that shows up (it refused silently, e.g. from a housing ward, 2026-11-22) the
            // native aetheryte menu takes over instead of waiting out the full 6 minutes.
            if (!sawActivity)
            {
                sawActivity = await _framework.Run(
                        () => _worldVisitActivitySync() || _clientState.TerritoryType != startTerritory,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!sawActivity && DateTime.UtcNow - started > TimeSpan.FromSeconds(30))
                {
                    _log.Warning($"[WorldTravel] Omni Toolbox showed no travel activity toward {targetWorld} in 30s; falling back.");
                    return null;
                }
            }
            var arrived = await _framework.Run(
                    () => _worldVisitReadySync() 
                          && _objectTable.LocalPlayer?.CurrentWorld.IsValid == true
                          && string.Equals(
                              _objectTable.LocalPlayer.CurrentWorld.Value.Name.ToString(),
                              targetWorld,
                              StringComparison.OrdinalIgnoreCase),
                    cancellationToken)
                .ConfigureAwait(false);
            if (arrived)
                return true;

            // Omni gave up (queue cancelled, refused): the native menu takes over, unless a visit is still under way.
            var state = await fast.ReadAsync(operation, cancellationToken).ConfigureAwait(false);
            ended = state is { IsTerminal: true, State: not OmniOperationState.Succeeded }
                    && !await _framework.Run(() => _worldVisitActivitySync(), cancellationToken).ConfigureAwait(false)
                ? ended + 1
                : 0;
            if (ended >= 6)
            {
                _log.Warning($"[WorldTravel] Omni Toolbox ended the travel toward {targetWorld}: {state.State} {OmniIpcText.Explain(state.Error)}; falling back.");
                return null;
            }
        }

        _log.Warning($"[WorldTravel] Omni Toolbox did not reach {targetWorld} within 6 minutes.");
        return false;
    }

    private static readonly TimeSpan StuckLoadingLimit = TimeSpan.FromMinutes(3);

    internal void OpenCosmicWindow() => _cosmicHost?.OpenMainWindow();

    internal void OpenMainUi()
    {
        _mainWindow.IsOpen = true;
    }

    /// <summary>The mutable local preset list owned by the plugin. The MainWindow edits it in place.</summary>
    internal List<LocalPreset> Presets
    {
        get => _presets;
        set
        {
            _presets.Clear();
            foreach (var p in value)
                _presets.Add(p);
            try
            {
                _presetStorage.Save(_presets);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Preset storage is protected; local changes were not written.");
            }
        }
    }

    /// <summary>Persists the current preset list to disk without replacing it.</summary>
    internal void SavePresets()
    {
        try
        {
            _presetStorage.Save(_presets);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Preset storage is protected; local changes were not written.");
        }
    }

    internal EmergencyStop EmergencyStop => _emergencyStop;
    internal SecurityGuard SecurityGuard => _securityGuard;
    internal IGameStateProvider GameStateProvider => _gameStateProvider;
    internal IItemCatalog ItemCatalog => _itemCatalog;

    /// <summary>NPC shop index (client sheets + bundled Garland snapshot); empty until game data loads.</summary>
    internal IVendorCatalog VendorCatalog => _vendorCatalog;

    /// <summary>Crafter/gatherer gear (stats, slots, sources) for stat totals and auto-equip.</summary>
    internal ICrafterGearCatalog CrafterGearCatalog => _crafterGearCatalog;
    internal ICraftStateObserver CraftStateObserver => _craftStateObserver;
    internal ICraftActionExecutor CraftActionExecutor => _craftActionExecutor;
    internal IExternalGatheringService ExternalGatheringService => _gatherBuddyService;
    internal IInventoryProvider InventoryProvider => _inventoryProvider;
    internal IntegrationStatus GatherBuddyStatus => _gatherBuddyService.GetStatus();

    internal GatheringSettings? GatheringSettings
        => (_gatherBuddyService as BuiltInGatheringAdapter)?.GetSettings();

    internal void SaveGatheringSettings(GatheringSettings settings)
        => (_gatherBuddyService as BuiltInGatheringAdapter)?.SaveSettings(settings);

    internal IReadOnlyList<CraftingConsumableCandidate>? CraftingConsumableCatalog
        => _craftingConsumables?.TryGetCatalog();
    internal IntegrationStatus VnavmeshStatus => _vnavmeshNavigator.GetStatus();
    internal IntegrationStatus FishingStatus => _fishingService.GetStatus();
    internal IExternalPurchaseService ExternalPurchaseService => _omniToolboxService;
    internal IntegrationStatus OmniToolboxStatus => _omniToolboxService.GetStatus();
    /// <summary>
    /// UI-facing Questionable status. Each probe is two IPC calls (throwing when Questionable is
    /// missing) and the main window reads it every frame, so it is cached briefly.
    /// </summary>
    internal uint CurrentClassJobId => _objectTable.LocalPlayer?.ClassJob.RowId ?? 0;

    internal QuestAutomationStatus QuestionableStatus
    {
        get
        {
            var now = MonotonicClock.UtcNow;
            if (Volatile.Read(ref _questionableStatusCache) is { } cached
                && now - cached.ProbedAt < QuestionableStatusCacheInterval)
            {
                return cached.Status;
            }

            var status = _questionableService.GetStatus();
            Volatile.Write(ref _questionableStatusCache, new QuestionableStatusCacheEntry(status, now));
            return status;
        }
    }

    /// <summary>Quest leveling can run: with ruri's own engine, or with Questionable.</summary>
    internal bool LevelingAvailable => _levelingQuests is not null && (_progression is not null || QuestionableStatus.Available);

    private static readonly TimeSpan QuestionableStatusCacheInterval = TimeSpan.FromSeconds(1);
    private sealed record QuestionableStatusCacheEntry(QuestAutomationStatus Status, DateTime ProbedAt);
    private QuestionableStatusCacheEntry? _questionableStatusCache;
    internal IPlayerDeliveryService PlayerDeliveryService => _deliveryService;
    internal IRetainerListingService RetainerListingService => _retainerListingService;
    internal AutoTradeAssistant AutoTradeAssistant => _autoTradeAssistant;
    internal IPlanStepExecutorRegistry StepExecutorRegistry => _executorRegistry;
    internal IOperationModeRunnerRegistry OperationModeRunners => _operationModeRegistry;
    internal OrchestrationResult? LastOrderResult => _lastOrderResult;
    internal OrderExecutionMetricsSnapshot OrderMetrics => _orderExecutionMetrics.Snapshot;

    internal bool IsOperationRunning => _operations.IsRunning;
    internal string? ActiveOperationName => _operations.ActiveOperationName;
    internal PluginOperationKind? ActiveOperationKind => _operations.ActiveOperationKind;

    /// <summary>Read-only watchdog snapshot of the active operation; null when idle.</summary>
    internal PluginOperationStatus? ActiveOperationStatus => _operations.GetStatus();

    /// <summary>Seconds since the active operation last reported progress; null when idle.</summary>
    internal double? SecondsSinceLastOperationProgress
        => _operations.GetStatus()?.SinceLastProgress.TotalSeconds;

    /// <summary>True between a stop request and the active operation actually exiting.</summary>
    internal bool IsOperationStopping => _operations.IsStopping;

    /// <summary>True when the active operation has exceeded the configured no-progress threshold.</summary>
    internal bool IsOperationStalled => _operations.GetStatus()?.IsStalled == true;

    /// <summary>Last operation force-released after a stop timeout (see watchdog), if any.</summary>
    internal AbandonedOperationInfo? LastAbandonedOperation => _operations.LastAbandonedOperation;

    /// <summary>
    /// Sums each crafting job's best saved gear set into the stats memory for jobs that have no
    /// live observation yet (live stats always win). Runs the game read on the framework thread;
    /// failures only cost the estimate.
    /// </summary>
    internal async Task RefreshGearsetCrafterStatsAsync(CancellationToken cancellationToken)
    {
        if (_crafterStats is null || _disposing)
            return;
        try
        {
            var characterId = _gameStateProvider?.GetState() is { IsLoggedIn: true } state ? state.CharacterId : 0;
            if (characterId == 0)
                return;
            var estimates = await _framework.Run(
                    () => GearsetCrafterStatsReader.ReadEstimates(
                        characterId, _profitDataManager, _crafterGearCatalog, DateTimeOffset.UtcNow),
                    cancellationToken)
                .ConfigureAwait(false);
            var changed = false;
            foreach (var estimate in estimates)
                changed |= _crafterStats.ObserveEstimate(estimate);
            if (changed)
                ScheduleCrafterStatsSave();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Stats] Gear set stat estimate failed.");
        }
    }

    /// <summary>Crafting jobs (8–15) with recorded stats for the logged-in character.</summary>
    internal int KnownCrafterJobCount
    {
        get
        {
            if (_crafterStats is null)
                return 0;
            var count = 0;
            for (uint job = 8; job <= 15; job++)
            {
                if (_crafterStats.Get(job) is not null)
                    count++;
            }

            return count;
        }
    }

    /// <summary>
    /// Single reset path for the command and the UI. Refuses while an operation is active, and
    /// also while a force-released (abandoned) operation is still alive: its game state is
    /// unknown, so the latch stays set until that task exits or the plugin is reloaded.
    /// </summary>
    internal bool TryAcknowledgeEmergencyStop(out string? blockedReason)
    {
        if (_operations.IsRunning)
        {
            blockedReason = "当前任务仍在运行，结束后才能确认并复位紧急停止。";
            return false;
        }

        if (_operations.LiveAbandonedOperationCount > 0)
        {
            blockedReason = "被强制释放的任务尚未退出，暂时不能复位；请稍候再试，若一直不退出请重载插件。";
            return false;
        }

        _emergencyStop.Acknowledge();
        blockedReason = null;
        return true;
    }

    internal PluginConfiguration Configuration => _configuration;

    /// <summary>Starts the unified native order pipeline as a managed operation.</summary>
    internal bool TryStartOrderExecution(string json, out string? error)
    {
        if (!_craftActionExecutor.IsLiveExecutionAvailable)
        {
            error = "本地逐动作执行不可用：动作映射未就绪或“启用本地制作”被关闭。";
            return false;
        }

        if (!_operations.TryStart("order execution", token => RunSelectedModeAsync(json, token)))
        {
            error = $"无法启动订单执行：{ActiveOperationName ?? "插件正在关闭"} 正在运行。";
            return false;
        }

        error = null;
        return true;
    }

    internal bool IsRecipeDataReady => _recipeProvider.IsInitialized;
    internal bool IsItemCatalogReady => _itemCatalog.IsInitialized;
    internal PluginDataInitializationState DataInitializationState
        => _dataInitializer.Snapshot.State;
    internal string? DataInitializationError
        => _dataInitializer.Snapshot.ErrorMessage;

    internal bool TryStartOperation(
        string operationName,
        Func<CancellationToken, Task> operation)
        => _operations.TryStart(operationName, operation);

    internal bool TryStartOperation(
        string operationName,
        PluginOperationKind kind,
        Func<CancellationToken, Task> operation)
        => _operations.TryStart(operationName, kind, operation);

    internal bool TryRetryDataInitialization()
        => _dataInitializer.TryStartOrRetry();

    internal async Task<PreparedOrderStrategy> PrepareOrderStrategyAsync(
        string json,
        InventorySnapshot? inventory = null,
        CancellationToken cancellationToken = default,
        bool forceMarketRefresh = false,
        bool allowStaleQuotes = true)
    {
        // The UI calls this from ImGui draw code. With cached quotes and solver results nothing
        // below necessarily yields, so import, preflight and the material optimizer could run
        // synchronously inside a frame. Always continue on the thread pool.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        OperationProgress.Report("准备：导入订单并计算材料策略");
        var imported = new OrderImporter(_configuration.DefaultAmountMode).ImportFromJson(json);
        if (!imported.Success)
        {
            return new PreparedOrderStrategy(
                MaterialStrategyResult.Failed(imported.ErrorMessage ?? "导入订单失败。"),
                null,
                new PurchaseConfirmationSummary());
        }

        var snapshot = inventory ?? _inventoryProvider.GetSnapshot();
        if (!snapshot.IsAvailable)
        {
            return new PreparedOrderStrategy(
                MaterialStrategyResult.Failed(snapshot.UnavailableReason ?? "读不到背包。"),
                null,
                new PurchaseConfirmationSummary());
        }

        var marketScope = string.Empty;
        var currentWorld = string.Empty;
        if (_configuration.AcquisitionStrategy != AcquisitionStrategy.SelfSufficient)
        {
            var identity = await ReadCurrentMarketIdentityAsync(cancellationToken).ConfigureAwait(false);
            currentWorld = identity.CurrentWorld ?? string.Empty;
            marketScope = MarketQuoteScope.Resolve(
                _configuration.MarketPurchaseScope,
                identity.DataCenter ?? string.Empty,
                currentWorld);
        }
        var fallbackPreparedOrders = await _hqMaterialFallbackPlanner.PrepareAsync(
                imported.Orders,
                cancellationToken)
            .ConfigureAwait(false);
        var optimized = await _orderStrategyCoordinator.OptimizeAsync(
                fallbackPreparedOrders,
                snapshot,
                _configuration.AcquisitionStrategy,
                marketScope,
                DateTimeOffset.UtcNow,
                cancellationToken,
                forceMarketRefresh,
                allowStaleQuotes,
                currentWorld,
                _configuration.MarketPurchaseScope,
                // Price the same recipes the execution expander will pick (current job first).
                RecipeSelectionContext.ForAutomaticJobSwitch(_gameStateProvider.GetState().CurrentClassJobId))
            .ConfigureAwait(false);
        if (!optimized.Success)
            return new PreparedOrderStrategy(optimized, null, new PurchaseConfirmationSummary());

        var optimizedImports = optimized.Orders.Select(ToOrderImport).ToArray();
        var optimizedJson = JsonSerializer.Serialize(optimizedImports, StrategyJsonOptions);
        OperationProgress.Report("准备：生成执行计划");
        var planPreparation = await _orchestrator.PreparePlanAsync(
                optimizedJson,
                snapshot,
                cancellationToken)
            .ConfigureAwait(false);
        if (!planPreparation.Success)
        {
            return new PreparedOrderStrategy(
                optimized with
                {
                    Success = false,
                    ErrorMessage = planPreparation.ErrorMessage ?? "生成执行计划失败。",
                },
                null,
                new PurchaseConfirmationSummary());
        }

        return new PreparedOrderStrategy(
            optimized,
            optimizedJson,
            PurchaseConfirmationSummary.FromPlan(planPreparation.Plan),
            planPreparation.Plan);
    }

    internal async Task<OperationModeResult> ExecutePreparedOrderStrategyAsync(
        PreparedOrderStrategy prepared,
        CancellationToken cancellationToken)
    {
        if (!prepared.Result.Success || string.IsNullOrWhiteSpace(prepared.Json))
            return OperationModeResult.Failed(prepared.Result.ErrorMessage ?? "材料方案生成失败。");

        _orderExecutionMetrics.Begin(
            prepared.Result.Estimate.EstimatedGil,
            prepared.Result.Estimate.EstimatedDuration);
        try
        {
            Task<OperationModeResult> Run(CancellationToken ct) => _operationModeRegistry.RunAsync(
                OperationMode.Orders,
                new OperationModeRequest(prepared.Json),
                ct);
            if (_progression is not { } hub)
                return await Run(cancellationToken).ConfigureAwait(false);
            // What the order brings in besides the ordered items is recorded for the bag cleanup.
            var ordered = new OrderImporter(_configuration.DefaultAmountMode).ImportFromJson(prepared.Json).Orders
                .Select(static o => o.ItemId).ToHashSet();
            return await hub.TrackOrderGainsAsync(ordered, Run, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _orderExecutionMetrics.Complete();
        }
    }

    internal Task<OperationModeResult> ExecutePerpetualOrderModeAsync(
        string json,
        CancellationToken cancellationToken)
        => _operationModeRegistry.RunAsync(
            OperationMode.PerpetualOrders,
            new OperationModeRequest(json),
            cancellationToken);

    internal QuickProductionStartResult TryStartQuickProduction(
        ItemCatalogEntry? item,
        int quantity,
        bool targetInventory,
        bool hq,
        bool collectable,
        uint? preferredRecipeId,
        Func<OrderImport, CancellationToken, Task> execute,
        OrderSourceIntent sourceIntent = OrderSourceIntent.Automatic,
        string? fishingPresetName = null)
        => _quickProductionController.TryStart(
            item,
            quantity,
            targetInventory,
            hq,
            collectable,
            preferredRecipeId,
            _recipeProvider.IsInitialized && _itemCatalog.IsInitialized,
            _dataInitializer.Snapshot.ErrorMessage,
            execute,
            sourceIntent,
            fishingPresetName);

    internal DirectPurchaseStartResult TryStartDirectPurchase(
        ItemCatalogEntry? item,
        int quantity,
        bool hq,
        int maxUnitPrice,
        Action<ExternalRunResult> completed)
        => _directPurchaseController.TryStart(
            item,
            quantity,
            hq,
            maxUnitPrice,
            completed);

    internal void CancelActiveOperation() => _operations.Cancel();

    internal bool TryStartDelivery(
        PresetDocument preset,
        NearbyPlayer target,
        out string? error)
    {
        if (!_operations.TryStart(
                "player delivery",
                token => _deliveryService.DeliverAsync(preset, target, token)))
        {
            error = $"无法开始发货：{ActiveOperationName ?? "插件正在关闭"} 正在运行。";
            return false;
        }

        error = null;
        return true;
    }

    internal bool TryStartRetainerListing(PresetDocument preset, out string? error)
        => TryStartRetainerListing(token => _retainerListingService.ListAsync(preset, token), out error);

    internal bool TryStartRetainerListing(IReadOnlyList<RetainerListingLine> lines, out string? error)
        => TryStartRetainerListing(token => _retainerListingService.ListAsync(lines, token), out error);

    private bool TryStartRetainerListing(Func<CancellationToken, Task<RetainerListingResult>> run, out string? error)
    {
        // The run itself checks Omni Toolbox; the status here may be some seconds old.
        if (!_operations.TryStart(
                "retainer listing",
                run))
        {
            error = $"无法开始雇员上架：{ActiveOperationName ?? "插件正在关闭"} 正在运行。";
            return false;
        }

        error = null;
        return true;
    }

    private async Task InitializeGameDataAsync(CancellationToken cancellationToken)
    {
        OperationProgress.Report("初始化：读取配方、物品和技能数据");
        // The recipe, item and action indexes enumerate whole Lumina sheets (hundreds of
        // milliseconds). They read only immutable sheet data, so they run on the thread pool;
        // running them inside a framework callback froze the game on every load and reload.
        await Task.Run(
                () =>
                {
                    var requiredErrors = new List<string>();
                    try
                    {
                        _recipeProvider.InitializeFromLumina(cancellationToken);
                        _log.Information("Ruri: Recipe cache initialized.");
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _log.Error(ex, "Ruri: Failed to initialize recipe cache.");
                        requiredErrors.Add($"Recipe: {ex.Message}");
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (_recipeProvider.IsInitialized)
                    {
                        try
                        {
                            _itemCatalog.InitializeFromLumina(cancellationToken);
                            _log.Information("Ruri: Item search catalog initialized.");
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _log.Error(ex, "Ruri: Failed to initialize item search catalog.");
                            requiredErrors.Add($"物品目录：{ex.Message}");
                        }
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (_itemCatalog.IsInitialized)
                    {
                        // Optional: without it NPC shops stay a manual, unpriced source.
                        try
                        {
                            var catalogs = GameCatalogLoader.Load(
                                _profitDataManager,
                                itemId => _itemCatalog.Find(itemId)?.Name,
                                itemId => _itemCatalog.Find(itemId) is not null,
                                cancellationToken);
                            _vendorCatalog.Publish(catalogs.Vendors);
                            _crafterGearCatalog.Publish(catalogs.Gear);
                            _log.Information($"Ruri: {catalogs.Summary}");
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _log.Error(ex, "Ruri: NPC shop / gear catalog is unavailable.");
                        }
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        _actionResolver.InitializeFromLumina(cancellationToken);
                        _log.Information(
                            $"Ruri: Mapped {_actionResolver.SupportedLogicalActionCount} logical crafting actions " +
                            $"(fingerprint {_actionResolver.MappingFingerprint}).");
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _log.Error(ex, "Ruri: Crafting action mapping is unavailable.");
                    }

                    if (!_recipeProvider.IsInitialized && requiredErrors.Count == 0)
                        requiredErrors.Add("配方数据没有加载完成。");
                    if (!_itemCatalog.IsInitialized && requiredErrors.Count == 0)
                        requiredErrors.Add("物品目录没有加载完成。");
                    if (requiredErrors.Count > 0)
                    {
                        throw new InvalidOperationException(
                            $"读取游戏数据失败：{string.Join("；", requiredErrors)}");
                    }
                },
                cancellationToken)
            .ConfigureAwait(false);
        OperationProgress.Report("初始化：检测外部插件");

        // Integration availability is independent from the local item/recipe index. Probe failures
        // are represented by each adapter's status and do not invalidate an otherwise usable catalog.
        await ProbeExternalIntegrationsAsync(cancellationToken).ConfigureAwait(false);
    }

    private int _reprobeQueued;

    /// <summary>
    /// A plugin loaded or unloaded: the integration states read at start (Omni Toolbox still loading, 2026-11-29) are
    /// read again once things settle.
    /// </summary>
    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (_disposing || Interlocked.Exchange(ref _reprobeQueued, 1) == 1)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                Interlocked.Exchange(ref _reprobeQueued, 0);
                if (!_disposing)
                    await ProbeExternalIntegrationsAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _reprobeQueued, 0);
                _log.Warning(ex, "Integration re-probe after a plugin change failed.");
            }
        });
    }

    internal async Task ProbeExternalIntegrationsAsync(CancellationToken cancellationToken = default)
    {
        var gatherBuddy = await _gatherBuddyService.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var vnavmesh = await _vnavmeshNavigator.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var lifestream = await _lifestreamNavigator.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var fishingData = await _fishingDataProvider.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var builtInFishing = await _builtInFishingService.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var fishing = await _fishingService.ProbeAsync(cancellationToken).ConfigureAwait(false);
        var omniToolbox = await _omniToolboxService.ProbeAsync(cancellationToken).ConfigureAwait(false);
        _log.Information($"Integration probe: {DescribeIntegration(gatherBuddy)}");
        _log.Information($"Integration probe: {DescribeIntegration(vnavmesh)}");
        _log.Information($"Integration probe: {DescribeIntegration(lifestream)}");
        _log.Information($"Integration probe: {DescribeIntegration(fishingData)}");
        _log.Information($"Integration probe: {DescribeIntegration(builtInFishing)}");
        _log.Information($"Integration probe: {DescribeIntegration(fishing)}");
        _log.Information($"Integration probe: {DescribeIntegration(omniToolbox)}");
    }

    internal void TriggerEmergencyStop(string reason)
    {
        _emergencyStop.Trigger(reason);
        _operations.Cancel(forceExternalCleanup: true);
        // The cosmic engine runs on its own frame tick, outside the operation controller.
        _cosmicHost?.Stop("紧急停止：" + reason);
    }

    private void StopExternalAutomationOnCancel()
    {
        _vnavmeshNavigator?.Stop();
        _lifestreamNavigator?.Stop();
        _ = StopExternalAutomationAsync();
    }

    private async Task StopExternalAutomationAsync()
    {
        using var cleanupCancellation = new CancellationTokenSource(ShutdownWaitTimeout);
        try
        {
            var cleanup = Task.WhenAll(
                _fishingService.StopAsync(cleanupCancellation.Token),
                _gatherBuddyService.StopAsync(cleanupCancellation.Token),
                _omniToolboxService.StopAsync(cleanupCancellation.Token),
                _quickSynthesisService.StopAsync(cleanupCancellation.Token));
            await cleanup.WaitAsync(ShutdownWaitTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "External automation cleanup after cancellation failed.");
        }
    }

    private void OnCommand(string command, string args)
    {
        var argSpan = args.AsSpan().Trim();

        // No args → open main window
        if (argSpan.IsEmpty)
        {
            _mainWindow.IsOpen = true;
            return;
        }

        var separator = argSpan.IndexOf(' ');
        var verb = (separator < 0 ? argSpan : argSpan[..separator]).ToString().ToLowerInvariant();
        var payload = separator < 0 ? string.Empty : argSpan[(separator + 1)..].Trim().ToString();

        if (verb == "simulate")
        {
            SimulateSelectedRecipe(_craftActionExecutor.ReadNotebookSelection(false).RecipeId);
            return;
        }

        if (verb == "takeover")
        {
            TakeOverNotebookCraft(_craftStateObserver.GetCurrentState());
            return;
        }

        if (verb == "stop")
        {
            TriggerEmergencyStop("用户用 /ruri stop 停止");
            _log.Information("Emergency stop triggered by user.");
            return;
        }

        if (verb == "ack")
        {
            if (TryAcknowledgeEmergencyStop(out var blockedReason))
                _log.Information("Emergency stop acknowledged and reset.");
            else
                _log.Warning(blockedReason!);
            return;
        }

        if (verb is "p" or "progress")
        {
            OnProgressionCommand(payload);
            return;
        }

        if (verb == "theme")
        {
            if (!Ruri.Ui.Policy.ThemePolicy.TryParse(payload, _configuration.UiTheme, out var theme))
            {
                _log.Warning("用法：/ruri theme [夜间|日间]（dark|light，不带参数时切换）。");
                return;
            }

            _configuration.UiTheme = theme;
            Ruri.Ui.Lumin.LuminPalette.Use(theme);
            SaveConfiguration();
            _log.Information(Ruri.Ui.Policy.ThemePolicy.Switched(theme));
            return;
        }

        if (verb == "status")
        {
            var state = _gameStateProvider.GetState();
            var craft = _craftStateObserver.GetCurrentState();
            _log.Information($"Status: EStop={_emergencyStop.IsTriggered}, CanCraft={state.CanCraft}, " +
                            $"LoggedIn={state.IsLoggedIn}, InCombat={state.IsInCombat}, Crafting={state.IsInCrafting}, " +
                            $"LiveExecutionAvailable={_craftActionExecutor.IsLiveExecutionAvailable}, " +
                            $"RecipeData={_recipeProvider.IsInitialized}, ActionMap={_actionResolver.IsAvailable}, " +
                            $"ActionMapFingerprint={_actionResolver.MappingFingerprint ?? "unavailable"}, " +
                            $"ObserverAvailable={craft.IsAvailable}, ObserverSession={craft.SessionId}, " +
                            $"ObserverRevision={craft.Revision}, " +
                            $"ObserverError={craft.ErrorMessage ?? "none"}, " +
                            $"ObservedRecipe={craft.RecipeId?.ToString() ?? "none"}, " +
                            $"ObservedJob={craft.ClassJobId?.ToString() ?? "none"}, " +
                            $"ObservedStep={craft.Step?.Index.ToString() ?? "none"}, " +
                             $"ObserverCanExecute={craft.CanExecuteAction}");
            _log.Information($"Operation: {DescribeOperationStatus()}");
            _log.Information($"Integration: {DescribeIntegration(_gatherBuddyService.GetStatus())}");
            _log.Information($"Integration: {DescribeIntegration(_vnavmeshNavigator.GetStatus())}");
            _log.Information($"Integration: {DescribeIntegration(_omniToolboxService.GetStatus())}");
            _log.Information($"Maintenance: Repair={_repairService.GetStatus().MinimumDurabilityPercent}%, " +
                             $"DarkMatter={_repairService.GetStatus().DarkMatterCount}, " +
                             $"MateriaCandidates={_materiaExtractionService.GetStatus().Candidates.Count}, " +
                             $"PromeRotation={DescribeCombat(_promeRotationService.GetStatus())}, " +
                             $"Questionable={DescribeQuest(_questionableService.GetStatus())}, " +
                             $"AutoDuty={DescribeExpedition(_expeditionService.GetStatus())}");
            if (craft is { IsAvailable: true, Step: { } step, Bounds: { } bounds })
            {
                _log.Information(
                    $"ObserverValues: Condition={step.Condition}, Progress={step.Progress}/{bounds.MaxProgress}, " +
                    $"Quality={step.Quality}/{bounds.MaxQuality}, " +
                    $"Durability={step.Durability}/{bounds.MaxDurability}, " +
                    $"CP={step.RemainingCP}/{bounds.MaxCP}");
                _log.Information(
                    $"ObserverFlags: Preparing={craft.IsPreparingToCraft}, " +
                    $"Executing={craft.IsActionExecuting}, Occupied={craft.IsOccupied}, " +
                    $"Complete={craft.IsComplete}, Failed={craft.IsFailed}, Aborted={craft.IsAborted}, " +
                    $"PreviousActionObserved={craft.HasObservedPreviousAction}, " +
                    $"ActionResourcesComplete={craft.HasCompleteActionResourceState}");
                _log.Information(
                    $"ObserverBuffs: IQ={step.InnerQuietStacks}, WN={step.WasteNotSteps}, " +
                    $"Manip={step.ManipulationSteps}, Ven={step.VenerationSteps}, " +
                    $"Inno={step.InnovationSteps}, GS={step.GreatStridesSteps}, " +
                    $"FA={step.FinalAppraisalSteps}, MM={step.MuscleMemorySteps}, " +
                    $"HeartAndSoul={step.HasHeartAndSoul}, TrainedPerfection={step.HasTrainedPerfection}");
            }
            return;
        }

        if (verb is "repair" or "equip" or "materia" or "exchange" or "battle" or "battlestop"
            or "quest" or "questpriority" or "queststop" or "desynth" or "expedition" or "expeditionstop")
        {
            if (!TryStartExternalCommand(verb, payload))
                _log.Warning($"无法启动 {verb}：{_operations.ActiveOperationName ?? "插件正在关闭"}。");
            return;
        }

        if (verb == "inventory")
        {
            if (!uint.TryParse(payload, out var itemId) || itemId == 0)
            {
                _log.Warning("Usage: /ruri inventory <ItemId>");
                return;
            }

            var itemName = _itemCatalog.Find(itemId)?.Name ?? "未知物品";
            _log.Information($"[Inventory] {itemName} [{itemId}]: {_inventoryProvider.DescribeItemLocations(itemId)}");
            return;
        }

        if (verb == "dryrun")
        {
            if (string.IsNullOrWhiteSpace(payload))
            {
                _log.Warning("Usage: /ruri dryrun <json>");
                return;
            }

            if (!_recipeProvider.IsInitialized)
            {
                _log.Warning("Recipe data is not ready yet; try again after initialization completes.");
                return;
            }

            if (!_operations.TryStart(
                    "计划检查",
                    PluginOperationKind.PlanCheck,
                    token => RunDryRunAsync(payload, token)))
            {
                _log.Warning($"Cannot start plan check while {_operations.ActiveOperationName ?? "the plugin is shutting down"} is active.");
            }
            return;
        }

        if (verb is "run" or "craft")
        {
            if (string.IsNullOrWhiteSpace(payload))
            {
                _log.Warning("Usage: /ruri run <json>");
                return;
            }
            if (!_recipeProvider.IsInitialized || !_itemCatalog.IsInitialized)
            {
                _log.Warning("Recipe and item data are not ready yet; wait for initialization to complete.");
                return;
            }
            if (!_operations.TryStart("order execution", token => RunSelectedModeAsync(payload, token)))
            {
                _log.Warning(
                    $"Cannot start order execution while {_operations.ActiveOperationName ?? "the plugin is shutting down"} is active.");
            }
            return;
        }

        _log.Information($"Unknown subcommand: {args}");
    }

    private bool TryStartExternalCommand(string verb, string payload)
    {
        var tokens = payload.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return verb switch
        {
            "repair" => _operations.TryStart("auto repair", RunRepairAsync),
            "equip" => _operations.TryStart("equip optimal gear", RunEquipAsync),
            "materia" => _operations.TryStart("extract materia", ct => RunMateriaAsync(tokens, ct)),
            "exchange" => _operations.TryStart("exchange", ct => RunExchangeAsync(tokens, ct)),
            "battle" => _operations.TryStart("PromeRotation combat", ct => RunBattleAsync(tokens, ct)),
            "battlestop" => _operations.TryStart("stop PromeRotation", RunBattleStopAsync),
            "quest" => _operations.TryStart("Questionable quest", ct => RunQuestAsync(tokens, ct)),
            "questpriority" => _operations.TryStart("Questionable quest priority", ct => RunQuestPriorityAsync(payload, ct)),
            "queststop" => _operations.TryStart("stop Questionable", RunQuestStopAsync),
            "desynth" => _operations.TryStart("desynthesis", ct => RunDesynthAsync(tokens, ct)),
            "expedition" => _operations.TryStart("AutoDuty expedition", ct => RunExpeditionAsync(tokens, ct)),
            "expeditionstop" => _operations.TryStart("stop AutoDuty expedition", RunExpeditionStopAsync),
            _ => false,
        };
    }

    private async Task RunRepairAsync(CancellationToken cancellationToken)
    {
        var result = await _repairService.RepairAsync(
            _configuration.AutoRepairThreshold,
            _configuration.PreferNpcRepair,
            cancellationToken).ConfigureAwait(false);
        LogAutomationResult("Repair", result);
    }

    private async Task RunEquipAsync(CancellationToken cancellationToken)
    {
        var result = await _equipmentAdvisor.EquipOptimalAsync(cancellationToken).ConfigureAwait(false);
        LogAutomationResult("Gear", result);
    }

    private async Task RunMateriaAsync(string[] tokens, CancellationToken cancellationToken)
    {
        uint? itemId = null;
        if (tokens.Length > 0 && (!uint.TryParse(tokens[0], out var parsed) || parsed == 0))
        {
            _log.Warning("Usage: /ruri materia [ItemId]");
            return;
        }
        if (tokens.Length > 0)
            itemId = uint.Parse(tokens[0]);
        LogAutomationResult("Materia", await _materiaExtractionService.ExtractAsync(itemId, cancellationToken).ConfigureAwait(false));
    }

    private async Task RunExchangeAsync(string[] tokens, CancellationToken cancellationToken)
    {
        if (tokens.Length != 5
            || !uint.TryParse(tokens[1], out var nodeId)
            || !int.TryParse(tokens[2], out var index)
            || !int.TryParse(tokens[3], out var times)
            || !uint.TryParse(tokens[4], out var outputItemId))
        {
            _log.Warning("Usage: /ruri exchange <addon> <nodeId> <index> <times> <outputItemId>");
            return;
        }
        LogAutomationResult("Exchange", await _exchangeService.ExchangeAsync(new ExchangeTarget
        {
            AddonName = tokens[0],
            ListNodeId = nodeId,
            ListIndex = index,
            Quantity = times,
            OutputItemId = outputItemId,
        }, cancellationToken).ConfigureAwait(false));
    }

    private LevelingSettings ReadLevelingSettings()
        => new()
        {
            TargetLevel = Math.Max(0, _configuration.LevelingTargetLevel),
            JobId = _configuration.LevelingJobId,
            AcrByJob = new Dictionary<uint, string>(_configuration.LevelingAcrByJob ?? []),
            StuckTimeout = TimeSpan.FromMinutes(Math.Max(0, _configuration.LevelingStuckMinutes)),
            MaxRecoveries = Math.Max(0, _configuration.LevelingMaxRecoveries),
        };

    private async Task RunBattleAsync(string[] tokens, CancellationToken cancellationToken)
    {
        var rotation = tokens.Length == 0 ? null : string.Join(' ', tokens);
        LogAutomationResult("PromeRotation", await _promeRotationService.StartAsync(rotation, cancellationToken).ConfigureAwait(false));
    }

    private async Task RunBattleStopAsync(CancellationToken cancellationToken)
        => LogAutomationResult("PromeRotation", await _promeRotationService.StopAsync(cancellationToken).ConfigureAwait(false));

    private async Task RunQuestAsync(string[] tokens, CancellationToken cancellationToken)
    {
        if (tokens.Length != 1)
        {
            _log.Warning("Usage: /ruri quest <QuestId>");
            return;
        }
        LogAutomationResult("Questionable", await _questionableService.StartQuestAsync(tokens[0], false, cancellationToken).ConfigureAwait(false));
    }

    private async Task RunQuestPriorityAsync(string payload, CancellationToken cancellationToken)
        => LogAutomationResult("Questionable", await _questionableService.ImportPriorityAsync(payload, cancellationToken).ConfigureAwait(false));

    private async Task RunQuestStopAsync(CancellationToken cancellationToken)
        => LogAutomationResult("Questionable", await _questionableService.StopAsync(cancellationToken).ConfigureAwait(false));

    private async Task RunDesynthAsync(string[] tokens, CancellationToken cancellationToken)
    {
        if (tokens.Length < 1 || tokens.Length > 2 || !uint.TryParse(tokens[0], out var itemId)
            || itemId == 0 || (tokens.Length == 2 && (!int.TryParse(tokens[1], out var quantity) || quantity <= 0)))
        {
            _log.Warning("Usage: /ruri desynth <ItemId> [quantity]");
            return;
        }
        var amount = tokens.Length == 2 ? int.Parse(tokens[1]) : 1;
        LogAutomationResult("Desynth", await _desynthesisService.DesynthAsync(itemId, amount, cancellationToken).ConfigureAwait(false));
    }

    private async Task RunExpeditionAsync(string[] tokens, CancellationToken cancellationToken)
    {
        if (tokens.Length < 1 || tokens.Length > 2 || !uint.TryParse(tokens[0], out var territoryId)
            || territoryId == 0 || (tokens.Length == 2 && (!int.TryParse(tokens[1], out var loops) || loops <= 0)))
        {
            _log.Warning("Usage: /ruri expedition <TerritoryId> [loops]");
            return;
        }
        var amount = tokens.Length == 2 ? int.Parse(tokens[1]) : 1;
        LogAutomationResult("AutoDuty", await _expeditionService.RunDutyLoopAsync(territoryId, amount, cancellationToken).ConfigureAwait(false));
    }

    private async Task RunExpeditionStopAsync(CancellationToken cancellationToken)
        => LogAutomationResult("AutoDuty", await _expeditionService.StopAsync(cancellationToken).ConfigureAwait(false));

    private void LogAutomationResult(string name, Core.Automation.AutomationResult result)
        => _log.Information($"[{name}] {result.Disposition}: {result.Detail ?? "none"}");

    private static string DescribeCombat(CombatAutomationStatus status)
        => status.Available ? $"{(status.IsRunning ? "运行中" : "已停止")} ({status.CurrentRotation ?? "无循环"})" : status.Detail ?? "不可用";

    private static string DescribeQuest(QuestAutomationStatus status)
        => status.Available ? $"{(status.IsRunning ? "运行中" : "已停止")} ({status.CurrentQuestId ?? "无任务"})" : status.Detail ?? "不可用";

    private static string DescribeExpedition(ExpeditionStatus status)
        => status.Available ? $"{(status.IsRunning ? "循环中" : "已停止")}/{(status.IsNavigating ? "导航中" : "待机")}" : status.Detail ?? "不可用";

    private async Task RunDryRunAsync(string json, CancellationToken cancellationToken)
    {
        try
        {
            _emergencyStop.ThrowIfTriggered();
            var prepared = await PrepareOrderStrategyAsync(json, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            if (!prepared.Result.Success || string.IsNullOrWhiteSpace(prepared.Json))
            {
                _log.Warning(prepared.Result.ErrorMessage ?? "材料方案生成失败。");
                return;
            }

            await RefreshGearsetCrafterStatsAsync(cancellationToken).ConfigureAwait(false);
            var result = await _orchestrator.ProcessDryRunAsync(prepared.Json, _executorRegistry, cancellationToken)
                .ConfigureAwait(false);

            _log.Information($"DryRun result: Success={result.Success}, Steps={result.Plan.Steps.Count}");
            foreach (var step in result.Plan.Steps)
                _log.Information($"  step {step.Type} item {step.ItemId} x{step.Quantity} source={step.Source}{(step.RecipeId != 0 ? $" recipe {step.RecipeId}" : "")}");
            foreach (var evt in result.Timeline)
            {
                _log.Information($"  [{evt.Phase}] {evt.Success}: {evt.Detail}");
            }
        }
        catch (EmergencyStopException)
        {
            _log.Warning("DryRun was stopped by emergency stop.");
        }
        catch (OperationCanceledException)
        {
            _log.Information("DryRun was cancelled.");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Error during dry run.");
        }
    }

    private async Task RunSelectedModeAsync(string json, CancellationToken cancellationToken)
    {
        try
        {
            _emergencyStop.ThrowIfTriggered();
            OperationModeResult result;
            if (_configuration.OperationMode == OperationMode.Orders)
            {
                var prepared = await PrepareOrderStrategyAsync(
                        json,
                        cancellationToken: cancellationToken,
                        forceMarketRefresh: true,
                        allowStaleQuotes: false)
                    .ConfigureAwait(false);
                result = await ExecutePreparedOrderStrategyAsync(prepared, cancellationToken)
                    .ConfigureAwait(false);
            }
            else if (_configuration.OperationMode == OperationMode.PerpetualOrders)
            {
                result = await ExecutePerpetualOrderModeAsync(json, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                result = await _operationModeRegistry.RunAsync(
                        _configuration.OperationMode,
                        new OperationModeRequest(json),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            _log.Information(
                $"Mode result: Mode={_configuration.OperationMode}, Success={result.Success}, "
                + $"Cycles={result.CompletedCycles}, Detail={result.Detail ?? "none"}");
        }
        catch (EmergencyStopException)
        {
            _log.Warning("Order execution was stopped by emergency stop.");
        }
        catch (OperationCanceledException)
        {
            _log.Information("Order execution was cancelled.");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Error during order execution.");
        }
    }

    private async Task<OperationModeResult> ExecuteOrderCycleAsync(
        string json,
        CancellationToken cancellationToken)
    {
        using var historyOperation = _productionHistoryStore.BeginOperation();
        var preparation = await RunAutomationPreparationAsync(cancellationToken).ConfigureAwait(false);
        if (!preparation.Success)
            return OperationModeResult.Failed(preparation.Detail ?? "自动准备失败。", canRetry: preparation.Retryable);

        var result = await _orchestrator.ProcessAsync(
            json,
            _executorRegistry,
            cancellationToken).ConfigureAwait(false);
        _lastOrderResult = result;
        foreach (var evt in result.Timeline)
            _log.Information($"  [{evt.Phase}] {evt.Success}: {evt.Detail}");
        var indeterminate = result.FailureDisposition == PlanStepExecutionDisposition.Indeterminate;
        return result.Success
            ? OperationModeResult.Completed(
                $"{result.Plan.Steps.Count} 个步骤全部完成，已确认到背包。")
            : OperationModeResult.Failed(
                result.ErrorMessage ?? "订单执行失败。",
                canRetry: !indeterminate);
    }

    private async Task<PreparationResult> RunAutomationPreparationAsync(CancellationToken cancellationToken)
    {
        _emergencyStop.ThrowIfTriggered();
        _materiaBetweenCraftsSuppressed = false;

        if (_configuration.AutoEquipOptimalEnabled && !Ruri.Core.Execution.CraftInPlace.AsIs)
        {
            OperationProgress.Report("准备：切换最优装备");
            var equip = await _equipmentAdvisor.EquipOptimalAsync(cancellationToken).ConfigureAwait(false);
            LogAutomationResult("AutoEquip", equip);
            if (equip.Disposition != Core.Automation.AutomationDisposition.Completed)
            {
                // A remote request often arrives while the player is on a combat job.
                // That job may have no saved gearset, while NativeCraftStepExecutor
                // can still switch to and validate the recipe's crafting gearset.
                // Do not abort at this current-job-only probe; retain hard failure for
                // all other equip errors.
                if (!IsMissingSavedGearset(equip))
                    return PreparationResult.Failed(equip.Detail ?? "自动最强装备失败。", equip.Disposition == Core.Automation.AutomationDisposition.Indeterminate);

                _log.Warning($"[AutoEquip] {equip.Detail} 将由制作步骤按配方职业切换装备。");
            }
        }

        if (_configuration.AutoRepairEnabled)
        {
            OperationProgress.Report("准备：检查并修理装备");
            var repair = await AutomationRetryPolicy.ExecuteAsync(
                token => _repairService.RepairAsync(
                    EffectiveRepairThreshold,
                    _configuration.PreferNpcRepair,
                    token),
                IsEquipmentContainerReadinessFailure,
                MaintenanceRetryOptions,
                cancellationToken).ConfigureAwait(false);
            LogAutomationResult("AutoRepair", repair);
            if (repair.Disposition != Core.Automation.AutomationDisposition.Completed)
                return PreparationResult.Failed(repair.Detail ?? "自动修理失败。", repair.Disposition == Core.Automation.AutomationDisposition.Indeterminate);
        }

        if (_configuration.AutoExtractMateriaEnabled)
        {
            OperationProgress.Report("准备：精制魔晶石");
            var materia = await _materiaExtractionService.ExtractAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            LogAutomationResult("AutoMateria", materia);
            // Materia is optional upkeep: a full bag or a blocked window is reported but does not
            // stop the order (repair, which the safety guard depends on, still does).
            if (materia.Disposition != Core.Automation.AutomationDisposition.Completed)
                _log.Warning($"[AutoMateria] 订单前精制魔晶石未完成，继续执行订单：{materia.Detail ?? "自动精制魔晶石失败。"}");
        }

        return PreparationResult.Successful();
    }

    /// <summary>
    /// The configured threshold, raised to the safety floor so a low setting can never let
    /// gear wear below the point where <see cref="SecurityGuard"/> refuses to craft.
    /// </summary>
    private int EffectiveRepairThreshold
        => Math.Max(_configuration.AutoRepairThreshold, SecurityGuard.MinimumGearDurabilityPercent);

    private bool GearNeedsRepairBetweenCrafts(GameState state)
        => _configuration.AutoRepairEnabled
           && state.GearDurabilityPercent >= 0
           && state.GearDurabilityPercent <= EffectiveRepairThreshold;

    /// <summary>
    /// Crafting raises spiritbond, so gear can reach 100% in the middle of an order; like the
    /// DailyRoutines "自动精制魔晶石" behaviour, it is extracted as soon as that happens.
    /// </summary>
    private bool MateriaReadyBetweenCrafts()
    {
        if (!_configuration.AutoExtractMateriaEnabled || _materiaBetweenCraftsSuppressed)
            return false;
        var status = _materiaExtractionService.GetStatus();
        return MateriaExtractionPolicy.ShouldExtract(status);
    }

    /// <summary>Between-craft maintenance: repair first (required), then materia (best effort).</summary>
    private async Task<string?> MaintainGearBetweenCraftsAsync(CancellationToken cancellationToken)
    {
        if (GearNeedsRepairBetweenCrafts(_gameStateProvider.GetState())
            && await RepairBetweenCraftsAsync(cancellationToken).ConfigureAwait(false) is { } repairFailure)
            return repairFailure;

        if (!MateriaReadyBetweenCrafts())
            return null;

        OperationProgress.Report("制作中：装备精炼度已满，正在精制魔晶石");
        var materia = await _materiaExtractionService.ExtractAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        LogAutomationResult("AutoMateria", materia);
        if (materia.Disposition != Core.Automation.AutomationDisposition.Completed)
        {
            // Materia is optional: a failure (bag full, window blocked) must not stop the order,
            // and is not retried before every remaining craft of this order.
            _materiaBetweenCraftsSuppressed = true;
            _log.Warning($"[AutoMateria] 制作间隙精制魔晶石未完成，本次订单不再尝试：{materia.Detail}");
        }

        return null;
    }

    private async Task<string?> RepairBetweenCraftsAsync(CancellationToken cancellationToken)
    {
        OperationProgress.Report("制作中：装备耐久不足，正在修理");
        var repair = await AutomationRetryPolicy.ExecuteAsync(
            token => _repairService.RepairAsync(
                EffectiveRepairThreshold,
                _configuration.PreferNpcRepair,
                token),
            IsEquipmentContainerReadinessFailure,
            MaintenanceRetryOptions,
            cancellationToken).ConfigureAwait(false);
        LogAutomationResult("AutoRepair", repair);
        return repair.Disposition == Core.Automation.AutomationDisposition.Completed
            ? null
            : repair.Detail ?? "自动修理失败。";
    }

    private static bool IsEquipmentContainerReadinessFailure(AutomationResult result)
        => result.Disposition == Core.Automation.AutomationDisposition.Indeterminate
           && (result.Detail?.Contains("装备容器尚未加载", StringComparison.Ordinal) == true
               || result.Detail?.Contains("equipment container", StringComparison.OrdinalIgnoreCase) == true);

    private static bool IsMissingSavedGearset(AutomationResult result)
        => result.Disposition == Core.Automation.AutomationDisposition.Rejected
           && ((result.Detail?.Contains("没有找到职业", StringComparison.Ordinal) == true
                && result.Detail.Contains("完整已保存装备套装", StringComparison.Ordinal))
               || result.Detail?.Contains("No valid gearset", StringComparison.OrdinalIgnoreCase) == true
               || result.Detail?.Contains("no complete saved gearset", StringComparison.OrdinalIgnoreCase) == true);

    private async Task<bool> PrepareCraftingLocationAsync(int crafts, CancellationToken cancellationToken)
    {
        var estateChosen = _configuration.CraftingLocation == CraftingLocation.PrivateEstate;
        var inCity = await _framework.RunOnFrameworkThread(() =>
            _profitDataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(_clientState.TerritoryType) is { } t
            && t.TerritoryIntendedUse.RowId == CityIntendedUse).ConfigureAwait(false);
        if (!Ruri.Core.Execution.CraftInPlace.ShouldGoHome(estateChosen, _configuration.CraftAwayFromCities,
                _configuration.CraftHomeLongBatch, inCity, crafts))
            return true;
        // The owner's own choice of the house must get there; the city / long-batch rule falls back to crafting here.
        var mustArrive = estateChosen && !Ruri.Core.Execution.CraftInPlace.Active;
        _log.Information($"[CraftingLocation] 回家制作（{(inCity ? "在主城" : estateChosen ? "设置为房子" : $"{crafts} 次制作")}）。");

        var result = await _lifestreamNavigator.ReturnAfterGatherAsync(
                GatherCompletionDestination.PrivateEstate,
                cancellationToken)
            .ConfigureAwait(false);
        if (!result.Success)
            _log.Error($"[CraftingLocation] Private estate navigation failed: {result.Detail}");
        else
            _log.Information($"[CraftingLocation] {result.Detail}");
        if (!result.Success && !mustArrive)
        {
            _log.Warning("[CraftingLocation] 回不了家，就在这里做。");
            return true;
        }

        return result.Success;
    }

    /// <summary>TerritoryIntendedUse of the cities (利姆萨·罗敏萨 … 伊修加德, 图莱尤拉).</summary>
    private const uint CityIntendedUse = 0;

    private async Task<OperationModeResult> PrepareAndExecuteOrderCycleAsync(
        string originalJson,
        CancellationToken cancellationToken)
    {
        var prepared = await PrepareOrderStrategyAsync(
                originalJson,
                cancellationToken: cancellationToken,
                forceMarketRefresh: true,
                allowStaleQuotes: false)
            .ConfigureAwait(false);
        if (!prepared.Result.Success || string.IsNullOrWhiteSpace(prepared.Json))
        {
            return OperationModeResult.Failed(
                prepared.Result.ErrorMessage ?? "材料方案生成失败。");
        }

        // 「雇员」 source: take what the plan would buy / gather out of the retainers first, then
        // plan again so only the rest is bought or gathered.
        if (await SupplyFromRetainersAsync(prepared.Plan, cancellationToken).ConfigureAwait(false))
        {
            var replanned = await PrepareOrderStrategyAsync(
                    originalJson,
                    cancellationToken: cancellationToken,
                    forceMarketRefresh: false,
                    allowStaleQuotes: true)
                .ConfigureAwait(false);
            if (replanned.Result.Success && !string.IsNullOrWhiteSpace(replanned.Json))
                prepared = replanned;
        }

        _orderExecutionMetrics.Begin(
            prepared.Result.Estimate.EstimatedGil,
            prepared.Result.Estimate.EstimatedDuration);
        try
        {
            return await ExecuteOrderCycleAsync(prepared.Json, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _orderExecutionMetrics.Complete();
        }
    }

    private async Task<string> RunDeveloperProbeAsync(CancellationToken cancellationToken)
    {
        await ProbeExternalIntegrationsAsync(cancellationToken).ConfigureAwait(false);
        var available = new[]
        {
            GatherBuddyStatus,
            VnavmeshStatus,
            FishingStatus,
            OmniToolboxStatus,
        }.Count(status => status.IsAvailable);
        return $"外部插件检测完成：{available}/4 可用。";
    }

    public void Dispose()
    {
        _disposing = true;
        _recipeMenus.OnMenuOpened -= OnRecipeMenu;
        // First release every background reader that is waiting for the framework thread:
        // Dispose itself runs on that thread, so those reads could only time out (5 s each)
        // and would hold the shutdown wait below for the full timeout.
        FrameworkThreadGateLifetime.BeginShutdown(_framework);
        _pluginInterface.UiBuilder.Draw -= OnUiBuilderDraw;
        _pluginInterface.UiBuilder.OpenMainUi -= OpenMainUi;
        _pluginInterface.UiBuilder.OpenConfigUi -= OpenMainUi;
        _pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
        _commandManager.RemoveHandler(CommandName);
        if (_instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Not the owner (should not happen); nothing to release.
            }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }

        StopOperationsForUnload(_gatherBuddyService);
        _questEngine.Dispose();
        _promeRotationService.StopForUnload();
        _questionableService.StopForUnload();

        _gearsetReplacePrompt?.Dispose();
        _cosmicHost?.Dispose();
        _retainerListingService.Dispose();
        _retainerGuard.Restore();
        _retainerInventoryTracker.Dispose();
        _vnavmeshNavigator.Dispose();
        _lifestreamNavigator.Dispose();
        _fishingService.Dispose();
        _fishingDataProvider.Dispose();
        _builtInFishingService.Dispose();
        _omniToolboxService.Dispose();
        _marketRequestObserver.Dispose();
        _sameDataCenterPurchaseService.Dispose();
        _marketPurchaseTracker.Dispose();
        _marketPriceService.Dispose();
        _deliveryService.Dispose();
        _autoTradeAssistant.Dispose();
        _gatherBuddyService.Dispose();
        _craftStateObserver.Dispose();
        _quickSynthesisService.Dispose();
        _windowSystem.RemoveAllWindows();
        _mainWindow.Dispose();
        try
        {
            _productionHistoryStore.Flush();
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[ProductionHistory] Final flush during unload failed.");
        }
        SaveConfiguration();

        _log.Information("琉璃的宝石 disposed.");
        _fileLog?.Dispose();
    }

    /// <summary>
    /// Newly observed crafting stats are persisted with the configuration. Bursts (job switches,
    /// gear changes) are coalesced into one save after a short delay; unload saves anyway.
    /// </summary>
    private void ScheduleCrafterStatsSave()
    {
        if (_disposing || Interlocked.Exchange(ref _crafterStatsSaveScheduled, 1) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(CrafterStatsSaveDelay).ConfigureAwait(false);
                if (!_disposing)
                    SaveConfiguration();
            }
            finally
            {
                Interlocked.Exchange(ref _crafterStatsSaveScheduled, 0);
            }
        });
    }

    private static readonly TimeSpan CrafterStatsSaveDelay = TimeSpan.FromSeconds(30);

    public void SaveConfiguration()
    {
        try
        {
            // The UI thread and the license heartbeat (thread pool) both save; serialize the
            // writes so two concurrent serializations never race on the same config file.
            lock (_configSaveSync)
            {
                if (_crafterStats is not null)
                    _configuration.KnownCrafterStats = _crafterStats.Export();
                _configStorage ??= new PluginConfigStorage();
                _configStorage.Data = _configuration;
                _pluginInterface.SavePluginConfig(_configStorage);
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to save plugin configuration.");
        }
    }

    private void StopOperationsForUnload(IUnloadAwareGatheringService? gatherBuddyService)
    {
        DispatchOwnedStopsForUnload(gatherBuddyService);

        var timeout = _framework.IsInFrameworkUpdateThread
            ? FrameworkThreadShutdownWaitTimeout
            : ShutdownWaitTimeout;
        if (_operations.BeginShutdownAndWait(timeout))
            return;

        _log.Error(
            $"卸载插件时等待当前任务超过 {timeout.TotalSeconds:0} 秒"
            + $"（阶段：{_operations.GetStatus()?.Phase ?? "未知"}），已继续卸载；"
            + "请手动确认游戏里的状态。");
    }

    private void DispatchOwnedStopsForUnload(IUnloadAwareGatheringService? gatherBuddyService)
    {
        // Abort any normal asynchronous stop that may already be waiting for a Framework
        // callback. The synchronous callback below becomes the sole unload cleanup owner.
        gatherBuddyService?.BeginUnload();

        void Dispatch()
        {
            try
            {
                gatherBuddyService?.StopOwnedRequestForUnload();
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Could not issue the GatherBuddy unload stop.");
            }

        }

        if (_framework.IsInFrameworkUpdateThread)
        {
            Dispatch();
            return;
        }

        try
        {
            var dispatchTask = _framework.RunOnFrameworkThread(Dispatch);
            if (!dispatchTask.Wait(ShutdownWaitTimeout))
            {
                _log.Error(
                    $"卸载时通知外部插件停止超过 {ShutdownWaitTimeout.TotalSeconds:0} 秒。");
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to dispatch external unload stops on the Framework thread.");
        }
    }

    private TimeSpan ReadStallWarningThreshold()
    {
        var minutes = _configuration?.OperationStallWarningMinutes ?? 0;
        return minutes >= 1
            ? TimeSpan.FromMinutes(minutes)
            : PluginOperationWatchdogOptions.DefaultStallWarningThreshold;
    }

    private void OnOperationStalled(PluginOperationStatus status)
    {
        _log.Warning(
            $"[Watchdog] 任务“{Ruri.Ui.Policy.UiText.OperationName(status.Name)}”已 {status.SinceLastProgress.TotalMinutes:0.#} 分钟没有新的进展，"
            + $"当前阶段：{status.Phase ?? "未报告"}。可能卡住：请检查游戏画面与外部插件状态；"
            + "钓鱼窗口或限时采集点等待属于正常长时间等待。需要时可点击停止。");
    }

    private void OnOperationAbandoned(PluginOperationStatus status)
    {
        var seconds = status.SinceStopRequested?.TotalSeconds ?? 0;
        var reason =
            $"任务“{Ruri.Ui.Policy.UiText.OperationName(status.Name)}”在停止请求后 {seconds:0} 秒仍未退出（阶段：{status.Phase ?? "未报告"}），"
            + "已强制释放任务占用。后台残留任务可能仍在等待外部插件或游戏响应；"
            + "请确认游戏状态后再解除紧急停止（/ruri ack），若仍有异常动作请重载插件。";
        _log.Error($"[Watchdog] {reason}");
        // Fail closed: a task that ignores its stop request leaves the game state unknown. The
        // latch keeps new automation from starting until the user acknowledges it.
        _emergencyStop?.Trigger(reason);
    }

    private void OnAbandonedOperationExited(AbandonedOperationInfo info)
        => _log.Warning($"[Watchdog] 已强制释放的任务“{info.Name}”现已退出（最后阶段：{info.Phase ?? "未报告"}）。");

    private string DescribeOperationStatus()
    {
        var status = _operations.GetStatus();
        var abandoned = _operations.LastAbandonedOperation;
        var abandonedText = abandoned is null
            ? string.Empty
            : $", LastAbandoned={abandoned.Name} (exited={abandoned.HasExited})";
        return status is null
            ? $"idle{abandonedText}"
            : $"{status.Name}, Phase={status.Phase ?? "none"}, "
              + $"SinceProgress={status.SinceLastProgress.TotalSeconds:0}s, Stopping={status.IsStopping}, "
              + $"Stalled={status.IsStalled}{abandonedText}";
    }

    private static string DescribeIntegration(IntegrationStatus status)
        => $"{status.IntegrationName}: Available={status.IsAvailable}, Busy={status.IsBusy}, " +
           $"Version={status.Version ?? "unknown"}, Detail={status.Detail ?? "none"}, " +
           $"ObservedAt={status.ObservedAtUtc:O}";

    private async Task<(string? DataCenter, string? CurrentWorld)> ReadCurrentMarketIdentityAsync(
        CancellationToken cancellationToken)
    {
        (string? DataCenter, string? CurrentWorld) ReadIdentity()
        {
            var player = _objectTable.LocalPlayer;
            if (player?.CurrentWorld.IsValid != true)
                return (null, null);

            var world = player.CurrentWorld.Value;
            return (
                world.DataCenter.IsValid ? world.DataCenter.Value.Name.ToString() : null,
                world.Name.ToString());
        }

        return await _framework.Run(ReadIdentity, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> ReadCurrentWorldNameAsync(CancellationToken cancellationToken)
        => (await ReadCurrentMarketIdentityAsync(cancellationToken).ConfigureAwait(false)).CurrentWorld;

    private async Task<string?> ReadHomeWorldNameAsync(CancellationToken cancellationToken)
    {
        string? ReadHome()
        {
            var player = _objectTable.LocalPlayer;
            return player?.HomeWorld.IsValid == true
                ? player.HomeWorld.Value.Name.ToString()
                : null;
        }

        return await _framework.Run(ReadHome, cancellationToken).ConfigureAwait(false);
    }

    private static OrderImport ToOrderImport(Order order)
        => new()
        {
            Name = order.Name,
            ItemId = order.ItemId,
            Quantity = order.Quantity,
            Hq = order.Hq,
            Collectable = order.Collectable,
            QuickSynth = order.QuickSynth,
            SkipIfEnough = order.SkipIfEnough,
            PreferredRecipeId = order.PreferredRecipeId,
            SourceIntent = order.SourceIntent,
            FishingPresetName = order.FishingPresetName,
            PreferredClassJobId = order.PreferredClassJobId,
            MaterialSourceOverrides = new Dictionary<uint, MaterialSourceType>(order.MaterialSourceOverrides),
            // Written explicitly so the planner's own gather choices are not read as user pins.
            FreshGatherMaterialIds = [.. order.FreshGatherMaterialIds],
            FreshMaterials = order.FreshMaterials,
            MaterialQualityOverrides = new Dictionary<uint, bool>(order.MaterialQualityOverrides),
            MaxUnitPrice = order.MaxUnitPrice,
            MaterialMaxUnitPrices = new Dictionary<uint, int>(order.MaterialMaxUnitPrices),
            MaterialMarketTargets = [.. order.MaterialMarketTargets],
            MaterialFallbackPolicies = new Dictionary<uint, MaterialFallbackPolicy>(order.MaterialFallbackPolicies),
        };
}

internal sealed record PreparedOrderStrategy(
    MaterialStrategyResult Result,
    string? Json,
    PurchaseConfirmationSummary PurchaseConfirmation,
    Plan? Plan = null);
internal sealed record PreparationResult(bool Success, string? Detail, bool Retryable)
{
    public static PreparationResult Successful() => new(true, null, false);
    public static PreparationResult Failed(string detail, bool retryable) => new(false, detail, retryable);
}

/// <summary>
/// Adapter that bridges Dalamud's IPluginLog to Core's ILogger.
/// </summary>
internal sealed class DalamudLogger : ILogger
{
    private readonly IPluginLog _log;

    public DalamudLogger(IPluginLog log) => _log = log;

    public void Debug(string message) => _log.Debug(message);
    public void Information(string message) => _log.Information(message);
    public void Warning(string message) => _log.Warning(message);
    public void Error(string message) => _log.Error(message);
    public void Error(Exception ex, string message) => _log.Error(ex, message);
}
