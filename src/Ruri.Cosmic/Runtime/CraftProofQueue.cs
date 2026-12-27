using System.Threading;

namespace Ruri.Cosmic.Runtime;

/// <summary>
/// Proves in the background, one recipe at a time and only while no craft runs, which of its quality
/// targets a recipe reaches with the current stats. Thread safe.
/// </summary>
internal sealed class CraftProofQueue(
    Func<(int Craftsmanship, int Control, int Cp)> stats,
    Func<bool> busy,
    Func<CraftProofRequest, CancellationToken, Task<int?>> prove,
    Action<string> info,
    Action<string> warn) : IDisposable
{
    private static readonly TimeSpan BusyPoll = TimeSpan.FromMilliseconds(500);
    private readonly object _lock = new();
    private readonly Dictionary<(uint Recipe, (int, int, int) Stats, int Targets), int> _proofs = [];
    private readonly CancellationTokenSource _lifetime = new();
    private Dictionary<uint, int> _targets = [];
    private (int, int, int) _stats;
    private Queue<CraftProofRequest> _queue = new();
    private bool _running;

    public int? ProvenQuality(uint recipeId)
    {
        lock (_lock)
        {
            return _targets.TryGetValue(recipeId, out var targets) && _proofs.TryGetValue((recipeId, _stats, targets), out var quality)
                ? quality
                : null;
        }
    }

    /// <summary>Replaces what is queued; recipes already proven with the current stats are skipped.</summary>
    public void Request(IReadOnlyList<CraftProofRequest> requests)
    {
        var current = stats();
        CancellationToken token;
        lock (_lock)
        {
            if (_lifetime.IsCancellationRequested)
                return;
            _stats = current;
            _targets = [];
            foreach (var request in requests)
                _targets[request.RecipeId] = TargetsKey(request);
            _queue = new(requests.Where(request => !_proofs.ContainsKey((request.RecipeId, current, TargetsKey(request)))));
            if (_running || _queue.Count == 0)
                return;
            _running = true;
            token = _lifetime.Token;
        }

        _ = Task.Run(() => RunAsync(token), CancellationToken.None);
    }

    private static int TargetsKey(CraftProofRequest request)
        => request.QualityTargets.Aggregate(17, static (hash, quality) => unchecked(hash * 31 + quality));

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (busy())
                {
                    await Task.Delay(BusyPoll, token).ConfigureAwait(false);
                    continue;
                }

                CraftProofRequest request;
                (int, int, int) current;
                lock (_lock)
                {
                    // Ended under the same lock Request checks: a request that arrives now is either
                    // seen here or starts the next run.
                    if (_queue.Count == 0)
                    {
                        _running = false;
                        return;
                    }

                    request = _queue.Dequeue();
                    current = _stats;
                }

                try
                {
                    var quality = await prove(request, token).ConfigureAwait(false);
                    // Stats that changed meanwhile (food, gear) make the answer belong to neither set.
                    if (quality is not { } proven || stats() != current)
                        continue;
                    lock (_lock)
                        _proofs[(request.RecipeId, current, TargetsKey(request))] = proven;
                    info($"配方 {request.RecipeId} 预检：{(proven < 0 ? "做不完" : proven == 0 ? "只能做完" : $"品质 {proven}")}（目标 {string.Join("/", request.QualityTargets)}）。");
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    warn($"配方 {request.RecipeId} 品质预检失败：{ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                warn($"品质预检中断：{ex.Message}");
            lock (_lock)
                _running = false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
            _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
