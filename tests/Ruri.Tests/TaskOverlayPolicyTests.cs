using System;
using System.Collections.Generic;
using Ruri.Core.Execution;
using Ruri.Core.Models;
using Ruri.Ui.Policy;
using Xunit;

namespace Ruri.Tests;

public sealed class TaskOverlayPolicyTests
{
    private static PluginOperationStatus Status(
        string name = "order execution",
        PluginOperationKind kind = PluginOperationKind.Execution,
        string? phase = null,
        bool stopping = false)
        => new(name, kind, phase, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, TimeSpan.Zero, stopping, null, false);

    private static Func<uint, (int Total, int Hq)> Counts(Dictionary<uint, (int, int)> counts)
        => id => counts.TryGetValue(id, out var count) ? count : (0, 0);

    private static string Name(uint id) => $"item{id}";

    [Fact]
    public void ShouldShow_OnlyForEnabledUserTasks()
    {
        Assert.True(TaskOverlayPolicy.ShouldShow(true, Status()));
        Assert.False(TaskOverlayPolicy.ShouldShow(false, Status()));
        Assert.False(TaskOverlayPolicy.ShouldShow(true, null));
        Assert.False(TaskOverlayPolicy.ShouldShow(true, Status(kind: PluginOperationKind.PlanCheck)));
        Assert.False(TaskOverlayPolicy.ShouldShow(true, Status("game data initialization")));
        Assert.False(TaskOverlayPolicy.ShouldShow(true, Status("integration probe")));
    }

    [Fact]
    public void Fishing_ReportsRemainingFishAgainstBaseline()
    {
        var step = new PlanStep { Type = StepType.Fisher, ItemId = 10, Quantity = 20 };
        var active = new ActiveStepInfo(step, 1, 4, BaselineCount: 5, DateTimeOffset.UtcNow);

        var model = TaskOverlayPolicy.Build(
            Status(phase: "订单步骤 2/4：钓鱼 物品 10 ×20"),
            active,
            Counts(new() { [10] = (12, 0) }),
            Name,
            _ => null);

        Assert.True(model.HasItemProgress);
        Assert.Equal(7, model.Obtained);
        Assert.Equal(20, model.Target);
        Assert.Equal(13, model.Remaining);
        Assert.Equal("还差 13 条", model.RemainingText);
        Assert.Equal("钓鱼 · 第 2/4 步", model.StepLabel);
        Assert.Null(model.Activity); // the generic orchestrator phase is folded into the step line
        Assert.Empty(model.Materials);
    }

    [Fact]
    public void HqStep_CountsOnlyHq()
    {
        var step = new PlanStep { Type = StepType.Gather, ItemId = 3, Quantity = 10, RequireHq = true };
        var active = new ActiveStepInfo(step, 0, 1, BaselineCount: 2, DateTimeOffset.UtcNow);

        var model = TaskOverlayPolicy.Build(Status(), active, Counts(new() { [3] = (30, 6) }), Name, _ => null);

        Assert.Equal(4, model.Obtained);
        Assert.Equal(6, model.Remaining);
    }

    [Fact]
    public void Craft_ListsMaterialsForRemainingCrafts()
    {
        var recipe = new CraftRecipe
        {
            RecipeId = 77,
            ItemResultId = 100,
            AmountResult = 3,
            Ingredients = [(201, 2), (202, 1), (0, 0)],
        };
        var step = new PlanStep { Type = StepType.Craft, ItemId = 100, RecipeId = 77, Quantity = 4, OutputQuantity = 12 };
        var active = new ActiveStepInfo(step, 0, 2, BaselineCount: 0, DateTimeOffset.UtcNow);

        var model = TaskOverlayPolicy.Build(
            Status(phase: "制作：等待配方窗口"),
            active,
            Counts(new() { [100] = (5, 0), [201] = (4, 0), [202] = (10, 0) }),
            Name,
            id => id == 77 ? recipe : null);

        Assert.Equal(7, model.Remaining);
        Assert.Equal(3, model.CraftsRemaining); // ceil(7 / 3)
        Assert.Equal("制作：等待配方窗口", model.Activity);
        Assert.Collection(
            model.Materials,
            m =>
            {
                Assert.Equal(201u, m.ItemId);
                Assert.Equal(6, m.Needed);
                Assert.Equal(4, m.Have);
                Assert.True(m.IsShort);
            },
            m =>
            {
                Assert.Equal(202u, m.ItemId);
                Assert.Equal(3, m.Needed);
                Assert.False(m.IsShort);
            });
    }

    [Fact]
    public void CompletedTarget_ClampsAndSaysDone()
    {
        var step = new PlanStep { Type = StepType.Gather, ItemId = 3, Quantity = 5 };
        var active = new ActiveStepInfo(step, 0, 1, BaselineCount: 0, DateTimeOffset.UtcNow);

        var model = TaskOverlayPolicy.Build(Status(), active, Counts(new() { [3] = (9, 0) }), Name, _ => null);

        Assert.Equal(5, model.Obtained);
        Assert.Equal(0, model.Remaining);
        Assert.Equal("已达到目标数量", model.RemainingText);
    }

