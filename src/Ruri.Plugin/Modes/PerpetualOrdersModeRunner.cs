using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Execution;
using Ruri.Core.Modes;

namespace Ruri.Modes;

public sealed record PerpetualOrdersOptions(
    TimeSpan CycleDelay,
    TimeSpan MaximumFailureBackoff,
    Func<TimeSpan, CancellationToken, Task> DelayAsync)
{
    public static PerpetualOrdersOptions Default { get; } = new(
        TimeSpan.FromSeconds(5),
        TimeSpan.FromMinutes(1),
        Task.Delay);

    public static PerpetualOrdersOptions Immediate { get; } = new(
        TimeSpan.Zero,
        TimeSpan.Zero,
        static (_, _) => Task.CompletedTask);
}

public sealed class PerpetualOrdersModeRunner : IOperationModeRunner
{
    private readonly Func<string, CancellationToken, Task<OperationModeResult>> _executeAsync;
    private readonly PerpetualOrdersOptions _options;

    public PerpetualOrdersModeRunner(
        Func<string, CancellationToken, Task<OperationModeResult>> executeAsync,
        PerpetualOrdersOptions? options = null)
    {
        _executeAsync = executeAsync ?? throw new ArgumentNullException(nameof(executeAsync));
        _options = options ?? PerpetualOrdersOptions.Default;
    }

    public OperationMode Mode => OperationMode.PerpetualOrders;

    public async Task<OperationModeResult> RunAsync(
        OperationModeRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.MaxCycles is <= 0)
            return OperationModeResult.Failed("最大轮数必须大于 0。");

        var orderSnapshot = request.OrderJson ?? string.Empty;
        var attemptedCycles = 0;
        var completedCycles = 0;
        var consecutiveFailures = 0;
        OperationModeResult last = OperationModeResult.Completed();

        while (!request.MaxCycles.HasValue || attemptedCycles < request.MaxCycles.Value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OperationProgress.Report($"永续订单：第 {attemptedCycles + 1} 轮");
            last = await _executeAsync(orderSnapshot, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            attemptedCycles++;
            if (last.Success)
            {
                completedCycles++;
                consecutiveFailures = 0;
            }
            else
            {
                consecutiveFailures++;
                if (!last.CanRetry)
                    break;
            }

            if (request.MaxCycles.HasValue && attemptedCycles >= request.MaxCycles.Value)
                break;

            var delay = last.Success
                ? _options.CycleDelay
                : FailureDelay(consecutiveFailures);
            await _options.DelayAsync(delay, cancellationToken).ConfigureAwait(false);
        }

        return last.Success
            ? OperationModeResult.Completed(last.Detail, completedCycles)
            : OperationModeResult.Failed(
                last.Detail ?? "永续订单本轮失败。",
                completedCycles,
                last.CanRetry);
    }

    private TimeSpan FailureDelay(int consecutiveFailures)
    {
        if (_options.CycleDelay <= TimeSpan.Zero || _options.MaximumFailureBackoff <= TimeSpan.Zero)
            return TimeSpan.Zero;

        var multiplier = Math.Pow(2, Math.Max(0, consecutiveFailures - 1));
        var ticks = Math.Min(
            _options.MaximumFailureBackoff.Ticks,
            _options.CycleDelay.Ticks * multiplier);
        return TimeSpan.FromTicks((long)ticks);
    }
}
