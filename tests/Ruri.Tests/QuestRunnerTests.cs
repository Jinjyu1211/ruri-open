using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests;
using Ruri.Quests.Engine;
using Ruri.Quests.Model;
using Xunit;

namespace Ruri.Tests;

public sealed class QuestRunnerTests
{
    private static readonly QuestElementId Quest = QuestElementId.Quest(100);

    private const string Json = """
        {"quests":{"100":{"nameEn":"Test","group":"g","questSequence":[
          {"sequence":0,"steps":[{"type":"AcceptQuest","territory":1,"target":5}]},
          {"sequence":1,"steps":[{"type":"Interact","territory":1,"target":6},{"type":"Interact","territory":1,"target":7}]},
          {"sequence":255,"steps":[{"type":"CompleteQuest","territory":1,"target":5}]}]}}}
        """;

    private static QuestPathLibrary Library(string json = Json)
        => QuestPathLibrary.Load(new MemoryStream(Encoding.UTF8.GetBytes(json)), new MemoryStream(Encoding.UTF8.GetBytes("""{"gatheringPoints":{}}""")));

    private static QuestRunner Runner(
        QuestFakes game, Func<QuestStepContext, QuestStepResult>? step, QuestNextSuggestions? suggestions = null,
        string json = Json, QuestRunLimits? limits = null, IReadOnlyList<IQuestStepHandler>? handlers = null)
        => new(Library(json), game.Game, game.Travel, game.Windows, game.Work, game.Names, handlers ?? [new Handler(step!)],
            limits ?? new QuestRunLimits { SequenceWait = TimeSpan.FromSeconds(5) },
            delay: (span, _) =>
            {
                game.Clock += span;
                game.OnDelay?.Invoke();
                return Task.CompletedTask;
            },
            now: () => game.Clock, suggestions: suggestions);

    private static Task<QuestRunResult> RunAsync(QuestRunner runner, bool acceptOnly = false)
        => runner.RunAsync(Quest, new QuestEngineOptions(), static _ => { }, CancellationToken.None, acceptOnly);

    [Fact]
    public async Task RunsFromAcceptToHandIn()
    {
        var game = new QuestFakes();
        var seen = new List<string>();
        var result = await RunAsync(Runner(game, context =>
        {
            seen.Add($"{context.Sequence}.{context.StepIndex}");
            if (context.Sequence == 0)
                game.Accept();
            else if (context.Sequence == 1 && context.StepIndex == 1)
                game.Sequence = 255;
            else if (context.Sequence == 255)
                game.Complete();
            return QuestStepResult.Done;
        }));

        Assert.Equal(QuestRunOutcome.Completed, result.Outcome);
        Assert.Equal(["0.0", "1.0", "1.1", "255.0"], seen);
        Assert.Null(game.StepSet);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(null, 4)]
    public async Task StepsCanAskForFewerRetries(int? most, int expected)
    {
        var tries = 0;
        var result = await RunAsync(Runner(new QuestFakes(), _ =>
        {
            tries++;
            return QuestStepResult.Retry("没有任务标记") with { MaxRetries = most };
        }));

        Assert.Equal(QuestRunOutcome.Failed, result.Outcome);
        Assert.Equal(expected, tries);
    }

    [Fact]
    public async Task StartsInTheMiddle_AndTheGameSequenceDecides()
    {
        var game = new QuestFakes();
        game.Accept();
        game.Sequence = 255;
        var result = await RunAsync(Runner(game, context =>
        {
            Assert.Equal(255, context.Sequence);
            game.Complete();
            return QuestStepResult.Done;
        }));
        Assert.Equal(QuestRunOutcome.Completed, result.Outcome);
    }

    [Fact]
    public async Task AStepThatMovesTheQuestOnEndsTheSequenceEarly()
    {
        var game = new QuestFakes();
        game.Accept();
        var seen = new List<string>();
        await RunAsync(Runner(game, context =>
        {
            seen.Add($"{context.Sequence}.{context.StepIndex}");
            if (context.Sequence == 1)
                game.Sequence = 255;
            else
                game.Complete();
            return QuestStepResult.Done;
        }));
        Assert.Equal(["1.0", "255.0"], seen);
    }

    [Fact]
    public async Task AQuestThatNeverMovesOnEndsWithAReason()
    {
        var game = new QuestFakes();
        game.Accept();
        var result = await RunAsync(Runner(game, static _ => QuestStepResult.Done));
        Assert.Equal(QuestRunOutcome.Failed, result.Outcome);
        Assert.Contains("没有推进", result.Detail);
    }