    [Fact]
    public void NonItemStep_AndNoStep_ShowActivityOnly()
    {
        var noStep = TaskOverlayPolicy.Build(Status("Questionable quest", phase: "任务 1234"), null, Counts(new()), Name, _ => null);
        Assert.Equal("Questionable 任务", noStep.Title);
        Assert.Equal("任务 1234", noStep.Activity);
        Assert.Null(noStep.StepLabel);

        var travel = new ActiveStepInfo(new PlanStep { Type = StepType.TravelToCraftArea }, 0, 3, 0, DateTimeOffset.UtcNow);
        var model = TaskOverlayPolicy.Build(Status(), travel, Counts(new()), Name, _ => null);
        Assert.False(model.HasItemProgress);
        Assert.NotNull(model.StepLabel);
    }

    [Fact]
    public void Stopping_OverridesActivity()
    {
        var model = TaskOverlayPolicy.Build(Status(phase: "钓鱼中", stopping: true), null, Counts(new()), Name, _ => null);
        Assert.Equal("正在停止…", model.Activity);
    }

    [Fact]
    public void Tracker_EndOnlyClearsMatchingStep()
    {
        var tracker = new ActiveStepTracker();
        var first = new PlanStep { Type = StepType.Gather };
        var second = new PlanStep { Type = StepType.Fisher };
        tracker.Begin(new ActiveStepInfo(first, 0, 2, 0, DateTimeOffset.UtcNow));
        tracker.Begin(new ActiveStepInfo(second, 1, 2, 0, DateTimeOffset.UtcNow));

        tracker.End(first);
        Assert.Same(second, tracker.Current?.Step);

        tracker.End(second);
        Assert.Null(tracker.Current);
    }

    [Fact]
    public void OrderLines_CoverEveryItemStepWithDoneCurrentAndPendingProgress()
    {
        var gathered = new PlanStep { Type = StepType.Gather, ItemId = 1, Quantity = 30, Status = StepStatus.Completed };
        var travel = new PlanStep { Type = StepType.TravelToCraftArea };
        var bought = new PlanStep { Type = StepType.Purchase, ItemId = 2, Quantity = 6, Status = StepStatus.InProgress };
        var crafted = new PlanStep { Type = StepType.Craft, ItemId = 3, Quantity = 2, OutputQuantity = 6, RequireHq = true };
        var failed = new PlanStep { Type = StepType.Gather, ItemId = 4, Quantity = 5, Status = StepStatus.Failed };
        PlanStep[] plan = [gathered, travel, bought, crafted, failed];
        var active = new ActiveStepInfo(bought, 2, plan.Length, BaselineCount: 1, DateTimeOffset.UtcNow, plan);

        var model = TaskOverlayPolicy.Build(Status(), active, Counts(new() { [2] = (4, 0) }), Name, _ => null);

        Assert.Equal(4, model.Lines.Count);
        Assert.Equal(new TaskOverlayOrderLine(1, "item1", StepType.Gather, false, 30, 30, TaskOverlayLineState.Done), model.Lines[0]);
        Assert.Equal(TaskOverlayLineState.Current, model.Lines[1].State);
        Assert.Equal(3, model.Lines[1].Have);
        Assert.Equal(3, model.Lines[1].Missing);
        Assert.Equal((TaskOverlayLineState.Pending, 0, 6, true), (model.Lines[2].State, model.Lines[2].Have, model.Lines[2].Needed, model.Lines[2].Hq));
        Assert.Equal(TaskOverlayLineState.Failed, model.Lines[3].State);
    }

    [Fact]
    public void OrderLines_AreEmptyWithoutThePlan()
    {
        var step = new PlanStep { Type = StepType.Gather, ItemId = 1, Quantity = 3 };
        var model = TaskOverlayPolicy.Build(Status(), new ActiveStepInfo(step, 0, 1, 0, DateTimeOffset.UtcNow), Counts(new()), Name, _ => null);
        Assert.Empty(model.Lines);
    }

    [Fact]
    public void OrderLine_ShowsMinutesUntilATimedNodeIsUp()
    {
        var now = new DateTimeOffset(2026, 10, 22, 0, 0, 0, TimeSpan.Zero);
        var line = new TaskOverlayOrderLine(1, "玫瑰石榴石原石", StepType.Gather, false, 0, 4, TaskOverlayLineState.Current, now.AddMinutes(12.2));

        Assert.Equal("13 分钟后可采", line.WaitLabel(now));
        Assert.Equal("30 秒后可采", line.WaitLabel(now.AddMinutes(11.7)));
        Assert.Null(line.WaitLabel(now.AddMinutes(13)));
        Assert.Null((line with { State = TaskOverlayLineState.Done }).WaitLabel(now));
    }
}

