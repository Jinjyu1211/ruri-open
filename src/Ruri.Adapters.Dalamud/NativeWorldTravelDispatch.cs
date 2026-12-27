using System;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Unsafe dispatch half of the native world travel. Lives outside the offline test build.
/// Mirrors DR's FastWorldTravel: write the target world into AgentWorldTravel, call
/// SetupWorldTravelInfo, and kick the agent with ReceiveEvent — no UI addon is opened.
/// </summary>
public static unsafe partial class NativeWorldTravel
{
    /// <summary>
    /// Issues a native same-DC world visit. Must run on the framework thread.
    /// Returns true when the travel request was accepted by the agent.
    /// </summary>
    public static bool TravelTo(uint targetWorldId, ushort currentWorldId)
    {
        if (!NativeWorldTravelRequest.TryCreate(
                targetWorldId,
                currentWorldId,
                out var request))
            return false;

        var worldTravel = AgentWorldTravel.Instance();
        if (worldTravel == null
            || AgentWorldTravel.Addresses.SetupWorldTravelInfo.Value == 0)
            return false;

        // OmniTools models this as a uint at +76. Preserve that exact write width before
        // SetupWorldTravelInfo consumes the ushort world-row id.
        *(uint*)((byte*)worldTravel + NativeWorldTravelRequest.WorldToTravelOffset)
            = request.TargetWorldId;

        // FFXIVClientStructs resolves this member with the same validated CN signature
        // recorded in NativeWorldTravelRequest.SetupWorldTravelInfoSignature.
        worldTravel->SetupWorldTravelInfo(
            request.CurrentWorldId,
            request.SetupTargetWorldId);

        // OmniTools' SendEvent(1, 0) supplies one typed integer value. A default AtkValue
        // has type zero and is not an equivalent event payload.
        AtkValue returnValue = default;
        var eventValue = new AtkValue
        {
            Type = AtkValueType.Int,
            Int = request.EventParameter,
        };
        _ = worldTravel->ReceiveEvent(
            &returnValue,
            &eventValue,
            1,
            request.EventKind);

        return true;
    }

    public static ushort GetCurrentWorldId(global::Dalamud.Plugin.Services.IObjectTable objectTable)
    {
        var player = objectTable.LocalPlayer;
        return (ushort)(player?.CurrentWorld.IsValid == true
            ? player.CurrentWorld.RowId
            : 0);
    }
}
