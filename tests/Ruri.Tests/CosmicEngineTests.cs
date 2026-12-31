using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;
using Ruri.Cosmic.Runtime;
using Xunit;
using static Ruri.Tests.CosmicTestData;

namespace Ruri.Tests;

public sealed class CosmicEngineTests
{
    private const string MissionInfoAddon = "WKSMissionInfomation";

    private sealed class Rig
    {
        public FakeCosmicGame Game { get; } = new();
        public FakeCosmicNavigation Nav { get; } = new();
        public FakeCosmicCrafter Crafter { get; } = new();
        public FakeCosmicFisher Fisher { get; } = new();
        public FakeCosmicClock Clock { get; } = new();
        public FakeCosmicLog Log { get; } = new();
        public CosmicEngine Engine { get; }

        public Rig(params MissionInfo[] missions)
        {
            var catalog = new MissionCatalog(missions);
            var store = new CosmicConfigStore(null);
            CosmicConfigMigration.PatchForCatalog(store.Config, catalog, _ => false);
            Engine = new CosmicEngine(Game, Nav, Crafter, Fisher, store, catalog, new MissionScoreTable(), new RouteStore(null),
                new FishingSpotStore(null), Clock, Log);
            Game.Now = () => Clock.UtcNow;
        }

        /// <summary>Run frames at ~60 fps.</summary>
        public void Run(int frames, int msPerFrame = 16)
        {
            for (var i = 0; i < frames; i++)
            {
                Engine.Tick();
                Clock.Advance(TimeSpan.FromMilliseconds(msPerFrame));
            }
        }

        public void RunUntil(Func<bool> condition, int maxFrames = 600)
        {
            for (var i = 0; i < maxFrames && !condition(); i++)
            {
                Engine.Tick();
                Clock.Advance(TimeSpan.FromMilliseconds(16));
            }

            Assert.True(condition(), $"condition not reached; state {Engine.State}, step {Engine.CurrentStep}");
        }
    }

    private static MissionInfo CraftMission(ushort id = 10)
        => Mission(id, [CosmicJobs.Carpenter], rank: 2, traits: MissionTraits.Craft, products: [Recipe(1, 900, 1, new ItemAmount(1, 1))]);

    [Fact]
    public void Start_RefusedOffPlanet()
    {
        var rig = new Rig(CraftMission());
        rig.Engine.LiveEnabled = true;
        rig.Game.TerritoryId = 132;
        Assert.False(rig.Engine.Start());
        Assert.False(rig.Engine.IsRunning);
        Assert.Contains(rig.Game.Errors, e => e.Contains("宇宙探索星球"));
    }

    [Fact]
    public void Start_RefusedForNonCosmicJob()
    {
        var rig = new Rig(CraftMission());
        rig.Engine.LiveEnabled = true;
        rig.Game.JobId = 19;
        Assert.False(rig.Engine.CanStart(out var reason));
        Assert.Contains("职业", reason);
    }

    [Fact]
    public void Start_RefusedWhileLiveDisabled()
    {
        var rig = new Rig(CraftMission());
        Assert.False(rig.Engine.LiveEnabled);
        Assert.False(rig.Engine.Start());
        Assert.Equal(CosmicState.Idle, rig.Engine.State);
        Assert.Contains(rig.Game.Errors, e => e.Contains("Live"));
    }

    [Fact]
    public void Start_LevelingRefusedWithoutLevelingMissions()
    {
        var rig = new Rig(Mission(10, [9], rank: 1));
        rig.Engine.LiveEnabled = true;
        rig.Engine.Store.Config.Mode = RunMode.Leveling;
        Assert.False(rig.Engine.CanStart(out var reason));
        Assert.Contains("练级", reason);
    }

    [Fact]
    public void Start_SucceedsOnPlanetAndRefusesSecondStart()
    {
        var rig = new Rig(CraftMission());
        rig.Engine.LiveEnabled = true;
        Assert.True(rig.Engine.Start());
        Assert.Equal(CosmicState.StartCheck, rig.Engine.State);
        Assert.Equal(CosmicJobs.Carpenter, rig.Engine.SelectedJob);
        Assert.False(rig.Engine.CanStart(out var reason));
        Assert.Equal("已在运行。", reason);
    }

    [Fact]
    public void RepeatedCraftFailures_StopTheRunWithTheReason()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.Items[1] = 99;
        rig.Crafter.StartSucceeds = true;
        rig.Crafter.LastError = "Rejected: 背包已满";
        Assert.True(rig.Engine.Start());

        rig.RunUntil(() => !rig.Engine.IsRunning, 20_000);

        Assert.Equal(CosmicEngine.MaxCraftFailuresInARow, rig.Crafter.Requests.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MultipleProducts_UsesMissionCountsAndConfirmedCrafts(bool reenter)
    {
        var m = Mission(165, [CosmicJobs.Carpenter], rank: 2, traits: MissionTraits.Craft, products:
            [Recipe(36393, 48421, 1, new ItemAmount(1, 1)), Recipe(36392, 48420, 1, new ItemAmount(1, 1)),
             Recipe(36391, 48419, 1, new ItemAmount(1, 1))]);
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.Items[1] = 99;
        if (reenter)
        {
            rig.Game.MissionCounts[48421] = 2;
            rig.Game.MissionCounts[48420] = 0; // UI can lag the completed order.
        }
        rig.Crafter.StartSucceeds = true;
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Crafter.Requests.Count == (reenter ? 2 : 3), 3000);
        Assert.Equal(reenter ? new uint[] {36392, 36391} : [36393, 36392, 36391],
            rig.Crafter.Requests.Select(r => r.RecipeId));
    }

