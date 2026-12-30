using System;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Adapters.Dalamud;

public readonly record struct OmniMarketPurchaseSnapshot(
    bool PluginLoaded,
    bool IsCompatible,
    bool IsAvailable,
    bool CanPurchaseInCurrentArea,
    bool IsBusy,
    string? StatusKey,
    string? Version,
    string Detail)
{
    public static OmniMarketPurchaseSnapshot Unavailable(
        string detail,
        string? version = null,
        bool pluginLoaded = false,
        bool isCompatible = false,
        string? statusKey = null)
        => new(
            pluginLoaded,
            isCompatible,
            IsAvailable: false,
            CanPurchaseInCurrentArea: false,
            IsBusy: false,
            statusKey,
            version,
            detail);
}

/// <summary>
/// Omni Toolbox market-board purchase (module <c>VoidMarketBoard</c>) over its official IPC.
/// Every call is asynchronous: Omni handles the request on a later framework tick, so callers
/// must await and never block the framework thread on these tasks.
/// </summary>
public interface IOmniMarketPurchaseBridge : IDisposable
{
    Task<OmniMarketPurchaseSnapshot> ProbeAsync(CancellationToken cancellationToken = default);

    Task<OmniOperationRequest> RequestPurchaseAsync(
        uint itemId,
        bool? isHq,
        uint quantity,
        int maxUnitPrice,
        CancellationToken cancellationToken = default);

    /// <summary>Returns null when Omni no longer knows the ID (plugin reload or eviction).</summary>
    Task<OmniOperationSnapshot?> GetOperationAsync(
        string operationId,
        CancellationToken cancellationToken = default);

    /// <summary>Cancels only the given request; it cannot touch another caller's purchase.</summary>
    Task<bool> CancelAsync(string operationId, CancellationToken cancellationToken = default);
}
