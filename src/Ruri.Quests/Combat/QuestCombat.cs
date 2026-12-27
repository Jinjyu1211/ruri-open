using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Engine;
using Ruri.Quests.Logic;
using Ruri.Quests.Model;

namespace Ruri.Quests.Combat;

/// <summary>Fights for quest steps.</summary>
public interface IQuestFight
{
    /// <summary>Null when fights can be fought, otherwise why not.</summary>
    Task<string?> WhyNotAsync(CancellationToken ct);

    /// <summary>The fight of a combat step.</summary>
    Task<QuestStepResult> FightStepAsync(QuestStepContext context, CancellationToken ct);

    /// <summary>Ends a fight the player was drawn into; done at once when there is none.</summary>
    Task<QuestStepResult> FightOffAsync(QuestStepContext context, CancellationToken ct);
}

/// <summary>
/// Fights: picks targets, walks up to them, counts kills, and lets a rotation plugin attack. Fights
/// end by the quest's variables, by reward items or with the combat state, and always by a limit.
/// </summary>
public sealed class QuestCombat : IQuestFight
{
    private readonly IQuestCombatGame _game;
    private readonly QuestCombatModuleSelector _modules;
    private readonly QuestCombatLimits _limits;
    private readonly Func<bool>? _othersFight;

    /// <param name="othersFight">True while something else fights (solo duties), so that no second plugin is started.</param>
    public QuestCombat(IQuestCombatGame game, QuestCombatModuleSelector modules, QuestCombatLimits? limits = null, Func<bool>? othersFight = null)
    {
        _othersFight = othersFight;
        _game = game;
        _modules = modules;
        _limits = limits ?? new QuestCombatLimits();
    }

    public async Task<string?> WhyNotAsync(CancellationToken ct)
    {
        var (module, why) = await _modules.SelectAsync(ct).ConfigureAwait(false);
        return module is null ? why : null;
    }

    public Task<QuestStepResult> FightStepAsync(QuestStepContext context, CancellationToken ct) => FightAsync(DataOf(context), context, ct);

    public Task<QuestStepResult> FightOffAsync(QuestStepContext context, CancellationToken ct) => FightAsync(new QuestCombatData(), context, ct);

    /// <summary>For <see cref="IQuestWork.FightAsync"/>: null on success.</summary>
    public async Task<string?> FightForWorkAsync(QuestStepContext context, CancellationToken ct)
    {
        var result = await FightStepAsync(context, ct).ConfigureAwait(false);
        return result.Outcome is QuestStepOutcome.Done or QuestStepOutcome.Skipped ? null : result.Detail;
    }

    public static QuestCombatData DataOf(QuestStepContext context) => new()
    {
        Quest = context.Quest,
        Sequence = context.Sequence,
        Spawn = context.Step.EnemySpawnType,
        KillEnemyDataIds = context.Step.KillEnemyDataIds,
        Targets = context.Step.ComplexCombatData,
        ItemUse = context.Step.CombatItemUse,
        CompletionFlags = context.Step.CompletionFlags,
        IsLastStep = context.IsLastStep,
    };

    public async Task<QuestStepResult> FightAsync(QuestCombatData data, QuestStepContext context, CancellationToken ct)
    {
        if (_othersFight?.Invoke() is true)
            return QuestStepResult.Done;
        if (data.EndsWithCombat && await _game.ViewAsync(ct).ConfigureAwait(false) is { InCombat: false })
            return QuestStepResult.Done;
        var (module, why) = await _modules.SelectAsync(ct).ConfigureAwait(false);
        if (module is null)
            return QuestStepResult.NeedsPlayer(why);
        try
        {
            if (await module.StartAsync(ct).ConfigureAwait(false) is { } refused)
                return QuestStepResult.NeedsPlayer($"{module.Name} 没能开始战斗：{refused}");
            return await new Session(_game, module, _limits, data, context).RunAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await _game.StopMoveAsync().ConfigureAwait(false);
            await module.StopAsync().ConfigureAwait(false);
        }
    }

