using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Automation;
using Ruri.Core.Interfaces;
using Ruri.Core.Models;
using Ruri.Modes;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Xunit;

namespace Ruri.Tests;

public sealed class EngineFirstQuestServiceTests
{
    [Fact]
    public async Task AChainIsRunByTheEngineToItsEnd()
    {
        var world = new World { Results = { ["1000"] = Done(1000, 1001), ["1001"] = Done(1001) } };
        Assert.Equal(AutomationDisposition.Completed, (await world.Service.BeginQuestAsync(" 1000 ")).Disposition);
        await world.UntilStopped();
        Assert.Equal(["1000", "1001"], world.Runs);
        Assert.Empty(world.Questionable.Begins);
        Assert.Equal("1001", world.Service.GetStatus().CurrentQuestId);
    }

    [Fact]
    public async Task StatusNamesTheQuestWhileItRuns()
    {
        var gate = new TaskCompletionSource();
        var world = new World { Results = { ["1000"] = Done(1000) }, Gate = gate.Task };
        await world.Service.BeginQuestAsync("1000");
        var status = world.Service.GetStatus();
        Assert.True(status is { Available: true, IsRunning: true, CurrentQuestId: "1000" });
        gate.SetResult();
        await world.UntilStopped();
    }

    [Theory]
    [InlineData("1000")]
    [InlineData("A5")]
    public async Task QuestsWithoutAPathGoToQuestionable(string quest)
    {
        var world = new World();
        Assert.Equal(AutomationDisposition.Completed, (await world.Service.BeginQuestAsync(quest)).Disposition);
        Assert.Equal([quest], world.Questionable.Begins);
        Assert.Empty(world.Runs);
        Assert.True(world.Service.GetStatus().IsRunning);
        await world.Service.StopAsync();
        Assert.Equal(1, world.Questionable.Stops);
    }

    [Fact]
    public async Task WithoutQuestionableTheReasonIsSaid()
    {
        var world = new World { Questionable = { Available = false } };
        var result = await world.Service.BeginQuestAsync("1000");
        Assert.Equal(AutomationDisposition.Rejected, result.Disposition);
        Assert.Contains("没有任务 1000 的路径", result.Detail);
        Assert.True(world.Service.GetStatus().Available);
    }

    [Fact]
    public async Task TheChainIsHandedOverWhereTheEngineEnds()
    {
        var world = new World { Results = { ["1000"] = Done(1000, 1001) } };
        await world.Service.BeginQuestAsync("1000");
        await Until(() => world.Questionable.Begins.Count == 1);
        Assert.Equal(["1001"], world.Questionable.Begins);
        Assert.True(world.Service.GetStatus() is { IsRunning: true, CurrentQuestId: "1001" });
    }

    [Fact]
    public async Task AFailedQuestIsHandedOver()
    {
        var world = new World { Results = { ["1000"] = Ended(1000, QuestRunOutcome.Failed, "走不到") } };
        await world.Service.BeginQuestAsync("1000");
        await Until(() => world.Questionable.Begins.Count == 1);
        Assert.Equal(["1000"], world.Questionable.Begins);
    }

    [Theory]
    [InlineData(QuestRunOutcome.NeedsPlayer)]
    [InlineData(QuestRunOutcome.Blocked)]
    public async Task WhatThePlayerHasToSolveEndsTheChain(QuestRunOutcome outcome)
    {
        var world = new World { Results = { ["1000"] = Ended(1000, outcome, "请自己来") } };
        await world.Service.BeginQuestAsync("1000");
        await world.UntilStopped();
        Assert.Empty(world.Questionable.Begins);
        Assert.Equal("请自己来", world.Service.GetStatus().Detail);
    }

    [Fact]
    public async Task AFailureWithoutQuestionableKeepsItsReason()
    {
        var world = new World { Results = { ["1000"] = Ended(1000, QuestRunOutcome.Failed, "走不到") }, Questionable = { Available = false } };
        await world.Service.BeginQuestAsync("1000");
        await world.UntilStopped();
        var status = world.Service.GetStatus();
        Assert.True(status.Available);
        Assert.Equal("走不到", status.Detail);
    }

    [Fact]
    public async Task StopEndsTheEngineAndLeavesTheirOwnQuestionableAlone()
    {
        var world = new World { Results = { ["1000"] = Done(1000) }, Gate = new TaskCompletionSource().Task };
        await world.Service.BeginQuestAsync("1000");
        await world.Service.StopAsync();
        Assert.False(world.Service.GetStatus().IsRunning);
        Assert.Equal(0, world.Questionable.Stops);
    }

