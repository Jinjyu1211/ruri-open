using System.Collections.Generic;
using System;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Ruri.Core.Models;

namespace Ruri.Adapters.Dalamud;

/// <summary>Production wiring: live flight state for long trips.</summary>
public sealed partial class VnavmeshIpcNavigator
{
    partial void AttachFlightGame(IDalamudPluginInterface pluginInterface)
    {
        // At plugin load, never from the framework tick (Create<T> blocks on Dalamud's service container).
        try
        {
            if (pluginInterface.Create<FlightTravelServices>() is { } services)
                FlightGame = new NativeFlightTravelGame(pluginInterface, services);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "[Navigation] Flight services unavailable; trips stay on the ground.");
        }
    }

    private sealed unsafe class NativeFlightTravelGame(IDalamudPluginInterface pluginInterface, FlightTravelServices services) : IFlightTravelGame
    {
        private const uint MountRouletteGeneralAction = 9;
        private readonly Ruri.Gathering.Game.NavigationIpc _navigation = new(pluginInterface);

        private const uint DismountGeneralAction = 23;
        private const uint JumpGeneralAction = 2;

        public IReadOnlyList<System.Numerics.Vector3>? Cruise(System.Numerics.Vector3 from, System.Numerics.Vector3 to)
        {
            // Navex takes no waypoints, and finds long flights quickly by itself.
            if (_navigation.UsesNavex)
                return null;
            float? ground = null;
            foreach (var sample in Ruri.Core.Travel.FlightCruise.Samples(from, to))
            {
                try
                {
                    if (_navigation.PointOnFloor(sample, true, 3f) is { } floor && (ground is not { } top || floor.Y > top))
                        ground = floor.Y;
                }
                catch (Exception)
                {
                    // The lines decide alone then.
                    break;
                }
            }

            return Ruri.Core.Travel.FlightCruise.Plan(from, to, FlightRay.IsClear, ground);
        }

        public void Jump()
        {
            var actions = ActionManager.Instance();
            if (actions != null && !services.Condition[ConditionFlag.Casting] && !services.Condition[ConditionFlag.Occupied])
                actions->UseAction(ActionType.GeneralAction, JumpGeneralAction);
        }

        private uint _territory = uint.MaxValue;
        private uint _currentSet;

        public FlightTravelSettings ReadSettings()
        {
            var settings = GatheringSettings.Load(pluginInterface.ConfigDirectory);
            return new FlightTravelSettings(settings.UseFlight, settings.MountId, settings.MountDistance);
        }

        public FlightTravelState Read()
        {
            var condition = services.Condition;
            var actions = ActionManager.Instance();
            return new FlightTravelState(
                ZoneAllowsFlight(),
                condition[ConditionFlag.BoundByDuty] || condition[ConditionFlag.BoundByDuty56] || condition[ConditionFlag.BoundByDuty95],
                condition[ConditionFlag.Diving],
                condition[ConditionFlag.Mounted],
                condition[ConditionFlag.Mounting] || condition[ConditionFlag.Mounting71],
                condition[ConditionFlag.InFlight],
                actions != null && actions->GetActionStatus(ActionType.GeneralAction, MountRouletteGeneralAction) == 0);
        }

        public bool Mount(uint mountId)
        {
            var actions = ActionManager.Instance();
            if (actions == null)
                return false;
            if (mountId != 0 && actions->GetActionStatus(ActionType.Mount, mountId) == 0)
                return actions->UseAction(ActionType.Mount, mountId);
            return actions->GetActionStatus(ActionType.GeneralAction, MountRouletteGeneralAction) == 0
                && actions->UseAction(ActionType.GeneralAction, MountRouletteGeneralAction);
        }

        public void Dismount()
        {
            var actions = ActionManager.Instance();
            if (actions != null)
                actions->UseAction(ActionType.GeneralAction, DismountGeneralAction);
        }

        private bool ZoneAllowsFlight()
        {
            var territory = services.ClientState.TerritoryType;
            if (territory != _territory)
            {
                _territory = territory;
                _currentSet = services.Data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(territory)
                    ?.AetherCurrentCompFlgSet.RowId ?? 0;
            }

            var player = PlayerState.Instance();
            return _currentSet != 0 && player != null && player->IsAetherCurrentZoneComplete(_currentSet);
        }
    }
}

/// <summary>Dalamud services for flying trips (constructor injection).</summary>
public sealed class FlightTravelServices(IClientState clientState, ICondition condition, IDataManager data)
{
    internal IClientState ClientState { get; } = clientState;
    internal ICondition Condition { get; } = condition;
    internal IDataManager Data { get; } = data;
}
