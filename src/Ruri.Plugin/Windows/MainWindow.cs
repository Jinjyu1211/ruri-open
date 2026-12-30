using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Safety;
using Ruri.Models;
using Ruri.Planning;
using Ruri.Ui.Host;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;

namespace Ruri.Windows;

/// <summary>
/// Main order editor, execution preview and runtime status window. The window is split
/// into feature partials (Shell, Overview, Workspace, OrderEditor, MaterialPreview, OrderTable,
/// Plan, MarketStrategy, Monitor, Execution, Settings, GatheringSettings, Diagnostics,
/// Integrations, Cosmic, SolverPreview, Presets, Delivery, History, popups). Every plugin dependency goes
/// through <see cref="IRuriUiHost"/> so the same code renders in the offline preview.
/// </summary>
public sealed partial class MainWindow : Window, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private const int NavWorkspace = (int)NavPage.Workspace;
    private const int NavPresets = (int)NavPage.Presets;
    private const int NavProfit = (int)NavPage.Profit;
    private const int NavDelivery = (int)NavPage.Delivery;
    private const int NavHistory = (int)NavPage.History;
    private const int NavCosmic = (int)NavPage.Cosmic;
    private const int NavLeveling = (int)NavPage.Leveling;
    private const int NavQuests = (int)NavPage.Quests;
    private const int NavScrips = (int)NavPage.Scrips;
    private const int NavInventory = (int)NavPage.Inventory;
    private const int NavRelic = (int)NavPage.Relic;
    private const int NavIsland = (int)NavPage.Island;
    private const int NavSettings = (int)NavPage.Settings;
    private const int NavDiagnostics = (int)NavPage.Diagnostics;
    private const int NavOverview = (int)NavPage.Overview;

    private readonly EmergencyStop _emergencyStop;
    private readonly SecurityGuard _securityGuard;
    private readonly IGameStateProvider _gameStateProvider;
    private readonly IItemCatalog _itemCatalog;
    private readonly IRecipeProvider _recipeProvider;
    private readonly OrderOrchestrator _orchestrator;
    private readonly ILogger _logger;
    private readonly IRuriUiHost _host;
    private readonly IItemIconSource _icons;
    private readonly ICraftActionExecutor _actionExecutor;
    private readonly PluginConfiguration _configuration;
    private readonly IProductionHistoryStore? _historyStore;
    private readonly List<OrderDraft> _orders = [];

    // Background completions that touch UI-owned state (order list, toasts) are queued
    // here and applied at the start of the next Draw, on the UI thread.
    private readonly ConcurrentQueue<Action> _uiThreadQueue = new();

    private readonly LuminShell.NavItem[] _navItems = new LuminShell.NavItem[NavCatalog.PageCount];
    private static readonly LuminShell.NavGroup[] NavGroups =
        NavCatalog.Groups.Select(static group => new LuminShell.NavGroup(group.Heading, group.Pages.Select(static page => (int)page).ToArray())).ToArray();

    private readonly Action _drawOverview;
    private readonly Action _drawWorkspace;
    private readonly Action _drawPresets;
    private readonly Action _drawDelivery;
    private readonly Action _drawHistory;
    private readonly Action _drawCosmic;
    private readonly Action _drawProfit;
    private readonly Action _drawSettings;
    private readonly Action _drawLeveling;
    private readonly Action _drawQuests;
    private readonly Action _drawScrips;
    private readonly Action _drawRelic;
    private readonly Action _drawIsland;
    private readonly Action _drawInventory;
    private readonly Action _drawDiagnostics;
    private readonly Action _drawRailFooter;

    private OrchestrationResult? _lastResult;
    private GameState? _cachedUiGameState;
    private long _nextGameStateRefresh;
    private string _orderJson = "[]";
    private string _statusMessage = string.Empty;
    private int _selectedNavTab = NavOverview;

    private readonly TitleBarButton _themeTitleButton;

    // Lumin style scope: pushed for this window's full frame in PreDraw and
    // released in PostDraw so the theme never leaks into other plugin windows.
    private LuminUiStyleScope? _luminStyleScope;

    internal MainWindow(
        EmergencyStop emergencyStop,
        SecurityGuard securityGuard,
        IGameStateProvider gameStateProvider,
        IItemCatalog itemCatalog,
        IRecipeProvider recipeProvider,
        OrderOrchestrator orchestrator,
        ILogger logger,
        IRuriUiHost host,
        IItemIconSource icons,
        ICraftActionExecutor actionExecutor,
        PluginConfiguration configuration,
        IProductionHistoryStore? historyStore)
        : base("琉璃的宝石###RuriMain")
    {
        _emergencyStop = emergencyStop;
        _securityGuard = securityGuard;
        _gameStateProvider = gameStateProvider;
        _itemCatalog = itemCatalog;
        _recipeProvider = recipeProvider;
        _orchestrator = orchestrator;
        _logger = logger;
        _host = host;
        _icons = icons;
        _actionExecutor = actionExecutor;
        _configuration = configuration;
        _historyStore = historyStore;

        _drawOverview = DrawOverviewPage;
        _drawWorkspace = DrawWorkspace;
        _drawPresets = DrawPresetLibrary;
        _drawDelivery = DrawDelivery;
        _drawHistory = DrawProductionHistory;
        _drawCosmic = DrawCosmicPage;
        _drawLeveling = DrawLevelingPage;
        _drawQuests = DrawQuestsPage;
        _drawScrips = DrawScripsPage;
        _drawRelic = DrawCosmicRelicPage;
        _drawIsland = DrawIslandPage;
        _drawInventory = DrawInventoryPage;
        _drawProfit = DrawProfitPage;
        _drawSettings = DrawSettingsPage;
        _drawDiagnostics = DrawDiagnosticsPage;
        _drawRailFooter = DrawRailFooter;

        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(720, 520),
            MaximumSize = new Vector2(1600, 1100),
        };

        // Quick 夜间/日间 toggle next to the window's own title-bar buttons.
        _themeTitleButton = new TitleBarButton
        {
            Icon = ThemeToggleIcon(configuration.UiTheme),
            IconOffset = new Vector2(1.5f, 1f),
            Priority = -1,
            Click = _ => ToggleTheme(),
            ShowTooltip = () => ImGui.SetTooltip(ThemePolicy.ToggleTooltip(_configuration.UiTheme)),
        };
        TitleBarButtons.Add(_themeTitleButton);
    }

    public override void PreDraw()
    {
        // The Lumin look is scoped to this window's full frame (frame + content)
        // and released in PostDraw, so it never leaks into other plugins' windows.
        // The configuration is the source of truth for the theme (settings page, title-bar
        // toggle and "/ruri theme" all write it); applying it here keeps every window in sync.
        LuminPalette.Use(_configuration.UiTheme);
        _themeTitleButton.Icon = ThemeToggleIcon(_configuration.UiTheme);
        _luminStyleScope?.Dispose();
        _luminStyleScope = LuminTheme.PushGlobalStyle();
        base.PreDraw();
    }

    public override void PostDraw()
    {
        base.PostDraw();
        _luminStyleScope?.Dispose();
        _luminStyleScope = null;
        UpdateCloseHotkeyGuard();
    }

    private int _closeHotkeyGuardFrames;

    /// <summary>
    /// Esc inside a popup (confirmation dialogs, combos) must only close that popup. Dalamud
    /// treats the window as focused while its popups are focused and would otherwise close the
    /// whole main window on the same key press, so the close hotkey is ignored while any popup
    /// is open and until Esc has been released for a couple of frames.
    /// </summary>
    private void UpdateCloseHotkeyGuard()
    {
        if (ImGui.IsPopupOpen(string.Empty, ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            _closeHotkeyGuardFrames = 2;
        else if (_closeHotkeyGuardFrames > 0 && !ImGui.IsKeyDown(ImGuiKey.Escape))
            _closeHotkeyGuardFrames--;

        RespectCloseHotkey = _closeHotkeyGuardFrames == 0;
    }

    public override void Draw()
    {
        DrainUiThreadQueue();

        DrawStatusHeader();

        var running = _host.IsOperationRunning;
        var cosmicRunning = _host.CosmicStatus?.Running == true;
        var runningPage = running ? FeatureCatalog.ForOperation(_host.ActiveOperationName, _configuration.OperationMode)?.Target.Page : null;
        SetNavItem(NavPage.Overview, FontAwesomeIcon.ThLarge, _drawOverview);
        SetNavItem(NavPage.Workspace, FontAwesomeIcon.Hammer, _drawWorkspace, running, "有任务正在执行");
        SetNavItem(NavPage.Presets, FontAwesomeIcon.BookOpen, _drawPresets);
        SetNavItem(NavPage.Profit, FontAwesomeIcon.ChartLine, _drawProfit);
        SetNavItem(NavPage.Delivery, FontAwesomeIcon.BoxOpen, _drawDelivery);
        SetNavItem(NavPage.History, FontAwesomeIcon.History, _drawHistory);
        SetNavItem(NavPage.Cosmic, FontAwesomeIcon.Rocket, _drawCosmic, cosmicRunning, "宇宙探索正在运行");
        SetNavItem(NavPage.Leveling, FontAwesomeIcon.ArrowUp, _drawLeveling);
        SetNavItem(NavPage.Quests, FontAwesomeIcon.MapSigns, _drawQuests);
        SetNavItem(NavPage.Scrips, FontAwesomeIcon.Ticket, _drawScrips);
        SetNavItem(NavPage.Inventory, FontAwesomeIcon.Boxes, _drawInventory);
        SetNavItem(NavPage.Relic, FontAwesomeIcon.Tools, _drawRelic);
        SetNavItem(NavPage.Island, FontAwesomeIcon.UmbrellaBeach, _drawIsland);
        SetNavItem(NavPage.Settings, FontAwesomeIcon.Cog, _drawSettings);
        SetNavItem(NavPage.Diagnostics, FontAwesomeIcon.Stethoscope, _drawDiagnostics);
        LuminShell.NavRail("mainNav", ref _selectedNavTab, _navItems, NavGroups, _drawRailFooter, RailFooterHeight);

        void SetNavItem(NavPage page, FontAwesomeIcon icon, Action draw, bool badge = false, string? badgeTooltip = null)
        {
            if (!badge && page == runningPage)
                (badge, badgeTooltip) = (true, "正在运行");
            _navItems[(int)page] = new LuminShell.NavItem(NavCatalog.Label(page), icon, draw, badge, badgeTooltip, LuminTone.Info);
        }

        DrawManualAcquisitionPopup();
        DrawConsumableSetupPopup();
        DrawPurchaseConfirmationPopup();
        LuminShell.ToastDraw();
    }

    /// <summary>Moon while 夜间 is active, sun while 日间 is active.</summary>
    private static FontAwesomeIcon ThemeToggleIcon(UiThemeMode mode)
        => ThemePolicy.Normalize(mode) == UiThemeMode.Light ? FontAwesomeIcon.Sun : FontAwesomeIcon.Moon;

    private void ToggleTheme() => SetTheme(ThemePolicy.Toggle(_configuration.UiTheme));

    /// <summary>Persists and applies a theme; every Ruri window restyles on its next frame.</summary>
    private void SetTheme(UiThemeMode mode)
    {
        mode = ThemePolicy.Normalize(mode);
        if (_configuration.UiTheme == mode && ReferenceEquals(LuminPalette.Current, LuminSchemes.For(mode)))
            return;
        _configuration.UiTheme = mode;
        LuminPalette.Use(mode);
        _themeTitleButton.Icon = ThemeToggleIcon(mode);
        _host.SaveConfiguration();
        LuminShell.ToastShow(ThemePolicy.Switched(mode), LuminShell.ToastKind.Info);
    }

    /// <summary>Queues work that must run on the UI thread (applied at the next Draw).</summary>
    private void RunOnUiThread(Action action) => _uiThreadQueue.Enqueue(action);

    private void DrainUiThreadQueue()
    {
        // Bounded so a misbehaving producer can never stall a frame.
        for (var i = 0; i < 32 && _uiThreadQueue.TryDequeue(out var action); i++)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "UI completion failed");
            }
        }
    }

    private GameState GetUiGameState()
    {
        var now = Environment.TickCount64;
        if (_cachedUiGameState == null || now >= _nextGameStateRefresh)
        {
            _cachedUiGameState = _gameStateProvider.GetState();
            _nextGameStateRefresh = now + 250;
        }

        return _cachedUiGameState;
    }

    public void Dispose()
    {
        DisposeProfit();
        CancelStrategyEstimate();
        StopLiveSolve();
        _solveCts?.Cancel();
        _solveCts?.Dispose();
        _solveCts = null;
        _recursiveTreeCts?.Cancel();
        _recursiveTreeCts?.Dispose();
        _recursiveTreeCts = null;
        _luminStyleScope?.Dispose();
        _luminStyleScope = null;
        LuminLayout.ReleaseNativeResources();
        _icons.Dispose();
    }
}