    [Fact]
    public void Reduction_OnlyReducesTheSelectedCollectableBeforeNextNode()
    {
        var m = Mission(99, [CosmicJobs.Miner], rank: 2, traits: MissionTraits.Gather | MissionTraits.Reduction);
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.JobId = CosmicJobs.Miner;
        rig.Game.ReadyAddons.UnionWith([MissionInfoAddon, "Gathering"]);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.Node = new NodeState([new NodeSlot(0, 700, 100, 0, true, true)], 4, 4);
        Assert.True(rig.Engine.Start());
        rig.Game.Conditions.Add(CosmicCondition.Gathering);
        rig.RunUntil(() => rig.Engine.CurrentStep == "节点采集");
        rig.Run(100);
        rig.Game.Conditions.Remove(CosmicCondition.Gathering);
        rig.Game.ReadyAddons.Remove("Gathering");
        rig.Run(15); // inventory update arrives after the gathering window closes
        rig.Game.Reducible.UnionWith([700, 701]);
        rig.RunUntil(() => rig.Game.Clicks.Contains((MissionInfoAddon, 36u)));
        rig.Game.ReadyAddons.Add("PurifyItemSelector");
        rig.RunUntil(() => !rig.Game.Reducible.Contains(700));
        Assert.Contains(701u, rig.Game.Reducible);
    }

