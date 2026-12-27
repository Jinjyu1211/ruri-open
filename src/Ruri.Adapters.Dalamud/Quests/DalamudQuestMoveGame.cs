using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Ruri.Core.Models;
using Ruri.Core.Timing;
using Ruri.Gathering.Game;
using Ruri.Quests.Movement;
using BattleCharaStruct = FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara;

namespace Ruri.Adapters.Dalamud.Quests;

/// <summary>
/// Game and pathfinding side of quest movement (Navex or vnavmesh, whatever the version).
/// Flying and the mount follow the gathering settings. Pending Manual Validation.
/// </summary>
public sealed class DalamudQuestMoveGame : IQuestMoveGame
{
    private const uint JumpGeneralAction = 2;
    private const uint SprintGeneralAction = 4;
    private const uint MountRouletteGeneralAction = 9;
    private const uint DismountGeneralAction = 23;
    private const float PathTolerance = 0.25f;

    // Quest 3304 is done on mount 198, which flies without aether currents.
    private const uint FlyingMountQuest = 3304;
    private const uint FlyingMount = 198;

    private static readonly uint[] MountQuests = [65536 + 700, 65536 + 701, 65536 + 702];
    private static readonly string[] LoadingAddons = ["FadeMiddle", "FadeBack", "NowLoading"];
    private static readonly TimeSpan SettingsAge = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    private static readonly ConditionFlag[] EventFlags =
    [
        ConditionFlag.Occupied,
        ConditionFlag.Occupied30,
        ConditionFlag.Occupied33,
        ConditionFlag.Occupied38,
        ConditionFlag.Occupied39,
        ConditionFlag.OccupiedInEvent,
        ConditionFlag.OccupiedInQuestEvent,
        ConditionFlag.OccupiedInCutSceneEvent,
    ];

    private static readonly ConditionFlag[] OtherOccupiedFlags =
    [
        ConditionFlag.Casting,
        ConditionFlag.MountOrOrnamentTransition,
        ConditionFlag.BetweenAreas,
        ConditionFlag.BetweenAreas51,
        ConditionFlag.Jumping,
        ConditionFlag.Jumping61,
        ConditionFlag.ExecutingGatheringAction,
        ConditionFlag.Mounting71,
    ];

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly IObjectTable _objects;
    private readonly IGameGui _gameGui;
    private readonly IDataManager _data;
    private readonly IPluginLog _log;

    private readonly NavigationIpc _navigation;

    private volatile GatheringSettings _settings = new();
    private DateTime _settingsReadAt = DateTime.MinValue;
    private uint _territory = uint.MaxValue;
    private uint _currentSet;
    private uint _intendedUse;

    public DalamudQuestMoveGame(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IClientState clientState,
        ICondition condition,
        IObjectTable objects,
        IGameGui gameGui,
        IDataManager data,
        IPluginLog log)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _clientState = clientState ?? throw new ArgumentNullException(nameof(clientState));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _objects = objects ?? throw new ArgumentNullException(nameof(objects));
        _gameGui = gameGui ?? throw new ArgumentNullException(nameof(gameGui));
        _data = data ?? throw new ArgumentNullException(nameof(data));
        _log = log ?? throw new ArgumentNullException(nameof(log));

