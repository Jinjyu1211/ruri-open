using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Combat;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestCombatTests
{
    private const uint Enemy = 500;
    private const uint Marker = 71244;

    private static readonly IReadOnlySet<int> None = new HashSet<int>();

    private static QuestCombatUnit Unit(ulong id, uint baseId = Enemy, float x = 2, uint icon = Marker) =>
        new() { Id = id, BaseId = baseId, Position = new(x, 0, 0), NamePlateIconId = icon, HitboxRadius = 0.5f };

    private static QuestCombatView View(params QuestCombatUnit[] units) => new() { Position = Vector3.Zero, Units = units };

    private static QuestCombatData Data(QuestEnemySpawnType spawn = QuestEnemySpawnType.AutoOnEnterArea) => new()
    {
        Quest = QuestStepFake.Quest,
        Sequence = 1,
        Spawn = spawn,
        KillEnemyDataIds = [Enemy],
    };

    private static void Is(QuestStepOutcome outcome, QuestStepResult result) =>
        Assert.True(outcome == result.Outcome, $"{result.Outcome}: {result.Detail}");

    // Targets ------------------------------------------------------------------------------------

    [Fact]
    public void Priority_QuestEnemiesAndExclusions()
    {
        int? Of(QuestCombatUnit unit, QuestCombatData? data = null) => QuestCombatTargeting.Priority(unit, data ?? Data(), View(unit), None);

        Assert.Equal(90, Of(Unit(1)));
        Assert.Equal(0, Of(Unit(1, baseId: 9)));
        Assert.Equal(0, Of(Unit(1, icon: 0)));
        Assert.Null(Of(Unit(1) with { Dead = true }));
        Assert.Null(Of(Unit(1) with { Targetable = false }));
        Assert.Null(Of(Unit(1, baseId: 9) with { Kind = QuestCombatUnitKind.Other }));
        Assert.Null(Of(Unit(1, baseId: 9, icon: 60093)));
        Assert.Null(QuestCombatTargeting.Priority(Unit(1), Data(), View(), None, static _ => false));

        // FATE enemies belong to FATE steps unless they attack.
        Assert.Null(Of(Unit(1) with { FateId = 4 }));
        Assert.Equal(90, Of(Unit(1) with { FateId = 4, TargetsPlayer = true }));
        Assert.Equal(90, Of(Unit(1, icon: 0) with { FateId = 4 }, Data(QuestEnemySpawnType.FateEnemies)));
    }

    [Fact]
    public void Priority_MarkersAreNotAskedForFarAwayOrWhenFinishing()
    {
        var far = Unit(1, x: 51, icon: 0);
        Assert.Equal(90, QuestCombatTargeting.Priority(far, Data(QuestEnemySpawnType.OverworldEnemies), View(far), None));
        Assert.Equal(0, QuestCombatTargeting.Priority(Unit(1, x: 49, icon: 0), Data(QuestEnemySpawnType.OverworldEnemies), View(), None));
        Assert.Equal(0, QuestCombatTargeting.Priority(far, Data(), View(far), None));
        Assert.Equal(90, QuestCombatTargeting.Priority(Unit(1, icon: 0), Data(QuestEnemySpawnType.FinishCombatIfAny), View(), None));
    }

    [Fact]
    public void Priority_Attackers()
    {
        var unit = Unit(1, baseId: 9) with { InCombat = true };
        Assert.Equal(0, QuestCombatTargeting.Priority(unit, Data(), View(), None));
        Assert.Equal(150, QuestCombatTargeting.Priority(unit with { TargetsPlayer = true }, Data(), View(), None));
        Assert.Equal(125, QuestCombatTargeting.Priority(unit with { HatesPlayer = true }, Data(), View(), None));
        Assert.Equal(240, QuestCombatTargeting.Priority(Unit(1) with { InCombat = true, TargetsPlayer = true, HatesPlayer = true }, Data(), View(), None));
    }

    [Fact]
    public void Priority_ComplexTargets()
    {
        var data = Data() with
        {
            KillEnemyDataIds = [],
            Targets =
            [
                new QuestCombatTarget { Target = Enemy, NameId = 7 },
                new QuestCombatTarget { Target = 501, IgnoreQuestMarker = true },
            ],
        };
        Assert.Equal(0, QuestCombatTargeting.Priority(Unit(1), data, View(), None));
        Assert.Equal(100, QuestCombatTargeting.Priority(Unit(1) with { NameId = 7 }, data, View(), None));
        Assert.Equal(0, QuestCombatTargeting.Priority(Unit(1) with { NameId = 7 }, data, View(), new HashSet<int> { 0 }));
        Assert.Equal(100, QuestCombatTargeting.Priority(Unit(1, baseId: 501, icon: 0), data, View(), None));
    }

    [Fact]
    public void Next_IsTheNearest()
    {
        var near = Unit(1, x: 3);
        var attacker = Unit(2, baseId: 9, x: 6) with { InCombat = true, TargetsPlayer = true };
        Assert.Equal(near, QuestCombatTargeting.Next(Data(), View(attacker, near, Unit(3, baseId: 9, x: 1)), None));
        var same = Unit(4, baseId: 9, x: 3) with { InCombat = true, TargetsPlayer = true };
        Assert.Equal(same, QuestCombatTargeting.Next(Data(), View(near, same), None));
    }

    [Fact]
    public void Approach_RangeAndSight()
    {
        var view = View() with { HitboxRadius = 0.5f };
        Assert.Null(QuestCombatTargeting.Approach(Unit(1, x: 3.5f), view, true));
        Assert.Equal((2.9f + 1 - 0.25f, false), QuestCombatTargeting.Approach(Unit(1, x: 5), view, true));
        Assert.Equal((2.9f + 1 - 0.25f, true), QuestCombatTargeting.Approach(Unit(1, x: 20), view, true));
        Assert.Null(QuestCombatTargeting.Approach(Unit(1, x: 20), view with { IsRanged = true }, true));

        // In range but behind something: half the way, on a path.
        Assert.Equal((10f + 1 - 0.25f, true), QuestCombatTargeting.Approach(Unit(1, x: 20.5f), view with { IsRanged = true }, false));
    }

    [Fact]
    public void MarkDone_RewardsAndFlags()
    {
        var data = Data() with
        {
            Targets =
            [
                new QuestCombatTarget { Target = 1, RewardItemId = 10, RewardItemCount = 2 },
                new QuestCombatTarget { Target = 2, CompletionFlags = [null, null, null, null, null, QuestVariableFlag.FromByte(0x80)] },
                new QuestCombatTarget { Target = 3 },
            ],
        };
        var done = new HashSet<int>();
        QuestCombatTargeting.MarkDone(data, new byte[6], new Dictionary<uint, int> { [10] = 1 }, done);
        Assert.Empty(done);
        QuestCombatTargeting.MarkDone(data, [0, 0, 0, 0, 0, 0x80], new Dictionary<uint, int> { [10] = 2 }, done);
        Assert.Equal([0, 1], done.Order());
    }

    [Fact]
    public void ItemConditions()
    {
        var unit = Unit(1) with { HealthPercent = 39, Statuses = [5] };
        Assert.True(QuestCombatTargeting.ItemConditionMet(new(1, QuestCombatItemCondition.HealthPercent, 40), unit));
        Assert.False(QuestCombatTargeting.ItemConditionMet(new(1, QuestCombatItemCondition.HealthPercent, 39), unit));
        Assert.False(QuestCombatTargeting.ItemConditionMet(new(1, QuestCombatItemCondition.MissingStatus, 5), unit));
        Assert.True(QuestCombatTargeting.ItemConditionMet(new(1, QuestCombatItemCondition.MissingStatus, 6), unit));
        Assert.False(QuestCombatTargeting.ItemConditionMet(new(1, QuestCombatItemCondition.Incapacitated, null), unit));
        Assert.True(QuestCombatTargeting.ItemConditionMet(new(1, QuestCombatItemCondition.Incapacitated, null), unit with { Incapacitated = true }));
    }

    // Modules ------------------------------------------------------------------------------------

    [Fact]
    public async Task Selector_PrefersAndObeys()
    {
        var bossMod = new Module(QuestCombatModuleKind.BossMod);
        var prome = new Module(QuestCombatModuleKind.PromeRotation) { Available = false };
        var setting = QuestCombatModuleKind.Automatic;
        var selector = new QuestCombatModuleSelector([bossMod, prome], () => setting);
        Assert.Same(bossMod, (await selector.SelectAsync(CancellationToken.None)).Module);
        prome.Available = true;
        Assert.Same(prome, (await selector.SelectAsync(CancellationToken.None)).Module);
        setting = QuestCombatModuleKind.BossMod;
        Assert.Same(bossMod, (await selector.SelectAsync(CancellationToken.None)).Module);
        foreach (var missing in new[] { QuestCombatModuleKind.AEAssist, QuestCombatModuleKind.None })
        {
            setting = missing;
            var (module, why) = await selector.SelectAsync(CancellationToken.None);
            Assert.Null(module);
            Assert.NotEmpty(why);
        }
    }

    [Fact]
    public void BossModPresets_AreOwnAndComplete()
    {
        foreach (var name in BossModPresets.Names)
        {
            Assert.StartsWith("Ruri", name);
            using var json = JsonDocument.Parse(BossModPresets.Build(name));
            Assert.Equal(name, json.RootElement.GetProperty("Name").GetString());
            var modules = json.RootElement.GetProperty("Modules");
            Assert.Equal(name != BossModPresets.Fight, modules.TryGetProperty("BossMod.Autorotation.MiscAI.AutoTarget", out _));
            Assert.Equal(name != BossModPresets.Movement, modules.TryGetProperty("BossMod.Autorotation.xan.DRG", out _));
            foreach (var module in modules.EnumerateObject())
            {
                foreach (var track in module.Value.EnumerateArray())
                    Assert.True(track.TryGetProperty("Track", out _) && track.TryGetProperty("Option", out _));
            }
        }
    }

    // Fights -------------------------------------------------------------------------------------

    [Fact]
    public async Task Fight_EndsWhenCombatIsOver()
    {
        var arena = new Arena();
        arena.Spawn(Unit(1));
        Is(QuestStepOutcome.Done, await arena.FightAsync(Data()));
        Assert.Equal((1, 1), (arena.Module.Starts, arena.Module.Stops));
        Assert.Empty(arena.Units);
    }

    [Fact]
    public async Task Fight_WithoutModuleAsksThePlayer()
    {
        var arena = new Arena();
        arena.Spawn(Unit(1));
        arena.Module.Available = false;
        Is(QuestStepOutcome.NeedsPlayer, await arena.FightAsync(Data()));
        Assert.Null(arena.TargetId);
        arena.Module.Available = true;
        arena.Module.Refusal = "坏了";
        Assert.Contains("坏了", (await arena.FightAsync(Data())).Detail);
        arena.Module.Refusal = null;
        arena.Module.Lost = "循环停了";
        var lost = await arena.FightAsync(Data());
        Is(QuestStepOutcome.NeedsPlayer, lost);
        Assert.Contains("循环停了", lost.Detail);
        Assert.Equal(arena.Module.Starts, arena.Module.Stops);
    }

    [Fact]
    public async Task Fight_FlagsCountKills()
    {
        var arena = new Arena();
        for (ulong id = 1; id <= 3; id++)
            arena.Spawn(Unit(id, x: 10 * id));
        arena.OnKill = kills => arena.Step.Variables = [0, 0, 0, 0, 0, (byte)(kills == 3 ? 0x80 : 0)];
        var data = Data(QuestEnemySpawnType.OverworldEnemies) with { CompletionFlags = [null, null, null, null, null, QuestVariableFlag.FromByte(0x80)] };
        Is(QuestStepOutcome.Done, await arena.FightAsync(data));
        Assert.Equal(3, arena.Kills);
    }

    [Fact]
    public async Task Fight_OverworldWaitsForTheKillToCount()
    {
        var arena = new Arena { BodySeconds = 5 };
        arena.Spawn(Unit(1));
        arena.Spawn(Unit(2, x: 4));
        // The kill counts three seconds later.
        arena.OnKill = kills => arena.Step.After(3, () => arena.Step.Variables = [(byte)kills, 0, 0, 0, 0, (byte)(kills == 2 ? 0x80 : 0)]);
        var data = Data(QuestEnemySpawnType.OverworldEnemies) with { CompletionFlags = [null, null, null, null, null, QuestVariableFlag.FromByte(0x80)] };
        Is(QuestStepOutcome.Done, await arena.FightAsync(data));
        Assert.Equal(2, arena.Kills);
        Assert.True(arena.SecondTargetAt - arena.FirstKillAt >= 3);
    }

    [Fact]
    public async Task Fight_RewardItemsCount()
    {
        var arena = new Arena();
        arena.Spawn(Unit(1));
        arena.OnKill = kills =>
        {
            arena.Step.Stock[10] = kills;
            if (kills < 3)
                arena.Step.After(5, () => arena.Spawn(Unit((ulong)kills + 1)));
        };
        var data = Data(QuestEnemySpawnType.OverworldEnemies) with
        {
            KillEnemyDataIds = [],
            Targets = [new QuestCombatTarget { Target = Enemy, RewardItemId = 10, RewardItemCount = 3 }],
        };
        Is(QuestStepOutcome.Done, await arena.FightAsync(data));
        Assert.Equal(3, arena.Kills);
    }

    [Fact]
    public async Task Fight_EndsWhenTheQuestMovesOn()
    {
        var arena = new Arena();
        arena.Spawn(Unit(1));
        arena.Spawn(Unit(2, x: 30));
        arena.OnKill = _ => arena.Step.Sequence = 2;
        Is(QuestStepOutcome.Done, await arena.FightAsync(Data() with { IsLastStep = true }));
        Assert.Equal(1, arena.Kills);
    }

    [Fact]
    public async Task Fight_LastStepFightsOnAndEndsIdle()
    {
        var arena = new Arena();
        arena.Spawn(Unit(1));
        arena.OnKill = kills =>
        {
            if (kills == 1)
                arena.Step.After(8, () => arena.Spawn(Unit(2)));
        };
        Is(QuestStepOutcome.Done, await arena.FightAsync(Data() with { IsLastStep = true }));
        Assert.Equal(2, arena.Kills);
    }

    [Fact]
    public async Task Fight_LimitsEndEverything()
    {
        var arena = new Arena();
        var nobody = await arena.FightAsync(Data());
        Is(QuestStepOutcome.Failed, nobody);
        Assert.Contains("没有出现", nobody.Detail);
        Assert.InRange(arena.Step.Seconds, 59, 70);

        // Enemies of the open world come back.
        Is(QuestStepOutcome.Retry, await new Arena().FightAsync(Data() with { Spawn = QuestEnemySpawnType.OverworldEnemies }));

        arena = new Arena { Damage = 0 };
        arena.Spawn(Unit(1));
        var idle = await arena.FightAsync(Data());
        Is(QuestStepOutcome.Failed, idle);
        Assert.Contains("没有打伤", idle.Detail);
        Assert.True(arena.Attacks > 0);
    }

    [Fact]
    public async Task Fight_DeathIsRetriedAndZoneChangeEnds()
    {
        var arena = new Arena { Damage = 1 };
        arena.Spawn(Unit(1));
        arena.Step.After(5, () => arena.Dead = true);
        Is(QuestStepOutcome.Retry, await arena.FightAsync(Data()));
        arena = new Arena { Damage = 1 };
        arena.Spawn(Unit(1));
        arena.Step.After(5, () => arena.Step.Territory = 101);
        Is(QuestStepOutcome.Done, await arena.FightAsync(Data()));
        Assert.Equal(1, arena.Module.Stops);
    }

    [Fact]
    public async Task Fight_WalksToFarEnemies()
    {
        var arena = new Arena();
        arena.Spawn(Unit(1, x: 60));
        Is(QuestStepOutcome.Done, await arena.FightAsync(Data(QuestEnemySpawnType.OverworldEnemies)));
        Assert.True(arena.Moves.Count >= 1);
        Assert.True(arena.Moves[0].FindPath);
    }

    [Fact]
    public async Task FightOff_OnlyWhenAttacked()
    {
        var arena = new Arena();
        Is(QuestStepOutcome.Done, await arena.OffAsync());
        Assert.Equal(0, arena.Module.Starts);

        arena.Spawn(Unit(1, baseId: 9, icon: 0) with { InCombat = true, TargetsPlayer = true });
        arena.Spawn(Unit(2, baseId: 9, icon: 0, x: 3));
        arena.InCombat = true;
        Is(QuestStepOutcome.Done, await arena.OffAsync());
        // The one that did not attack is left alone.
        Assert.Equal(2ul, Assert.Single(arena.Units).Id);
    }

    [Fact]
    public async Task Fight_NoSecondPluginWhileASoloDutyIsPlayed()
    {
        var arena = new Arena { OthersFight = true };
        arena.Spawn(Unit(1, baseId: 9, icon: 0) with { InCombat = true, TargetsPlayer = true });
        arena.InCombat = true;
        Is(QuestStepOutcome.Done, await arena.OffAsync());
        Is(QuestStepOutcome.Done, await arena.FightAsync(Data(QuestEnemySpawnType.OverworldEnemies)));
        Assert.Equal(0, arena.Module.Starts);
        Assert.Empty(arena.Moves);
    }

    [Fact]
    public async Task Fight_UsesTheItemAtItsCondition()
    {
        var arena = new Arena { Damage = 10 };
        arena.Spawn(Unit(1));
        arena.Step.Stock[90] = 1;
        arena.OnItem = () =>
        {
            arena.Step.Stock[90] = 0;
            arena.Kill(1);
        };
        var data = Data() with { ItemUse = new(90, QuestCombatItemCondition.HealthPercent, 50) };
        Is(QuestStepOutcome.Done, await arena.FightAsync(data));
        Assert.Equal(1, arena.ItemsUsed);
        Assert.False(arena.RotationRanAtItem);
    }

    [Fact]
    public async Task Fight_SyncsToFates()
    {
        var arena = new Arena { NeedsSync = true };
        arena.Spawn(Unit(1, icon: 0) with { FateId = 3 });
        Is(QuestStepOutcome.Done, await arena.FightAsync(Data(QuestEnemySpawnType.FateEnemies)));
        Assert.False(arena.NeedsSync);
    }

    private sealed class Module(QuestCombatModuleKind kind) : IQuestCombatModule
    {
        public bool Available { get; set; } = true;

        public string? Refusal { get; set; }

        public string? Lost { get; set; }

        public bool Running { get; private set; }

        public int Starts { get; private set; }

        public int Stops { get; private set; }

        public QuestCombatModuleKind Kind => kind;

        public string Name => kind.ToString();

        public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(Available);

        public Task<string?> StartAsync(CancellationToken ct)
        {
            Starts++;
            Running = Refusal is null;
            return Task.FromResult(Refusal);
        }

        public Task<string?> UpdateAsync(CancellationToken ct) => Task.FromResult(Lost);

        public Task StopAsync()
        {
            Stops++;
            Running = false;
            return Task.CompletedTask;
        }
    }

    /// <summary>Enemies lose health while targeted in reach and the module runs.</summary>
    private sealed class Arena : IQuestCombatGame
    {
        private readonly QuestCombat _combat;
        private (Vector3 Position, float Stop)? _move;

        public Arena() => _combat = new QuestCombat(this, new QuestCombatModuleSelector([Module]), null, () => OthersFight);

        public QuestStepFake Step { get; } = new();

        public Module Module { get; } = new(QuestCombatModuleKind.BossMod);

        public List<QuestCombatUnit> Units { get; } = [];

        public List<(Vector3 Position, bool FindPath)> Moves { get; } = [];

        public float Damage { get; init; } = 25;

        public double BodySeconds { get; init; }

        public bool Dead { get; set; }

        public bool InCombat { get; set; }

        public bool NeedsSync { get; set; }

        public bool OthersFight { get; set; }

        public bool RotationRanAtItem { get; private set; }

        public ulong? TargetId { get; private set; }

        public int Kills { get; private set; }

        public int Attacks { get; private set; }

        public int ItemsUsed { get; private set; }

        public double FirstKillAt { get; private set; }

        public double SecondTargetAt { get; private set; }

        public Action<int> OnKill { get; set; } = static _ => { };

        public Action OnItem { get; set; } = static () => { };

        public void Spawn(QuestCombatUnit unit) => Units.Add(unit);

        public Task<QuestStepResult> FightAsync(QuestCombatData data) =>
            _combat.FightAsync(data, Step.Context(new QuestStep { Type = QuestStepType.Combat, Territory = 100 }), CancellationToken.None);

        public Task<QuestStepResult> OffAsync() =>
            _combat.FightOffAsync(Step.Context(new QuestStep { Type = QuestStepType.Combat, Territory = 100 }), CancellationToken.None);

        public void Kill(ulong id)
        {
            var index = Units.FindIndex(unit => unit.Id == id);
            Units[index] = Units[index] with { Dead = true, HealthPercent = 0, InCombat = false };
            if (Kills++ == 0)
                FirstKillAt = Step.Seconds;
            TargetId = null;
            InCombat = Units.Any(static unit => unit is { Dead: false, InCombat: true });
            if (BodySeconds == 0)
                Units.RemoveAt(index);
            else
                Step.After(BodySeconds, () => Units.RemoveAll(unit => unit.Id == id));
            OnKill(Kills);
        }

        public Task<QuestCombatView?> ViewAsync(CancellationToken ct)
        {
            Tick();
            return Task.FromResult<QuestCombatView?>(new QuestCombatView
            {
                Position = Step.Position,
                Territory = Step.Territory,
                InCombat = InCombat,
                Dead = Dead,
                NeedsLevelSync = NeedsSync,
                TargetId = TargetId,
                Units = [.. Units],
            });
        }

        private void Tick()
        {
            if (!Module.Running || TargetId is not { } id || Units.FindIndex(unit => unit.Id == id) is not (>= 0 and var index) || Damage == 0)
                return;
            var unit = Units[index];
            if (unit.Dead || Vector3.Distance(unit.Position, Step.Position) > 4)
                return;
            InCombat = true;
            Units[index] = unit with { InCombat = true, TargetsPlayer = true, HealthPercent = unit.HealthPercent - Damage };
            if (Units[index].HealthPercent <= 0)
                Kill(id);
        }

        public Task<bool> SetTargetAsync(ulong? unitId, CancellationToken ct)
        {
            TargetId = unitId;
            if (unitId is not null && Kills == 1 && SecondTargetAt == 0)
                SecondTargetAt = Step.Seconds;
            return Task.FromResult(true);
        }

        public Task<bool> HasLineOfSightAsync(ulong unitId, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> UseItemOnTargetAsync(uint itemId, CancellationToken ct)
        {
            ItemsUsed++;
            RotationRanAtItem = Module.Running;
            OnItem();
            return Task.FromResult(true);
        }

        public Task<bool> StartMoveAsync(Vector3 position, float stopDistance, bool findPath, CancellationToken ct)
        {
            Moves.Add((position, findPath));
            _move = (position, stopDistance);
            return Task.FromResult(true);
        }

        public Task<bool> IsMovingAsync(CancellationToken ct)
        {
            if (_move is not { } move)
                return Task.FromResult(false);
            _move = null;
            Step.Position = move.Position - (Vector3.Normalize(move.Position - Step.Position) * (move.Stop - 0.1f));
            return Task.FromResult(true);
        }

        public Task StopMoveAsync()
        {
            _move = null;
            return Task.CompletedTask;
        }

        public Task<bool> AttackAsync(CancellationToken ct)
        {
            Attacks++;
            return Task.FromResult(true);
        }

        public Task<bool> LevelSyncAsync(CancellationToken ct)
        {
            NeedsSync = false;
            return Task.FromResult(true);
        }
    }
}
