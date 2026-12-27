using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Automation;
using Ruri.Core.Interfaces;
using Ruri.Core.Leveling;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Modes;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestionableLevelingModeRunnerTests
{
    private const uint Warrior = 21;
    private const uint WhiteMage = 24;
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task QuestionableStoppingMidQuest_IsAFailureNotACompletion()
    {
        var world = new World { Quest = "1000" };
        world.OnRead = w => { if (w.Polls == 5) w.QuestRunning = false; };

        var result = await Run(world, new LevelingSettings());

        Assert.False(result.Success);
        Assert.False(result.CanRetry);
        Assert.Contains("1000 未完成", result.Detail);
        Assert.Single(world.Begins);
    }

    [Fact]
    public async Task QuestionableStoppingAfterTheLastQuestIsComplete_IsCompleted()
    {
        var world = new World { Quest = "1000" };
        world.OnRead = w =>
        {
            if (w.Polls == 5)
            {
                w.CompleteQuests.Add("1000");
                w.QuestRunning = false;
            }
        };

        var result = await Run(world, new LevelingSettings());

        Assert.True(result.Success);
        Assert.Contains("1000 已完成", result.Detail);
    }

    [Fact]
    public async Task ChainFinishingBelowTheTargetLevel_Fails()
    {
        var world = new World { Quest = "1000", Level = 50 };
        world.OnRead = w =>
        {
            if (w.Polls == 3)
            {
                w.CompleteQuests.Add("1000");
                w.QuestRunning = false;
            }
        };

        var result = await Run(world, new LevelingSettings { TargetLevel = 60 });

        Assert.False(result.Success);
        Assert.Contains("50 级", result.Detail);
        Assert.Contains("60 级", result.Detail);
    }

    [Fact]
    public async Task ReachingTheTargetLevel_StopsQuestionableAndCompletes()
    {
        var world = new World { Quest = "1000", Level = 58 };
        world.OnRead = w => { if (w.Polls == 4) w.Level = 60; };

        var result = await Run(world, new LevelingSettings { TargetLevel = 60 });

        Assert.True(result.Success);
        Assert.Contains("60 级", result.Detail);
        Assert.False(world.QuestRunning);
        Assert.True(world.QuestStops >= 1);
    }

    [Fact]
    public async Task AlreadyAtTheTargetLevel_DoesNotStartAnything()
    {
        var world = new World { Level = 70 };

        var result = await Run(world, new LevelingSettings { TargetLevel = 70 });

        Assert.True(result.Success);
        Assert.Empty(world.Begins);
        Assert.Empty(world.CombatStarts);
    }

    [Fact]
    public async Task LevelOfAnotherJob_DoesNotCountTowardsTheTarget()
    {
        var world = new World { Quest = "1000", Level = 40 };
        world.OnRead = w =>
        {
            if (w.Polls == 2) { w.Job = WhiteMage; w.Level = 90; }
            if (w.Polls == 4) { w.Job = Warrior; w.Level = 41; }
            if (w.Polls == 6) w.Level = 45;
        };

        var result = await Run(world, new LevelingSettings { TargetLevel = 45 });

        Assert.True(result.Success);
        Assert.True(world.Polls >= 6);
    }

    [Fact]
    public async Task ConfiguredJob_IsSwitchedToBeforeQuesting()
    {
        var world = new World { Job = WhiteMage, Quest = "1000", Level = 10 };
        world.OnRead = w => { if (w.Polls == 2) w.Level = 15; };

        var result = await Run(world, new LevelingSettings { JobId = Warrior, TargetLevel = 15 });

        Assert.True(result.Success);
        Assert.Equal([Warrior], world.Switches);
    }

    [Fact]
    public async Task FailedJobSwitch_FailsWithoutStartingQuestionable()
    {
        var world = new World
        {
            Job = WhiteMage,
            SwitchResult = AutomationResult.Rejected("没有找到战士的完整已保存装备套装"),
        };

        var result = await Run(world, new LevelingSettings { JobId = Warrior });

        Assert.False(result.Success);
        Assert.Contains("装备套装", result.Detail);
        Assert.Empty(world.Begins);
    }

    [Fact]
    public async Task ConfiguredAcr_IsPassedToPromeRotation_AndOwnedCombatIsStopped()
    {
        var world = new World { Quest = "1000" };
        world.OnRead = w => { if (w.Polls == 2) { w.CompleteQuests.Add("1000"); w.QuestRunning = false; } };

        await Run(world, new LevelingSettings
        {
            AcrByJob = new Dictionary<uint, string> { [Warrior] = "PR-WAR" },
        });

        Assert.Equal(["PR-WAR"], world.CombatStarts);
        Assert.False(world.CombatRunning);
    }

    [Fact]
    public async Task RunningPromeRotation_IsSwitchedToTheJobAcr_AndLeftRunning()
    {
        var world = new World { Quest = "1000", CombatRunning = true, Acr = "PR-WHM" };
        world.OnRead = w => { if (w.Polls == 2) { w.CompleteQuests.Add("1000"); w.QuestRunning = false; } };

        await Run(world, new LevelingSettings
        {
            AcrByJob = new Dictionary<uint, string> { [Warrior] = "PR-WAR" },
        });

        Assert.Equal(["PR-WAR"], world.CombatStarts);
        Assert.True(world.CombatRunning);
        Assert.Equal(0, world.CombatStops);
    }

    [Fact]
    public async Task JobChangeDuringTheRun_SwitchesTheAcr()
    {
        var world = new World { Quest = "1000" };
        world.OnRead = w =>
        {
            if (w.Polls == 2) w.Job = WhiteMage;
            if (w.Polls == 4) { w.CompleteQuests.Add("1000"); w.QuestRunning = false; }
        };

        await Run(world, new LevelingSettings
        {
            AcrByJob = new Dictionary<uint, string> { [Warrior] = "PR-WAR", [WhiteMage] = "PR-WHM" },
        });

        Assert.Equal(["PR-WAR", "PR-WHM"], world.CombatStarts);
    }

    [Fact]
    public async Task PromeRotationRefusingToStart_FailsBeforeQuesting()
    {
        var world = new World { CombatStartResult = AutomationResult.Rejected("PromeRotation 拒绝启动") };

        var result = await Run(world, new LevelingSettings());

        Assert.False(result.Success);
        Assert.Empty(world.Begins);
    }

    [Fact]
    public async Task Death_IsRevived_AndQuestionableResumesFromTheLastQuest()
    {
        var world = new World { Quest = "1000" };
        world.OnRead = w =>
        {
            if (w.Polls == 2) w.Quest = "1001";
            if (w.Polls == 3) w.Dead = true;
            if (w.Begins.Count == 2 && !w.Dead && w.Polls >= 6) { w.CompleteQuests.Add("1001"); w.QuestRunning = false; }
        };

        var result = await Run(world, new LevelingSettings());

        Assert.True(result.Success);
        Assert.Equal(1, world.Revives);
        Assert.Equal(["1000", "1001"], world.Begins);
    }

    [Fact]
    public async Task FailedRevive_FailsTheRun()
    {
        var world = new World { Quest = "1000", ReviveResult = AutomationResult.Indeterminate("未能复活") };
        world.OnRead = w => { if (w.Polls == 2) w.Dead = true; };

        var result = await Run(world, new LevelingSettings());

        Assert.False(result.Success);
        Assert.Contains("未能复活", result.Detail);
        Assert.False(world.QuestRunning);
    }

    [Fact]
    public async Task StandingStillWithoutQuestProgress_RestartsQuestionable()
    {
        var world = new World { Quest = "1000" };
        world.OnRead = w =>
        {
            if (w.Begins.Count == 2) { w.CompleteQuests.Add("1000"); w.QuestRunning = false; }
        };

        var result = await Run(world, new LevelingSettings { StuckTimeout = TimeSpan.FromSeconds(30) });

        Assert.True(result.Success);
        Assert.Equal(2, world.Begins.Count);
        Assert.True(world.QuestStops >= 1);
    }

    [Fact]
    public async Task RepeatedStalls_ExhaustTheRecoveryBudget()
    {
        var world = new World { Quest = "1000" };

        var result = await Run(world, new LevelingSettings
        {
            StuckTimeout = TimeSpan.FromSeconds(10),
            MaxRecoveries = 2,
        });

        Assert.False(result.Success);
        Assert.Contains("已恢复 2 次", result.Detail);
        Assert.Equal(3, world.Begins.Count);
        Assert.False(world.QuestRunning);
    }

    [Fact]
    public async Task StandingStillInCombatOrMoving_IsNotStuck()
    {
        var world = new World { Quest = "1000" };
        world.OnRead = w =>
        {
            if (w.Polls < 60) w.Busy = true;
            else if (w.Polls < 120) { w.Busy = false; w.X += 5; }
            else if (w.Polls == 120) { w.CompleteQuests.Add("1000"); w.QuestRunning = false; }
        };

        var result = await Run(world, new LevelingSettings { StuckTimeout = TimeSpan.FromSeconds(20) });

        Assert.True(result.Success);
        Assert.Single(world.Begins);
    }

    [Fact]
    public async Task PriorityList_IsRestartedThroughThePriorityPath()
    {
        var world = new World { Quest = "1000" };
        world.OnRead = w =>
        {
            if (w.Polls == 2) w.Dead = true;
            if (w.Begins.Count == 2 && !w.Dead && w.Polls >= 5) { w.CompleteQuests.Add("1000"); w.QuestRunning = false; }
        };

        var result = await Run(world, new LevelingSettings(), priority: "encoded");

        Assert.True(result.Success);
        Assert.Equal(["priority:encoded", "priority:encoded"], world.Begins);
    }

    [Fact]
    public async Task UnloadedQuestionable_EndsFailClosed()
    {
        var world = new World { Quest = "1000" };
        world.OnRead = w => { if (w.Polls == 3) w.QuestAvailable = false; };

        var result = await Run(world, new LevelingSettings());

        Assert.False(result.Success);
        Assert.Contains("无法读取任务状态", result.Detail);
    }

    [Fact]
    public async Task MissingQuestSource_FailsImmediately()
    {
        var world = new World();

        var result = await Run(world, new LevelingSettings(), questId: "");

        Assert.False(result.Success);
        Assert.Empty(world.Begins);
    }

    [Fact]
    public async Task Cancellation_StopsQuestionableAndOwnedCombat()
    {
        var world = new World { Quest = "1000" };
        using var cancel = new CancellationTokenSource();
        world.OnRead = w => { if (w.Polls == 3) cancel.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Run(world, new LevelingSettings(), cancellationToken: cancel.Token));

        Assert.False(world.QuestRunning);
        Assert.False(world.CombatRunning);
    }

    [Fact]
    public void LevelingSettingsDefaults_AreConservative()
    {
        var configuration = new PluginConfiguration();

        Assert.Equal(0, configuration.LevelingTargetLevel);
        Assert.Equal(0u, configuration.LevelingJobId);
        Assert.Equal(5, configuration.LevelingStuckMinutes);
        Assert.Equal(3, configuration.LevelingMaxRecoveries);
        Assert.Empty(configuration.LevelingAcrByJob);
        Assert.Equal("战士", LevelingJobs.Name(Warrior));
        Assert.Equal("当前职业", LevelingJobs.Name(0));
    }

    private static Task<OperationModeResult> Run(
        World world,
        LevelingSettings settings,
        string questId = "1000",
        string priority = "",
        CancellationToken cancellationToken = default)
    {
        var now = new DateTime(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc);
        var runner = new QuestionableLevelingModeRunner(
            world,
            world,
            world,
            () => questId,
            () => priority,
            () => settings with { PollInterval = TimeSpan.FromSeconds(1) },
            () => now,
            (interval, token) =>
            {
                token.ThrowIfCancellationRequested();
                now += interval;
                return Task.CompletedTask;
            });
        return runner.RunAsync(new OperationModeRequest(string.Empty), cancellationToken).WaitAsync(TestTimeout);
    }

    /// <summary>Questionable, PromeRotation and the game in one scripted fake.</summary>
    private sealed class World : IQuestAutomationService, ICombatAutomationService, ILevelingGameService
    {
        public Action<World>? OnRead { get; set; }
        public int Polls { get; private set; }

        public bool QuestAvailable { get; set; } = true;
        public bool QuestRunning { get; set; }
        public string? Quest { get; set; }
        public List<string> Begins { get; } = [];
        public int QuestStops { get; private set; }

        public bool CombatRunning { get; set; }
        public string? Acr { get; set; }
        public List<string?> CombatStarts { get; } = [];
        public int CombatStops { get; private set; }
        public AutomationResult? CombatStartResult { get; set; }

        public uint Job { get; set; } = Warrior;
        public int Level { get; set; } = 50;
        public bool Dead { get; set; }
        public bool Busy { get; set; }
        public float X { get; set; }
        public HashSet<string> CompleteQuests { get; } = [];
        public List<uint> Switches { get; } = [];
        public AutomationResult? SwitchResult { get; set; }
        public int Revives { get; private set; }
        public AutomationResult? ReviveResult { get; set; }

        QuestAutomationStatus IQuestAutomationService.GetStatus()
            => QuestAvailable
                ? new QuestAutomationStatus(true, QuestRunning, QuestRunning ? Quest : null)
                : QuestAutomationStatus.Unavailable("unloaded");

        Task<AutomationResult> IQuestAutomationService.StartQuestAsync(string questId, bool single, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        Task<AutomationResult> IQuestAutomationService.ImportPriorityAsync(string encodedPriority, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        Task<AutomationResult> IQuestAutomationService.BeginQuestAsync(string questId, CancellationToken cancellationToken)
        {
            Begins.Add(questId);
            QuestRunning = true;
            return Task.FromResult(AutomationResult.Completed());
        }

        Task<AutomationResult> IQuestAutomationService.BeginPriorityAsync(string encodedPriority, CancellationToken cancellationToken)
        {
            Begins.Add("priority:" + encodedPriority);
            QuestRunning = true;
            return Task.FromResult(AutomationResult.Completed());
        }

        Task<AutomationResult> IQuestAutomationService.StopAsync(CancellationToken cancellationToken)
        {
            QuestStops++;
            QuestRunning = false;
            return Task.FromResult(AutomationResult.Completed());
        }

        CombatAutomationStatus ICombatAutomationService.GetStatus()
            => new(true, CombatRunning, Acr);

        Task<AutomationResult> ICombatAutomationService.StartAsync(string? rotation, CancellationToken cancellationToken)
        {
            CombatStarts.Add(rotation);
            if (CombatStartResult is { } refused)
                return Task.FromResult(refused);
            CombatRunning = true;
            if (rotation is not null)
                Acr = rotation;
            return Task.FromResult(AutomationResult.Completed());
        }

        Task<AutomationResult> ICombatAutomationService.StopAsync(CancellationToken cancellationToken)
        {
            CombatStops++;
            CombatRunning = false;
            return Task.FromResult(AutomationResult.Completed());
        }

        public Task<LevelingPlayerSnapshot> ReadAsync(CancellationToken cancellationToken = default)
        {
            Polls++;
            OnRead?.Invoke(this);
            return Task.FromResult(new LevelingPlayerSnapshot(true, Job, Level, Dead, Busy, X, 0, 0));
        }

        public Task<bool?> IsQuestCompleteAsync(string questId, CancellationToken cancellationToken = default)
            => Task.FromResult<bool?>(CompleteQuests.Contains(questId));

        public Task<AutomationResult> SwitchJobAsync(uint jobId, CancellationToken cancellationToken = default)
        {
            Switches.Add(jobId);
            if (SwitchResult is { } refused)
                return Task.FromResult(refused);
            Job = jobId;
            return Task.FromResult(AutomationResult.Completed());
        }

        public Task<AutomationResult> ReviveAsync(CancellationToken cancellationToken = default)
        {
            Revives++;
            if (ReviveResult is { } failed)
                return Task.FromResult(failed);
            Dead = false;
            return Task.FromResult(AutomationResult.Completed());
        }
    }
}
