using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Quests.Model;
using Ruri.Quests.Steps.Interactions;
using Ruri.Quests.Steps.Shared;

namespace Ruri.Quests.Engine;

public enum QuestRunOutcome
{
    Completed,

    /// <summary>Accepted as asked; the quest itself is not done.</summary>
    Accepted,

    /// <summary>Done but for the hand-in, as asked.</summary>
    ReadyToHandIn,

    /// <summary>Its sequence was left, as asked; the quest is not done.</summary>
    Advanced,

    /// <summary>Nothing to do: it was already done.</summary>
    AlreadyDone,

    /// <summary>Cannot be accepted now, or ruri has no path for it.</summary>
    Blocked,

    NeedsPlayer,
    Failed,
}

/// <param name="Detail">Plain Chinese reason.</param>
public sealed record QuestRunResult(QuestElementId Quest, QuestRunOutcome Outcome, string Detail)
{
    public bool Success => Outcome is QuestRunOutcome.Completed or QuestRunOutcome.Accepted or QuestRunOutcome.AlreadyDone
        or QuestRunOutcome.ReadyToHandIn or QuestRunOutcome.Advanced;

    /// <summary>Quest the hand-in named as the next one. Only a suggestion: the runner does not run it.</summary>
    public QuestElementId? Next { get; init; }
}

/// <summary>How far a quest is run.</summary>
public enum QuestRunGoal
{
    Complete,

    /// <summary>Until it is accepted (several dailies are accepted first, then done).</summary>
    Accept,

    /// <summary>Until only the hand-in (sequence 255) is left.</summary>
    ReadyToHandIn,

    /// <summary>Until the sequence it is in is left.</summary>
    LeaveSequence,

    /// <summary>Like <see cref="ReadyToHandIn"/>, and what the hand-in takes is gathered and made.</summary>
    PrepareHandIn,
}

/// <summary>Where a run is; for the overlay and for other modules.</summary>
public sealed record QuestRunStatus(QuestElementId Quest, string QuestName, byte Sequence, int StepIndex, int StepCount, QuestStepType? Type);

