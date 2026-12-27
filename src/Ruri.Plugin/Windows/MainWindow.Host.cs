using Dalamud.Interface;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Safety;
using Ruri.Planning;
using Ruri.Ui.Host;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// In-game wiring only. The offline preview harness compiles every other MainWindow
// partial and uses the IRuriUiHost constructor with a fake host instead.
public sealed partial class MainWindow
{
    internal MainWindow(
        EmergencyStop emergencyStop,
        SecurityGuard securityGuard,
        IGameStateProvider gameStateProvider,
        IItemCatalog itemCatalog,
        IRecipeProvider recipeProvider,
        OrderOrchestrator orchestrator,
        ILogger logger,
        RuriPlugin plugin,
        IconCache iconCache,
        ICraftActionExecutor actionExecutor,
        PluginConfiguration configuration,
        IProductionHistoryStore? historyStore)
        : this(
            emergencyStop,
            securityGuard,
            gameStateProvider,
            itemCatalog,
            recipeProvider,
            orchestrator,
            logger,
            new RuriPluginUiHost(plugin),
            new IconCacheSource(iconCache),
            actionExecutor,
            configuration,
            historyStore)
    {
        LuminFonts.UseIconFont(static () => UiBuilder.IconFont);
    }
}