    [Fact]
    public async Task AQuestNamedAgainEndsTheChain()
    {
        var world = new World { Results = { ["1000"] = Done(1000, 1000) } };
        await world.Service.BeginQuestAsync("1000");
        await world.UntilStopped();
        Assert.Equal(["1000"], world.Runs);
    }

    [Fact]
    public async Task AListIsDoneInOrderAndBlockedQuestsAreTriedAgain()
    {
        var world = new World
        {
            Results = { ["2"] = Ended(2, QuestRunOutcome.Blocked, "等级不够"), ["3"] = Ended(3, QuestRunOutcome.AlreadyDone, "做过了"), ["4"] = Done(4) },
        };
        world.OnRun = quest =>
        {
            if (quest == "4")
                world.Results["2"] = Done(2);
        };
        await world.Service.BeginPriorityAsync(Encoded("2", "3", "4"));
        await world.UntilStopped();
        Assert.Equal(["2", "3", "4", "2"], world.Runs);
        Assert.Empty(world.Questionable.Begins);
    }

    [Fact]
    public async Task WhatAListHasLeftWithoutAPathGoesToQuestionable()
    {
        var world = new World { Results = { ["2"] = Done(2) } };
        var list = Encoded("2", "99");
        await world.Service.BeginPriorityAsync(list);
        await Until(() => world.Questionable.Begins.Count == 1);
        Assert.Equal([$"list:{list}"], world.Questionable.Begins);
    }

    [Fact]
    public async Task AListRuriCannotReadGoesToQuestionable()
    {
        var world = new World();
        await world.Service.BeginPriorityAsync("encoded");
        Assert.Equal(["list:encoded"], world.Questionable.Begins);
    }

    [Theory]
    [InlineData("qst:priority:", "1000;A5; 7 ", new[] { "1000", "A5", "7" })]
    [InlineData("qst:v1:", "1000", new[] { "1000" })]
    [InlineData("", "1000", new string[0])]
    public void PriorityData(string prefix, string ids, string[] expected)
        => Assert.Equal(expected, EngineFirstQuestService.DecodePriority(prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(ids))));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("qst:priority:")]
    [InlineData("qst:priority:???")]
    public void BrokenPriorityDataIsEmpty(string? text) => Assert.Empty(EngineFirstQuestService.DecodePriority(text));

    private static string Encoded(params string[] ids) => "qst:priority:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join(';', ids)));

    private static QuestRunResult Done(ushort quest, ushort next = 0)
        => Ended(quest, QuestRunOutcome.Completed, "完成") with { Next = next == 0 ? null : QuestElementId.Quest(next) };

    private static QuestRunResult Ended(ushort quest, QuestRunOutcome outcome, string detail) => new(QuestElementId.Quest(quest), outcome, detail);

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class World
    {
        public World() => Service = new EngineFirstQuestService(
            Questionable,
            row => Task.FromResult(Results.ContainsKey(Id(row))),
            async (row, _, ct) =>
            {
                if (!Results.TryGetValue(Id(row), out var result))
                    return null;
                await Gate.WaitAsync(ct);
                lock (Runs)
                    Runs.Add(Id(row));
                OnRun?.Invoke(Id(row));
                return result;
            });

        public EngineFirstQuestService Service { get; }

        public Other Questionable { get; } = new();

        public Dictionary<string, QuestRunResult> Results { get; } = [];

        public List<string> Runs { get; } = [];

        public Action<string>? OnRun { get; set; }

        public Task Gate { get; init; } = Task.CompletedTask;

        public Task UntilStopped() => Until(() => !Service.GetStatus().IsRunning);

        private static string Id(uint row) => (row - QuestElementId.QuestRowOffset).ToString();
    }

    private sealed class Other : IQuestAutomationService
    {
        public bool Available { get; set; } = true;

        public List<string> Begins { get; } = [];

        public int Stops { get; private set; }

        public QuestAutomationStatus GetStatus() => Available
            ? new QuestAutomationStatus(true, Begins.Count > 0 && Stops == 0, Begins.LastOrDefault())
            : QuestAutomationStatus.Unavailable("没装");

        public Task<AutomationResult> StartQuestAsync(string questId, bool single = false, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<AutomationResult> ImportPriorityAsync(string encodedPriority, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<AutomationResult> BeginQuestAsync(string questId, CancellationToken cancellationToken = default) => Begin(questId);

        public Task<AutomationResult> BeginPriorityAsync(string encodedPriority, CancellationToken cancellationToken = default) => Begin($"list:{encodedPriority}");

        public Task<AutomationResult> StopAsync(CancellationToken cancellationToken = default)
        {
            Stops++;
            return Task.FromResult(AutomationResult.Completed());
        }

        private Task<AutomationResult> Begin(string what)
        {
            Begins.Add(what);
            return Task.FromResult(AutomationResult.Completed());
        }
    }
}
