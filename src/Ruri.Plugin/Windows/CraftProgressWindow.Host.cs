using System;
using Dalamud.Interface;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Ui.Lumin;

namespace Ruri.Windows;

// In-game wiring only (the offline preview harness uses the portable constructor).
public sealed partial class CraftProgressWindow
{
    public CraftProgressWindow(
        RuriPlugin plugin,
        IRecipeProvider recipeProvider,
        IItemCatalog itemCatalog,
        Func<PluginConfiguration> config,
        Action saveConfig)
        : this(
            () => plugin.CraftStateObserver,
            recipeProvider,
            itemCatalog,
            config,
            saveConfig,
            static () => Adapters.Dalamud.CraftActionThrottle.AnimationLock)
    {
        _takeOver = plugin.TakeOverNotebookCraft;
        _busy = () => plugin.IsOperationRunning;
        LuminFonts.UseIconFont(static () => UiBuilder.IconFont);
    }
}
