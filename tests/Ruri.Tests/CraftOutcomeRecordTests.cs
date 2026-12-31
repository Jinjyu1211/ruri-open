using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Ruri.Core.Crafting;
using Ruri.Core.Models;
using Ruri.Crafting.Execution;
using Ruri.Crafting.Rules;
using Ruri.Crafting.Simulation;
using Ruri.Crafting.Solvers;
using Xunit;
using SC = SirenCraft.Core;
using SCS = SirenCraft.Solver;

namespace Ruri.Tests;

public sealed class CraftOutcomeRecordTests
{
    [Theory]
    [InlineData("读不到角色制作属性：作业精度、加工精度是 0。通常是这个职业身上没有装备。", CraftFailureCategory.Stats)]
    [InlineData("制作职业或属性未就绪，未接管。", CraftFailureCategory.Stats)]
    [InlineData("HQ 预检没通过：按当前属性品质最多约 16184，达不到要求", CraftFailureCategory.Stats)]
    [InlineData("HQ 预检：预计品质 10550 达不到要求的 17935。", CraftFailureCategory.Quality)]
    [InlineData("制作前检查未通过（材料未消耗）：保证不了任何一档收藏价值", CraftFailureCategory.Quality)]
    [InlineData("配方已切换或开始制作按钮不可用，请检查材料和制作条件。", CraftFailureCategory.Materials)]
    [InlineData("未观测到新的制作会话，未重复点击。", CraftFailureCategory.Session)]
    [InlineData(null, CraftFailureCategory.Other)]
    public void Classify_GroupsFailureReasons(string? reason, CraftFailureCategory expected)
        => Assert.Equal(expected, CraftOutcomeDiagnostics.Classify(reason));

    [Fact]
    public void Summary_CountsSuccessesFailuresAndAverages()
    {
        var entries = new[]
        {
            Success(20, 32.5),
            Success(30, 47.5),
            Failure("读不到角色制作属性：制作力是 0。"),
            Failure("打不开配方 123 的制作。"),
        };

        var summary = CraftOutcomeSummary.From(entries);
        Assert.Equal(4, summary.Total);
        Assert.Equal(2, summary.Succeeded);
        Assert.Equal(2, summary.Failed);
        Assert.Equal(25d, summary.AverageSteps);
        Assert.Equal(40d, summary.AverageSeconds);
        Assert.Equal(1, summary.StatsFailures);
    }

    [Fact]
    public void DurationText_FormatsSecondsAndMinutes()
    {
        Assert.Equal("—", Success(20, 0).DurationText);
        Assert.Equal("12.3 秒", Success(20, 12.34).DurationText);
        Assert.Equal("1 分 5 秒", Success(20, 65).DurationText);
    }

    [Fact]
    public void Store_AppendsKeepsNewestFirstAndHonoursLimit()
    {
        var path = Path.Combine(Path.GetTempPath(), "ruri-craft-outcomes-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = new CraftOutcomeStore(path, 3);
            for (var i = 0; i < 5; i++)
                store.Append(Success(i + 1, i + 1).WithTime(i));

            var loaded = store.Load();
            Assert.Equal(3, loaded.Count);
            Assert.Equal(5, loaded[0].Steps);
            Assert.Equal(4, loaded[1].Steps);
            Assert.Equal(3, loaded[2].Steps);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
        }
    }

