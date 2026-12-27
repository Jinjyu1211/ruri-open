using Ruri.Core.Crafting;

namespace Ruri.Core.Interfaces;

/// <summary>Resolves logical crafting actions against current-client game data.</summary>
public interface ICraftActionResolver
{
    bool IsAvailable { get; }
    string? UnavailableReason { get; }
    int SupportedLogicalActionCount { get; }
    string? MappingFingerprint { get; }

    bool TryResolve(
        CraftAction action,
        uint classJobId,
        out ResolvedCraftAction resolved);

    /// <summary>Resolve the row and mapping fingerprint under one adapter lock.</summary>
    bool TryResolveWithFingerprint(
        CraftAction action,
        uint classJobId,
        out ResolvedCraftActionSnapshot snapshot);

    bool TryResolveLogical(uint actionId, out CraftAction action);
}
