using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Core.Quests;

public enum QuestRunState
{
    Waiting,
    Running,
    Done,
    NeedsPlayer,
    Failed,
}

/// <summary>How a quest of the list ended.</summary>
/// <param name="State">Done, NeedsPlayer or Failed.</param>
/// <param name="Detail">Plain Chinese reason.</param>
public sealed record QuestRunVerdict(QuestRunState State, string Detail);

public sealed record QuestRunEntry(uint QuestId, string Name, QuestRunState State = QuestRunState.Waiting, string Detail = "")
{
    /// <summary>What the list shows.</summary>
    public string Result => State switch
    {
        QuestRunState.Running => "正在做",
        QuestRunState.Done => "完成",
        QuestRunState.NeedsPlayer => $"需要你来：{Detail}",
        QuestRunState.Failed => $"失败：{Detail}",
        _ => "等着做",
    };
}

/// <summary>
/// Quests to run one after another. May be edited from any thread while it runs: the runner always
/// takes the first waiting quest, and the quest being run cannot be moved or removed.
/// </summary>
public sealed class QuestRunList
{
    private readonly object _gate = new();
    private readonly List<QuestRunEntry> _entries = [];
    private IReadOnlyList<QuestRunEntry> _snapshot = [];
    private int _version;

    /// <summary>An unchanging copy.</summary>
    public IReadOnlyList<QuestRunEntry> Entries
    {
        get
        {
            lock (_gate)
                return _snapshot;
        }
    }

    /// <summary>Goes up with every change.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>What is worth keeping over a restart: the quests that are not done.</summary>
    public IReadOnlyList<uint> Unfinished
        => Entries.Where(static entry => entry.State != QuestRunState.Done).Select(static entry => entry.QuestId).ToArray();

    /// <summary>
    /// Adds quests so that they run in the given order (prerequisites first). One that is in the list
    /// already is not added again: it moves forward when a later one of <paramref name="quests"/> stands
    /// before it, and waits again when it had ended.
    /// </summary>
    public void Add(IReadOnlyList<(uint QuestId, string Name)> quests)
    {
        ArgumentNullException.ThrowIfNull(quests);
        Edit(() =>
        {
            var limit = _entries.Count;
            for (var i = quests.Count - 1; i >= 0; i--)
            {
                var (id, name) = quests[i];
                var at = IndexOf(id);
                if (at < 0)
                {
                    _entries.Insert(limit, new QuestRunEntry(id, name));
                    continue;
                }

                if (_entries[at].State == QuestRunState.Running)
                    continue;
                var waiting = _entries[at] with { State = QuestRunState.Waiting, Detail = string.Empty };
                if (at < limit)
                {
                    _entries[at] = waiting;
                    limit = at;
                }
                else
                {
                    _entries.RemoveAt(at);
                    _entries.Insert(limit, waiting);
                }
            }
        });
    }

    public void Add(uint questId, string name) => Add([(questId, name)]);

    /// <summary>Puts a quest first, for one that is to be run right away.</summary>
    public void AddFirst(uint questId, string name) => Edit(() =>
    {
        var at = IndexOf(questId);
        if (at >= 0 && _entries[at].State == QuestRunState.Running)
            return;
        if (at >= 0)
            _entries.RemoveAt(at);
        _entries.Insert(0, new QuestRunEntry(questId, name));
    });

    /// <param name="by">Places; negative = earlier.</param>
    public void Move(uint questId, int by) => Edit(() =>
    {
        var at = IndexOf(questId);
        if (at < 0 || _entries[at].State == QuestRunState.Running)
            return;
        var entry = _entries[at];
        _entries.RemoveAt(at);
        _entries.Insert(Math.Clamp(at + by, 0, _entries.Count), entry);
    });

    public void Remove(uint questId)
        => Edit(() => _entries.RemoveAll(entry => entry.QuestId == questId && entry.State != QuestRunState.Running));

    public void RemoveDone() => Edit(() => _entries.RemoveAll(static entry => entry.State == QuestRunState.Done));

    /// <summary>Everything but the quest being run.</summary>
    public void Clear() => Edit(() => _entries.RemoveAll(static entry => entry.State != QuestRunState.Running));

    /// <summary>
    /// Runs the waiting quests, and those that did not work out before once more. Stops at the first
    /// quest that is not done unless <paramref name="goOn"/> is set.
    /// </summary>
    /// <param name="only">Run this quest and nothing else.</param>
    /// <returns>One plain Chinese line.</returns>
    public async Task<string> RunAsync(
        Func<QuestRunEntry, CancellationToken, Task<QuestRunVerdict>> run, bool goOn, CancellationToken cancellationToken, uint? only = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        Edit(() =>
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].State != QuestRunState.Done && (only is null || _entries[i].QuestId == only))
                    _entries[i] = _entries[i] with { State = QuestRunState.Waiting, Detail = string.Empty };
            }
        });
        var ran = new List<QuestRunEntry>();
        while (Take(only) is { } next)
        {
            QuestRunVerdict verdict;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                verdict = await run(next, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Set(next.QuestId, QuestRunState.Waiting, string.Empty);
                throw;
            }
            catch (Exception ex)
            {
                verdict = new(QuestRunState.Failed, ex.Message);
            }

            ran.Add(next with { State = verdict.State, Detail = verdict.Detail });
            Set(next.QuestId, verdict.State, verdict.Detail);
            if (verdict.State != QuestRunState.Done && !goOn)
                break;
        }

        return Summary(ran);
    }

    private static string Summary(IReadOnlyList<QuestRunEntry> ran)
    {
        if (ran.Count == 0)
            return "没有要做的任务。";
        if (ran.Count == 1)
            return $"「{ran[0].Name}」{ran[0].Result}";
        var open = ran.Where(static entry => entry.State != QuestRunState.Done).ToArray();
        var done = $"做完 {ran.Count - open.Length} 个任务";
        return open.Length == 0 ? $"{done}。" : $"{done}，{open.Length} 个没做成：「{open[^1].Name}」{open[^1].Result}";
    }

    private QuestRunEntry? Take(uint? only)
    {
        QuestRunEntry? taken = null;
        Edit(() =>
        {
            var at = _entries.FindIndex(entry => entry.State == QuestRunState.Waiting && (only is null || entry.QuestId == only));
            if (at >= 0)
                taken = _entries[at] = _entries[at] with { State = QuestRunState.Running };
        });
        return taken;
    }

    private void Set(uint questId, QuestRunState state, string detail) => Edit(() =>
    {
        var at = IndexOf(questId);
        if (at >= 0)
            _entries[at] = _entries[at] with { State = state, Detail = detail };
    });

    private int IndexOf(uint questId) => _entries.FindIndex(entry => entry.QuestId == questId);

    private void Edit(Action edit)
    {
        lock (_gate)
        {
            edit();
            _snapshot = _entries.ToArray();
            _version++;
        }
    }
}