    [Fact]
    public void Craft_AimsForQualityAndRecordsIt()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.Items[1] = 99;
        rig.Crafter.StartSucceeds = true;
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Crafter.Requests.Count > 0);
        // Full quality first, two partial steps below; completion only when nothing is proven.
        Assert.Equal([5000, 4250, 3000], rig.Crafter.Requests[0].QualityTargets);

        rig.Game.CurrentRank = MissionRank.Gold;
        rig.Engine.StopAfterCurrent = true;
        rig.RunUntil(() => rig.Engine.State == CosmicState.TurnIn);
        rig.Run(10);
        rig.Game.CurrentMissionId = 0;
        rig.RunUntil(() => !rig.Engine.IsRunning);
        Assert.True(Assert.Single(rig.Engine.Config.Missions[m.Id].Stats.Records).Aimed);
        Assert.False(rig.Engine.Config.Missions[m.Id].Stats.AimMax);
    }

    [Fact]
    public void CollectableTierMissingGold_TriesFullQualityNextTime()
    {
        var recipe = Recipe(1, 900, 1, new ItemAmount(1, 1)) with { QualityTierPercents = [40, 55, 70] };
        var m = Mission(10, [CosmicJobs.Carpenter], rank: 2, traits: MissionTraits.Craft, products: [recipe]);
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.Items[1] = 1;
        rig.Crafter.StartSucceeds = true;
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Crafter.Requests.Count > 0);
        Assert.Equal([3500, 2750, 2000], rig.Crafter.Requests[0].QualityTargets);

        rig.Game.Items[1] = 0;
        rig.Game.CurrentRank = MissionRank.Silver;
        rig.RunUntil(() => rig.Game.ReportCalls.Count > 0);
        rig.Game.CurrentMissionId = 0;
        rig.Run(10);
        var stats = rig.Engine.Config.Missions[m.Id].Stats;
        Assert.Equal(1, stats.Silver);
        Assert.True(stats.AimMax);
        Assert.Equal([5000, 3500, 2750, 2000], CraftQuality.Targets(recipe, TurnInGoal.Gold, CraftStrategy.Default, stats.AimMax).Select(t => t.Quality));
    }

    [Theory]
    [InlineData(MissionRank.Silver, 2)]
    [InlineData(MissionRank.None, 5)]
    public void OutOfMaterials_EndsAfterTheResultHadTimeToShow(MissionRank rank, int seconds)
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.CurrentRank = rank;
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Engine.State == CosmicState.CraftLoop);
        var since = rig.Clock.UtcNow;
        rig.RunUntil(() => rig.Game.ReportCalls.Count + rig.Game.AbandonCalls.Count > 0);
        Assert.InRange((rig.Clock.UtcNow - since).TotalSeconds, seconds, seconds + 0.5);
        Assert.Equal(rank == MissionRank.None ? 0 : 1, rig.Game.ReportCalls.Count);
    }

    [Fact]
    public void OutOfMaterials_GoldThatShowsLateIsTurnedIn()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Engine.State == CosmicState.CraftLoop);
        rig.Run(60);
        rig.Game.CurrentRank = MissionRank.Gold;
        rig.RunUntil(() => rig.Engine.State == CosmicState.TurnIn);
        Assert.Empty(rig.Game.AbandonCalls);
    }

    [Fact]
    public void GoldMission_TurnsInWithThrottledReports()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.CurrentRank = MissionRank.Silver;
        rig.Game.Items[1] = 99;
        rig.Crafter.StartSucceeds = true;
        Assert.True(rig.Engine.Start());

        // Silver with a Gold goal keeps crafting (one craft per humanised delay).
        rig.Run(1000);
        Assert.Equal(CosmicState.CraftLoop, rig.Engine.State);
        Assert.NotEmpty(rig.Crafter.Requests);
        Assert.All(rig.Crafter.Requests, r => Assert.Equal(1u, r.RecipeId));
        Assert.Empty(rig.Game.ReportCalls);

        rig.Game.CurrentRank = MissionRank.Gold;
        rig.RunUntil(() => rig.Engine.State == CosmicState.TurnIn);

        // 125 frames x 16 ms = 2 s: at most one report per 500 ms.
        rig.Run(125);
        Assert.InRange(rig.Game.ReportCalls.Count, 2, 5);
        for (var i = 1; i < rig.Game.ReportCalls.Count; i++)
            Assert.True(rig.Game.ReportCalls[i] - rig.Game.ReportCalls[i - 1] >= TimeSpan.FromMilliseconds(500));
        Assert.Empty(rig.Game.AbandonCalls);

        // Mission accepted by the game: the engine records stats and, with stop-after-current, stops.
        rig.Engine.StopAfterCurrent = true;
        rig.Game.CurrentMissionId = 0;
        rig.Game.CompletionStates[m.Id] = CompletionState.Gold;
        rig.RunUntil(() => !rig.Engine.IsRunning);
        var stats = rig.Engine.Config.Missions[m.Id].Stats;
        Assert.Equal(1, stats.Gold);
        Assert.Equal(CompletionState.Gold, rig.Engine.CompletionOf(m.Id));
        Assert.Contains("已完成当前任务", rig.Engine.LastStopReason);
    }

    [Fact]
    public void LiveDisabledMidRun_DoesNotReport()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.CurrentRank = MissionRank.Gold;
        Assert.True(rig.Engine.Start());
        rig.Engine.LiveEnabled = false;
        rig.Run(120);
        Assert.Equal(CosmicState.TurnIn, rig.Engine.State);
        Assert.Empty(rig.Game.ReportCalls);
        Assert.Contains(rig.Log.Warnings, w => w.Contains("Live"));
    }

    [Fact]
    public void TimedOutMission_AbandonsAtMostOncePerSecond()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.MissionTimedOut = true;
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Engine.State == CosmicState.Abandon);

        rig.Run(190); // ~3 s
        Assert.InRange(rig.Game.AbandonCalls.Count, 2, 4);
        for (var i = 1; i < rig.Game.AbandonCalls.Count; i++)
            Assert.True(rig.Game.AbandonCalls[i] - rig.Game.AbandonCalls[i - 1] >= TimeSpan.FromSeconds(1));
        Assert.Empty(rig.Game.ReportCalls);

        rig.Engine.StopAfterCurrent = true;
        rig.Game.CurrentMissionId = 0;
        rig.Game.MissionTimedOut = false;
        rig.RunUntil(() => !rig.Engine.IsRunning);
        Assert.Equal(1, rig.Engine.Config.Missions[m.Id].Stats.Attempts);
        Assert.Equal(0, rig.Engine.Config.Missions[m.Id].Stats.Completed);
    }

    [Fact]
    public void FailedMission_GoesToAbandonAndReportsWithRank()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.CurrentRank = MissionRank.Failed;
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Engine.State == CosmicState.Abandon);
        rig.Run(70);
        Assert.NotEmpty(rig.Game.ReportCalls);
        Assert.Empty(rig.Game.AbandonCalls);
    }

    [Fact]
    public void LeavingTerritory_StopsEngine()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.CurrentMissionId = m.Id;
        Assert.True(rig.Engine.Start());
        rig.Run(5);
        Assert.True(rig.Engine.IsRunning);

        rig.Game.TerritoryId = 132;
        rig.Run(1);
        Assert.False(rig.Engine.IsRunning);
        Assert.Equal(CosmicState.Idle, rig.Engine.State);
        Assert.Equal("离开了宇宙探索区域。", rig.Engine.LastStopReason);
    }

    [Fact]
    public void NotLoggedIn_StopsAtOnceWithTheReason()
    {
        var rig = new Rig(CraftMission());
        rig.Engine.LiveEnabled = true;
        Assert.True(rig.Engine.Start());
        rig.Game.PlayerAvailable = false;
        rig.Game.LoggedIn = false;
        rig.Run(1);
        Assert.False(rig.Engine.IsRunning);
        Assert.Equal(CosmicEngine.NotLoggedIn, rig.Engine.LastStopReason);
        Assert.False(rig.Engine.CanStart(out var reason));
        Assert.Equal(CosmicEngine.NotLoggedIn, reason);
    }

    [Fact]
    public void PlayerGoneWhileLoading_WaitsAndThenStops()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.CurrentMissionId = m.Id;
        Assert.True(rig.Engine.Start());
        rig.Game.PlayerAvailable = false;
        rig.Run(20, 1000);
        Assert.True(rig.Engine.IsRunning);
        rig.Game.PlayerAvailable = true;
        rig.Run(1);
        rig.Game.PlayerAvailable = false;
        rig.Run(20, 1000);
        Assert.True(rig.Engine.IsRunning);
        rig.Run(15, 1000);
        Assert.False(rig.Engine.IsRunning);
        Assert.Contains("不可用", rig.Engine.LastStopReason);
        Assert.NotEmpty(rig.Game.Printed);
    }

    // ---------------------------------------------------------------- bounded waits

    [Fact]
    public void Disconnected_StopsWithTheReason()
    {
        var rig = BoardRig(BasicId);
        rig.Game.AcceptMissions = false;
        Assert.True(rig.Engine.Start());
        rig.Game.ReadyAddons.Add("Dialogue");
        rig.Run(5, 1000);
        Assert.True(rig.Engine.IsRunning);
        rig.Run(5, 1000);
        Assert.Contains("断开", rig.Engine.LastStopReason);
    }

    /// <summary>Runs whole seconds until the engine stops, at most <paramref name="limit"/>.</summary>
    private static TimeSpan RunToStop(Rig rig, TimeSpan limit, Action? everySecond = null)
    {
        var since = rig.Clock.UtcNow;
        while (rig.Engine.IsRunning && rig.Clock.UtcNow - since < limit)
        {
            everySecond?.Invoke();
            rig.Run(1, 1000);
        }

        Assert.False(rig.Engine.IsRunning, $"still {rig.Engine.State} / {rig.Engine.CurrentStep}");
        Assert.NotEmpty(rig.Game.Printed);
        return rig.Clock.UtcNow - since;
    }

    [Fact]
    public void DialogueOpen_EndsTheRunAndNamesIt()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.CurrentMissionId = m.Id;
        Assert.True(rig.Engine.Start());
        rig.Game.ReadyAddons.Add("Talk");
        var took = RunToStop(rig, TimeSpan.FromMinutes(30));
        Assert.True(took <= CosmicEngine.IdleLimit + TimeSpan.FromSeconds(5), took.ToString());
        Assert.Contains("对话窗口", rig.Engine.LastStopReason);
    }

    [Fact]
    public void BagFullWhileNothingHappens_IsNamed()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.FreeBagSlots = 0;
        Assert.True(rig.Engine.Start());
        RunToStop(rig, TimeSpan.FromMinutes(30));
        Assert.Contains("背包已满", rig.Engine.LastStopReason);
    }

    [Fact]
    public void NoAcceptableMission_EndsThePick()
    {
        var rig = BoardRig(BasicId);
        rig.Game.BoardTabs[0] = [];
        Assert.True(rig.Engine.Start());
        var took = RunToStop(rig, TimeSpan.FromHours(1), () => rig.Game.Position += new System.Numerics.Vector3(5, 0, 0));
        Assert.True(took <= CosmicEngine.PickLimit + TimeSpan.FromSeconds(5), took.ToString());
        Assert.Contains("没有接到任务", rig.Engine.LastStopReason);
    }

    [Fact]
    public void WaitingForSpecialMissions_IsAllowedLongerButNotForever()
    {
        var rig = BoardRig(WeatherId);
        rig.Game.BoardTabs[1] = [];
        Assert.True(rig.Engine.Start());
        var took = RunToStop(rig, TimeSpan.FromHours(8));
        Assert.True(took > TimeSpan.FromHours(5), took.ToString());
        Assert.Contains("特殊任务", rig.Engine.LastStopReason);
    }

    [Fact]
    public void MovingWithoutProgress_EndsToo()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.Items[1] = 99;
        Assert.True(rig.Engine.Start());
        RunToStop(rig, TimeSpan.FromHours(1), () => rig.Game.Position += new System.Numerics.Vector3(5, 0, 0));
        Assert.Contains("超时", rig.Engine.LastStopReason);
    }

    [Fact]
    public void ManualModeWithoutThePlayer_Ends()
    {
        var rig = new Rig(CraftMission());
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = 777;
        Assert.True(rig.Engine.Start());
        var took = RunToStop(rig, TimeSpan.FromHours(1));
        Assert.True(took > TimeSpan.FromMinutes(29), took.ToString());
        Assert.Contains("手动模式", rig.Engine.LastStopReason);
    }

    [Fact]
    public void TurnInThatNeverEnds_StopsWithTheReason()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.CurrentRank = MissionRank.Gold;
        Assert.True(rig.Engine.Start());
        RunToStop(rig, TimeSpan.FromHours(1), () => rig.Game.Position += new System.Numerics.Vector3(5, 0, 0));
        Assert.Contains("交付", rig.Engine.LastStopReason);
    }

    // ---------------------------------------------------------------- synthesis left open

    private static Rig LeftoverRig(MissionInfo m)
    {
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Engine.Config.Safety.AcceptDelay = false;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.Items[1] = 1;
        rig.Crafter.StartSucceeds = true;
        // The first craft fails and leaves its synthesis open with the materials in it.
        rig.Crafter.OnStart = _ =>
        {
            rig.Game.Items[1] = 0;
            rig.Game.Conditions.Add(CosmicCondition.Crafting);
            rig.Crafter.LastError = "Rejected: 求解失败";
        };
        return rig;
    }

    [Fact]
    public void FailedCraftLeftOpen_IsFinishedForCompletionOnly()
    {
        var m = CraftMission();
        var rig = LeftoverRig(m);
        var fail = rig.Crafter.OnStart!;
        rig.Crafter.OnStart = request =>
        {
            fail(request);
            if (rig.Crafter.Requests.Count < 2)
                return;
            rig.Game.Conditions.Clear();
            rig.Crafter.LastError = null;
            rig.Game.CurrentRank = MissionRank.Gold;
        };
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Game.ReportCalls.Count > 0, 5000);
        Assert.Equal(2, rig.Crafter.Requests.Count);
        Assert.Empty(rig.Crafter.Requests[1].QualityTargets);
        Assert.Equal(0, rig.Game.QuitSynthesisCalls);
    }

    [Fact]
    public void FailedCraftThatCannotBeFinished_IsQuitOnceAndAbandoned()
    {
        var m = CraftMission();
        var rig = LeftoverRig(m);
        rig.Game.OnQuitSynthesis = () =>
        {
            rig.Game.ReadyAddons.Add("SelectYesno");
            rig.Game.AddonStrings[("SelectYesno", 0)] = "确定要中止制作作业吗？";
        };
        rig.Game.OnYesno = () =>
        {
            rig.Game.ReadyAddons.Remove("SelectYesno");
            rig.Game.Conditions.Clear();
        };
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Game.AbandonCalls.Count > 0, 5000);
        Assert.Equal(2, rig.Crafter.Requests.Count);
        Assert.Equal(1, rig.Game.QuitSynthesisCalls);
        Assert.Equal([true], rig.Game.YesnoAnswers);
    }

    [Fact]
    public void SynthesisThatCannotBeQuit_StopsWithoutAnsweringForeignPrompts()
    {
        var m = CraftMission();
        var rig = LeftoverRig(m);
        rig.Game.OnQuitSynthesis = () =>
        {
            rig.Game.ReadyAddons.Add("SelectYesno");
            rig.Game.AddonStrings[("SelectYesno", 0)] = "要中止当前任务吗？";
        };
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => !rig.Engine.IsRunning, 8000);
        Assert.Equal(1, rig.Game.QuitSynthesisCalls);
        Assert.Empty(rig.Game.YesnoAnswers);
        Assert.Contains("中止不了", rig.Engine.LastStopReason);
        Assert.Empty(rig.Game.AbandonCalls);
    }

    [Fact]
    public void AbandonWithASynthesisOpen_QuitsItFirst()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = m.Id;
        rig.Game.MissionTimedOut = true;
        rig.Game.Conditions.Add(CosmicCondition.Crafting);
        rig.Game.OnQuitSynthesis = () => rig.Game.Conditions.Clear();
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Game.AbandonCalls.Count > 0, 2000);
        Assert.Equal(1, rig.Game.QuitSynthesisCalls);
        Assert.Empty(rig.Crafter.Requests);
    }

    [Fact]
    public void LingeringCraftState_IsNotTakenForALeftover()
    {
        var m = CraftMission();
        var rig = LeftoverRig(m);
        rig.Crafter.OnStart = _ => rig.Game.Conditions.Add(CosmicCondition.Crafting);
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Crafter.Requests.Count == 1, 2000);
        rig.Run(120);
        rig.Game.Conditions.Clear();
        rig.Game.Items[1] = 0;
        rig.RunUntil(() => rig.Game.AbandonCalls.Count > 0, 2000);
        Assert.Single(rig.Crafter.Requests);
        Assert.Equal(0, rig.Game.QuitSynthesisCalls);
    }

    [Theory]
    [InlineData("确定要中止制作作业吗？", true)]
    [InlineData("要取消制作吗？", true)]
    [InlineData("中止会导致当前执行的任务失败。\n要中止当前任务吗？", false)]
    [InlineData("确定要制作吗？", false)]
    [InlineData("没有发现该套装中主手上的旧工具。要用适合同职业的新工具替换该装备吗？", false)]
    [InlineData(null, false)]
    public void SynthesisQuitPrompt_IsRecognisedByItsWords(string? text, bool expected)
        => Assert.Equal(expected, SynthesisQuitPrompt.Matches(text));

    // ---------------------------------------------------------------- run overrides

    [Fact]
    public void RunOverrides_ApplyToTheRunAndNeverReachTheStore()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ruri-cosmic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "cosmic.json");
            var store = new CosmicConfigStore(path);
            store.Config.Mode = RunMode.Standard;
            store.Config.StylistAfterResearch = true;
            store.Config.Characters[1] = new CharacterOverrides { SwitchJobForResearch = false, ResearchCombatJob = 19 };
            var m = CraftMission();
            var catalog = new MissionCatalog([m]);
            CosmicConfigMigration.PatchForCatalog(store.Config, catalog, _ => false);
            var game = new FakeCosmicGame();
            var clock = new FakeCosmicClock();
            var engine = new CosmicEngine(game, new FakeCosmicNavigation(), new FakeCosmicCrafter(), new FakeCosmicFisher(), store, catalog,
                new MissionScoreTable(), new RouteStore(null), new FishingSpotStore(null), clock, new FakeCosmicLog())
            {
                LiveEnabled = true,
                RunOverrides = new CosmicRunOverrides(RunMode.Research, true, false, true, 21),
            };

            Assert.True(engine.Start());
            Assert.Equal(RunMode.Research, engine.ActiveMode);
            Assert.Equal(RunMode.Research, engine.EffectiveMode);
            Assert.True(engine.EffectiveAutoResearchTurnIn);
            Assert.True(engine.Effective is { SwitchJobForResearch: true, ResearchCombatJob: 21, StylistAfterResearch: false });

            store.MarkDirty(clock.UtcNow);
            clock.Advance(TimeSpan.FromSeconds(2));
            engine.Tick();
            Assert.False(store.IsDirty);
            var saved = CosmicConfigStore.Load(path);
            Assert.Equal(RunMode.Standard, saved.Mode);
            Assert.False(saved.AutoResearchTurnIn);
            Assert.False(saved.SwitchJobForResearch);
            Assert.True(saved.StylistAfterResearch);
            Assert.Equal(0, saved.ResearchCombatJob);

            engine.RunOverrides = null;
            Assert.Equal(RunMode.Standard, engine.EffectiveMode);
            Assert.True(engine.Effective is { SwitchJobForResearch: false, ResearchCombatJob: 19, StylistAfterResearch: true });
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RunOverrides_TurnInAppliesToStopChecksAndHub()
    {
        var research = new ResearchInfo(CosmicJobs.Carpenter, 1, 2, [new ResearchXp(1, 10, 10, 20)]);
        var cfg = new CosmicConfiguration { Stop = { ResearchComplete = true } };
        var facts = new PlayerFacts
        {
            TerritoryId = Sinus,
            JobLevel = _ => 100,
            ClassScore = _ => 0,
            Mastery = _ => 0,
            Research = _ => research,
            Completion = _ => CompletionState.None,
        };
        var catalog = new MissionCatalog([CraftMission()]);
        Assert.Equal(StopCheck.Stop, StopConditions.Check(cfg, CosmicJobs.Carpenter, facts, catalog).Check);
        Assert.Equal(StopCheck.Pass, StopConditions.Check(cfg, CosmicJobs.Carpenter, facts, catalog, autoResearchTurnIn: true).Check);
    }

    // ---------------------------------------------------------------- job switch

    [Fact]
    public void JobSwitch_LeavesThePromptToTheHandlerWhileItIsArmed()
    {
        var rig = BoardRig(OtherJobWeatherId);
        rig.Game.GearsetPromptHandled = true;
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Engine.CurrentStep == "切换职业");
        rig.Game.ReadyAddons.Add("SelectYesno");
        rig.Game.AddonStrings[("SelectYesno", 0)] = "没有发现该套装中主手上的旧工具。要用适合同职业的新工具替换该装备吗？";
        rig.Run(300);
        Assert.Empty(rig.Game.YesnoAnswers);
        rig.Game.GearsetPromptHandled = false;
        rig.Run(60);
        Assert.Single(rig.Game.YesnoAnswers);
    }

    [Fact]
    public void JobSwitch_ForeignPromptEndsTheRunAfterABoundedWait()
    {
        var rig = BoardRig(OtherJobWeatherId);
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Engine.CurrentStep == "切换职业");
        rig.Game.ReadyAddons.Add("SelectYesno");
        rig.Game.AddonStrings[("SelectYesno", 0)] = "要丢弃新工具吗？";
        var took = RunToStop(rig, TimeSpan.FromMinutes(5));
        Assert.True(took <= CosmicEngine.ForeignPromptLimit + TimeSpan.FromSeconds(3), took.ToString());
        Assert.Contains("要丢弃新工具吗", rig.Engine.LastStopReason);
        Assert.Empty(rig.Game.YesnoAnswers);
    }

    [Fact]
    public void JobSwitch_ThatNeverHappensEndsTheRun()
    {
        var rig = BoardRig(OtherJobWeatherId);
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Engine.CurrentStep == "切换职业");
        var took = RunToStop(rig, TimeSpan.FromMinutes(5));
        Assert.True(took <= CosmicEngine.JobSwitchLimit + TimeSpan.FromSeconds(3), took.ToString());
        Assert.Contains("切换到", rig.Engine.LastStopReason);
    }

    // ---------------------------------------------------------------- tool mastery tab

    [Fact]
    public void ResearchMode_LeavesToolMasteryMissionsOut()
    {
        var master = Mission(60, [CosmicJobs.Carpenter], rank: 6, traits: MissionTraits.Craft | MissionTraits.Master);
        var normal = CraftMission(BasicId);
        var cfg = ConfigWith([master, normal], master.Id, normal.Id);
        var catalog = new MissionCatalog([master, normal]);
        Assert.False(MissionSelector.BuildPool(Input(catalog, cfg, RunMode.Research)).Contains(master.Id));
        Assert.True(MissionSelector.BuildPool(Input(catalog, cfg)).Contains(master.Id));
    }

    [Fact]
    public void MasterTabThatDoesNotExist_IsTriedOncePerRun()
    {
        var master = Mission(60, [CosmicJobs.Carpenter], rank: 6, traits: MissionTraits.Craft | MissionTraits.Master);
        var rig = new Rig(CraftMission(BasicId), master);
        rig.Engine.LiveEnabled = true;
        rig.Engine.Config.Missions[master.Id].Enabled = true;
        rig.Game.MissionAgentActive = true;
        rig.Game.BoardAvailable = true;
        rig.Game.ReadyAddons.Add(FakeCosmicGame.BoardAddon);
        rig.Game.BoardTabs[0] = [BasicId];
        rig.Game.DeadBoardTabs.Add(3);
        int Clicks() => rig.Game.Clicks.Count(c => c == (FakeCosmicGame.BoardAddon, 20u));
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Log.Infos.Any(i => i.Contains("没有工具精通分页")), 2000);
        var clicks = Clicks();
        Assert.True(clicks is > 0 and <= 12, clicks.ToString());
        rig.Run(3000);
        Assert.Equal(clicks, Clicks());
        Assert.True(rig.Engine.IsRunning);
    }

    [Fact]
    public void Tracker_ClosedWindowForgetsTheListsAndKeepsItsOwnCopy()
    {
        var tracker = new BoardTabTracker();
        var context = new BoardContext(true, 8, 8, Sinus, 0);
        var rows = new List<ushort> { BasicId };
        tracker.Observe(0, context, 0, 1, rows);
        tracker.Observe(400, context, 0, 1, rows);
        rows.Clear();
        Assert.Equal([BasicId], tracker.List(0, 400, 1000));

        tracker.WindowClosed();
        Assert.Equal(long.MaxValue, tracker.AgeMs(0, 500));
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
            tracker.WindowClosed();
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }

    [Fact]
    public void UnknownCurrentMission_SwitchesToManual()
    {
        var rig = new Rig(CraftMission());
        rig.Engine.LiveEnabled = true;
        rig.Game.ReadyAddons.Add(MissionInfoAddon);
        rig.Game.CurrentMissionId = 777;
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Engine.State == CosmicState.Manual);
        rig.Run(30);
        Assert.Equal(CosmicState.Manual, rig.Engine.State);
        Assert.Empty(rig.Game.ReportCalls);
    }

    [Fact]
    public void EmptyPool_StopsWithMessage()
    {
        var rig = new Rig(CraftMission());
        rig.Engine.LiveEnabled = true;
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => !rig.Engine.IsRunning);
        Assert.Equal("没有符合当前模式和职业的任务。", rig.Engine.LastStopReason);
        Assert.Equal(0, rig.Game.InitiateCalls);
    }

    [Fact]
    public void StopConditionMet_StopsAtStartCheck()
    {
        var rig = new Rig(CraftMission());
        rig.Engine.LiveEnabled = true;
        rig.Engine.Store.Config.Stop.Level = true;
        rig.Engine.Store.Config.Stop.LevelTarget = 100;
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => !rig.Engine.IsRunning);
        Assert.Contains("100", rig.Engine.LastStopReason);
        Assert.Contains(rig.Game.Printed, p => p.Contains("100"));
    }

    [Fact]
    public void IdleTick_RefreshesCompletionOnPlanet()
    {
        var m = CraftMission();
        var rig = new Rig(m);
        rig.Game.CompletionStates[m.Id] = CompletionState.Completed;
        rig.Run(1);
        Assert.Equal(CompletionState.Completed, rig.Engine.CompletionOf(m.Id));
        Assert.False(rig.Engine.IsRunning);
    }

    // ---------------------------------------------------------------- mission board

    private const ushort BasicId = 10;
    private const ushort WeatherId = 20;
    private const ushort AlertId = 30;
    private const ushort OtherJobWeatherId = 40;

    private static MissionInfo[] BoardMissions() =>
    [
        CraftMission(BasicId),
        Mission(WeatherId, [CosmicJobs.Carpenter], rank: 2, traits: MissionTraits.Craft | MissionTraits.WeatherBound),
        Mission(AlertId, [CosmicJobs.Carpenter], rank: 1, traits: MissionTraits.Craft | MissionTraits.Critical),
        Mission(OtherJobWeatherId, [9], rank: 2, traits: MissionTraits.Craft | MissionTraits.WeatherBound),
    ];

    /// <summary>The board window is open and shows basic, provisional and critical lists; the missions given are ticked.</summary>
    private static Rig BoardRig(params ushort[] enabled)
    {
        var rig = new Rig(BoardMissions());
        rig.Engine.LiveEnabled = true;
        rig.Engine.Config.Safety.AcceptDelay = false;
        rig.Engine.Config.ProvisionalAllJobs = true;
        foreach (var id in enabled)
            rig.Engine.Config.Missions[id].Enabled = true;
        rig.Game.MissionAgentActive = true;
        rig.Game.BoardAvailable = true;
        rig.Game.ReadyAddons.Add(FakeCosmicGame.BoardAddon);
        rig.Game.BoardTabs[0] = [BasicId];
        rig.Game.BoardTabs[1] = [WeatherId, OtherJobWeatherId];
        rig.Game.BoardTabs[2] = [AlertId];
        rig.Game.StaleRowsFor = TimeSpan.FromMilliseconds(100);
        rig.Game.AcceptMissions = true;
        return rig;
    }

    private static void RunUntilPicking(Rig rig)
    {
        Assert.True(rig.Engine.Start());
        rig.RunUntil(() => rig.Engine.State == CosmicState.PickMission);
    }

    [Fact]
    public void Board_AcceptsFromEveryTabInUnderTwoSeconds()
    {
        foreach (var id in new[] { BasicId, WeatherId, AlertId })
        {
            var rig = BoardRig(id);
            RunUntilPicking(rig);
            var since = rig.Clock.UtcNow;
            rig.RunUntil(() => rig.Game.InitiateCalls > 0);
            Assert.Equal(id, Assert.Single(rig.Game.Initiated));
            Assert.True(rig.Clock.UtcNow - since < TimeSpan.FromSeconds(2.5), $"{id}: {rig.Clock.UtcNow - since}");
        }
    }

    [Fact]
    public void Board_ResearchPickReadsAllThreeTabsInUnderTwoSeconds_WithoutAnAlert()
    {
        var rig = BoardRig();
        rig.Game.BoardTabs[2] = [];
        rig.Engine.Config.Mode = RunMode.Research;
        RunUntilPicking(rig);
        var since = rig.Clock.UtcNow;
        rig.RunUntil(() => rig.Log.Infos.Any(i => i.StartsWith("任务板：")));
        Assert.True(rig.Clock.UtcNow - since < TimeSpan.FromSeconds(2), (rig.Clock.UtcNow - since).ToString());
        Assert.Contains("基础 1，临时 2，紧急 0", rig.Log.Infos.First(i => i.StartsWith("任务板：")));
    }

    [Fact]
    public void Board_StaleRowsUnderANewTabIndexAreNotRecorded()
    {
        var rig = BoardRig(WeatherId);
        rig.Game.StaleRowsFor = TimeSpan.FromMilliseconds(250);
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Game.InitiateCalls > 0);
        Assert.Equal(WeatherId, rig.Game.Initiated[0]);
        Assert.DoesNotContain(rig.Log.Infos, i => i.Contains("剔除"));
    }

    [Fact]
    public void Board_ListThatStaysStaleIsDroppedByCatalogFlagsAndTheVisitStillEnds()
    {
        var rig = BoardRig(BasicId);
        rig.Game.BoardTabs[1] = [BasicId];
        rig.Game.BoardTabs[2] = [BasicId, 999];
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Game.InitiateCalls > 0, 1200);
        Assert.Equal(BasicId, rig.Game.Initiated[0]);
        Assert.Contains(rig.Log.Infos, i => i.Contains("临时 0") && i.Contains("剔除"));
        Assert.DoesNotContain(rig.Log.Infos, i => i.StartsWith("任务板：") && !i.Contains("临时 0，紧急 0"));
    }

    [Fact]
    public void Board_LateRealListReplacesALongStaleOne()
    {
        var rig = BoardRig(WeatherId);
        rig.Game.StaleRowsFor = TimeSpan.FromMilliseconds(700);
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Game.InitiateCalls > 0, 1200);
        Assert.Equal(WeatherId, rig.Game.Initiated[0]);
    }

    [Fact]
    public void Board_TabThatNeverComesUpIsGivenUp()
    {
        var rig = BoardRig(BasicId);
        rig.Game.DeadBoardTabs.Add(1);
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Game.InitiateCalls > 0, 1200);
        Assert.Equal(BasicId, rig.Game.Initiated[0]);
        Assert.Equal(12, rig.Game.Clicks.Count(c => c == (FakeCosmicGame.BoardAddon, 18u)));
    }

    [Fact]
    public void Board_AllTabsEmptyStillEnds()
    {
        var rig = BoardRig(BasicId);
        rig.Game.BoardTabs.Clear();
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Engine.CurrentStep == "等待任务板刷新", 1200);
        Assert.Equal(0, rig.Game.InitiateCalls);
    }

    [Fact]
    public void Board_JobIsSetOncePerCheckAndAgainOnlyWhenItChanges()
    {
        var rig = BoardRig();
        rig.Engine.Config.Mode = RunMode.Research;
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Game.Clicks.Contains((FakeCosmicGame.BoardAddon, 18u)));
        // One from opening the board, one from the start of the check.
        Assert.Equal(2, rig.Game.SetBoardJobCalls.Count);
        rig.Run(10);
        Assert.Equal(2, rig.Game.SetBoardJobCalls.Count);

        rig.Game.BoardJob = 9;
        rig.Run(1);
        Assert.Equal(3, rig.Game.SetBoardJobCalls.Count);
        Assert.Equal(CosmicJobs.Carpenter, rig.Game.BoardJob);
        rig.Run(5);
        Assert.Equal(3, rig.Game.SetBoardJobCalls.Count);
    }

    [Fact]
    public void Board_JobSwitchBeforeAcceptReadsTheTabAgain()
    {
        var rig = BoardRig(OtherJobWeatherId);
        rig.Game.EquipWorks = true;
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Game.JobId == 9);
        Assert.Equal(0, rig.Game.InitiateCalls);
        var switched = rig.Clock.UtcNow;
        rig.RunUntil(() => rig.Game.InitiateCalls > 0);
        Assert.Equal(OtherJobWeatherId, rig.Game.Initiated[0]);
        Assert.True(rig.Clock.UtcNow - switched >= TimeSpan.FromMilliseconds(BoardTabTracker.SettleMs));
    }

    [Fact]
    public void Board_MissionGoneAfterTheJobSwitchIsNotInitiated()
    {
        var rig = BoardRig(OtherJobWeatherId);
        rig.Game.EquipWorks = true;
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Game.JobId == 9);
        rig.Game.BoardTabs[1] = [WeatherId];
        rig.RunUntil(() => rig.Log.Warnings.Any(w => w.Contains("任务板上没有找到")));
        Assert.Equal(0, rig.Game.InitiateCalls);
    }

    [Fact]
    public void Board_ListsAreForgottenAfterAccepting()
    {
        var rig = BoardRig(BasicId);
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Game.InitiateCalls > 0);
        var cleared = rig.Game.ClearBoardsCalls;
        rig.Run(1);
        Assert.True(rig.Game.ClearBoardsCalls > cleared);
        Assert.False(rig.Game.ReadBoards(false).Any(BasicId));
    }

    [Theory]
    [InlineData("window")]
    [InlineData("job")]
    [InlineData("board-job")]
    [InlineData("territory")]
    [InlineData("mission")]
    [InlineData("gap")]
    public void Tracker_ForgetsListsWhenWhatTheyDependOnChanges(string what)
    {
        var tracker = new BoardTabTracker();
        var context = new BoardContext(true, 8, 8, Sinus, 0);
        tracker.Observe(1_000, context, 0, 1, [BasicId]);
        tracker.Observe(1_299, context, 0, 1, [BasicId]);
        Assert.Equal(long.MaxValue, tracker.AgeMs(0, 1_299));
        tracker.Observe(1_300, context, 0, 1, [BasicId]);
        Assert.Equal(0, tracker.AgeMs(0, 1_300));
        Assert.Equal(BasicId, Assert.Single(tracker.List(0, 1_300, 1_000)));

        var now = what == "gap" ? 1_300 + BoardTabTracker.MaxGapMs + 1 : 1_316;
        context = what switch
        {
            "window" => context with { WindowOpen = false },
            "job" => context with { Job = 9 },
            "board-job" => context with { BoardJob = 9 },
            "territory" => context with { TerritoryId = Phaenna },
            "mission" => context with { MissionId = BasicId },
            _ => context,
        };
        tracker.Observe(now, context, context.WindowOpen ? 0 : -1, 1, [BasicId]);
        Assert.Equal(long.MaxValue, tracker.AgeMs(0, now));
        Assert.Empty(tracker.List(0, now, 30_000));
    }

    [Fact]
    public void Tracker_EmptyListCountsOnlyOnceTheWindowHasShownRows()
    {
        var tracker = new BoardTabTracker();
        var context = new BoardContext(true, 8, 8, Sinus, 0);
        for (var t = 0; t <= 1_500; t += 100)
            tracker.Observe(t, context, 2, 0, []);
        Assert.Equal(long.MaxValue, tracker.AgeMs(2, 1_500));

        tracker.Observe(1_600, context, 0, 1, [BasicId]);
        tracker.Observe(1_700, context, 2, 0, []);
        tracker.Observe(1_700 + BoardTabTracker.SettleMs, context, 2, 0, []);
        Assert.Equal(long.MaxValue, tracker.AgeMs(2, 2_000));
        tracker.Observe(1_700 + BoardTabTracker.EmptySettleMs, context, 2, 0, []);
        Assert.Equal(0, tracker.AgeMs(2, 1_700 + BoardTabTracker.EmptySettleMs));
    }

    [Fact]
    public void Tracker_ChangingRowsRestartTheWait()
    {
        var tracker = new BoardTabTracker();
        var context = new BoardContext(true, 8, 8, Sinus, 0);
        tracker.Observe(0, context, 1, 2, [1, 2]);
        tracker.Observe(250, context, 1, 3, [1, 2]);
        tracker.Observe(500, context, 1, 3, [1, 3]);
        tracker.Observe(799, context, 1, 3, [1, 3]);
        Assert.Equal(long.MaxValue, tracker.AgeMs(1, 799));
        tracker.Observe(800, context, 1, 3, [1, 3]);
        Assert.Equal(0, tracker.AgeMs(1, 800));
    }

    [Theory]
    [InlineData("没有发现该套装中主手上的旧工具。要用适合同职业的新工具替换该装备吗？", true)]
    [InlineData("要丢弃新工具吗？", false)]
    [InlineData(null, false)]
    public void JobSwitch_AnswersOnlyTheGearsetReplacePrompt(string? text, bool answered)
    {
        var rig = BoardRig(OtherJobWeatherId);
        RunUntilPicking(rig);
        rig.RunUntil(() => rig.Engine.CurrentStep == "切换职业");
        rig.Game.ReadyAddons.Add("SelectYesno");
        if (text != null)
            rig.Game.AddonStrings[("SelectYesno", 0)] = text;
        var equips = rig.Game.EquipCalls;
        rig.Run(120);
        Assert.Equal(answered, rig.Game.YesnoAnswers.Count > 0);
        Assert.All(rig.Game.YesnoAnswers, Assert.True);
        Assert.Equal(equips, rig.Game.EquipCalls);
        Assert.Equal(!answered, rig.Log.Warnings.Any(w => w.Contains("与换装无关")));
    }
}
