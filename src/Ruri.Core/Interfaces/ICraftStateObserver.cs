using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Crafting;

namespace Ruri.Core.Interfaces;

/// <summary>Publishes immutable, versioned observations without exposing native pointers.</summary>
public interface ICraftStateObserver
{
    CraftSnapshot GetCurrentState();

    Task<CraftSnapshot> WaitForStateChangeAsync(
        long previousRevision,
        TimeSpan timeout,
        CancellationToken ct = default);
}
