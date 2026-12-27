using System;
using Ruri.Ui.Lumin;
using Ruri.Ui.Policy;
using Xunit;

namespace Ruri.Tests;

public sealed class OperationWatchPolicyTests
{
    private static PluginOperationStatus Status(
        string? phase = "制作：配方 35001 第 3 步",
        double secondsSinceProgress = 2,
        bool stopping = false,
        double? secondsSinceStop = null,
        bool stalled = false)
        => new(
            "Order execution",
            PluginOperationKind.Execution,
            phase,
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch,
            TimeSpan.FromSeconds(secondsSinceProgress),
            stopping,
            secondsSinceStop is { } s ? TimeSpan.FromSeconds(s) : null,
            stalled);

    [Fact]
    public void Idle_WithoutAbandonedOperation_AddsNothing()
    {
        var text = OperationWatchPolicy.Describe(running: false, status: null, abandoned: null);

        Assert.Null(text.ChipLabel);
        Assert.Null(text.Hint);
        Assert.Null(text.Banner);
    }

    [Fact]
    public void Running_ShowsCurrentPhaseAndRecentProgress()
    {
        var text = OperationWatchPolicy.Describe(true, Status(), null);

        Assert.Null(text.ChipLabel);
        Assert.Equal("当前阶段：制作：配方 35001 第 3 步 · 刚刚有进展", text.Hint);
        Assert.Null(text.Banner);
    }

    [Fact]
    public void Running_WithoutReportedPhase_KeepsDefaultHint()
    {
        var text = OperationWatchPolicy.Describe(true, Status(phase: "  "), null);

        Assert.Null(text.Hint);
        Assert.Null(text.Banner);
    }

    [Fact]
    public void Stopping_OverridesChipAndShowsWaitedTime()
    {
        var text = OperationWatchPolicy.Describe(true, Status(stopping: true, secondsSinceStop: 12), null);

        Assert.Equal("停止中", text.ChipLabel);
        Assert.Equal(LuminTone.Warn, text.ChipTone);
        Assert.True(text.ChipPulse);
        Assert.Contains("已等待 12秒", text.Hint);
    }

    [Fact]
    public void Stalled_ShowsWarningBannerWithPhaseAndSilence()
    {
        var text = OperationWatchPolicy.Describe(true, Status(secondsSinceProgress: 660, stalled: true), null);

        Assert.Equal(LuminTone.Warn, text.BannerTone);
        Assert.Contains("11分00秒", text.Banner);
        Assert.Contains("制作：配方 35001 第 3 步", text.Banner);
    }

    [Fact]
    public void AbandonedOperationStillAlive_ShowsBlockingBannerWhileIdle()
    {
        var abandoned = new AbandonedOperationInfo("Order execution", "采集：等待限时采集点", DateTimeOffset.UnixEpoch, HasExited: false);

        var text = OperationWatchPolicy.Describe(false, null, abandoned);

        Assert.Equal(LuminTone.Bad, text.BannerTone);
        Assert.Contains("采集：等待限时采集点", text.Banner);
        Assert.Contains("重载插件", text.Banner);
    }

    [Fact]
    public void AbandonedOperationThatExited_NoLongerShowsBanner()
    {
        var abandoned = new AbandonedOperationInfo("Order execution", null, DateTimeOffset.UnixEpoch, HasExited: true);

        Assert.Null(OperationWatchPolicy.Describe(false, null, abandoned).Banner);
    }
}
