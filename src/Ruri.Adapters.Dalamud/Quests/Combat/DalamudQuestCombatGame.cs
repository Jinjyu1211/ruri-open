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
using FFXIVClientStructs.FFXIV.Client.Game.Fate;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using Ruri.Gathering.Game;
using Ruri.Quests.Combat;
using BattleCharaStruct = FFXIVClientStructs.FFXIV.Client.Game.Character.BattleChara;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace Ruri.Adapters.Dalamud.Quests.Combat;

/// <summary>Game and pathfinding side of quest fights. Pending Manual Validation.</summary>
public sealed class DalamudQuestCombatGame : IQuestCombatGame
{
    private const float EyeHeight = 2f;
    private const byte IncapacitatedFlag = 0x40;
    private const uint AutoAttackGeneralAction = 1;
    private const byte RangedRole = 3;
    private const byte HealerRole = 4;

    private readonly IFramework _framework;
    private readonly IClientState _clientState;
    private readonly ICondition _condition;
    private readonly IObjectTable _objects;
    private readonly IPluginLog _log;
    private readonly NavigationIpc _navigation;
    private (Vector3 Position, float StopDistance)? _move;

    public DalamudQuestCombatGame(
        IDalamudPluginInterface pluginInterface, IFramework framework, IClientState clientState, ICondition condition, IObjectTable objects, IPluginLog log)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _clientState = clientState ?? throw new ArgumentNullException(nameof(clientState));
        _condition = condition ?? throw new ArgumentNullException(nameof(condition));
        _objects = objects ?? throw new ArgumentNullException(nameof(objects));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _navigation = new NavigationIpc(pluginInterface);
    }

    public Task<QuestCombatView?> ViewAsync(CancellationToken ct) => _framework.Run(Read, ct);

    private unsafe QuestCombatView? Read()
    {
        if (_objects.LocalPlayer is not { } player)
            return null;
        var haters = new HashSet<uint>();
        var ui = UIState.Instance();
        if (ui != null)
        {
            var list = ui->Hater.Haters;
            for (var index = 0; index < Math.Min(ui->Hater.HaterCount, list.Length); index++)
                haters.Add(list[index].EntityId);
        }

        var target = TargetSystem.Instance();
        var targetId = target == null || target->Target == null ? (ulong?)null : target->Target->GetGameObjectId();
        return new QuestCombatView
        {
            Position = player.Position,
            HitboxRadius = player.HitboxRadius,
            Territory = _clientState.TerritoryType,
            MountId = player.CurrentMount?.RowId ?? 0,
            IsRanged = player.ClassJob.ValueNullable?.Role is RangedRole or HealerRole,
            InCombat = _condition[ConditionFlag.InCombat],
            Casting = _condition[ConditionFlag.Casting] || _condition[ConditionFlag.Casting87],
            Dead = player.IsDead,
            NeedsLevelSync = NeedsLevelSync(player.Level),
            TargetId = targetId,
            Units = _objects.OfType<IBattleNpc>().Select(unit => Describe(unit, player.GameObjectId, haters)).ToArray(),
        };
    }

    private static unsafe QuestCombatUnit Describe(IBattleNpc unit, ulong playerId, HashSet<uint> haters)
    {
        var game = (GameObjectStruct*)unit.Address;
        var battle = (BattleCharaStruct*)unit.Address;
        return new QuestCombatUnit
        {
            Id = unit.GameObjectId,
            BaseId = unit.BaseId,
            NameId = unit.NameId,
            Kind = unit.BattleNpcKind switch
            {
                BattleNpcSubKind.Combatant => QuestCombatUnitKind.Combatant,
                BattleNpcSubKind.BNpcPart => QuestCombatUnitKind.Part,
                _ => QuestCombatUnitKind.Other,
            },
            Position = unit.Position,
            HitboxRadius = unit.HitboxRadius,
            Dead = unit.IsDead,
            Targetable = unit.IsTargetable,
            FateId = game->FateId,
            InCombat = unit.StatusFlags.HasFlag(StatusFlags.InCombat),
            TargetsPlayer = unit.TargetObjectId == playerId,
            HatesPlayer = haters.Contains(unit.EntityId),
            NamePlateIconId = game->NamePlateIconId,
            HealthPercent = unit.MaxHp == 0 ? 100 : 100f * unit.CurrentHp / unit.MaxHp,
            Incapacitated = (battle->ActorControlFlags & IncapacitatedFlag) != 0,
            // A long list for each of up to a hundred units; only what can be attacked is asked for it.
            Statuses = unit.IsTargetable && !unit.IsDead ? unit.StatusList.Select(static status => status.StatusId).Where(static id => id != 0).ToArray() : [],
        };
    }

    private static unsafe bool NeedsLevelSync(int level)
    {
        var fates = FateManager.Instance();
        return fates != null && fates->CurrentFate != null
            && level > fates->CurrentFate->MaxLevel && fates->SyncedFateId != fates->CurrentFate->FateId;
    }

    public Task<bool> AttackAsync(CancellationToken ct) => _framework.Run(() =>
    {
        unsafe
        {
            var actions = ActionManager.Instance();
            return actions != null && actions->GetActionStatus(ActionType.GeneralAction, AutoAttackGeneralAction) == 0
                && actions->UseAction(ActionType.GeneralAction, AutoAttackGeneralAction);
        }
    }, ct);

    public Task<bool> LevelSyncAsync(CancellationToken ct) => _framework.Run(() =>
    {
        unsafe
        {
            var fates = FateManager.Instance();
            if (fates == null || fates->CurrentFate == null)
                return false;
            fates->LevelSync();
            return true;
        }
    }, ct);

    public Task<bool> SetTargetAsync(ulong? unitId, CancellationToken ct) => _framework.Run(() =>
    {
        unsafe
        {
            var system = TargetSystem.Instance();
            if (system == null)
                return false;
            if (unitId is not { } id)
            {
                system->Target = null;
                return true;
            }

            if (_objects.FirstOrDefault(entry => entry.GameObjectId == id) is not { IsTargetable: true } found)
                return false;
            system->Target = (GameObjectStruct*)found.Address;
            return true;
        }
    }, ct);

    public Task<bool> HasLineOfSightAsync(ulong unitId, CancellationToken ct) => _framework.Run(() =>
    {
        if (_objects.LocalPlayer is not { } player || _objects.FirstOrDefault(entry => entry.GameObjectId == unitId) is not { } unit)
            return true;
        var from = player.Position + new Vector3(0, EyeHeight, 0);
        var way = unit.Position + new Vector3(0, EyeHeight, 0) - from;
        var distance = way.Length();
        return distance < 0.1f || !BGCollisionModule.RaycastMaterialFilter(from, way / distance, out _, distance);
    }, ct);

    public Task<bool> UseItemOnTargetAsync(uint itemId, CancellationToken ct) => _framework.Run(() =>
    {
        unsafe
        {
            var agent = AgentInventoryContext.Instance();
            return agent != null && agent->UseItem(itemId) is 0 or 1;
        }
    }, ct);

    public Task<bool> StartMoveAsync(Vector3 position, float stopDistance, bool findPath, CancellationToken ct) => _framework.Run(() =>
    {
        try
        {
            if (_objects.LocalPlayer is not { } player)
                return false;
            if (Vector3.Distance(player.Position, position) <= stopDistance)
                return true;
            _move = (position, stopDistance);
            if (findPath)
                return _navigation.MoveTo(position, _condition[ConditionFlag.InFlight]);
            return _navigation.Follow([position], _condition[ConditionFlag.InFlight]);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Quest] The pathfinding plugin did not take the way to the enemy.");
            _move = null;
            return false;
        }
    }, ct);

    /// <summary>Also ends the walk at its stop distance.</summary>
    public Task<bool> IsMovingAsync(CancellationToken ct) => _framework.Run(() =>
    {
        if (_move is not { } move)
            return false;
        try
        {
            if (_objects.LocalPlayer is { } player && Vector3.Distance(player.Position, move.Position) <= move.StopDistance)
            {
                _move = null;
                _navigation.Stop();
                return false;
            }

            if (_navigation.PathfindInProgress() || _navigation.IsRunning())
                return true;
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "[Quest] The pathfinding plugin does not answer.");
        }

        _move = null;
        return false;
    }, ct);

    public Task StopMoveAsync() => ModuleRelease.RunAsync(_framework, _log, "navigation", () =>
    {
        if (_move is null)
            return;
        _move = null;
        _navigation.Stop();
    });
}
