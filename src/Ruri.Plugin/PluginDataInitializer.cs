using System;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri;

internal enum PluginDataInitializationState
{
    NotStarted,
    Running,
    Ready,
    Failed,
    Cancelled,
}

internal sealed record PluginDataInitializationSnapshot(
    PluginDataInitializationState State,
    int Attempt,
    string? ErrorMessage)
{
    public bool CanRetry => State is PluginDataInitializationState.Failed
        or PluginDataInitializationState.Cancelled;
}

internal sealed class PluginDataInitializer
{
    private readonly object _sync = new();
    private readonly PluginOperationController _operations;
    private readonly Func<CancellationToken, Task> _initialize;
    private PluginDataInitializationSnapshot _snapshot = new(
        PluginDataInitializationState.NotStarted,
        0,
        null);

    public PluginDataInitializer(
        PluginOperationController operations,
        Func<CancellationToken, Task> initialize)
    {
        _operations = operations ?? throw new ArgumentNullException(nameof(operations));
        _initialize = initialize ?? throw new ArgumentNullException(nameof(initialize));
    }

    public PluginDataInitializationSnapshot Snapshot
    {
        get
        {
            lock (_sync)
                return _snapshot;
        }
    }

    public bool TryStartOrRetry()
    {
        PluginDataInitializationSnapshot previous;
        int attempt;
        lock (_sync)
        {
            if (_snapshot.State is PluginDataInitializationState.Running
                or PluginDataInitializationState.Ready)
            {
                return false;
            }

            previous = _snapshot;
            attempt = checked(previous.Attempt + 1);
            _snapshot = new PluginDataInitializationSnapshot(
                PluginDataInitializationState.Running,
                attempt,
                null);
        }

        if (_operations.TryStart(
                "game data initialization",
                cancellationToken => RunAttemptAsync(attempt, cancellationToken)))
        {
            return true;
        }

        lock (_sync)
        {
            if (_snapshot.Attempt == attempt
                && _snapshot.State == PluginDataInitializationState.Running)
            {
                _snapshot = previous;
            }
        }
        return false;
    }

    private async Task RunAttemptAsync(int attempt, CancellationToken cancellationToken)
    {
        try
        {
            await _initialize(cancellationToken).ConfigureAwait(false);
            Publish(attempt, PluginDataInitializationState.Ready, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Publish(attempt, PluginDataInitializationState.Cancelled, "数据加载已取消。");
            throw;
        }
        catch (Exception ex)
        {
            Publish(attempt, PluginDataInitializationState.Failed, ex.Message);
            throw;
        }
    }

    private void Publish(
        int attempt,
        PluginDataInitializationState state,
        string? errorMessage)
    {
        lock (_sync)
        {
            if (_snapshot.Attempt == attempt)
                _snapshot = new PluginDataInitializationSnapshot(state, attempt, errorMessage);
        }
    }
}
