using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Core.Timing;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// The player's own estate as the game's teleport list sees it. The game adds the
/// district aetheryte to the Telepo list with the estate's territory/ward/plot when
/// the player owns one; teleporting to (AetheryteId, SubIndex) lands directly in the
/// estate's ward. This is exactly what Lifestream's property shortcut does.
/// </summary>
public readonly record struct EstateTeleportTarget(
    uint AetheryteId,
    byte SubIndex,
    ushort TerritoryId,
    byte Ward,
    byte Plot);

public static partial class NativeHousingReturn
{
    // Housing district entrance aetherytes: Mist=59, Lavender Beds=60, Goblet=61,
    // Shirogane=97, Empyreum=165 (Lifestream's GetPrivateHouseAetheryteID set).
    // Used only as a sanity check — the authoritative data is the Telepo entry.
    private static readonly uint[] HousingDistrictAetherytes = [59, 60, 61, 97, 165];

    /// <summary>
    /// Finds the player's private-estate entry in the game's own teleport list. Unlike
    /// sheet lookups this is per-player (everyone's home is different) and immune to the
    /// CN client's renumbered PlaceName rows. Must run on the framework thread.
    /// </summary>
    public static unsafe EstateTeleportTarget? ResolvePrivateEstateTarget(
        ReturnHouseLocation? expectedEstate,
        ILogger? logger = null)
    {
        var telepo = Telepo.Instance();
        if (telepo == null)
            return null;

        var entries = telepo->UpdateAetheryteList();
        if (entries == null)
            return null;

        EstateTeleportTarget? anyEstate = null;
        for (var entry = entries->First; entry != entries->Last; entry++)
        {
            if (entry->EstateType != EstateType.PersonalEstate || entry->HouseId.Id == 0)
                continue;

            var target = new EstateTeleportTarget(
                entry->AetheryteId,
                entry->SubIndex,
                entry->TerritoryId,
                entry->Ward,
                entry->Plot);
            if (anyEstate is null)
                anyEstate = target;

            // Prefer the entry that matches the expected estate snapshot (ward/plot in
            // the list are 0-based; the snapshot's HouseId indexes already match it).
            if (expectedEstate is not null
                && expectedEstate.Value.TerritoryId == target.TerritoryId
                && expectedEstate.Value.Ward == target.Ward
                && expectedEstate.Value.Plot == target.Plot)
            {
                return target;
            }
        }

        if (anyEstate is { } estate)
            logger?.Information(
                $"[Nav] Estate teleport entry does not match the snapshot exactly; " +
                $"using aetheryte {estate.AetheryteId}, sub {estate.SubIndex}, " +
                $"territory {estate.TerritoryId}, ward {estate.Ward}, plot {estate.Plot}.");
        return anyEstate;
    }

