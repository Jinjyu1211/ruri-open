using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Native game command dispatch via GameMain.ExecuteCommand — the same internal command
/// bus the game's own UI uses for teleport, world travel, housing ward moves, and return.
/// DR/OmenTools wrap exactly these commands; calling GameMain directly skips their hooks
/// and any UI churn entirely.
/// </summary>
public static partial class NativeGameCommand
{
    // Command ids mirror the game's ExecuteCommandFlag enum (verified against CN 7.x).
    public const int Teleport = 202;
    public const int RequestWorldTravel = 316;
    public const int ReturnIfNotLalafell = 214;
    public const int RequestHousingWard = 1107;
    public const int StartTerritoryTransport = 201;
}

/// <summary>Unsafe dispatch half; excluded from the offline test build.</summary>
public static unsafe partial class NativeGameCommand
{
    /// <summary>
    /// Executes one native game command. Must run on the framework thread.
    /// Returns true when the game accepted the command.
    /// </summary>
    public static bool Execute(int command, int param1 = 0, int param2 = 0, int param3 = 0, int param4 = 0)
        => GameMain.ExecuteCommand(command, param1, param2, param3, param4);

    public static Task<bool> ExecuteAsync(
        IFramework framework,
        int command,
        int param1 = 0,
        int param2 = 0,
        int param3 = 0,
        int param4 = 0,
        CancellationToken cancellationToken = default)
        => framework.Run(() => Execute(command, param1, param2, param3, param4), cancellationToken);

    /// <summary>Teleports to an attuned aetheryte (the teleport menu's own action).</summary>
    public static Task<bool> TeleportToAetheryteAsync(
        IFramework framework,
        uint aetheryteId,
        uint subId = 0,
        bool useTicket = false,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(framework, Teleport, (int)aetheryteId, useTicket ? 1 : 0, (int)subId, 0, cancellationToken);

    /// <summary>Requests a same-DC world visit (aetheryte "visit another world").</summary>
    public static Task<bool> RequestWorldTravelAsync(
        IFramework framework,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(framework, RequestWorldTravel, 0, 0, 0, 0, cancellationToken);

    /// <summary>Return (the "Return" action, a.k.a. black/white mage teleport home).</summary>
    public static Task<bool> ReturnAsync(
        IFramework framework,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(framework, ReturnIfNotLalafell, 0, 0, 0, 0, cancellationToken);

    /// <summary>
    /// Moves to a housing ward — the housing district teleport used to return to an
    /// estate's district after choosing the ward.
    /// </summary>
    public static Task<bool> RequestHousingWardAsync(
        IFramework framework,
        uint territoryType,
        uint wardIndex,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(framework, RequestHousingWard, (int)territoryType, (int)wardIndex, 0, 0, cancellationToken);
}
