using System;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace Ruri.Adapters.Dalamud.Quests.Combat;

/// <summary>
/// Walks on in a solo duty where MasterPlayer stands still (赤红疾风, 2026-11-24): to the nearest enemy, or after the
/// ally who went ahead. Only out of combat. Framework thread only.
/// </summary>
internal sealed class DutyGuide(IDalamudPluginInterface pluginInterface, IObjectTable objects, ICondition condition, IPluginLog log)
{
    /// <summary>MasterPlayer gets this long to go on by itself.</summary>
    private const double IdleSeconds = 25;

    /// <summary>Closer than this there is nothing to walk to.</summary>
    private const float AtEnemy = 4f;
    private const float AtAlly = 10f;

    private static readonly TimeSpan Again = TimeSpan.FromSeconds(6);

    private readonly Ruri.Gathering.Game.NavigationIpc _navigation = new(pluginInterface);

    private DateTimeOffset _movedAt;
    private bool _moving;

    /// <summary>Null when there is nothing to do, else what it walks to.</summary>
    public string? Look(bool expected, double idleSeconds, DateTimeOffset now)
    {
        if (!expected || condition[ConditionFlag.InCombat] || condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.OccupiedInCutSceneEvent])
        {
            Stop();
            return null;
        }

        if ((idleSeconds < IdleSeconds && !_moving) || now - _movedAt < Again || objects.LocalPlayer is not { } player)
            return null;
        var units = objects.OfType<IBattleNpc>()
            .Where(static unit => unit.IsTargetable && !unit.IsDead && unit.CurrentHp > 0)
            .Select(unit => (Unit: unit, Distance: Vector3.Distance(unit.Position, player.Position)))
            .OrderBy(static pair => pair.Distance)
            .ToArray();
        var enemy = units.FirstOrDefault(static pair => pair.Unit.BattleNpcKind == BattleNpcSubKind.Combatant
            && pair.Unit.StatusFlags.HasFlag(StatusFlags.Hostile));
        var goal = enemy.Unit ?? units.FirstOrDefault(static pair => !pair.Unit.StatusFlags.HasFlag(StatusFlags.Hostile) && pair.Unit.OwnerId is 0 or 0xE0000000).Unit;
        if (goal is null || Vector3.Distance(goal.Position, player.Position) < (enemy.Unit is null ? AtAlly : AtEnemy))
        {
            Stop();
            return null;
        }

        _movedAt = now;
        try
        {
            if (!_navigation.MoveTo(goal.Position, false))
                return null;
            _moving = true;
            log.Information($"[SoloDuty] Nothing moves; walking to {goal.Name} at {goal.Position:0.0} ({Vector3.Distance(goal.Position, player.Position):0} y).");
            return goal.Name.ToString();
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "[SoloDuty] walk.");
            return null;
        }
    }

    public void Stop()
    {
        if (!_moving)
            return;
        _moving = false;
        try
        {
            _navigation.Stop();
        }
        catch (Exception ex)
        {
            log.Verbose(ex, "[SoloDuty] stop walking.");
        }
    }
}
