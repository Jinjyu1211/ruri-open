using System;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Ruri.Adapters.Dalamud;
using Ruri.Core.Interfaces;
using Xunit;

namespace Ruri.Tests;

public sealed class VnavmeshIpcLifecycleTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task ProbeReturningAfterDispose_CannotRepublishAvailable()
    {
        using var harness = new VnavmeshHarness();
        var lateProbe = harness.Framework.PauseAfterRunInvocation(0);
        var probe = harness.Adapter.ProbeAsync();
        await lateProbe.Entered.Task.WaitAsync(TestTimeout);

        harness.Adapter.Dispose();
        var statusAfterDispose = harness.Adapter.GetStatus();
        lateProbe.Release.TrySetResult();

        var result = await probe.WaitAsync(TestTimeout);
        harness.Adapter.Dispose();
        var finalStatus = harness.Adapter.GetStatus();

        Assert.False(statusAfterDispose.IsAvailable);
        Assert.False(result.IsAvailable);
        Assert.False(finalStatus.IsAvailable);
        Assert.Contains("连接已关闭", finalStatus.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProbeQueuedBeforeDispose_DoesNotInvokeIpcAfterDispose()
    {
        using var harness = new VnavmeshHarness();
        var queuedProbe = harness.Framework.PauseNextRun();
        var probe = harness.Adapter.ProbeAsync();
        await queuedProbe.Entered.Task.WaitAsync(TestTimeout);

        harness.Adapter.Dispose();
        queuedProbe.Release.TrySetResult();

        var result = await probe.WaitAsync(TestTimeout);
        Assert.False(result.IsAvailable);
        Assert.False(harness.Adapter.GetStatus().IsAvailable);
        Assert.Equal(0, harness.ReadinessGateCalls);
    }

    [Fact]
    public async Task DirectNavigation_IsFailClosedWithoutClaimingAPath()
    {
        using var harness = new VnavmeshHarness();

        Assert.False(await harness.Adapter.TravelTo(new Vector3(1, 2, 3)));
        Assert.False(await harness.Adapter.TravelToArea("Test Area", new Vector3(4, 5, 6)));
        harness.Adapter.Stop();

        Assert.False(harness.Adapter.IsNavigating);
    }

    private sealed class VnavmeshHarness : IDisposable
    {
        public VnavmeshHarness()
        {
            var plugin = new FakePluginInterface();
            plugin.Plugins.Add(new InstalledPluginState
            {
                InternalName = "vnavmesh",
                Version = new Version(0, 0, 0, 54),
                IsLoaded = true,
            });
            plugin.Register(
                "vnavmesh.Nav.IsReady",
                new FuncCallGate<bool>(() =>
                {
                    ReadinessGateCalls++;
                    return true;
                }));
            plugin.Register(
                "vnavmesh.Path.IsRunning",
                new FuncCallGate<bool>(() =>
                {
                    ReadinessGateCalls++;
                    return false;
                }));
            plugin.Register(
                "vnavmesh.Path.GetMovementAllowed",
                new FuncCallGate<bool>(() =>
                {
                    ReadinessGateCalls++;
                    return true;
                }));
            plugin.Register(
                "vnavmesh.SimpleMove.PathfindInProgress",
                new FuncCallGate<bool>(() => false));
            plugin.Register(
                "vnavmesh.SimpleMove.PathfindAndMoveTo",
                new BinaryCallGate<Vector3, bool, bool>(function: (_, _) => false));
            plugin.Register(
                "vnavmesh.Path.Stop",
                new FuncCallGate<object>(action: () => { }));

            Adapter = new VnavmeshIpcNavigator(
                plugin,
                Framework,
                new NullLogger());
        }

        public FakeFramework Framework { get; } = new();
        public VnavmeshIpcNavigator Adapter { get; }
        public int ReadinessGateCalls { get; private set; }

        public void Dispose() => Adapter.Dispose();
    }

    private sealed class NullLogger : ILogger
    {
        public void Debug(string message)
        {
        }

        public void Information(string message)
        {
        }

        public void Warning(string message)
        {
        }

        public void Error(string message)
        {
        }

        public void Error(Exception ex, string message)
        {
        }
    }
}