        _navigation = new NavigationIpc(pluginInterface, message => _log.Information(message));
    }

    public Task<MoveState> ReadAsync(CancellationToken cancellationToken)
    {
        RefreshSettings();
        return Run(Read, cancellationToken);
    }

    public Task<bool> MountAsync(CancellationToken cancellationToken)
    {
        RefreshSettings();
        return Run(Mount, cancellationToken);
    }

    private bool Mount()
    {
        var mountId = _settings.MountId;
        unsafe
        {
            var actions = ActionManager.Instance();
            if (actions == null)
                return false;
            // A preferred mount that is not usable right now falls back to the roulette.
            if (mountId != 0 && actions->GetActionStatus(ActionType.Mount, mountId) == 0)
                return actions->UseAction(ActionType.Mount, mountId);
        }

        return UseGeneralAction(MountRouletteGeneralAction);
    }

    public Task<bool> DismountAsync(CancellationToken cancellationToken)
        => Run(() => UseGeneralAction(DismountGeneralAction), cancellationToken);

    public Task<bool> JumpAsync(CancellationToken cancellationToken)
        => Run(() => UseGeneralAction(JumpGeneralAction), cancellationToken);

    public Task<bool> SprintAsync(CancellationToken cancellationToken)
        => Run(() => UseGeneralAction(SprintGeneralAction), cancellationToken);

    public Task StopAutoRunAsync(CancellationToken cancellationToken)
        => Run(() => IsAutoRunning() && NativeChatCommand.Send("/automove off"), cancellationToken);

    public async Task<IReadOnlyList<Vector3>> PathfindAsync(Vector3 from, Vector3 to, bool fly, CancellationToken cancellationToken)
    {
        var search = await Run(
            () =>
            {
                TryCall(() => _navigation.SetTolerance(PathTolerance));
                return _navigation.Pathfind(from, to, fly, cancellationToken);
            },
            cancellationToken).ConfigureAwait(false);
        if (search is null)
            throw new InvalidOperationException("The pathfinding plugin returned no path search.");
        var path = await search.WaitAsync(cancellationToken).ConfigureAwait(false);
        return path is null ? [] : MoveRules.WithoutStart(from, path);
    }

    public Task<IReadOnlyList<Vector3>?> CruiseAsync(Vector3 from, Vector3 to, CancellationToken cancellationToken)
        => Run(
            () =>
            {
                // Navex takes no waypoints, and finds long flights quickly by itself.
                if (_navigation.UsesNavex)
                    return null;
                float? ground = null;
                foreach (var sample in Ruri.Core.Travel.FlightCruise.Samples(from, to))
                {
                    if (PointUnder(sample) is { } floor && (ground is not { } top || floor.Y > top))
                        ground = floor.Y;
                }

                return Ruri.Core.Travel.FlightCruise.Plan(from, to, FlightRay.IsClear, ground);
            },
            cancellationToken);

    public Task<bool> IsWalkableLineAsync(Vector3 from, Vector3 to, CancellationToken cancellationToken)
        => Run(() => FlightRay.IsWalkable(from, to), cancellationToken);

    public Task<IReadOnlyList<Vector3?>> WalkStepsAsync(IReadOnlyList<(Vector3 From, Vector3 To)> steps, CancellationToken cancellationToken)
        => Run<IReadOnlyList<Vector3?>>(() => steps.Select(static step => FlightRay.StepEnd(step.From, step.To)).ToArray(), cancellationToken);

    public Task<bool> IsFreeWayAsync(IReadOnlyList<Vector3> way, float length, CancellationToken cancellationToken)
        => Run(() => FlightRay.IsFree(way, length), cancellationToken);

    public Task<bool> IsIndoorsAsync(Vector3 position, CancellationToken cancellationToken)
        => Run(() => !FlightRay.IsClear(position + new Vector3(0, 1.5f, 0), position + new Vector3(0, 9f, 0)), cancellationToken);

    private Vector3? PointUnder(Vector3 position)
    {
        try
        {
            return _navigation.PointOnFloor(position, true, 3f);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public Task<bool> FollowAsync(IReadOnlyList<Vector3> waypoints, bool fly, CancellationToken cancellationToken)
        => Run(() =>
        {
            if (waypoints.Count == 0 || !Read(_navigation.MovementAllowed, true))
                return false;
            try
            {
                _navigation.Stop();
                return _navigation.Follow(waypoints, fly);
            }
            catch (Exception ex)
            {
                _log.Warning($"[QuestMove] {_navigation.ActiveName} did not take the path: {ex.Message}");
                return false;
            }
        }, cancellationToken);

    public async Task StopAsync()
    {
        if (FrameworkThreadGate.IsShuttingDown(_framework))
        {
            if (_framework.IsInFrameworkUpdateThread)
                TryCall(_navigation.Stop);
            return;
        }

        using var timeout = new CancellationTokenSource(StopTimeout);
        try
        {
            await _framework.Run(
                () =>
                {
                    TryCall(_navigation.Stop);
                    if (IsAutoRunning())
                        NativeChatCommand.Send("/automove off");
                },
                timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning($"[QuestMove] Stop failed: {ex.Message}");
        }
    }

    public Task<IReadOnlyList<Vector3>> RemainingWaypointsAsync(CancellationToken cancellationToken)
        => Run<IReadOnlyList<Vector3>>(() => Read(_navigation.IsRunning, false) ? Read(_navigation.Waypoints, []) : [], cancellationToken);

    public Task<Vector3?> PointOnFloorAsync(Vector3 position, CancellationToken cancellationToken)
        => Run(() =>
        {
            try
            {
                return _navigation.PointOnFloor(position, true, 0.2f);
            }
            catch (Exception)
            {
                return null;
            }
        }, cancellationToken);

    public Task<Vector3?> NearestPointAsync(Vector3 position, float halfExtentXz, float halfExtentY, CancellationToken cancellationToken)
        => Run(() => NearestPoint(position, halfExtentXz, halfExtentY), cancellationToken);

    private Vector3? NearestPoint(Vector3 position, float halfExtentXz, float halfExtentY)
    {
        try
        {
            return _navigation.NearestPoint(position, halfExtentXz, halfExtentY);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public Task<MoveTarget?> FindObjectAsync(uint baseId, CancellationToken cancellationToken)
        => Run<MoveTarget?>(() =>
        {
            if (_objects.LocalPlayer is not { } player)
                return null;
            IGameObject? nearest = null;
            foreach (var candidate in _objects)
            {
                if (candidate.BaseId != baseId
                    || candidate.ObjectKind is not (ObjectKind.EventNpc or ObjectKind.EventObj or ObjectKind.BattleNpc
                        or ObjectKind.Aetheryte or ObjectKind.GatheringPoint or ObjectKind.Treasure)
                    || (candidate.ObjectKind == ObjectKind.GatheringPoint && !candidate.IsTargetable))
                {
                    continue;
                }

                if (nearest is null
                    || Vector3.DistanceSquared(candidate.Position, player.Position) < Vector3.DistanceSquared(nearest.Position, player.Position))
                {
                    nearest = candidate;
                }
            }

            return nearest is null ? null : new MoveTarget(nearest.Position, KindOf(nearest));
        }, cancellationToken);

    public Task<bool> RebuildMeshAsync(CancellationToken cancellationToken)
        => Run(() => Read(_navigation.Rebuild, false), cancellationToken);

    private MoveState Read()
    {
        var player = _objects.LocalPlayer;
        var territory = _clientState.TerritoryType;
        ReadTerritory(territory);
        var loading = _condition[ConditionFlag.BetweenAreas] || _condition[ConditionFlag.BetweenAreas51] || IsLoadingScreenUp();
        bool navAvailable, meshReady;
        try
        {
            meshReady = _navigation.IsReady();
            navAvailable = true;
        }
        catch (Exception)
        {
            meshReady = navAvailable = false;
        }

        var cutscene = _condition[ConditionFlag.WatchingCutscene] || _condition[ConditionFlag.WatchingCutscene78]
            || _condition[ConditionFlag.OccupiedInCutSceneEvent];
        var state = new MoveState
        {
            Available = player is not null && _clientState.IsLoggedIn,
            Loading = loading,
            Territory = territory,
            TerritoryIntendedUse = _intendedUse,
            Position = player?.Position ?? Vector3.Zero,
            Mounted = _condition[ConditionFlag.Mounted],
            Mounting = _condition[ConditionFlag.Mounting] || _condition[ConditionFlag.Mounting71]
                || _condition[ConditionFlag.MountOrOrnamentTransition],
            InFlight = _condition[ConditionFlag.InFlight],
            Diving = _condition[ConditionFlag.Diving],
            Swimming = _condition[ConditionFlag.Swimming],
            InCombat = _condition[ConditionFlag.InCombat],
            Casting = _condition[ConditionFlag.Casting] || _condition[ConditionFlag.Casting87],
            Jumping = _condition[ConditionFlag.Jumping] || _condition[ConditionFlag.Jumping61],
            InCutscene = cutscene,
            InEvent = Any(EventFlags),
            Occupied = player is null || loading || Any(EventFlags) || Any(OtherOccupiedFlags),
            NavAvailable = navAvailable,
            MeshReady = meshReady,
            MeshProgress = navAvailable ? Read(_navigation.BuildProgress, -1f) : -1f,
            PathRunning = navAvailable && Read(_navigation.IsRunning, false),
            AutoRunning = IsAutoRunning(),
        };
        if (player is null || loading)
            return state;

        bool mountBlocked = false, sprintBlocked = false, jog = false;
        foreach (var status in player.StatusList)
        {
            mountBlocked |= MoveRules.MountBlockingStatuses.Contains(status.StatusId);
            sprintBlocked |= MoveRules.SprintBlockingStatuses.Contains(status.StatusId);
            jog |= status.StatusId == MoveRules.JogStatus;
        }

        var canFly = CanFly(state.Mounted, player.Address);
        return state with
        {
            HasJog = jog,
            CanFly = canFly,
            CanMount = !mountBlocked && (!state.Swimming || canFly) && IsMountUnlocked()
                && IsGeneralActionReady(MountRouletteGeneralAction),
            CanSprint = !sprintBlocked && IsGeneralActionReady(SprintGeneralAction),
        };
    }

    private unsafe bool CanFly(bool mounted, nint playerAddress)
    {
        if (!_settings.UseFlight)
            return false;
        var quests = QuestManager.Instance();
        if (mounted && quests != null && quests->IsQuestAccepted(FlyingMountQuest)
            && ((BattleCharaStruct*)playerAddress)->Mount.MountId == FlyingMount)
        {
            return true;
        }

        var player = PlayerState.Instance();
        return _currentSet != 0 && player != null && player->IsAetherCurrentZoneComplete(_currentSet);
    }

    private void ReadTerritory(uint territory)
    {
        if (territory == _territory)
            return;
        _territory = territory;
        var row = _data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(territory);
        _currentSet = row?.AetherCurrentCompFlgSet.RowId ?? 0;
        _intendedUse = row?.TerritoryIntendedUse.RowId ?? uint.MaxValue;
    }

    private MoveTargetKind KindOf(IGameObject target)
        => target.ObjectKind switch
        {
            ObjectKind.EventNpc or ObjectKind.BattleNpc => MoveTargetKind.Character,
            ObjectKind.EventObj => MoveTargetKind.EventObject,
            ObjectKind.Aetheryte => _data.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>().GetRowOrDefault(target.BaseId)?.IsAetheryte == false
                ? MoveTargetKind.AethernetShard
                : MoveTargetKind.LargeAetheryte,
            _ => MoveTargetKind.Other,
        };

    /// <summary>Reads the settings file on the caller's thread: never in a read on the game thread.</summary>
    private void RefreshSettings()
    {
        var now = MonotonicClock.UtcNow;
        if (now - _settingsReadAt < SettingsAge || _framework.IsInFrameworkUpdateThread)
            return;
        _settingsReadAt = now;
        _settings = GatheringSettings.Load(_pluginInterface.ConfigDirectory);
    }

    private static bool IsMountUnlocked()
    {
        foreach (var quest in MountQuests)
        {
            if (QuestManager.IsQuestComplete(quest))
                return true;
        }

        return false;
    }

    private static unsafe bool IsGeneralActionReady(uint action)
    {
        var actions = ActionManager.Instance();
        return actions != null && actions->GetActionStatus(ActionType.GeneralAction, action) == 0;
    }

    private static unsafe bool UseGeneralAction(uint action)
    {
        var actions = ActionManager.Instance();
        return actions != null
            && actions->GetActionStatus(ActionType.GeneralAction, action) == 0
            && actions->UseAction(ActionType.GeneralAction, action);
    }

    private static bool IsAutoRunning() => InputManager.IsAutoRunning();

    private unsafe bool IsLoadingScreenUp()
    {
        foreach (var name in LoadingAddons)
        {
            var addon = (AtkUnitBase*)_gameGui.GetAddonByName(name, 1).Address;
            if (addon != null && addon->IsReady && addon->IsVisible)
                return true;
        }

        return false;
    }

    private bool Any(ConditionFlag[] flags)
    {
        foreach (var flag in flags)
        {
            if (_condition[flag])
                return true;
        }

        return false;
    }

    private static T Read<T>(Func<T> gate, T fallback)
    {
        try
        {
            return gate();
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    private static void TryCall(Action call)
    {
        try
        {
            call();
        }
        catch (Exception)
        {
            // The pathfinding plugin is not there (any more).
        }
    }

    private Task<T> Run<T>(Func<T> read, CancellationToken cancellationToken)
        => FrameworkThreadGate.IsShuttingDown(_framework)
            ? Task.FromCanceled<T>(new CancellationToken(canceled: true))
            : _framework.Run(read, cancellationToken).WaitAsync(cancellationToken);
}
