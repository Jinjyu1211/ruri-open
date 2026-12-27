using Ruri.Core.Models;

namespace Ruri.Core.Interfaces;

/// <summary>
/// Provides inventory data. Implemented by Adapters.Dalamud using game memory.
/// </summary>
public interface IInventoryProvider
{
    /// <summary>Take a snapshot of current inventory state.</summary>
    InventorySnapshot GetSnapshot();
}
