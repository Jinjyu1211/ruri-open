using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Ruri.Core.Modes;

public sealed record OperationModeRequest(
    string OrderJson,
    int? MaxCycles = null);

public readonly record struct OperationModeResult(
    bool Success,
    string? Detail = null,
    int CompletedCycles = 0,
    bool CanRetry = true)
{
    public static OperationModeResult Completed(string? detail = null, int completedCycles = 0)
        => new(true, detail, completedCycles);

    public static OperationModeResult Failed(
        string detail,
        int completedCycles = 0,
        bool canRetry = true)
        => new(false, detail, completedCycles, canRetry);
}

public interface IOperationModeRunner
{
    OperationMode Mode { get; }

    Task<OperationModeResult> RunAsync(
        OperationModeRequest request,
        CancellationToken cancellationToken = default);
}

public interface IOperationModeRunnerRegistry
{
    bool TryGet(OperationMode mode, out IOperationModeRunner runner);

    Task<OperationModeResult> RunAsync(
        OperationMode mode,
        OperationModeRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class OperationModeRunnerRegistry : IOperationModeRunnerRegistry
{
    private readonly IReadOnlyDictionary<OperationMode, IOperationModeRunner> _runners;

    public OperationModeRunnerRegistry(IEnumerable<IOperationModeRunner> runners)
    {
        ArgumentNullException.ThrowIfNull(runners);
        var registered = new Dictionary<OperationMode, IOperationModeRunner>();
        foreach (var runner in runners)
        {
            ArgumentNullException.ThrowIfNull(runner);
            if (!registered.TryAdd(runner.Mode, runner))
            {
                throw new ArgumentException(
                    $"An operation-mode runner is already registered for {runner.Mode}.",
                    nameof(runners));
            }
        }
        _runners = registered;
    }

    public bool TryGet(OperationMode mode, out IOperationModeRunner runner)
        => _runners.TryGetValue(mode, out runner!);

    public Task<OperationModeResult> RunAsync(
        OperationMode mode,
        OperationModeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return TryGet(mode, out var runner)
            ? runner.RunAsync(request, cancellationToken)
            : Task.FromResult(OperationModeResult.Failed(
                $"没有能运行“{mode}”模式的模块。"));
    }
}