    [Fact]
    public void Store_CorruptFile_IsReadOnlyUntilReload()
    {
        var path = Path.Combine(Path.GetTempPath(), "ruri-craft-outcomes-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{ not json");
            var store = new CraftOutcomeStore(path, 10);
            Assert.Empty(store.Load());
            Assert.Throws<InvalidOperationException>(() => store.Save([Success(1, 1)]));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
        }
    }

    [Fact]
    public void Trace_RecordsSetupAndBeforeAfterSnapshots_AndRoundTripsThroughStore()
    {
        var craft = new CraftState
        {
            ItemId = 46038,
            RecipeId = 37825,
            StatCraftsmanship = 4278,
            StatControl = 4124,
            StatCP = 708,
            StatLevel = 100,
            CraftLevel = 100,
            CraftDurability = 80,
            CraftProgress = 6600,
            CraftQualityMax = 12000,
            CanHq = true,
            Specialist = true,
            UnlockedManipulation = true,
        };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var initial = simulator.CreateInitial(0);
        var trace = new CraftOutcomeTrace();
        trace.CaptureSetup(craft, initial, "SirenCraft", "7.x");

        var first = simulator.SimulateDeterministic(initial, CraftAction.MuscleMemory).State;
        trace.BeginStep(initial, CraftAction.MuscleMemory, "SirenCraft: 起手进度");
        trace.CompleteStep(first);

        var path = Path.Combine(Path.GetTempPath(), "ruri-craft-trace-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = new CraftOutcomeStore(path, 10);
            store.Append(new CraftOutcomeRecord
            {
                Success = false,
                RecipeId = craft.RecipeId,
                ItemId = craft.ItemId,
                Steps = 1,
                Setup = trace.Setup,
                StepLog = trace.Steps,
                FailureReason = "测试中止",
            });

            var loaded = Assert.Single(store.Load());
            Assert.NotNull(loaded.Setup);
            Assert.Equal("SirenCraft", loaded.Setup.Kernel);
            Assert.Equal(4278, loaded.Setup.Craftsmanship);
            Assert.Equal(80, loaded.Setup.InitialState.Durability);
            var step = Assert.Single(loaded.StepLog);
            Assert.Equal(CraftAction.MuscleMemory, step.Action);
            Assert.Equal(SirenCraftCraftSolver.ActionChineseName(CraftAction.MuscleMemory), step.ActionName);
            Assert.Equal(SirenCraftCraftSolver.MacroWait(CraftAction.MuscleMemory), step.MacroWait);
            Assert.Equal("SirenCraft: 起手进度", step.Decision);
            Assert.Equal(80, step.Before.Durability);
            Assert.Equal(70, step.After!.Durability);
            Assert.Equal(0, step.Before.Progress);
            Assert.True(step.After.Progress > 0);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
        }
    }

    [Fact]
    public void RecordedStepLog_CanReplayFinalStateWithSimulator()
    {
        var craft = new CraftState
        {
            ItemId = 46038,
            RecipeId = 37825,
            StatCraftsmanship = 4278,
            StatControl = 4124,
            StatCP = 708,
            StatLevel = 100,
            CraftLevel = 100,
            CraftDurability = 80,
            CraftProgress = 6600,
            CraftQualityMax = 12000,
            CanHq = true,
        };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var trace = new CraftOutcomeTrace();
        var current = simulator.CreateInitial(0);
        trace.CaptureSetup(craft, current, "SirenCraft", "7.x");

        CraftAction[] plan =
        [
            CraftAction.MuscleMemory,
            CraftAction.InnerQuiet,
            CraftAction.BasicTouch,
            CraftAction.CarefulSynthesis,
        ];
        foreach (var action in plan)
        {
            trace.BeginStep(current, action, "SirenCraft: 回归复现");
            current = simulator.SimulateDeterministic(current, action).State;
            trace.CompleteStep(current);
        }

        // Replay from the persisted setup + before/after snapshots using the same simulator.
        var replay = simulator.CreateInitial(trace.Setup!.InitialState.Quality);
        foreach (var step in trace.Steps)
        {
            Assert.Equal(replay.Index, step.Before.Index);
            Assert.Equal(replay.Durability, step.Before.Durability);
            Assert.Equal(replay.RemainingCP, step.Before.RemainingCP);
            Assert.Equal(replay.Progress, step.Before.Progress);
            Assert.Equal(replay.Quality, step.Before.Quality);
            replay = simulator.SimulateDeterministic(replay, step.Action).State;
            Assert.Equal(step.After!.Progress, replay.Progress);
            Assert.Equal(step.After.Quality, replay.Quality);
            Assert.Equal(step.After.Durability, replay.Durability);
            Assert.Equal(step.After.RemainingCP, replay.RemainingCP);
        }
        Assert.Equal(current, replay);
    }

    [Fact]
    public void JsonlExport_ProducesCraftRecordReadableBySirenCraftTools()
    {
        var craft = new CraftState
        {
            ItemId = 46038,
            RecipeId = 37825,
            StatCraftsmanship = 4278,
            StatControl = 4124,
            StatCP = 708,
            StatLevel = 100,
            CraftLevel = 100,
            CraftDurability = 80,
            CraftProgress = 20000,
            CraftQualityMax = 12000,
            CraftProgressDivider = 170,
            CraftQualityDivider = 150,
            CraftProgressModifier = 90,
            CraftQualityModifier = 75,
            CanHq = true,
            Specialist = true,
            UnlockedManipulation = true,
        };
        var simulator = new CraftSimulator(CraftContext.CreateDefault(craft));
        var trace = new CraftOutcomeTrace();
        var current = simulator.CreateInitial(0);
        trace.CaptureSetup(craft, current, "SirenCraft", "7.x");
        var plan = new[] { CraftAction.MuscleMemory, CraftAction.BasicTouch };
        foreach (var action in plan)
        {
            trace.BeginStep(current, action, "SirenCraft: 测试");
            current = simulator.SimulateDeterministic(current, action).State;
            trace.CompleteStep(current);
        }

        var last = trace.Steps[^1].After!;
        Assert.True(last.Quality > 0, $"s0: p={trace.Steps[0].After?.Progress} d={trace.Steps[0].After?.Durability}; s1: q={last.Quality} p={last.Progress}");
        var completed = last.Progress >= craft.CraftProgress;
        var record = new CraftOutcomeRecord
        {
            Success = completed,
            Source = "制作笔记接管",
            RecipeId = craft.RecipeId,
            ItemId = craft.ItemId,
            Steps = plan.Length,
            Progress = last.Progress,
            MaxProgress = craft.CraftProgress,
            Quality = last.Quality,
            MaxQuality = craft.CraftQualityMax,
            Setup = trace.Setup,
            StepLog = trace.Steps,
        };

        var mapped = CraftOutcomeJsonl.ToCraftRecord(record, "Ruri 测试", null);
        var expectedOutcome = completed
            ? SC.CraftOutcome.Completed
            : record.Progress >= record.MaxProgress && record.MaxProgress > 0
                ? SC.CraftOutcome.BelowRequirement
                : SC.CraftOutcome.Broken;
        Assert.Equal(37825, mapped.Recipe);
        Assert.Equal(100, mapped.Level);
        Assert.Equal(4278, mapped.Craftsmanship);
        Assert.Equal(4124, mapped.Control);
        Assert.Equal(708, mapped.Cp);
        Assert.True(mapped.Specialist);
        Assert.Equal(expectedOutcome, mapped.Outcome);
        Assert.Equal(SCS.Aim.Best, mapped.Goal);
        Assert.Equal("Ruri 测试", mapped.App);
        Assert.False(mapped.Auto);
        Assert.Equal(2, mapped.Steps.Count);
        Assert.Equal(SC.CraftAction.MuscleMemory, mapped.Steps[0].Action);
        Assert.Equal(SC.CraftAction.BasicTouch, mapped.Steps[1].Action);
        Assert.True(mapped.Steps[1].Quality > 0);
        Assert.Equal(last.Quality, mapped.Quality);
        Assert.Equal(craft.CraftQualityMax, mapped.MaxQuality);

        // SirenCraft 工具按行读回：序列化 → CraftLog.Read 必须无损往返（JSON 文本一致）。
        var path = Path.Combine(Path.GetTempPath(), "ruri-jsonl-export-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var line = JsonSerializer.Serialize(mapped, SCS.SolveService.Json);
            File.WriteAllText(path, line);
            var roundTrip = Assert.Single(SCS.CraftLog.Read(path));
            Assert.Equal(line, JsonSerializer.Serialize(roundTrip, SCS.SolveService.Json));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static CraftOutcomeRecord Success(int steps, double seconds) => new()
    {
        Success = true,
        RecipeId = 37825,
        ItemId = 46038,
        ItemName = "测试物品",
        Steps = steps,
        DurationSeconds = seconds,
        Progress = 11250,
        MaxProgress = 11250,
        Quality = 31520,
        MaxQuality = 31520,
    };

    private static CraftOutcomeRecord Failure(string reason) => new()
    {
        Success = false,
        RecipeId = 37825,
        ItemId = 46038,
        FailureReason = reason,
    };
}

internal static class CraftOutcomeTestExtensions
{
    public static CraftOutcomeRecord WithTime(this CraftOutcomeRecord record, int minutes)
        => record with { OccurredUtc = new DateTimeOffset(2026, 12, 31, 0, minutes, 0, TimeSpan.Zero) };
}
