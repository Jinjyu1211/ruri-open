using System;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Request lifecycle reported by Omni Toolbox's official IPC (<c>GetOperation</c>).
/// <see cref="Unknown"/> covers a state string this build does not recognise.
/// </summary>
public enum OmniOperationState
{
    Unknown,
    Running,
    Succeeded,
    Failed,
    Cancelled,
    Unconfirmed,
}

/// <summary>Snapshot of one Omni request, looked up by the ID Omni returned on acceptance.</summary>
public sealed record OmniOperationSnapshot(
    string OperationId,
    OmniOperationState State,
    string? Error = null,
    bool ResultKnown = false)
{
    /// <summary>
    /// Running and unrecognised states keep the request alive; everything else has ended.
    /// An ended request may still have moved items (Unconfirmed, partial fills), so callers
    /// reconcile inventory instead of trusting the state alone.
    /// </summary>
    public bool IsTerminal => State is not (OmniOperationState.Running or OmniOperationState.Unknown);

    public static OmniOperationState ParseState(string? state)
        => Enum.TryParse<OmniOperationState>(state, ignoreCase: true, out var parsed)
            ? parsed
            : OmniOperationState.Unknown;
}

/// <summary>
/// Result of a Start* IPC call. <see cref="OperationId"/> is only set when Omni accepted the
/// request; it is the only handle Ruri uses to query or cancel that request.
/// </summary>
public readonly record struct OmniOperationRequest(bool Accepted, string? OperationId, string? Error)
{
    public static OmniOperationRequest Rejected(string? error) => new(false, null, error);

    public static OmniOperationRequest Started(string? operationId) => new(true, operationId, null);
}