    private sealed class Session(IQuestCombatGame game, IQuestCombatModule module, QuestCombatLimits limits, QuestCombatData data, QuestStepContext context)
    {
        private readonly HashSet<int> _done = [];
        private readonly DateTimeOffset _startedAt = context.Now();
        private QuestCombatData _data = data;
        private bool _wasInCombat = data.EndsWithCombat;
        private ulong? _killTarget;
        private DateTimeOffset? _bodySince;
        private IReadOnlyList<byte> _countedVariables = [];
        private IReadOnlyList<byte> _variables = [];
        private DateTimeOffset _nextDistanceCheck;
        private DateTimeOffset? _movingSince;
        private DateTimeOffset? _noEnemySince;
        private DateTimeOffset _nextLevelSync;
        private DateTimeOffset _nextItemAction;
        private DateTimeOffset? _pullSince;
        private bool _rotationRuns = true;
        private (ulong Id, float Health, DateTimeOffset Since)? _harm;
        private string? _lost;

        public async Task<QuestStepResult> RunAsync(CancellationToken ct)
        {
            uint? territory = null;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var now = context.Now();
                if (now - _startedAt > limits.Total)
                    return QuestStepResult.Failed($"打了 {limits.Total.TotalMinutes:0} 分钟还没有打完");
                if (await game.ViewAsync(ct).ConfigureAwait(false) is { } view)
                {
                    territory ??= view.Territory;
                    if (view.Territory != territory)
                        return QuestStepResult.Done;
                    if (view.Dead)
                        return QuestStepResult.Retry("战斗中倒下了");
                    if (await TickAsync(view, now, ct).ConfigureAwait(false) is { } result)
                        return result;
                    if (_lost is { } lost)
                        return QuestStepResult.NeedsPlayer($"{module.Name} 不再出手：{lost}");
                }

                await context.Delay(limits.Poll, ct).ConfigureAwait(false);
            }
        }

        private async Task<QuestStepResult?> TickAsync(QuestCombatView view, DateTimeOffset now, CancellationToken ct)
        {
            if (await ReadQuestAsync(ct).ConfigureAwait(false))
            {
                // The quest is past this fight: only what still attacks is finished.
                if (!view.InCombat)
                    return QuestStepResult.Done;
                _data = new QuestCombatData();
                _wasInCombat = true;
            }

            if (await game.IsMovingAsync(ct).ConfigureAwait(false))
            {
                _movingSince ??= now;
                if (now - _movingSince < limits.Approach)
                    return null;
                await game.StopMoveAsync().ConfigureAwait(false);
            }

            _movingSince = null;
            if (WaitForKill(view, now))
                return Ending(view, now, true);

            var attackable = await PursueAsync(view, now, ct).ConfigureAwait(false);
            if (view.InCombat)
            {
                _wasInCombat = true;
                // Nothing to attack although the fight goes on: an enemy that cannot be reached.
                if (attackable || !NoEnemyFor(now, limits.NoEnemy * 2))
                    return Harm(view, now);
                return QuestStepResult.Failed("在战斗中，但一直没有能打的敌人");
            }

            return Ending(view, now, attackable) ?? Harm(view, now);
        }

        /// <summary>True when the quest is in another sequence.</summary>
        private async Task<bool> ReadQuestAsync(CancellationToken ct)
        {
            if (_data.Quest is not { Kind: QuestElementKind.Quest } quest)
                return false;
            var progress = await context.Game.ProgressAsync(quest, ct).ConfigureAwait(false);
            _variables = progress.Variables;
            if (_countedVariables.Count == 0)
                _countedVariables = progress.Variables;
            if (_data.Sequence != 0 && (!progress.Accepted || progress.Sequence != _data.Sequence))
                return true;
            var owned = new Dictionary<uint, int>();
            foreach (var target in _data.Targets)
            {
                if (target.RewardItemId is { } item && !owned.ContainsKey(item))
                    owned[item] = (await context.Game.ItemStockAsync(item, ct).ConfigureAwait(false)).Total;
            }

            QuestCombatTargeting.MarkDone(_data, _variables.ToArray(), owned, _done);
            return false;
        }