/// <summary>Limits of a run. Every wait of the runner ends by one of them.</summary>
public sealed record QuestRunLimits
{
    /// <summary>Wait for the game to move the quest on after the last step of a sequence.</summary>
    public TimeSpan SequenceWait { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// The same when nothing goes on any more (no talk, window, fight or change of the quest): the game moves a quest on
    /// within moments. Walks and the like may start something slower and get the full wait once.
    /// </summary>
    public TimeSpan IdleSequenceWait { get; init; } = TimeSpan.FromSeconds(12);

    /// <summary>Times the steps of one sequence are gone through without the quest moving on.</summary>
    public int SequencePasses { get; init; } = 3;

    /// <summary>Times one step is done again after being cut off.</summary>
    public int StepRetries { get; init; } = 5;

    /// <summary>Repeats in a row that ended for the same reason at the same place without the quest changing.</summary>
    public int FutileRetries { get; init; } = 3;

    public int Deaths { get; init; } = 5;

    public TimeSpan Quest { get; init; } = TimeSpan.FromMinutes(45);

    public TimeSpan Poll { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Loading screens and cutscenes before a step.</summary>
    public TimeSpan Ready { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The quest cannot be read (between two zones, reconnecting).</summary>
    public TimeSpan Unreadable { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>A quest that left the journal counts as completed a moment later.</summary>
    public TimeSpan CompletedMark { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Runs quests from their path data: accepts, does every step of the current sequence, hands in. The
/// game's own sequence always decides where the quest is, so a run can start in the middle. Only the
/// quests the caller names are run; nothing else is accepted on its own.
/// </summary>
public sealed class QuestRunner
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReadyPoll = TimeSpan.FromMilliseconds(250);

    private readonly QuestPathLibrary _library;
    private readonly IQuestGame _game;
    private readonly IQuestTravel _travel;
    private readonly IQuestWindows _windows;
    private readonly IQuestWork _work;
    private readonly IQuestNameResolver _names;
    private readonly IReadOnlyList<IQuestStepHandler> _handlers;
    private readonly QuestRunLimits _limits;
    private readonly QuestNextSuggestions? _suggestions;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _now;

    public QuestRunner(
        QuestPathLibrary library, IQuestGame game, IQuestTravel travel, IQuestWindows windows, IQuestWork work, IQuestNameResolver names,
        IEnumerable<IQuestStepHandler> handlers, QuestRunLimits? limits = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTimeOffset>? now = null, QuestNextSuggestions? suggestions = null)
    {
        _library = library;
        _game = game;
        _travel = travel;
        _windows = windows;
        _work = work;
        _names = names;
        // The order is part of the behaviour (a step may talk, emote and use an item).
        _handlers = handlers.OrderBy(static h => h.Order).ToArray();
        _limits = limits ?? new QuestRunLimits();
        _suggestions = suggestions;
        _delay = delay ?? Task.Delay;
        _now = now ?? (static () => DateTimeOffset.UtcNow);
    }

    /// <summary>The step being run, or null.</summary>
    public QuestRunStatus? Status { get; private set; }

    public bool HasPath(QuestElementId quest) => _library.Get(quest) is { Disabled: false };

    /// <summary>Runs the quests in order; stops at the first that does not succeed. No quest is run twice.</summary>
    /// <param name="allowNext">
    /// Asked for each finished quest that names a next one (<see cref="QuestRunResult.Next"/>): true runs that quest
    /// right after it. Without it only <paramref name="quests"/> are run.
    /// </param>
    public async Task<IReadOnlyList<QuestRunResult>> RunListAsync(
        IReadOnlyList<QuestElementId> quests, QuestEngineOptions options, Action<string> report, CancellationToken cancellationToken,
        Func<QuestRunResult, bool>? allowNext = null)
    {
        ArgumentNullException.ThrowIfNull(quests);
        var results = new List<QuestRunResult>();
        var left = new LinkedList<QuestElementId>(quests);
        var seen = new HashSet<QuestElementId>();
        while (left.First is { } first)
        {
            left.RemoveFirst();
            if (!seen.Add(first.Value))
                continue;
            var result = await RunAsync(first.Value, options, report, cancellationToken).ConfigureAwait(false);
            results.Add(result);
            if (!result.Success)
                break;
            if (result.Next is { } next && !seen.Contains(next) && allowNext?.Invoke(result) == true)
                left.AddFirst(next);
        }

        return results;
    }

    /// <param name="acceptOnly">Stop as soon as the quest is accepted (several dailies are accepted first, then done).</param>
    public Task<QuestRunResult> RunAsync(
        QuestElementId quest, QuestEngineOptions options, Action<string> report, CancellationToken cancellationToken, bool acceptOnly = false)
        => RunAsync(quest, acceptOnly ? QuestRunGoal.Accept : QuestRunGoal.Complete, options, report, cancellationToken);

    public async Task<QuestRunResult> RunAsync(
        QuestElementId quest, QuestRunGoal goal, QuestEngineOptions options, Action<string> report, CancellationToken cancellationToken)
    {
        if (_library.Get(quest) is not { } path)
            return new(quest, QuestRunOutcome.Blocked, $"没有任务 {quest} 的路径数据");
        var name = await _game.QuestNameAsync(quest, cancellationToken).ConfigureAwait(false);
        if (path.Disabled)
            return new(quest, QuestRunOutcome.Blocked, $"「{name}」的路径数据标记为停用");
        try
        {
            return await RunAsync(path, name, goal, options, report, cancellationToken).ConfigureAwait(false);
        }
        catch (UnreadableException ex)
        {
            return new(quest, QuestRunOutcome.Failed, $"「{name}」的进度一直读不到：{ex.Message}");
        }
    }

    private async Task<QuestRunResult> RunAsync(
        QuestPath path, string name, QuestRunGoal goal, QuestEngineOptions options, Action<string> report, CancellationToken cancellationToken)
    {
        var quest = path.Id;
        var started = await ReadProgressAsync(quest, cancellationToken).ConfigureAwait(false);
        if (started.Accepted && goal == QuestRunGoal.Accept)
            return new(quest, QuestRunOutcome.AlreadyDone, $"「{name}」已经接了");
        // A repeatable quest counts as completed while it is accepted again.
        if (!started.Accepted)
        {
            if (await _game.WhyNotAcceptableAsync(quest, cancellationToken).ConfigureAwait(false) is { } why)
            {
                return started.Completed
                    ? new(quest, QuestRunOutcome.AlreadyDone, $"「{name}」已经完成")
                    : new(quest, QuestRunOutcome.Blocked, $"「{name}」现在不能接：{why}");
            }
        }

        // A suggestion left by an earlier run that did not finish.
        _suggestions?.Take(quest);
        try
        {
            var result = await RunSequencesAsync(path, name, started, options, report, goal, cancellationToken).ConfigureAwait(false);
            return result.Outcome == QuestRunOutcome.Completed ? result with { Next = _suggestions?.Take(quest) } : result;
        }
        finally
        {
            Status = null;
            _windows.SetStep(null);
            await _travel.StopAsync().ConfigureAwait(false);
        }
    }

    private async Task<QuestRunResult> RunSequencesAsync(
        QuestPath path, string name, QuestProgress started, QuestEngineOptions options, Action<string> report, QuestRunGoal goal, CancellationToken cancellationToken)
    {
        var quest = path.Id;
        var deadline = _now() + _limits.Quest;
        var wasAccepted = started.Accepted;
        var deaths = 0;
        var passes = 0;
        var lastSequence = -1;
        var recovered = -1;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_now() > deadline)
                return new(quest, QuestRunOutcome.Failed, $"「{name}」{_limits.Quest.TotalMinutes:0} 分钟没有做完");
            var progress = await ReadProgressAsync(quest, cancellationToken).ConfigureAwait(false);
            if (wasAccepted && !progress.Accepted)
            {
                // Only the last sequence hands in; elsewhere the player may have given the quest up.
                return lastSequence == path.Sequences.Select(static s => (int)s.Sequence).DefaultIfEmpty(-1).Max()
                    || await IsMarkedCompletedAsync(quest, cancellationToken).ConfigureAwait(false)
                    ? new(quest, QuestRunOutcome.Completed, $"「{name}」完成")
                    : new(quest, QuestRunOutcome.Failed, $"「{name}」不在任务列表里了（可能被放弃）");
            }

            // Some quests are done the moment they are accepted and never are in the journal.
            if (!wasAccepted && !started.Completed && progress is { Accepted: false, Completed: true })
                return new(quest, QuestRunOutcome.Completed, $"「{name}」完成");
            wasAccepted |= progress.Accepted;
            if (goal == QuestRunGoal.Accept && progress.Accepted)
                return new(quest, QuestRunOutcome.Accepted, $"「{name}」已接取");
            if (goal == QuestRunGoal.ReadyToHandIn && progress is { Accepted: true, Sequence: byte.MaxValue })
                return new(quest, QuestRunOutcome.ReadyToHandIn, $"「{name}」做完，等待交任务");
            if (goal == QuestRunGoal.LeaveSequence && progress.Accepted && (!started.Accepted || progress.Sequence != started.Sequence))
                return new(quest, QuestRunOutcome.Advanced, $"「{name}」推进了一步");
            var sequence = progress.Accepted ? progress.Sequence : (byte)0;
            if (sequence != lastSequence)
            {
                lastSequence = sequence;
                passes = 0;
            }

            if (++passes > _limits.SequencePasses)
                return new(quest, QuestRunOutcome.Failed, $"「{name}」第 {sequence} 步做了 {_limits.SequencePasses} 遍，任务没有推进{Refusal()}");
            var steps = path.StepsOf(sequence);
            // Some sequences only last for a scene (3250, 2026-11-24: 2 → 3 → 255 at the end of the duty).
            if (path.FindSequence(sequence) is null)
            {
                await WaitForMoveAsync(quest, sequence, wasAccepted, _limits.SequenceWait, cancellationToken).ConfigureAwait(false);
                if (await HasMovedOnAsync(quest, sequence, wasAccepted, cancellationToken).ConfigureAwait(false))
                    continue;
            }

            if (path.FindSequence(sequence) is null)
                return new(quest, QuestRunOutcome.Failed, $"「{name}」的路径数据里没有第 {sequence} 步");

            var preparing = goal == QuestRunGoal.PrepareHandIn && progress is { Accepted: true, Sequence: byte.MaxValue };
            var count = preparing ? WorkBeforeHandIn(steps) : steps.Count;
            var moved = false;
            for (var index = await InsideDutyStepAsync(steps, cancellationToken).ConfigureAwait(false); index < count && !moved; index++)
            {
                var result = await RunStepAsync(path, name, sequence, index, steps, options, report, () => ++deaths <= _limits.Deaths, cancellationToken).ConfigureAwait(false);
                // The game decides: a step that was overtaken (the quest moved on meanwhile) did not fail.
                moved = await HasMovedOnAsync(quest, sequence, wasAccepted, cancellationToken).ConfigureAwait(false);
                if (moved)
                    break;
                // Neither an unreachable place nor an unanswered window gets better by it.
                if (result.Outcome is QuestStepOutcome.Failed && !result.Final && recovered != sequence && _windows.LastRefusal is not { Length: > 0 }
                    && LastTalk(path, sequence) is { Count: > 0 } again)
                {
                    // What the sequence before handed out may be lost (carried things expire, 2026-11-24 quest
                    // 70055): get it once more, then this sequence again.
                    recovered = sequence;
                    report($"「{name}」：{result.Detail}，回上一步重新拿一次");
                    for (var i = 0; i < again.Count; i++)
                        await RunStepAsync(path, name, sequence, i, again, options, report, () => ++deaths <= _limits.Deaths, cancellationToken).ConfigureAwait(false);
                    moved = true;
                    break;
                }

                if (result.Outcome is QuestStepOutcome.Failed)
                    return new(quest, QuestRunOutcome.Failed, $"「{name}」第 {sequence} 步第 {index + 1} 项：{result.Detail}{Refusal(result.Detail)}");
                if (result.Outcome is QuestStepOutcome.NeedsPlayer)
                    return new(quest, QuestRunOutcome.NeedsPlayer, $"「{name}」第 {sequence} 步第 {index + 1} 项要你来：{result.Detail}");
            }

            if (preparing && !moved)
                return new(quest, QuestRunOutcome.ReadyToHandIn, $"「{name}」做完，等待交任务");
            if (!moved)
            {
                var idle = passes == 1 && steps.Count > 0 && MayTakeLong(steps[^1]) ? _limits.SequenceWait : _limits.IdleSequenceWait;
                await WaitForMoveAsync(quest, sequence, wasAccepted, idle, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The run begins (or goes on) inside the duty: the steps up to it are done. 0 elsewhere.</summary>
    private async Task<int> InsideDutyStepAsync(IReadOnlyList<QuestStep> steps, CancellationToken cancellationToken)
    {
        var duty = steps.ToList().FindIndex(static step => step.Type is QuestStepType.SinglePlayerDuty);
        return duty > 0 && (await _game.StateAsync(cancellationToken).ConfigureAwait(false)).HasFlag(QuestPlayerState.InDuty) ? duty : 0;
    }

    /// <summary>Steps of the last sequence up to the last one that gathers or makes something.</summary>
    internal static int WorkBeforeHandIn(IReadOnlyList<QuestStep> steps) =>
        steps.ToList().FindLastIndex(static step => step.Type is QuestStepType.Gather or QuestStepType.Craft or QuestStepType.Fish) + 1;

    /// <summary>What the step starts may go on by itself for a while (an escort, more enemies).</summary>
    private static bool MayTakeLong(QuestStep step) =>
        step.Type is QuestStepType.WalkTo or QuestStepType.Combat or QuestStepType.None or QuestStepType.WaitForNpcAtPosition
            or QuestStepType.Duty or QuestStepType.SinglePlayerDuty or QuestStepType.Jump;

    private async Task<bool> IsMarkedCompletedAsync(QuestElementId quest, CancellationToken cancellationToken)
    {
        for (var waited = TimeSpan.Zero; ; waited += _limits.Poll)
        {
            if ((await ReadProgressAsync(quest, cancellationToken).ConfigureAwait(false)).Completed)
                return true;
            if (waited >= _limits.CompletedMark)
                return false;
            await _delay(_limits.Poll, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The quest's progress; waits a while when the game cannot be read just now.</summary>
    private async Task<QuestProgress> ReadProgressAsync(QuestElementId quest, CancellationToken cancellationToken)
    {
        for (var waited = TimeSpan.Zero; ; waited += Second)
        {
            try
            {
                return await _game.ProgressAsync(quest, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                if (waited >= _limits.Unreadable)
                    throw new UnreadableException(ex.Message, ex);
            }

            await _delay(Second, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class UnreadableException(string message, Exception inner) : Exception(message, inner);

    /// <summary>The last interaction of the sequence before, with the walk to it.</summary>
    private static IReadOnlyList<QuestStep> LastTalk(QuestPath path, byte sequence)
    {
        if (path.Sequences.Where(s => s.Sequence < sequence && s.Sequence > 0).MaxBy(static s => s.Sequence) is not { } before)
            return [];
        var last = before.Steps.ToList().FindLastIndex(static s => s.Type is QuestStepType.Interact && s.TargetTerritory is null);
        if (last < 0)
            return [];
        var first = last;
        while (first > 0 && before.Steps[first - 1].Type is QuestStepType.WalkTo)
            first--;
        return before.Steps.Skip(first).Take(last - first + 1)
            .Select(static s => s with { CompletionFlags = null, RequiredQuestVariables = null, SkipConditions = null }).ToArray();
    }

    private async Task<QuestStepResult> RunStepAsync(
        QuestPath path, string name, byte sequence, int index, IReadOnlyList<QuestStep> steps, QuestEngineOptions options, Action<string> report,
        Func<bool> mayDieAgain, CancellationToken cancellationToken)
    {
        var step = steps[index];
        Status = new(path.Id, name, sequence, index, steps.Count, step.Type);
        var context = new QuestStepContext
        {
            Quest = path.Id,
            QuestName = name,
            Sequence = sequence,
            StepIndex = index,
            Step = step,
            SequenceSteps = steps,
            Game = _game,
            Travel = _travel,
            Windows = _windows,
            Work = _work,
            Names = _names,
            Options = options,
            Report = report,
            Delay = _delay,
            Now = _now,
        };

        // The step takes the player to another zone and they are there already.
        if (step.TargetTerritory is { } target && target != step.Territory
            && await _game.TerritoryAsync(cancellationToken).ConfigureAwait(false) == target)
            return QuestStepResult.Skipped("已经在目标地图");

        (string Why, Vector3? Place, string Variables)? last = null;
        var futile = 0;
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _windows.SetStep(context);
            var result = QuestStepResult.Done;
            try
            {
                await WaitReadyAsync(cancellationToken).ConfigureAwait(false);
                result = await RunHandlersAsync(path.Id, context, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (UnreadableException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A read that failed because of a loading screen says nothing about the step; whatever else goes wrong
                // fails it once and never repeats on its own.
                var loading = ex is InvalidOperationException && (await _game.StateAsync(cancellationToken).ConfigureAwait(false)).HasFlag(QuestPlayerState.Loading);
                result = loading ? QuestStepResult.Retry("读图打断了这一步") : QuestStepResult.Failed($"{step.Type} 出错：{ex.Message}");
            }

            if ((await _game.StateAsync(cancellationToken).ConfigureAwait(false)).HasFlag(QuestPlayerState.Dead))
            {
                if (!mayDieAgain())
                    return QuestStepResult.NeedsPlayer($"死了 {_limits.Deaths} 次");
                if (!await WaitAliveAsync(cancellationToken).ConfigureAwait(false))
                    return QuestStepResult.NeedsPlayer("角色倒下了，没能复活");
                continue;
            }

            if (result.Outcome is not QuestStepOutcome.Retry)
                return result;
            var now = (
                result.Detail,
                await _game.PositionAsync(cancellationToken).ConfigureAwait(false),
                string.Join(',', (await ReadProgressAsync(path.Id, cancellationToken).ConfigureAwait(false)).Variables ?? []));
            futile = last is { } before && IsSame(before, now) ? futile + 1 : 0;
            last = now;
            if (attempt >= _limits.StepRetries || futile >= _limits.FutileRetries || attempt >= result.MaxRetries)
                return QuestStepResult.Failed($"重试了 {attempt} 次还是不行：{result.Detail}");
            report($"「{name}」：{result.Detail}，重做这一步");
            await _delay(Second, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsSame((string Why, Vector3? Place, string Variables) before, (string Why, Vector3? Place, string Variables) now) =>
        before.Why == now.Why && before.Variables == now.Variables
        && (before.Place is { } from && now.Place is { } to ? Vector3.Distance(from, to) < 2f : before.Place is null && now.Place is null);

    /// <summary>All parts of a step; ends when the quest moves on meanwhile.</summary>
    private async Task<QuestStepResult> RunHandlersAsync(QuestElementId quest, QuestStepContext context, CancellationToken cancellationToken)
    {
        try
        {
            return await RunHandlersInOrderAsync(quest, context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var handler in _handlers)
            {
                if (handler is IQuestStepCleanup cleanup && handler.Handles(context))
                    await cleanup.StepEndedAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<QuestStepResult> RunHandlersInOrderAsync(QuestElementId quest, QuestStepContext context, CancellationToken cancellationToken)
    {
        var moved = false;
        // Already inside: no way to the duty, no talk that starts it.
        var inside = context.Step.Type is QuestStepType.SinglePlayerDuty
            && (await _game.StateAsync(cancellationToken).ConfigureAwait(false)).HasFlag(QuestPlayerState.InDuty);
        foreach (var handler in _handlers)
        {
            if (inside && handler.Order is < QuestInteractionOrder.SoloDuty and not QuestInteractionOrder.ArmSoloDuty)
                continue;
            // What comes after a hand-in (the talk, the rewards) belongs to it.
            if ((moved && handler.Order < QuestStepOrder.WaitAtEnd) || !handler.Handles(context))
                continue;
            var result = await handler.RunAsync(context, cancellationToken).ConfigureAwait(false);
            // Skipped ends the whole step, as the rest of its parts belong together.
            if (result.Outcome is not QuestStepOutcome.Done)
                return result;
            if (moved || !await HasMovedOnAsync(quest, context.Sequence, context.Sequence != 0, cancellationToken).ConfigureAwait(false))
                continue;
            moved = true;
            if (context.Step.Type is not QuestStepType.CompleteQuest)
                break;
        }

        return QuestStepResult.Done;
    }

    /// <summary>Reads and commands fail while a zone loads.</summary>
    private async Task WaitReadyAsync(CancellationToken cancellationToken)
    {
        var refused = TimeSpan.Zero;
        for (var waited = TimeSpan.Zero; waited < _limits.Ready && refused < QuestStepWaits.RefusalLimit; waited += ReadyPoll)
        {
            if ((await _game.StateAsync(cancellationToken).ConfigureAwait(false) & (QuestPlayerState.Loading | QuestPlayerState.Cutscene)) == 0)
                return;
            refused = _windows.LastRefusal is { Length: > 0 } ? refused + ReadyPoll : TimeSpan.Zero;
            await _delay(ReadyPoll, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<bool> WaitAliveAsync(CancellationToken cancellationToken)
    {
        for (var waited = TimeSpan.Zero; waited < TimeSpan.FromMinutes(2); waited += TimeSpan.FromSeconds(1))
        {
            if (!(await _game.StateAsync(cancellationToken).ConfigureAwait(false)).HasFlag(QuestPlayerState.Dead))
            {
                // The return to the home point follows; the next attempt waits for its loading screen.
                await _delay(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                return true;
            }

            await _game.AcceptReviveAsync(cancellationToken).ConfigureAwait(false);
            await _delay(Second, cancellationToken).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>The quest is in another sequence, was accepted, or was handed in.</summary>
    private async Task<bool> HasMovedOnAsync(QuestElementId quest, byte sequence, bool wasAccepted, CancellationToken cancellationToken)
    {
        var progress = await ReadProgressAsync(quest, cancellationToken).ConfigureAwait(false);
        return progress.Accepted ? !wasAccepted || progress.Sequence != sequence : wasAccepted;
    }

    private async Task WaitForMoveAsync(QuestElementId quest, byte sequence, bool wasAccepted, TimeSpan idleLimit, CancellationToken cancellationToken)
    {
        var waited = TimeSpan.Zero;
        var idle = TimeSpan.Zero;
        var refused = TimeSpan.Zero;
        string? variables = null;
        while (waited < _limits.SequenceWait && idle < idleLimit && refused < QuestStepWaits.RefusalLimit)
        {
            var progress = await ReadProgressAsync(quest, cancellationToken).ConfigureAwait(false);
            if (progress.Accepted ? !wasAccepted || progress.Sequence != sequence : wasAccepted)
                return;
            var now = string.Join(',', progress.Variables ?? []);
            if (now != variables)
                idle = TimeSpan.Zero;
            variables = now;
            // A talk or cutscene may be what moves it on: that time does not count.
            var state = await _game.StateAsync(cancellationToken).ConfigureAwait(false);
            var busy = (state & (QuestPlayerState.Occupied | QuestPlayerState.Loading | QuestPlayerState.Cutscene | QuestPlayerState.InCombat)) != 0;
            var working = busy || await _windows.IsBusyAsync(cancellationToken).ConfigureAwait(false);
            refused = _windows.LastRefusal is { Length: > 0 } ? refused + _limits.Poll : TimeSpan.Zero;
            await _delay(_limits.Poll, cancellationToken).ConfigureAwait(false);
            waited += busy ? _limits.Poll / 10 : _limits.Poll;
            idle = working ? TimeSpan.Zero : idle + _limits.Poll;
        }
    }

    private string Refusal(string told = "") =>
        _windows.LastRefusal is { Length: > 0 } refusal && !told.Contains(refusal, StringComparison.Ordinal) ? $"（{refusal}）" : string.Empty;
}
