namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Validated arguments for the native AgentWorldTravel request. The signature, field offset,
/// and event payload match OmniTools' public world-travel helper for the current CN client.
/// </summary>
public readonly record struct NativeWorldTravelRequest(
    uint TargetWorldId,
    ushort CurrentWorldId,
    ushort SetupTargetWorldId,
    ulong EventKind,
    int EventParameter)
{
    public const string SetupWorldTravelInfoSignature =
        "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC ?? 48 8B F9 41 0F B7 F0 48 8B 49";

    public const int WorldToTravelOffset = 76;

    public static bool TryCreate(
        uint targetWorldId,
        ushort currentWorldId,
        out NativeWorldTravelRequest request)
    {
        if (targetWorldId == 0
            || targetWorldId > ushort.MaxValue
            || currentWorldId == 0)
        {
            request = default;
            return false;
        }

        request = new NativeWorldTravelRequest(
            targetWorldId,
            currentWorldId,
            (ushort)targetWorldId,
            EventKind: 1,
            EventParameter: 0);
        return true;
    }
}