        private bool FlagsMatch() => QuestVariableFlags.Matches(_variables.ToArray(), _data.CompletionFlags);

        /// <summary>Open world enemies: the kill has to be counted before the next enemy is attacked.</summary>
        private bool WaitForKill(QuestCombatView view, DateTimeOffset now)
        {
            if (_data.Spawn is not QuestEnemySpawnType.OverworldEnemies)
                return false;
            if (view.Find(view.TargetId) is { Dead: false } target)
            {
                _killTarget = target.Id;
                _bodySince = null;
                return false;
            }

            if (_killTarget is null)
                return false;
            if (view.Find(_killTarget) is not { Dead: true })
            {
                _killTarget = null;
                _bodySince = null;
                return false;
            }

            _bodySince ??= now;
            var counted = !_variables.SequenceEqual(_countedVariables);
            if ((counted && !FlagsMatch()) || now - _bodySince > limits.KillCount)
            {
                _countedVariables = _variables;
                _killTarget = null;
                _bodySince = null;
                return false;
            }

            return true;
        }

        /// <summary>True while there is something to attack.</summary>
        private async Task<bool> PursueAsync(QuestCombatView view, DateTimeOffset now, CancellationToken ct)
        {
            var next = QuestCombatTargeting.Next(_data, view, _done, module.CanAttack);
            var current = view.Find(view.TargetId);
            if (next is null)
            {
                if (current is not null)
                    await game.SetTargetAsync(null, ct).ConfigureAwait(false);
                return false;
            }

            _noEnemySince = null;
            if (_data.Spawn is QuestEnemySpawnType.FateEnemies && view.NeedsLevelSync && now >= _nextLevelSync)
            {
                _nextLevelSync = now + TimeSpan.FromSeconds(2);
                await game.LevelSyncAsync(ct).ConfigureAwait(false);
            }

            var target = next;
            if (current is not null && current.Id != next.Id)
            {
                var priority = QuestCombatTargeting.Priority(current, _data, view, _done, module.CanAttack) ?? 0;
                var better = QuestCombatTargeting.Priority(next, _data, view, _done, module.CanAttack) ?? 0;
                if (priority > 0 && better <= priority)
                    target = current;
            }

            var selected = current?.Id == target.Id;
            if (!selected && Vector3.Distance(target.Position, view.Position) <= QuestCombatTargeting.TargetDistance)
            {
                selected = await game.SetTargetAsync(target.Id, ct).ConfigureAwait(false);
                _nextDistanceCheck = now;
            }

            // In a fight the rotation plugin may move on its own, so the distance is looked at less often.
            if (!view.InCombat || now >= _nextDistanceCheck)
            {
                _nextDistanceCheck = now + limits.DistanceCheck;
                var sight = await game.HasLineOfSightAsync(target.Id, ct).ConfigureAwait(false);
                if (QuestCombatTargeting.Approach(target, view, sight) is { } approach)
                {
                    await game.StartMoveAsync(target.Position, approach.StopDistance, approach.FindPath, ct).ConfigureAwait(false);
                    _movingSince = now;
                    return true;
                }
            }

            if (selected && !await UseItemAsync(target, view, now, ct).ConfigureAwait(false) && _rotationRuns)
                _lost = await module.UpdateAsync(ct).ConfigureAwait(false);
            await PullAsync(view, now, selected, ct).ConfigureAwait(false);
            return true;
        }

        /// <summary>Some rotations only play once there is a fight.</summary>
        private async Task PullAsync(QuestCombatView view, DateTimeOffset now, bool selected, CancellationToken ct)
        {
            if (view.InCombat || !selected || !_rotationRuns)
            {
                _pullSince = null;
                return;
            }

            _pullSince ??= now;
            if (now - _pullSince < limits.Pull)
                return;
            _pullSince = now;
            await game.AttackAsync(ct).ConfigureAwait(false);
        }

