namespace Ruri.Cosmic.Runtime;

public interface ICosmicClock
{
    DateTime UtcNow { get; }
    long Frame { get; }
}

public sealed class SystemClock : ICosmicClock
{
    public DateTime UtcNow => DateTime.UtcNow;
    public long Frame { get; set; }
}

public enum StepStatus : byte
{
    Pending,
    Done,
}

/// <summary>A polled step: called every frame until it reports Done.</summary>
public sealed class Step
{
    public Step(string name, Func<StepStatus> run, TimeSpan? timeout = null, bool longRunning = false)
    {
        Name = name;
        Run = run;
        Timeout = timeout ?? StepQueue.DefaultTimeout;
        LongRunning = longRunning;
    }

    public string Name { get; }
    public Func<StepStatus> Run { get; }
    public TimeSpan Timeout { get; }

    /// <summary>Long steps (craft, turn-in, lottery…) only warn on timeout instead of aborting.</summary>
    public bool LongRunning { get; }

    public DateTime? StartedAt { get; set; }
    public bool Warned { get; set; }
}

/// <summary>
/// Frame-polled step queue. Normal steps abort the queue after <see cref="DefaultTimeout"/>
/// (the engine then re-plans from its state); long steps get <see cref="LongTimeout"/> and only warn.
/// </summary>
public sealed class StepQueue
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LongTimeout = TimeSpan.FromMinutes(30);

    private readonly LinkedList<Step> _steps = new();
    private readonly ICosmicClock _clock;
    private readonly Action<string> _warn;

    public StepQueue(ICosmicClock clock, Action<string> warn)
    {
        _clock = clock;
        _warn = warn;
    }

    public int Count => _steps.Count;
    public bool IsEmpty => _steps.Count == 0;
    public string? Current => _steps.First?.Value.Name;

    /// <summary>The step whose timeout last aborted the queue.</summary>
    public string? LastTimedOut { get; private set; }

    public void Enqueue(Step step) => _steps.AddLast(step);

    public void Enqueue(string name, Func<StepStatus> run, TimeSpan? timeout = null) => _steps.AddLast(new Step(name, run, timeout));

    public void EnqueueLong(string name, Func<StepStatus> run) => _steps.AddLast(new Step(name, run, LongTimeout, true));

    public void Insert(Step step) => _steps.AddFirst(step);

    public void Insert(string name, Func<StepStatus> run, TimeSpan? timeout = null) => _steps.AddFirst(new Step(name, run, timeout));

    /// <summary>Insert several steps at the front in the given order.</summary>
    public void InsertRange(IEnumerable<Step> steps)
    {
        LinkedListNode<Step>? after = null;
        foreach (var s in steps)
            after = after == null ? _steps.AddFirst(s) : _steps.AddAfter(after, s);
    }

    public void EnqueueDelay(string name, TimeSpan delay)
    {
        DateTime? until = null;
        Enqueue(name, () =>
        {
            until ??= _clock.UtcNow + delay;
            return _clock.UtcNow >= until ? StepStatus.Done : StepStatus.Pending;
        });
    }

    public void Clear() => _steps.Clear();

    /// <summary>Run the front step once. Returns false when the queue was aborted on a timeout.</summary>
    public bool Tick()
    {
        var node = _steps.First;
        if (node == null)
            return true;
        var step = node.Value;
        step.StartedAt ??= _clock.UtcNow;
        var elapsed = _clock.UtcNow - step.StartedAt.Value;
        if (elapsed > step.Timeout)
        {
            if (step.LongRunning)
            {
                if (!step.Warned)
                {
                    step.Warned = true;
                    _warn($"步骤“{step.Name}”已运行 {step.Timeout.TotalMinutes:0} 分钟，仍在等待。");
                }
            }
            else
            {
                _warn($"步骤“{step.Name}”超时，重新规划。");
                LastTimedOut = step.Name;
                _steps.Clear();
                return false;
            }
        }

        var status = step.Run();
        // The step may have cleared the queue itself; only pop if it is still the head.
        if (status == StepStatus.Done && _steps.First == node)
            _steps.RemoveFirst();
        return true;
    }
}

/// <summary>Named time throttles and frame throttles.</summary>
public sealed class Throttles
{
    private readonly Dictionary<string, DateTime> _time = [];
    private readonly Dictionary<string, long> _frames = [];
    private readonly ICosmicClock _clock;

    public Throttles(ICosmicClock clock) => _clock = clock;

    /// <summary>True at most once per <paramref name="ms"/> for <paramref name="key"/>.</summary>
    public bool Ready(string key, int ms = 500)
    {
        var now = _clock.UtcNow;
        if (_time.TryGetValue(key, out var last) && (now - last).TotalMilliseconds < ms)
            return false;
        _time[key] = now;
        return true;
    }

    /// <summary>True at most once per <paramref name="frames"/> frames.</summary>
    public bool EveryFrames(string key, int frames = 8)
    {
        var f = _clock.Frame;
        if (_frames.TryGetValue(key, out var last) && f - last < frames)
            return false;
        _frames[key] = f;
        return true;
    }

    public void Reset(string key)
    {
        _time.Remove(key);
        _frames.Remove(key);
    }

    public void Clear()
    {
        _time.Clear();
        _frames.Clear();
    }
}
