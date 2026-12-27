using System;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Automation;
using Xunit;

namespace Ruri.Tests;

public sealed class AutomationRetryPolicyTests
{
    [Fact]
    public async Task RetriesOnlyMarkedReadinessFailures()
    {
        var calls = 0;
        var result = await AutomationRetryPolicy.ExecuteAsync(
            _ =>
            {
                calls++;
                return Task.FromResult(calls < 3
                    ? AutomationResult.Indeterminate("装备容器尚未加载。")
                    : AutomationResult.Completed("ready"));
            },
            value => value.Detail?.Contains("装备容器尚未加载", StringComparison.Ordinal) == true,
            new AutomationRetryPolicyOptions(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1)));

        Assert.Equal(3, calls);
        Assert.Equal(AutomationDisposition.Completed, result.Disposition);
    }

    [Fact]
    public async Task DoesNotRetryIndeterminateActionConfirmation()
    {
        var calls = 0;
        var result = await AutomationRetryPolicy.ExecuteAsync(
            _ =>
            {
                calls++;
                return Task.FromResult(AutomationResult.Indeterminate("修理调用已发送，但耐久度未确认。"));
            },
            value => value.Detail?.Contains("装备容器尚未加载", StringComparison.Ordinal) == true,
            new AutomationRetryPolicyOptions(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1)));

        Assert.Equal(1, calls);
        Assert.Equal(AutomationDisposition.Indeterminate, result.Disposition);
    }

    [Fact]
    public async Task CancellationStopsReadinessWait()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            AutomationRetryPolicy.ExecuteAsync(
                async token =>
                {
                    calls++;
                    cancellation.Cancel();
                    await Task.Delay(1, token);
                    return AutomationResult.Indeterminate("装备容器尚未加载。");
                },
                _ => true,
                new AutomationRetryPolicyOptions(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1)),
                cancellation.Token));

        Assert.Equal(1, calls);
    }
}
