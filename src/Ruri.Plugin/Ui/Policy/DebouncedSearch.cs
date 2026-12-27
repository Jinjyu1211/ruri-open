using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Ui.Policy;

/// <summary>
/// Debounced, off-UI-thread search shared by every item search box. The item catalog
/// search is a linear scan over the whole client item table, so it must not run on every
/// keystroke inside Draw: a request waits <see cref="Delay"/> for typing to settle, then
/// runs on the thread pool; only the newest request may publish results (generation
/// guard). <see cref="Poll"/> is called once per frame from the UI thread.
/// </summary>
internal sealed class DebouncedSearch<T>
{
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromMilliseconds(180);

    private readonly Func<string, int, IReadOnlyList<T>> _search;
    private readonly Func<Func<Task>, Task> _schedule;
    private readonly int _limit;
    private readonly object _gate = new();
    private string _pendingQuery = string.Empty;
    private DateTimeOffset _dueAt;
    private bool _pending;
    private long _generation;
    private (long Generation, string Query, IReadOnlyList<T> Results, string? Error)? _completed;
    private int _inFlight;

    /// <param name="search">The (thread-safe) search; receives the trimmed query and the result limit.</param>
    /// <param name="limit">Maximum number of results.</param>
    /// <param name="delay">Debounce delay; defaults to <see cref="DefaultDelay"/>.</param>
    /// <param name="schedule">Runs the search work; defaults to <c>Task.Run</c> (tests may run inline).</param>
    public DebouncedSearch(
        Func<string, int, IReadOnlyList<T>> search,
        int limit,
        TimeSpan? delay = null,
        Func<Func<Task>, Task>? schedule = null)
    {
        _search = search ?? throw new ArgumentNullException(nameof(search));
        _limit = limit;
        Delay = delay ?? DefaultDelay;
        _schedule = schedule ?? (work => Task.Run(work));
    }

    public TimeSpan Delay { get; }

    /// <summary>Latest published results (for <see cref="ResultsQuery"/>).</summary>
    public IReadOnlyList<T> Results { get; private set; } = Array.Empty<T>();

    /// <summary>The query the current <see cref="Results"/> belong to.</summary>
    public string ResultsQuery { get; private set; } = string.Empty;

    /// <summary>Last search failure (results are cleared), or null.</summary>
    public string? Error { get; private set; }

    /// <summary>True while a request is waiting for the debounce or running.</summary>
    public bool IsSearching
    {
        get
        {
            lock (_gate)
                return _pending || Volatile.Read(ref _inFlight) > 0;
        }
    }

    /// <summary>Schedules a search for <paramref name="query"/>; an empty query clears immediately.</summary>
    public void Request(string query, DateTimeOffset now)
    {
        var trimmed = (query ?? string.Empty).Trim();
        lock (_gate)
        {
            _generation++;
            if (trimmed.Length == 0)
            {
                _pending = false;
                _completed = null;
                Results = Array.Empty<T>();
                ResultsQuery = string.Empty;
                Error = null;
                return;
            }

            _pendingQuery = trimmed;
            _dueAt = now + Delay;
            _pending = true;
        }
    }

    /// <summary>Runs the search now (e.g. Enter pressed before the debounce elapsed).</summary>
    public void Flush(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_pending)
                _dueAt = now;
        }

        Poll(now);
    }

    /// <summary>Drops any pending/in-flight request and clears the results.</summary>
    public void Clear() => Request(string.Empty, DateTimeOffset.MinValue);

    /// <summary>
    /// Starts a due request and publishes finished results. Returns true when
    /// <see cref="Results"/> changed this call.
    /// </summary>
    public bool Poll(DateTimeOffset now)
    {
        string? start = null;
        long generation = 0;
        var changed = false;
        lock (_gate)
        {
            if (_completed is { } completed)
            {
                _completed = null;
                if (completed.Generation == _generation)
                {
                    Results = completed.Results;
                    ResultsQuery = completed.Query;
                    Error = completed.Error;
                    changed = true;
                }
            }

            if (_pending && now >= _dueAt)
            {
                _pending = false;
                start = _pendingQuery;
                generation = _generation;
            }
        }

        if (start is not null)
        {
            Interlocked.Increment(ref _inFlight);
            _ = _schedule(() => RunAsync(start, generation));
        }

        return changed;
    }

    private Task RunAsync(string query, long generation)
    {
        IReadOnlyList<T> results;
        string? error = null;
        try
        {
            results = _search(query, _limit);
        }
        catch (Exception ex)
        {
            results = Array.Empty<T>();
            error = ex.Message;
        }

        // Publish before leaving the in-flight count so IsSearching never reports
        // "idle with no results" between the two steps.
        lock (_gate)
        {
            if (generation == _generation)
                _completed = (generation, query, results, error);
        }

        Interlocked.Decrement(ref _inFlight);
        return Task.CompletedTask;
    }
}