    [Fact]
    public async Task RetriesEnd_ExceptionsFailOnce()
    {
        var game = new QuestFakes();
        game.Accept();
        var calls = 0;
        var retry = await RunAsync(Runner(game, _ =>
        {
            calls++;
            return QuestStepResult.Retry("被打断");
        }));
        Assert.Equal(QuestRunOutcome.Failed, retry.Outcome);
        // The same reason at the same place: no use in going on.
        Assert.Equal(4, calls);

        calls = 0;
        game.Position = Vector3.Zero;
        retry = await RunAsync(Runner(game, _ =>
        {
            calls++;
            game.Position += new Vector3(10, 0, 0);
            return QuestStepResult.Retry("被打断");
        }));
        Assert.Equal(QuestRunOutcome.Failed, retry.Outcome);
        Assert.Equal(6, calls);

        calls = 0;
        var thrown = await RunAsync(Runner(game, _ =>
        {
            calls++;
            throw new ArgumentOutOfRangeException("index");
        }));
        Assert.Equal(QuestRunOutcome.Failed, thrown.Outcome);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AcceptOnlyStopsAtTheAccept_AndBlockedAndDoneAreTold()
    {
        var game = new QuestFakes();
        var runner = Runner(game, _ =>
        {
            game.Accept();
            return QuestStepResult.Done;
        });
        Assert.Equal(QuestRunOutcome.Accepted, (await RunAsync(runner, acceptOnly: true)).Outcome);
        game.Complete();
        game.Why = "已经完成";
        Assert.Equal(QuestRunOutcome.AlreadyDone, (await RunAsync(runner)).Outcome);
        game.Completed = false;
        game.Why = "等级不够";
        var blocked = await RunAsync(runner);
        Assert.Equal(QuestRunOutcome.Blocked, blocked.Outcome);
        Assert.Contains("等级不够", blocked.Detail);
    }

    [Fact]
    public async Task ASkippedPartEndsTheStepOnly()
    {
        var game = new QuestFakes();
        game.Accept();
        var after = new List<int>();
        var runner = new QuestRunner(Library(), game.Game, game.Travel, game.Windows, game.Work, game.Names,
            [
                new Handler(c => c.StepIndex == 0 && c.Sequence == 1 ? QuestStepResult.Skipped("有了") : QuestStepResult.Done, 10),
                new Handler(c =>
                {
                    after.Add(c.StepIndex);
                    if (c.Sequence == 1)
                        game.Sequence = 255;
                    else
                        game.Complete();
                    return QuestStepResult.Done;
                }, 20),
            ],
            delay: static (_, _) => Task.CompletedTask, now: () => game.Clock);
        Assert.Equal(QuestRunOutcome.Completed, (await RunAsync(runner)).Outcome);
        Assert.Equal([1, 0], after);
    }

    [Fact]
    public async Task DeathRedoesTheStep_UpToALimit()
    {
        var game = new QuestFakes();
        game.Accept();
        var calls = 0;
        var result = await RunAsync(Runner(game, _ =>
        {
            calls++;
            game.Dead = true;
            return QuestStepResult.Done;
        }));
        Assert.Equal(QuestRunOutcome.NeedsPlayer, result.Outcome);
        Assert.Equal(6, calls);
    }

    [Theory]
    [InlineData("Interact", 30, 50)]
    [InlineData("WalkTo", 60, 90)]
    public async Task WaitsForTheQuestToMoveOn_AreShortWhenNothingGoesOn(string last, int from, int to)
    {
        var game = new QuestFakes();
        game.Accept();
        var started = game.Clock;
        var result = await RunAsync(Runner(
            game, static _ => QuestStepResult.Done, json: Json.Replace("""{"type":"Interact","territory":1,"target":7}""", $$"""{"type":"{{last}}","territory":1}""", StringComparison.Ordinal),
            limits: new QuestRunLimits()));
        Assert.Equal(QuestRunOutcome.Failed, result.Outcome);
        Assert.InRange((game.Clock - started).TotalSeconds, from, to);
    }

    [Fact]
    public async Task WaitsForTheQuestToMoveOn_LastAsLongAsSomethingGoesOn()
    {
        var game = new QuestFakes();
        game.Accept();
        var passes = 0;
        game.OnDelay = () =>
        {
            game.Occupied = game.Elapsed < TimeSpan.FromMinutes(3);
            if (game.Elapsed > TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(8))
                game.Sequence = 255;
        };
        var result = await RunAsync(Runner(game, context =>
        {
            if (context.Sequence == 255)
                game.Complete();
            else if (context.StepIndex == 0)
                passes++;
            return QuestStepResult.Done;
        }, limits: new QuestRunLimits()));
        Assert.Equal(QuestRunOutcome.Completed, result.Outcome);
        Assert.Equal(1, passes);
    }

    [Fact]
    public async Task WaitsForTheQuestToMoveOn_EndWithAnUnansweredWindow()
    {
        var game = new QuestFakes { Occupied = true, Refusal = "没有对应的选项" };
        game.Accept();
        var started = game.Clock;
        var result = await RunAsync(Runner(game, static _ => QuestStepResult.Done, limits: new QuestRunLimits()));
        Assert.Equal(QuestRunOutcome.Failed, result.Outcome);
        Assert.Contains("没有对应的选项", result.Detail);
        Assert.True(game.Clock - started < TimeSpan.FromSeconds(100));
    }

    [Fact]
    public async Task AHandInIsFollowedByItsOwnEnd()
    {
        var game = new QuestFakes();
        var after = new List<int>();
        var runner = Runner(game, null, handlers:
        [
            new Handler(context => Play(game, context)),
            new Handler(context =>
            {
                after.Add(context.Sequence + 1000);
                return QuestStepResult.Done;
            }, 300),
            new Handler(context =>
            {
                after.Add(context.Sequence);
                return QuestStepResult.Done;
            }, 390),
        ]);
        Assert.Equal(QuestRunOutcome.Completed, (await RunAsync(runner)).Outcome);
        // The first step of the sequence, and the hand-in with its rewards; steps that moved the quest on end at once.
        Assert.Equal([1001, 1, 255], after);
    }

    [Fact]
    public async Task AQuestThatCannotBeReadForAMomentGoesOn_AndEndsWithAReasonWhenItStaysSo()
    {
        var game = new QuestFakes { Unreadable = 3 };
        Assert.Equal(QuestRunOutcome.Completed, (await RunAsync(Runner(game, context => Play(game, context)))).Outcome);

        game = new QuestFakes { Unreadable = int.MaxValue };
        var result = await RunAsync(Runner(game, context => Play(game, context)));
        Assert.Equal(QuestRunOutcome.Failed, result.Outcome);
        Assert.Contains("读不到", result.Detail);
        Assert.Null(game.StepSet);

        game = new QuestFakes();
        result = await RunAsync(Runner(game, context =>
        {
            game.Unreadable = int.MaxValue;
            return Play(game, context);
        }));
        Assert.Contains("读不到", result.Detail);
    }

    [Fact]
    public async Task AQuestThatIsGivenUpIsNotDone()
    {
        var game = new QuestFakes();
        game.Accept();
        var result = await RunAsync(Runner(game, _ =>
        {
            game.GiveUp();
            return QuestStepResult.Done;
        }));
        Assert.Equal(QuestRunOutcome.Failed, result.Outcome);
        Assert.Contains("放弃", result.Detail);

        // Handed in from an earlier sequence than the last of the path.
        game = new QuestFakes();
        game.Accept();
        result = await RunAsync(Runner(game, _ =>
        {
            game.Complete();
            return QuestStepResult.Done;
        }));
        Assert.Equal(QuestRunOutcome.Completed, result.Outcome);
    }

    [Fact]
    public async Task AQuestThatIsDoneWhenAcceptedIsCompleted()
    {
        var game = new QuestFakes();
        var calls = 0;
        var result = await RunAsync(Runner(game, _ =>
        {
            calls++;
            game.Complete();
            return QuestStepResult.Done;
        }));
        Assert.Equal(QuestRunOutcome.Completed, result.Outcome);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task StepsWaitForLoadingScreens_AndReadsThatFailInOneAreDoneAgain()
    {
        var game = new QuestFakes { Loading = true };
        game.Accept();
        game.OnDelay = () => game.Loading &= game.Elapsed < TimeSpan.FromSeconds(20);
        var calls = 0;
        var result = await RunAsync(Runner(game, context =>
        {
            Assert.False(game.Loading);
            if (++calls == 1)
            {
                game.Loading = true;
                throw new InvalidOperationException("角色数据还没读到");
            }

            return Play(game, context);
        }));
        Assert.Equal(QuestRunOutcome.Completed, result.Outcome);
        Assert.True(game.Elapsed >= TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task AFailureIsMadeUpForByTheTalkBefore_UnlessThatIsNoUse()
    {
        foreach (var (failure, refusal, talks) in new (QuestStepResult, string?, int)[]
                 {
                     (QuestStepResult.Failed("丢了"), null, 1),
                     (QuestStepResult.Failed("走不到") with { Final = true }, null, 0),
                     (QuestStepResult.Failed("有窗口"), "没有对应的选项", 0),
                 })
        {
            var game = new QuestFakes { Refusal = refusal };
            game.Accept();
            game.Sequence = 255;
            var seen = 0;
            await RunAsync(Runner(game, context =>
            {
                if (context.Step.Type is not QuestStepType.Interact)
                    return failure;
                seen++;
                return QuestStepResult.Done;
            }));
            Assert.Equal(talks, seen);
        }
    }

    private static QuestStepResult Play(QuestFakes game, QuestStepContext context, List<string>? seen = null)
    {
        seen?.Add($"{context.Sequence}.{context.StepIndex}");
        if (context.Sequence == 0)
            game.Accept();
        else if (context.Sequence == 1 && context.StepIndex == 1)
            game.Sequence = 255;
        else if (context.Sequence == 255)
            game.Complete();
        return QuestStepResult.Done;
    }

    private static Task<QuestRunResult> RunAsync(QuestRunner runner, QuestRunGoal goal)
        => runner.RunAsync(Quest, goal, new QuestEngineOptions(), static _ => { }, CancellationToken.None);

    [Fact]
    public async Task StopsBeforeTheHandIn()
    {
        var game = new QuestFakes();
        var seen = new List<string>();
        var runner = Runner(game, context => Play(game, context, seen));
        var ready = await RunAsync(runner, QuestRunGoal.ReadyToHandIn);
        Assert.Equal(QuestRunOutcome.ReadyToHandIn, ready.Outcome);
        Assert.True(ready.Success);
        Assert.Equal(["0.0", "1.0", "1.1"], seen);
        // Nothing is left to do for that goal.
        Assert.Equal(QuestRunOutcome.ReadyToHandIn, (await RunAsync(runner, QuestRunGoal.ReadyToHandIn)).Outcome);
        Assert.Equal(3, seen.Count);
        Assert.Equal(QuestRunOutcome.Completed, (await RunAsync(runner, QuestRunGoal.Complete)).Outcome);
        Assert.Equal("255.0", seen[^1]);
    }

    [Fact]
    public async Task PreparesTheHandInWithoutGoingThere()
    {
        QuestStep[] steps =
        [
            new() { Type = QuestStepType.WalkTo, Territory = 1 }, new() { Type = QuestStepType.Gather, Territory = 1 },
            new() { Type = QuestStepType.Interact, Territory = 1 }, new() { Type = QuestStepType.CompleteQuest, Territory = 1 },
        ];
        Assert.Equal(2, QuestRunner.WorkBeforeHandIn(steps));
        Assert.Equal(0, QuestRunner.WorkBeforeHandIn(steps[2..]));

        // Up to the hand-in it is like any other run; without work there is nothing to do in the last sequence.
        var game = new QuestFakes();
        var seen = new List<string>();
        var runner = Runner(game, context => Play(game, context, seen));
        Assert.Equal(QuestRunOutcome.ReadyToHandIn, (await RunAsync(runner, QuestRunGoal.PrepareHandIn)).Outcome);
        Assert.Equal(["0.0", "1.0", "1.1"], seen);
        Assert.Equal(QuestRunOutcome.ReadyToHandIn, (await RunAsync(runner, QuestRunGoal.PrepareHandIn)).Outcome);
        Assert.Equal(3, seen.Count);
    }

    [Fact]
    public async Task LeavesOneSequence()
    {
        var game = new QuestFakes();
        game.Accept();
        var seen = new List<string>();
        Assert.Equal(QuestRunOutcome.Advanced, (await RunAsync(Runner(game, context => Play(game, context, seen)), QuestRunGoal.LeaveSequence)).Outcome);
        Assert.Equal(["1.0", "1.1"], seen);
    }

    [Fact]
    public async Task NextQuestIsOnlyASuggestion()
    {
        var game = new QuestFakes();
        var suggestions = new QuestNextSuggestions();
        var next = QuestElementId.Quest(101);
        // Left by an earlier run that did not finish.
        suggestions.SetNext(Quest, QuestElementId.Quest(99));
        var runner = Runner(game, context =>
        {
            if (context.Sequence == 255)
                suggestions.SetNext(Quest, next);
            return Play(game, context);
        }, suggestions);
        var result = await RunAsync(runner);
        Assert.Equal(QuestRunOutcome.Completed, result.Outcome);
        Assert.Equal(next, result.Next);
        Assert.Null(suggestions.Take(Quest));
    }

    [Fact]
    public async Task FailedQuestNamesNoNextOne()
    {
        var game = new QuestFakes();
        var suggestions = new QuestNextSuggestions();
        var runner = Runner(game, _ =>
        {
            suggestions.SetNext(Quest, QuestElementId.Quest(101));
            return QuestStepResult.Failed("x");
        }, suggestions);
        Assert.Null((await RunAsync(runner)).Next);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task ListRunsTheNextQuestOnlyWhenAllowed(bool? allowed, int runs)
    {
        var game = new QuestFakes();
        var suggestions = new QuestNextSuggestions();
        var asked = new List<QuestElementId?>();
        var runner = Runner(game, context =>
        {
            if (context.Sequence == 255)
                suggestions.SetNext(Quest, QuestElementId.Quest(101));
            return Play(game, context);
        }, suggestions);
        Func<QuestRunResult, bool>? allow = allowed is { } answer
            ? result =>
            {
                asked.Add(result.Next);
                return answer;
            }
            : null;
        var results = await runner.RunListAsync([Quest, Quest], new QuestEngineOptions(), static _ => { }, CancellationToken.None, allow);
        Assert.Equal(runs, results.Count);
        Assert.Equal(allowed is null ? 0 : 1, asked.Count);
        // The library of the test has no path for it.
        if (runs == 2)
            Assert.Equal(QuestRunOutcome.Blocked, results[1].Outcome);
    }

    [Fact]
    public void NotifierDoesNotRepeatItself()
    {
        var now = new DateTimeOffset(2026, 11, 24, 0, 0, 0, TimeSpan.Zero);
        var reports = new List<string>();
        var alerts = new List<string>();
        var notifier = new QuestNotifier(reports.Add, alerts.Add, () => now);
        notifier.NeedsPlayer("a");
        notifier.NeedsPlayer("a");
        notifier.NeedsPlayer("b");
        notifier.NeedsPlayer(" ");
        now += QuestNotifier.Repeat;
        notifier.NeedsPlayer("b");
        Assert.Equal(["a", "a", "b", "b"], reports);
        Assert.Equal(["a", "b", "b"], alerts);
        new QuestNotifier(reports.Add, null).NeedsPlayer("c");
        Assert.Equal("c", reports[^1]);
    }

    /// <summary>The runner only needs a few members; everything else answers with a default.</summary>
    private sealed class QuestFakes
    {
        private bool _accepted;

        public QuestFakes()
        {
            Game = DefaultProxy<IQuestGame>.Create((method, _) => method switch
            {
                nameof(IQuestGame.ProgressAsync) => Unreadable-- > 0
                    ? Task.FromException<QuestProgress>(new InvalidOperationException("任务数据还没读到"))
                    : Task.FromResult(new QuestProgress(_accepted, Completed, _accepted ? Sequence : (byte)0, new byte[6], 0)),
                nameof(IQuestGame.PositionAsync) => Task.FromResult<Vector3?>(Position),
                nameof(IQuestGame.QuestNameAsync) => Task.FromResult("测试"),
                nameof(IQuestGame.WhyNotAcceptableAsync) => Task.FromResult(Why),
                nameof(IQuestGame.StateAsync) => Task.FromResult(
                    (Dead ? QuestPlayerState.Dead : QuestPlayerState.None)
                    | (Loading ? QuestPlayerState.Loading : QuestPlayerState.None)
                    | (Occupied ? QuestPlayerState.Occupied : QuestPlayerState.None)),
                nameof(IQuestGame.AcceptReviveAsync) => Revive(),
                _ => null,
            });
            Windows = DefaultProxy<IQuestWindows>.Create((method, args) =>
            {
                if (method == nameof(IQuestWindows.SetStep))
                    StepSet = (QuestStepContext?)args[0];
                return method == $"get_{nameof(IQuestWindows.LastRefusal)}" ? Refusal : null;
            });
        }

        public IQuestGame Game { get; }

        public IQuestWindows Windows { get; }

        public IQuestTravel Travel { get; } = DefaultProxy<IQuestTravel>.Create(static (_, _) => null);

        public IQuestWork Work { get; } = DefaultProxy<IQuestWork>.Create(static (_, _) => null);

        public IQuestNameResolver Names { get; } = DefaultProxy<IQuestNameResolver>.Create(static (_, _) => null);

        public DateTimeOffset Clock { get; set; } = new(2026, 11, 23, 0, 0, 0, TimeSpan.Zero);

        public TimeSpan Elapsed => Clock - new DateTimeOffset(2026, 11, 23, 0, 0, 0, TimeSpan.Zero);

        public Action? OnDelay { get; set; }

        public Vector3 Position { get; set; }

        /// <summary>Reads of the quest that fail from now on.</summary>
        public int Unreadable { get; set; }

        public bool Loading { get; set; }

        public bool Occupied { get; set; }

        public string? Refusal { get; set; }

        public QuestStepContext? StepSet { get; private set; }

        public byte Sequence { get; set; } = 1;

        public bool Completed { get; set; }

        public bool Dead { get; set; }

        public string? Why { get; set; }

        public void Accept()
        {
            _accepted = true;
            Sequence = 1;
        }

        public void Complete()
        {
            _accepted = false;
            Completed = true;
        }

        public void GiveUp() => _accepted = false;

        private Task<bool> Revive()
        {
            Dead = false;
            return Task.FromResult(true);
        }
    }

    public class DefaultProxy<T> : DispatchProxy
        where T : class
    {
        private Func<string, object?[], object?> _answer = static (_, _) => null;

        public static T Create(Func<string, object?[], object?> answer)
        {
            var proxy = Create<T, DefaultProxy<T>>();
            ((DefaultProxy<T>)(object)proxy)._answer = answer;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (_answer(targetMethod!.Name, args ?? []) is { } answer)
                return answer;
            var type = targetMethod.ReturnType;
            if (type == typeof(Task))
                return Task.CompletedTask;
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = type.GetGenericArguments()[0];
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner)
                    .Invoke(null, [inner.IsValueType ? Activator.CreateInstance(inner) : null]);
            }

            return type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
        }
    }

    [Fact]
    public async Task WhatAStepLeftRunningIsEndedHoweverItEnded()
    {
        var cleanup = new Cleanup();
        var tries = 0;
        var result = await RunAsync(Runner(new QuestFakes(), null, handlers:
        [
            new Handler(_ => ++tries switch
            {
                1 => QuestStepResult.Retry("a"),
                2 => throw new InvalidOperationException("b"),
                _ => QuestStepResult.NeedsPlayer("c"),
            }),
            cleanup,
        ]));
        Assert.NotEqual(QuestRunOutcome.Completed, result.Outcome);
        Assert.True(tries > 0);
        Assert.Equal((0, tries), (cleanup.Runs, cleanup.Ends));

        cleanup = new Cleanup();
        using var cancel = new CancellationTokenSource();
        var runner = Runner(new QuestFakes(), null, handlers:
        [
            new Handler(_ =>
            {
                cancel.Cancel();
                throw new OperationCanceledException();
            }),
            cleanup,
        ]);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(Quest, new QuestEngineOptions(), static _ => { }, cancel.Token));
        Assert.Equal((0, 1), (cleanup.Runs, cleanup.Ends));
    }

    private sealed class Cleanup : IQuestStepHandler, IQuestStepCleanup
    {
        public int Runs { get; private set; }

        public int Ends { get; private set; }

        public int Order => 20;

        public bool Handles(QuestStepContext context) => true;

        public Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct)
        {
            Runs++;
            return Task.FromResult(QuestStepResult.Done);
        }

        public Task StepEndedAsync()
        {
            Ends++;
            return Task.CompletedTask;
        }
    }

    private sealed class Handler(Func<QuestStepContext, QuestStepResult> run, int order = 10) : IQuestStepHandler
    {
        public int Order => order;

        public bool Handles(QuestStepContext context) => true;

        public Task<QuestStepResult> RunAsync(QuestStepContext context, CancellationToken ct) => Task.FromResult(run(context));
    }
}
