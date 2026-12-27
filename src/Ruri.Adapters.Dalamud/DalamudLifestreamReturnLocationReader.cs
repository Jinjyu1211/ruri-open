using System;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using Ruri.Core.Models;

namespace Ruri.Adapters.Dalamud;

/// <summary>
/// Reads the native housing state used by the return policy. Call only on the Dalamud
/// framework thread; the navigator provides that scheduling boundary.
/// </summary>
public static unsafe class DalamudLifestreamReturnLocationReader
{
    private const uint InnTerritoryIntendedUse = 2;

    public static LifestreamReturnLocationSnapshot Read(
        IClientState clientState,
        IObjectTable objectTable,
        IDataManager dataManager)
    {
        try
        {
            var player = objectTable.LocalPlayer;
            if (!clientState.IsLoggedIn || player is null)
                return LifestreamReturnLocationSnapshot.Unknown;

            var currentTerritory = clientState.TerritoryType;
            var currentWorld = player.CurrentWorld.IsValid
                ? (ushort)player.CurrentWorld.Value.RowId
                : (ushort)0;
            var housing = HousingManager.Instance();
            if (housing == null || currentWorld == 0 || currentTerritory == 0)
                return LifestreamReturnLocationSnapshot.Unknown;

            var insideHouse = housing->IsInside();
            var currentHouseId = housing->GetCurrentHouseId();
            if (currentHouseId.Id == 0 && insideHouse)
                currentHouseId = housing->GetCurrentIndoorHouseId();

            // Indoor instances have their own TerritoryType row. Normalize it back to the
            // original residential district before comparing against the owned plot.
            var currentHouseTerritory = currentTerritory;
            if (insideHouse)
            {
                var originalTerritory = HousingManager.GetOriginalHouseTerritoryTypeId();
                if (originalTerritory != 0)
                    currentHouseTerritory = originalTerritory;
            }

            var ward = housing->GetCurrentWard();
            var plot = housing->GetCurrentPlot();
            var hasPlot = ward >= 0 && plot >= 0;
            ReturnHouseLocation? current = currentHouseId.Id != 0
                ? (ReturnHouseLocation?)ToLocation(currentHouseId, currentHouseTerritory)
                : hasPlot
                    ? (ReturnHouseLocation?)new ReturnHouseLocation(
                        (ushort)currentHouseTerritory,
                        currentWorld,
                        (byte)ward,
                        (byte)plot,
                        0)
                    : null;

            var ownedHouseId = HousingManager.GetOwnedHouseId(EstateType.PersonalEstate);
            ReturnHouseLocation? housingManagerEstate = ownedHouseId.Id == 0
                ? null
                : (ReturnHouseLocation?)ToLocation(ownedHouseId);
            var owned = LifestreamPrivateEstateResolver.Resolve(
                ReadPersonalEstateFromTeleportList(),
                housingManagerEstate);

            var row = dataManager.GetExcelSheet<TerritoryType>()
                ?.GetRowOrDefault(currentTerritory);
            var isInsideInn = row is { } territory
                && territory.TerritoryIntendedUse.RowId == InnTerritoryIntendedUse;

            return new LifestreamReturnLocationSnapshot(
                IsKnown: true,
                CurrentTerritoryId: currentTerritory,
                CurrentWorldId: currentWorld,
                HasCurrentResidentialPlot: hasPlot,
                CurrentWard: hasPlot ? (byte)ward : (byte)0,
                CurrentPlot: hasPlot ? (byte)plot : (byte)0,
                IsInsideHouse: insideHouse,
                IsInsideInn: isInsideInn,
                CurrentHouse: current,
                PrivateEstate: owned)
            {
                CurrentPosition = new ReturnLocationPoint(
                    player.Position.X,
                    player.Position.Y,
                    player.Position.Z),
            };
        }
        catch
        {
            // The client can tear down HousingManager during an area transition. Treat that
            // transient state as unknown; the caller will dispatch one normal Lifestream request.
            return LifestreamReturnLocationSnapshot.Unknown;
        }
    }

    private static ReturnHouseLocation ToLocation(HouseId house, uint? territoryOverride = null)
        => new(
            (ushort)(territoryOverride ?? house.TerritoryTypeId),
            house.WorldId,
            house.WardIndex,
            house.PlotIndex,
            house.Id);

    private static ReturnHouseLocation? ReadPersonalEstateFromTeleportList()
    {
        var telepo = Telepo.Instance();
        if (telepo == null)
            return null;

        var entries = telepo->UpdateAetheryteList();
        if (entries == null)
            return null;

        for (var entry = entries->First; entry != entries->Last; entry++)
        {
            if (entry->EstateType != EstateType.PersonalEstate || entry->HouseId.Id == 0)
                continue;

            return ToLocation(
                entry->HouseId,
                entry->TerritoryId != 0 ? entry->TerritoryId : null);
        }

        return null;
    }
}
