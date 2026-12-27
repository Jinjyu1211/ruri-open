using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Models;

namespace Ruri.Core.Interfaces;

public interface IRetainerListingService : IDisposable
{
    RetainerListingStatusSnapshot GetStatus();

    RetainerListingStatusSnapshot ProbeReadiness();

    Task<RetainerListingResult> ListAsync(
        PresetDocument preset,
        CancellationToken cancellationToken = default);

    /// <summary>Lists exactly these lines (from the player's bags and/or retainers' own inventories).</summary>
    Task<RetainerListingResult> ListAsync(
        IReadOnlyList<RetainerListingLine> lines,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Player bags, the character's retainers and the retainer inventories seen so far. Main thread only;
    /// cheap enough for the UI to call about once a second.
    /// </summary>
    ListingInventoryView ReadListingInventory();

    void Cancel();
}
