using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Models;
using Ruri.Quests.Combat;
using Ruri.Quests.Steps.Interactions;
using Xunit;

namespace Ruri.Tests;

/// <summary>Who plays a solo duty, and how MasterPlayer's answers are read and judged.</summary>
public sealed class QuestSoloDutyTests
{
    private static readonly QuestDutyInfo Duty = new(354, "测试任务", 999, 0, 50, false);
    private static readonly DateTimeOffset Start = new(2026, 11, 24, 0, 0, 0, TimeSpan.Zero);

    // Reading ------------------------------------------------------------------------------------

    [Fact]
    public void Support_IsRead()
    {
        var support = MasterPlayerSupport.Parse("""
            {"CfcId":354,"QuestId":66045,"ZoneModule":"TheLominsanWay","ZoneMaturity":"Contributed","BossModules":[{"Name":"X","NameId":1}],"Level":"full"}
            """);
        Assert.Equal(new MasterPlayerSupport(354, 66045, MasterPlayerLevel.Full, "TheLominsanWay"), support);
    }

    [Theory]
    [InlineData("""{"level":"BOSS"}""", MasterPlayerLevel.Boss)]
    [InlineData("""{"Level":"none","ZoneModule":null}""", MasterPlayerLevel.None)]
    [InlineData("""{"Level":"somethingNew"}""", MasterPlayerLevel.None)]
    [InlineData("""{"Level":2}""", MasterPlayerLevel.None)]
    [InlineData("""{"Level":"2"}""", MasterPlayerLevel.None)]
    [InlineData("""{"Level":["full"]}""", MasterPlayerLevel.None)]
    [InlineData("""{"Extra":{"Level":"full"},"CfcId":"x"}""", MasterPlayerLevel.None)]
    public void Support_IsReadTolerantly(string json, MasterPlayerLevel level) => Assert.Equal(level, MasterPlayerSupport.Parse(json)!.Level);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"Level\":")]
    [InlineData("请在 Framework 线程调用")]
    public void Json_ThatIsNoObjectIsNothing(string? json)
    {
        Assert.Null(MasterPlayerSupport.Parse(json));
        Assert.Null(MasterPlayerState.Parse(json));
    }

    [Fact]
    public void State_IsRead()
    {
        var state = MasterPlayerState.Parse("""
            {"ApiVersion":1,"State":"Running","Reason":"","Mode":"battle","Rotation":"pr","Preset":"","CfcId":354,"ZoneModule":"TheLominsanWay",
             "BossModule":null,"ObjectiveIndex":1,"ObjectiveCount":5,"Objective":"Kill","Pathfinding":false,"PathfindError":null,
             "HasMovementControl":true,"MovementError":null,"IdleSeconds":3,"LastAction":"x","LastRefusal":"y","LastError":null,"New":[1,{}]}
            """)!;
        Assert.Equal(MasterPlayerPhase.Running, state.Phase);
        Assert.Equal(354u, state.Duty);
        Assert.Equal("pr", state.Rotation);
        Assert.Equal("正在打，目标 2/5 Kill", state.Describe());
        Assert.Contains("zone=TheLominsanWay", state.DescribeForLog());
        Assert.Contains("refused=\"y\"", state.DescribeForLog());
    }

    [Fact]
    public void State_OfAnUnloadedStartIsRead()
    {
        // What it gives before its first update.
        var state = MasterPlayerState.Parse("""{"ApiVersion":1,"State":"Idle"}""")!;
        Assert.Equal((MasterPlayerPhase.Idle, -1, 0, 0d), (state.Phase, state.ObjectiveIndex, state.ObjectiveCount, state.IdleSeconds));
        Assert.Equal("没有在打", state.Describe());
    }

    [Fact]
    public void State_UnusableValuesAreLeftOut()
    {
        var state = MasterPlayerState.Parse("""
            {"state":"Dancing","CfcId":-5,"ObjectiveIndex":"2","ObjectiveCount":1e300,"IdleSeconds":"NaN","Reason":{"a":1},"LastRefusal":7,}
            """)!;
        Assert.Equal(MasterPlayerPhase.Unknown, state.Phase);
        Assert.Equal(0u, state.Duty);
        Assert.Equal(2, state.ObjectiveIndex);
        Assert.Equal(int.MaxValue, state.ObjectiveCount);
        Assert.Equal(0, state.IdleSeconds);
        Assert.Empty(state.Reason);
        Assert.Equal("7", state.LastRefusal);
    }

    [Fact]
    public void State_TellsWhatIsWrong()
    {
        var state = Running() with { PathfindError = "没有路", MovementError = "GreenMove 没有接受移动", LastRefusal = "距离太远" };
        Assert.Equal("正在打，寻路失败：没有路，走不了：GreenMove 没有接受移动", state.Describe());
        Assert.Equal(
            "正在打，有一会儿没有进展，寻路失败：没有路，走不了：GreenMove 没有接受移动，技能被拒绝：距离太远", (state with { IdleSeconds = 40 }).Describe());
        // The seconds do not make it new every time.
        Assert.Equal((state with { IdleSeconds = 40 }).Describe(), (state with { IdleSeconds = 41 }).Describe());
        Assert.Equal("暂停（过场或读图）", new MasterPlayerState { Phase = MasterPlayerPhase.Paused, Reason = "过场或读图" }.Describe());
    }

    [Fact]
    public void Start_TellsModeRotationAndDuty()
    {
        using var json = JsonDocument.Parse(MasterPlayerJson.Start("battle", 354));
        Assert.Equal("battle", json.RootElement.GetProperty("Mode").GetString());
        Assert.Equal("auto", json.RootElement.GetProperty("Rotation").GetString());
        Assert.Equal(354u, json.RootElement.GetProperty("CfcId").GetUInt32());
        Assert.False(json.RootElement.TryGetProperty("AllowUnsupported", out _));
    }

    // Judging ------------------------------------------------------------------------------------

    private static MasterPlayerState Running(double idle = 0) => new() { Phase = MasterPlayerPhase.Running, IdleSeconds = idle };

    /// <summary>Looks every second until something is to be done; the second it was, and what.</summary>
    private static (int Second, MasterPlayerStep Step, string Why) Until(
        MasterPlayerWatch watch, Func<int, MasterPlayerState?> state, bool busy = false, int from = 0, int limit = 600)
    {
        for (var second = from; second < limit; second++)
        {
            var (step, why) = watch.Look(state(second), busy, Start.AddSeconds(second));
            if (step is not MasterPlayerStep.GoOn)
                return (second, step, why);
        }

        return (limit, MasterPlayerStep.GoOn, string.Empty);
    }

    private static MasterPlayerWatch Watch()
    {
        var watch = new MasterPlayerWatch();
        watch.Begin(Start);
        return watch;
    }

    [Fact]
    public void Watch_AnOldStateRightAfterTheStartIsNoFailure()
    {
        Assert.Equal(MasterPlayerStep.GoOn, Until(Watch(), second => second < 2
            ? new MasterPlayerState { Phase = MasterPlayerPhase.Failed }
            : second < 4 ? new MasterPlayerState { Phase = MasterPlayerPhase.Finished } : Running()).Step);
    }

    [Fact]
    public void Watch_AFailureEndsIt()
    {
        var (_, step, why) = Until(Watch(), static _ => new MasterPlayerState { Phase = MasterPlayerPhase.Failed, Reason = "这个副本没有 BMR 模块" });
        Assert.Equal((MasterPlayerStep.GiveUp, "这个副本没有 BMR 模块"), (step, why));
    }

    [Fact]
    public void Watch_SilenceEndsItAfterAWhile()
    {
        var (second, step, why) = Until(Watch(), static second => second is > 20 and < 25 ? Running() : second < 14 ? Running() : null);
        Assert.Equal((35, MasterPlayerStep.GiveUp, "没有响应"), (second, step, why));
    }

    [Fact]
    public void Watch_IdleTooLongIsStartedAgainTwiceThenGivenUp()
    {
        var watch = Watch();
        var second = 0;
        for (var round = 0; round < MasterPlayerWatch.MaxRestarts; round++)
        {
            var begin = second;
            var (at, step, why) = Until(watch, s => Running(s - begin) with { PathfindError = "没有路" }, from: begin);
            Assert.Equal((begin + 120, MasterPlayerStep.Restart), (at, step));
            Assert.Equal("120 秒没有进展，寻路失败：没有路", why);
            second = at;
            watch.Started(Start.AddSeconds(second));
        }

        var last = second;
        Assert.Equal(MasterPlayerStep.GiveUp, Until(watch, s => Running(s - last), from: last).Step);
        // The next duty is judged by itself.
        watch.Begin(Start.AddHours(1));
        Assert.Equal(MasterPlayerStep.Restart, watch.Look(Running(130), false, Start.AddHours(1).AddSeconds(10)).Step);
    }

    [Fact]
    public void Watch_SwitchedOffInsideIsStartedAgain()
    {
        var (second, step, _) = Until(Watch(), static second => second < 10 ? Running() : new MasterPlayerState { Phase = MasterPlayerPhase.Idle });
        Assert.Equal((14, MasterPlayerStep.Restart), (second, step));
        // Leaving the duty looks the same for a moment.
        Assert.Equal(MasterPlayerStep.GoOn, Until(Watch(), static second => second is 10 or 11 ? new MasterPlayerState { Phase = MasterPlayerPhase.Finished } : Running()).Step);
    }

    [Fact]
    public void Watch_NotRecognisingTheDutyEndsIt()
    {
        var (second, step, why) = Until(Watch(), static _ => new MasterPlayerState { Phase = MasterPlayerPhase.Waiting });
        Assert.Equal((25, MasterPlayerStep.GiveUp, "没有认出这个副本"), (second, step, why));
    }

    [Fact]
    public void Watch_APauseOutsideOfScenesEndsIt()
    {
        static MasterPlayerState Paused(int second) => new() { Phase = MasterPlayerPhase.Paused, Reason = "机制库停用" };
        var (second, step, why) = Until(Watch(), Paused);
        Assert.Equal((185, MasterPlayerStep.GiveUp), (second, step));
        Assert.Contains("机制库停用", why);
        Assert.Equal(MasterPlayerStep.GoOn, Until(Watch(), Paused, busy: true).Step);
    }

    // Choosing -----------------------------------------------------------------------------------

    private static QuestSoloDutyRequest Ask(QuestSoloDutyPlugin plugin = QuestSoloDutyPlugin.Automatic) => new(Duty, plugin, true);

    [Theory]
    [InlineData(QuestSoloDutyPlugin.Automatic, true, true, "MasterPlayer")]
    [InlineData(QuestSoloDutyPlugin.Automatic, false, true, "BossMod")]
    [InlineData(QuestSoloDutyPlugin.MasterPlayer, true, true, "MasterPlayer")]
    [InlineData(QuestSoloDutyPlugin.BossMod, true, true, "BossMod")]
    public async Task Choice_FirstThatCan(QuestSoloDutyPlugin plugin, bool master, bool bossMod, string chosen)
    {
        var (solo, first, second) = Solo(master, bossMod);
        Assert.Null(await solo.WhyNotAsync(Ask(plugin), CancellationToken.None));
        Assert.Empty(first.Calls);
        Assert.Null(await solo.ArmAsync(Ask(plugin), CancellationToken.None));
        Assert.Null(await solo.EnableAsync(QuestSoloDutyAi.Battle, CancellationToken.None));
        var (on, off) = chosen == first.Name ? (first, second) : (second, first);
        Assert.Equal(["arm 354", "enable Battle"], on.Calls);
        Assert.Empty(off.Calls);
        Assert.Equal(chosen == first.Name, solo.PlaysWholeDuty);
    }

    [Theory]
    [InlineData(QuestSoloDutyPlugin.Automatic, "MasterPlayer 没有加载，BossMod 没有加载，请自己打单人任务「测试任务」")]
    [InlineData(QuestSoloDutyPlugin.MasterPlayer, "MasterPlayer 没有加载，请自己打单人任务「测试任务」")]
    [InlineData(QuestSoloDutyPlugin.BossMod, "BossMod 没有加载，请自己打单人任务「测试任务」")]
    [InlineData(QuestSoloDutyPlugin.None, "设置里选了单人副本自己打，请自己打单人任务「测试任务」")]
    public async Task Choice_NobodyIsToldWithBothNames(QuestSoloDutyPlugin plugin, string why)
    {
        var (solo, _, _) = Solo(false, false);
        Assert.Equal(why, await solo.WhyNotAsync(Ask(plugin), CancellationToken.None));
        Assert.Equal(why, await solo.ArmAsync(Ask(plugin), CancellationToken.None));
        Assert.NotNull(await solo.EnableAsync(QuestSoloDutyAi.Battle, CancellationToken.None));
        Assert.False(solo.IsPlaying);
    }

    [Fact]
    public async Task Choice_ARefusedStartGoesToTheNext()
    {
        var (solo, first, second) = Solo(true, true);
        first.ArmRefusal = "机制库总开关是关闭的";
        Assert.Null(await solo.ArmAsync(Ask(), CancellationToken.None));
        Assert.Equal(["arm 354", "disable"], first.Calls);
        Assert.Equal(["arm 354"], second.Calls);
        Assert.False(solo.PlaysWholeDuty);

        (solo, first, _) = Solo(true, false);
        first.ArmRefusal = "机制库总开关是关闭的";
        Assert.Equal(
            "MasterPlayer 机制库总开关是关闭的，BossMod 没有加载，请自己打单人任务「测试任务」", await solo.ArmAsync(Ask(), CancellationToken.None));
    }

    [Fact]
    public async Task Choice_ArmingTwiceIsOnce()
    {
        var (solo, first, _) = Solo(true, true);
        await solo.ArmAsync(Ask(), CancellationToken.None);
        await solo.ArmAsync(Ask(), CancellationToken.None);
        Assert.Equal(["arm 354"], first.Calls);
        await solo.ArmAsync(Ask() with { Duty = Duty with { Id = 355 } }, CancellationToken.None);
        Assert.Equal(["arm 354", "disable", "arm 355"], first.Calls);
    }

    [Fact]
    public async Task Playing_OnlyBetweenEnableAndTheEnd()
    {
        var (solo, first, _) = Solo(true, true);
        await solo.ArmAsync(Ask(), CancellationToken.None);
        Assert.False(solo.IsPlaying);
        await solo.EnableAsync(QuestSoloDutyAi.Battle, CancellationToken.None);
        Assert.True(solo.IsPlaying);
        await solo.PauseAsync();
        Assert.False(solo.IsPlaying);
        await solo.EnableAsync(QuestSoloDutyAi.Movement, CancellationToken.None);
        Assert.True(solo.IsPlaying);
        await solo.DisableAsync();
        await solo.DisableAsync();
        Assert.False(solo.IsPlaying);
        Assert.Equal(["arm 354", "enable Battle", "disable", "enable Movement", "disable"], first.Calls);
    }

    [Fact]
    public async Task Playing_ACutOffStartIsStopped()
    {
        var (solo, first, second) = Solo(true, true);
        first.OnArm = static () => throw new OperationCanceledException();
        await Assert.ThrowsAsync<OperationCanceledException>(() => solo.ArmAsync(Ask(), CancellationToken.None));
        await solo.DisableAsync();
        Assert.Equal(["arm 354", "disable"], first.Calls);
        Assert.Empty(second.Calls);
    }

    [Fact]
    public async Task Pulse_NamesThePlugin()
    {
        var (solo, first, _) = Solo(true, true);
        Assert.Equal(default, await solo.KeepAsync(false, CancellationToken.None));
        await solo.ArmAsync(Ask(), CancellationToken.None);
        first.Pulse = new("正在打", null);
        Assert.Equal(new QuestSoloDutyPulse("MasterPlayer：正在打", null), await solo.KeepAsync(false, CancellationToken.None));
        first.Pulse = new(null, "没有响应");
        Assert.Equal(new QuestSoloDutyPulse(null, "MasterPlayer 打不下去了：没有响应"), await solo.KeepAsync(false, CancellationToken.None));
    }

    private static (QuestSoloDuty Solo, FakePlugin MasterPlayer, FakePlugin BossMod) Solo(bool masterPlayer, bool bossMod)
    {
        var first = new FakePlugin("MasterPlayer", masterPlayer, true);
        var second = new FakePlugin("BossMod", bossMod, false);
        return (new QuestSoloDuty(new QuestStepFake(), first, second), first, second);
    }

    private sealed class FakePlugin(string name, bool available, bool whole) : IQuestSoloDutyPlugin
    {
        public List<string> Calls { get; } = [];

        public string? ArmRefusal { get; set; }

        public Action OnArm { get; set; } = static () => { };

        public QuestSoloDutyPulse Pulse { get; set; }

        public string Name => name;

        public Task<string?> WhyNotAsync(QuestSoloDutyRequest request, CancellationToken ct) => Task.FromResult(available ? null : "没有加载");

        public Task<bool> PlaysWholeDutyAsync(QuestDutyInfo duty, CancellationToken ct) => Task.FromResult(whole);

        public Task<string?> ArmAsync(QuestDutyInfo duty, CancellationToken ct)
        {
            Calls.Add($"arm {duty.Id}");
            OnArm();
            return Task.FromResult(ArmRefusal);
        }

        public Task<string?> EnableAsync(QuestSoloDutyAi mode, CancellationToken ct)
        {
            Calls.Add($"enable {mode}");
            return Task.FromResult<string?>(null);
        }

        public Task<QuestSoloDutyPulse> KeepAsync(bool busy, CancellationToken ct) => Task.FromResult(Pulse);

        public Task DisableAsync()
        {
            Calls.Add("disable");
            return Task.CompletedTask;
        }
    }
}
