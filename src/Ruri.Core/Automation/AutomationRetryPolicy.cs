using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Timing;

namespace Ruri.Core.Automation;

/// <summary>
/// Small, bounded retry helper for transient live-client readiness failures.
/// It never retries rejected or indeterminate operations unless the caller explicitly marks
/// the result as retryable; this prevents repeating an already-sent game action.
/// </summary>
public sealed record AutomationRetryPolicyOptions(TimeSpan Timeout, TimeSpan Delay)
{
    public static AutomationRetryPolicyOptions Default { get; } = new(
        TimeSpan.FromSeconds(15),
        TimeSpan.FromMilliseconds(250));
}

public static class AutomationRetryPolicy
{
    public static async Task<AutomationResult> ExecuteAsync(
        Func<CancellationToken, Task<AutomationResult>> operation,
        Func<AutomationResult, bool> shouldRetry,
        AutomationRetryPolicyOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(shouldRetry);
        options ??= AutomationRetryPolicyOptions.Default;
        if (options.Timeout <= TimeSpan.Zero || options.Delay <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options));

        var deadline = MonotonicClock.UtcNow + options.Timeout;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await operation(cancellationToken).ConfigureAwait(false);
            if (!shouldRetry(result))
                return result;

            var remaining = deadline - MonotonicClock.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return result;

            await Task.Delay(
                    remaining < options.Delay ? remaining : options.Delay,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
