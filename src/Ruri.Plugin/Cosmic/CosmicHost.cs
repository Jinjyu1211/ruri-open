using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Interfaces;
using Ruri.Core.Safety;
using Ruri.Cosmic.Config;
using Ruri.Cosmic.Game;
using Ruri.Crafting;
using Ruri.Crafting.Execution;
using Ruri.Core.Models;
using Ruri.Planning.Execution;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Cosmic.Hosting;

/// <summary>
/// Plugin-side wiring for the cosmic module: a dedicated native craft executor bound to the cosmic
/// recipe notebook and cosmo pouch, the built-in fisher in in-place mode, and the module itself.
/// </summary>
internal sealed class CosmicHost : IDisposable
{
    private readonly CosmicCraftBridge _crafter;

    // Constructor injection: Dalamud injects [PluginService] properties before running the
    // constructor, so "= null!" property initializers would wipe them back to null.
    private sealed class Services(ITargetManager targets, IChatGui chat, IGameConfig gameConfig)
    {
        public ITargetManager Targets { get; } = targets;
        public IChatGui Chat { get; } = chat;
        public IGameConfig GameConfig { get; } = gameConfig;
    }

    public CosmicHost(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IClientState clientState,
        IObjectTable objectTable,
        ICondition condition,
        IGameGui gameGui,
        IDataManager dataManager,
        ITextureProvider textureProvider,
        IPluginLog log,
        ICommandManager commandManager,
        WindowSystem windows,
        IRecipeProvider recipeProvider,
        IInventoryProvider inventoryProvider,
        IGameStateProvider gameStateProvider,
        SecurityGuard securityGuard,
        EmergencyStop emergencyStop,
        ICraftActionExecutor craftActionExecutor,
        INativeCraftSessionRunner sessionRunner,
        ICraftPreflightEvaluator preflightEvaluator,
        DalamudCraftingConsumableService craftingConsumables,
        ILogger logger,
        Func<CollectableTierPreference> collectableTier,
        BuiltInFishingService fishing,
        Func<UiThemeMode> theme)
    {
        var extra = pluginInterface.Create<Services>()
            ?? throw new InvalidOperationException("Dalamud 没有提供宇宙探索模块所需的服务。");

        var wksExecutor = new WksCraftActionExecutor(
            craftActionExecutor,
            framework,
            gameGui,
            condition,
            recipeId => recipeProvider.GetRecipe(recipeId) is { } r
                ? dataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(r.ItemResultId)?.Name.ExtractText()
                : null);
        var pouch = new CosmopouchInventoryProvider(inventoryProvider, framework);
        var targets = new CosmicQualityTargets();
        var craftExecutor = new NativeCraftStepExecutor(
            recipeProvider,
            pouch,
            gameStateProvider,
            securityGuard,
            emergencyStop,
            wksExecutor,
            sessionRunner,
            logger,
            preflightEvaluator: preflightEvaluator,
            collectableTierPreference: collectableTier,
            options: NativeCraftExecutionOptions.Default with
            {
                UseLiveMissionSolver = true,
                PrepareMissionConsumables = ct => PrepareConsumablesAsync(framework, dataManager, craftingConsumables, targets.Profile, ct),
                TrustObservedCompletion = true,
                IgnoreFullBag = true,
                // The synthesis itself was seen complete and the engine checks materials and rating
                // afterwards; a product the mission takes directly would only run out the full 3 s.
                InventoryObservationTimeout = TimeSpan.FromMilliseconds(500),
                QualityTargets = targets.For,
            });
        _crafter = new CosmicCraftBridge(
            craftExecutor,
            targets,
            () => gameStateProvider.GetState() is var state ? (state.Craftsmanship, state.Control, state.MaxCraftingPoints) : default,
            recipeId => recipeProvider.GetRecipe(recipeId) is { } recipe
                ? [recipe.ItemResultId, .. recipe.Ingredients.Select(static ingredient => ingredient.ItemId)]
                : Array.Empty<uint>(),
            pouch.Track,
            plan => wksExecutor.TempActions.Begin(plan),
            logger);

        var port = new InPlaceFisherPort(
            () => fishing.InPlaceUnavailableReason,
            () => fishing.InPlaceIsRunning,
            () => fishing.InPlaceStatus,
            () => fishing.InPlaceFault,
            fishing.TryStartInPlace,
            fishing.RequestStopInPlace);

        Module = new CosmicModule(
            new CosmicServices(pluginInterface, framework, clientState, objectTable, condition, gameGui, extra.Targets, extra.Chat,
                dataManager, textureProvider, log, commandManager, extra.GameConfig),
            _crafter,
            port,
            () => fishing.InPlaceSettings,
            windows);

        // The cosmic windows draw with ruri's own Lumin theme (and follow its 夜间 / 日间 switch).
        Module.Ui.IsLightTheme = () => ThemePolicy.Normalize(theme()) == UiThemeMode.Light;
        Module.Ui.WindowStyle = () =>
        {
            LuminPalette.Use(theme());
            return LuminTheme.PushGlobalStyle();
        };
    }

    public CosmicModule Module { get; }

    public void OpenMainWindow() => Module.Main.IsOpen = true;

    public void OpenPage(string page) => Module.Main.OpenPage(page);

    public void Stop(string reason)
    {
        if (Module.Engine.IsRunning)
            Module.Engine.Stop(reason);
    }

    /// <summary>
    /// Per-recipe food, medicine and manuals from the cosmic craft profile, each skipped while its
    /// status is already up (the manual's status comes from the item's ItemAction row).
    /// </summary>
    private static async Task<string?> PrepareConsumablesAsync(IFramework framework, IDataManager data,
        DalamudCraftingConsumableService consumables, CraftProfile profile, CancellationToken ct)
    {
        var error = await consumables.PrepareMissionAsync(profile.FoodId, profile.FoodHq,
            profile.MedicineId, profile.MedicineHq, ct).ConfigureAwait(false);
        if (error != null || (profile.ManualId == 0 && profile.SquadronManualId == 0))
            return error;
        uint ManualStatus(uint itemId)
        {
            if (itemId == 0 || data.GetExcelSheet<Lumina.Excel.Sheets.Item>().GetRowOrDefault(itemId)?.ItemAction.ValueNullable is not { } action)
                return 0;
            var status = action.Data[0];
            return data.GetExcelSheet<Lumina.Excel.Sheets.Status>().GetRowOrDefault(status) is { } row && !row.Name.IsEmpty ? status : 0u;
        }

        var manualStatus = ManualStatus(profile.ManualId);
        var squadronStatus = ManualStatus(profile.SquadronManualId);
        await framework.Run(() => UseManuals(profile, manualStatus, squadronStatus), ct).ConfigureAwait(false);
        return null;
    }

    private static unsafe void UseManuals(CraftProfile profile, uint manualStatus, uint squadronStatus)
    {
        var player = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.GetLocalPlayer();
        if (player == null)
            return;
        var status = player->StatusManager;
        var am = ActionManager.Instance();
        void Use(uint item, bool hq, uint statusId)
        {
            if (item == 0 || (statusId != 0 && status.HasStatus(statusId)))
                return;
            var id = hq ? item + 1_000_000 : item;
            if (am->GetActionStatus(ActionType.Item, id) == 0)
                am->UseAction(ActionType.Item, id, extraParam: 65535);
        }

        if (manualStatus != 0)
            Use(profile.ManualId, false, manualStatus);
        if (squadronStatus != 0)
            Use(profile.SquadronManualId, false, squadronStatus);
    }

    public void Dispose()
    {
        Module.Dispose();
        _crafter.Dispose();
    }
}