        /// <summary>Uses the step's item when its condition holds; the rotation pauses for it. True while it is at it.</summary>
        private async Task<bool> UseItemAsync(QuestCombatUnit target, QuestCombatView view, DateTimeOffset now, CancellationToken ct)
        {
            if (_data.ItemUse is not { } use || (!_data.IsObjective(target) && _rotationRuns))
                return false;
            if (now < _nextItemAction)
                return true;
            if (!_rotationRuns)
            {
                if (view.Casting)
                {
                    _nextItemAction = now + TimeSpan.FromSeconds(0.5);
                    return true;
                }

                _lost = await module.StartAsync(ct).ConfigureAwait(false);
                _rotationRuns = true;
                return true;
            }

            if (!QuestCombatTargeting.ItemConditionMet(use, target)
                || (await context.Game.ItemStockAsync(use.ItemId, ct).ConfigureAwait(false)).Total <= 0)
                return false;
            var offset = target.Position - view.Position;
            if (MathF.Sqrt((offset.X * offset.X) + (offset.Z * offset.Z)) > 3)
            {
                await game.StartMoveAsync(target.Position, 3, true, ct).ConfigureAwait(false);
                _nextItemAction = now + TimeSpan.FromSeconds(1);
                return true;
            }

            await module.StopAsync().ConfigureAwait(false);
            _rotationRuns = false;
            await game.UseItemOnTargetAsync(use.ItemId, ct).ConfigureAwait(false);
            _nextItemAction = now + TimeSpan.FromSeconds(2);
            return true;
        }

        /// <summary>Whether the fight is over; null while it is not.</summary>
        private QuestStepResult? Ending(QuestCombatView view, DateTimeOffset now, bool attackable)
        {
            if (view.InCombat)
                return null;
            if (_data.HasCompletionFlags && FlagsMatch())
                return QuestStepResult.Done;
            if (_wasInCombat)
            {
                if (_data.EndsWithCombat)
                    return QuestStepResult.Done;
                var more = _data.HasCompletionFlags || RewardsMissing();
                if (!more && !_data.IsLastStep)
                    return QuestStepResult.Done;
                // The quest moves on by itself after the last step; meanwhile more enemies may come.
                if (!more && !attackable && NoEnemyFor(now, limits.LastStepIdle))
                    return QuestStepResult.Done;
            }

            var limit = _data.Spawn is QuestEnemySpawnType.FateEnemies ? limits.NoFateEnemy : limits.NoEnemy;
            if (attackable || !NoEnemyFor(now, limit))
                return null;
            var why = $"等了 {limit.TotalSeconds:0} 秒没有出现要打的敌人";
            // Enemies of the open world come back, and may be at another place than the one the fight ended at.
            return _data.Spawn is QuestEnemySpawnType.OverworldEnemies ? QuestStepResult.Retry(why) : QuestStepResult.Failed(why);
        }

        private bool RewardsMissing()
        {
            for (var index = 0; index < _data.Targets.Count; index++)
            {
                if (_data.Targets[index] is { RewardItemId: not null, RewardItemCount: not null } && !_done.Contains(index))
                    return true;
            }

            return false;
        }

        private bool NoEnemyFor(DateTimeOffset now, TimeSpan limit)
        {
            _noEnemySince ??= now;
            return now - _noEnemySince > limit;
        }

        /// <summary>A target in reach that never loses health: the rotation plugin does nothing.</summary>
        private QuestStepResult? Harm(QuestCombatView view, DateTimeOffset now)
        {
            if (view.Find(view.TargetId) is not { } target || !_rotationRuns || _movingSince is not null)
            {
                _harm = null;
                return null;
            }

            if (_harm is not { } harm || harm.Id != target.Id || target.HealthPercent < harm.Health)
            {
                _harm = (target.Id, target.HealthPercent, now);
                return null;
            }

            return now - harm.Since > limits.NoDamage
                ? QuestStepResult.Failed($"{module.Name} {limits.NoDamage.TotalSeconds:0} 秒没有打伤目标，请检查它的设置")
                : null;
        }
    }
}