    /// <summary>
    /// Returns to the private estate natively: one Telepo teleport to the player's own
    /// district aetheryte (which lands in the estate's ward), with the housing ward
    /// command kept only as a same-district corrective. Returns true when the estate's
    /// district and ward were reached.
    /// </summary>
    public static async Task<bool> ReturnToEstateAsync(
        IFramework framework,
        ReturnHouseLocation estate,
        Func<Task<LifestreamReturnLocationSnapshot>> readLocation,
        Func<Task<bool>> worldReady,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(framework);
        ArgumentNullException.ThrowIfNull(logger);

        var target = await framework.Run(
                () => ResolvePrivateEstateTarget(estate, logger),
                cancellationToken)
            .ConfigureAwait(false);
        if (target is not { } resolved)
        {
            logger.Warning(
                "[Nav] No private estate found in the game's teleport list; " +
                "native estate return unavailable.");
            return false;
        }

        var knownDistrict = Array.IndexOf(HousingDistrictAetherytes, resolved.AetheryteId) >= 0;
        logger.Information(
            $"[Nav] Estate teleport target: aetheryte {resolved.AetheryteId}, " +
            $"sub {resolved.SubIndex}, territory {resolved.TerritoryId}, " +
            $"ward {resolved.Ward}, plot {resolved.Plot}" +
            (knownDistrict ? "." : " (unexpected aetheryte id); continuing anyway."));

        // Step 1: teleport to the estate's district — but only when not already there.
        // Dispatching while standing inside the district yanks the player to the
        // entrance crystal and the arrival state swallows follow-up commands.
        var locationNow = await readLocation().ConfigureAwait(false);
        var alreadyInDistrict = locationNow.IsKnown
                                && locationNow.CurrentTerritoryId == estate.TerritoryId;
        if (!alreadyInDistrict)
        {
            var teleported = await NativeTelepo.TeleportAsync(
                    framework, resolved.AetheryteId, resolved.SubIndex, cancellationToken)
                .ConfigureAwait(false);
            if (!teleported)
            {
                logger.Warning("[Nav] Native estate Telepo teleport was rejected.");
                return false;
            }
            logger.Information(
                $"[Nav] Native estate teleport dispatched: aetheryte {resolved.AetheryteId}, " +
                $"sub {resolved.SubIndex} (territory {estate.TerritoryId}).");

            if (!await WaitForTerritoryAsync(
                    readLocation, estate.TerritoryId, worldReady, cancellationToken).ConfigureAwait(false))
            {
                logger.Warning(
                    $"[Nav] Estate teleport did not reach territory {estate.TerritoryId}.");
                return false;
            }
        }
        else
        {
            logger.Information(
                "[Nav] Already inside the estate district; skipping the entrance teleport.");
        }

        // Step 2: the SubIndex usually lands in the estate's own ward already. Only when
        // the ward still differs, switch it with the housing ward command.
        var afterDistrict = await readLocation().ConfigureAwait(false);
        var alreadyInWard = afterDistrict.IsKnown
                            && afterDistrict.WardFor(estate) == estate.Ward;
        if (alreadyInWard)
        {
            logger.Information(
                $"[Nav] Already in ward {estate.Ward}; estate return complete.");
            return true;
        }

        if (!await worldReady().ConfigureAwait(false))
        {
            logger.Warning("[Nav] Client not ready before ward switch; aborting native return.");
            return false;
        }

        var wardSwitched = await NativeGameCommand.RequestHousingWardAsync(
                framework, estate.TerritoryId, estate.Ward, cancellationToken)
            .ConfigureAwait(false);
        if (!wardSwitched)
        {
            logger.Warning("[Nav] Native housing ward switch was rejected.");
            return false;
        }
        logger.Information(
            $"[Nav] Native ward switch dispatched: territory {estate.TerritoryId}, " +
            $"ward {estate.Ward}.");

        if (!await WaitForWardAsync(
                readLocation, estate, worldReady, cancellationToken).ConfigureAwait(false))
        {
            logger.Warning($"[Nav] Ward switch did not reach ward {estate.Ward}.");
            return false;
        }

        return true;
    }

    private static async Task<bool> WaitForTerritoryAsync(
        Func<Task<LifestreamReturnLocationSnapshot>> readLocation,
        uint targetTerritory,
        Func<Task<bool>> worldReady,
        CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(30);
        var readySamples = 0;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var location = await readLocation().ConfigureAwait(false);
            var ready = await worldReady().ConfigureAwait(false);
            readySamples = location.IsKnown
                            && location.CurrentTerritoryId == targetTerritory
                            && ready
                ? readySamples + 1
                : 0;
            if (readySamples >= 2)
                return true;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }

    private static async Task<bool> WaitForWardAsync(
        Func<Task<LifestreamReturnLocationSnapshot>> readLocation,
        ReturnHouseLocation estate,
        Func<Task<bool>> worldReady,
        CancellationToken cancellationToken)
    {
        var deadline = MonotonicClock.UtcNow + TimeSpan.FromSeconds(20);
        var readySamples = 0;
        while (MonotonicClock.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var location = await readLocation().ConfigureAwait(false);
            var ready = await worldReady().ConfigureAwait(false);
            var ward = location.IsKnown ? location.WardFor(estate) : (byte)0;
            readySamples = ward != 0
                            && ward == estate.Ward
                            && ready
                ? readySamples + 1
                : 0;
            if (readySamples >= 2)
                return true;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
        return false;
    }

}
