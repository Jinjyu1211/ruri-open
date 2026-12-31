using Ruri.Core.Models;
using Ruri.Crafting.Solvers;
using Ruri.Windows;

namespace Ruri;

public sealed partial class RuriPlugin
{
    /// <summary>Applies the persisted SirenCraft 0.1.5 tuning to every router in this process.</summary>
    internal void ApplySirenCraftTuning(SirenCraftTuningSettings settings)
        => SolverRouter.SetSirenCraftTuning(MainWindow.ToKernelTuning(settings));
}
