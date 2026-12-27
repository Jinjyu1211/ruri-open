using System;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Adapters.Dalamud;

public readonly record struct OmniNpcPurchaseSnapshot(
    bool PluginLoaded,
    bool IsCompatible,
    bool IsAvailable,
    bool IsBusy,
    string? StatusKey,
    string? Version,
    string Detail)
{
    public static OmniNpcPurchaseSnapshot Unavailable(
        string detail,
        string? version = null,
        bool pluginLoaded = false,
        bool isCompatible = false,
        string? statusKey = null)
        => new(
            pluginLoaded,
            isCompatible,
            IsAvailable: false,
            IsBusy: false,
            statusKey,
            version,
            detail);
}

/// <summary>
/// Omni Toolbox NPC shop purchase (module <c>VoidNPCShop</c>) over its official IPC. The
/// vendor ID pins an exact NPC; 0 lets Omni choose.
/// </summary>
public interface IOmniNpcPurchaseBridge : IDisposable
{
    Task<OmniNpcPurchaseSnapshot> ProbeAsync(CancellationToken cancellationToken = default);

    Task<OmniOperationRequest> RequestPurchaseAsync(
        uint itemId,
        uint quantity,
        uint vendorId = 0,
        CancellationToken cancellationToken = default);

    /// <summary>Returns null when Omni no longer knows the ID (plugin reload or eviction).</summary>
    Task<OmniOperationSnapshot?> GetOperationAsync(
        string operationId,
        CancellationToken cancellationToken = default);

    Task<bool> CancelAsync(string operationId, CancellationToken cancellationToken = default);
}
