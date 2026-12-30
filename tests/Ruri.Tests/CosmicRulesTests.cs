using Ruri.Cosmic.Config;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;
using Xunit;
using static Ruri.Tests.CosmicTestData;

namespace Ruri.Tests;

public sealed class CosmicRulesTests
{
    private const byte Crp = CosmicJobs.Carpenter;

    private static ScoreVerdict Decide(MissionInfo m, MissionRank rank, uint score = 0, bool timedOut = false, TurnInGoal goal = TurnInGoal.Gold,
        RunMode mode = RunMode.Standard, Func<uint, int>? held = null, int visited = 0, bool gathering = false, bool executing = false,
        Action<MissionSettings>? edit = null)
    {
        var settings = new MissionSettings { Goal = goal };
        edit?.Invoke(settings);
        return TurnInRules.Decide(new ScoreInput
        {
            Mission = m,
            Settings = settings,
            Rank = rank,
            Score = score,
            TimedOut = timedOut,
            Mode = mode,
            Held = held ?? (_ => 0),
            VisitedNodes = visited,
            Gathering = gathering,
            ExecutingGatherAction = executing,
        });
    }

    // ------------------------------------------------------------ turn-in matrix

    [Fact]
    public void Decide_FailedAlwaysAbandons()
    {
        Assert.Equal(ScoreVerdict.Abandon, Decide(Mission(1, [Crp]), MissionRank.Failed));
        Assert.Equal(ScoreVerdict.Abandon, Decide(Mission(1, [16, Crp]), MissionRank.Failed));
        Assert.Equal(ScoreVerdict.Abandon, Decide(Mission(1, [Crp], traits: MissionTraits.Critical, bronze: 1), MissionRank.Failed, score: 99));
    }

    [Fact]
    public void Decide_CriticalCraftComparesScoreWithBronze()
    {
        var m = Mission(1, [Crp], traits: MissionTraits.Critical, bronze: 100);
        Assert.Equal(ScoreVerdict.Continue, Decide(m, MissionRank.None, score: 99));
        Assert.Equal(ScoreVerdict.TurnIn, Decide(m, MissionRank.None, score: 100));

        var noBronze = Mission(2, [Crp], traits: MissionTraits.Critical);
        Assert.Equal(ScoreVerdict.Continue, Decide(noBronze, MissionRank.None));
        Assert.Equal(ScoreVerdict.TurnIn, Decide(noBronze, MissionRank.Bronze));
    }

    [Fact]
    public void Decide_CriticalGatherNeedsMinimums()
    {
        var m = Mission(1, [16], traits: MissionTraits.Critical, gatherMinimums: [new(500, 3), new(501, 1)]);
        Assert.Equal(ScoreVerdict.Continue, Decide(m, MissionRank.None, held: Held((500, 2), (501, 1))));
        Assert.Equal(ScoreVerdict.Continue, Decide(m, MissionRank.Gold, held: Held((500, 3))));
        Assert.Equal(ScoreVerdict.TurnIn, Decide(m, MissionRank.None, held: Held((500, 3), (501, 1))));
    }

    [Fact]
    public void Decide_NoRankContinues()
    {
        Assert.Equal(ScoreVerdict.Continue, Decide(Mission(1, [Crp]), MissionRank.None));
        Assert.Equal(ScoreVerdict.Continue, Decide(Mission(1, [16], traits: MissionTraits.TimeScored), MissionRank.None));
        Assert.Equal(ScoreVerdict.Continue, Decide(Mission(1, [Crp]), MissionRank.None, timedOut: true));
    }

    [Fact]
    public void Decide_TimeScoredTurnsInOnAnyRank()
        => Assert.Equal(ScoreVerdict.TurnIn, Decide(Mission(1, [16], traits: MissionTraits.TimeScored), MissionRank.Bronze));

    [Fact]
    public void Decide_TimedOutWithRankTurnsIn()
        => Assert.Equal(ScoreVerdict.TurnIn, Decide(Mission(1, [Crp]), MissionRank.Bronze, timedOut: true));

    [Fact]
    public void Decide_LevelingTurnsInAtBronze()
    {
        Assert.Equal(ScoreVerdict.TurnIn, Decide(Mission(1, [Crp]), MissionRank.Bronze, mode: RunMode.Leveling));
        Assert.Equal(ScoreVerdict.Continue, Decide(Mission(1, [Crp]), MissionRank.Bronze, mode: RunMode.Standard));
    }

    [Fact]
    public void Decide_LimitedNodesTurnInAfterEightVisits()
    {
        var m = Mission(1, [16], traits: MissionTraits.LimitedNodes);
        Assert.Equal(ScoreVerdict.TurnIn, Decide(m, MissionRank.Bronze, visited: 8));
        Assert.Equal(ScoreVerdict.Continue, Decide(m, MissionRank.Bronze, visited: 8, gathering: true));
        Assert.Equal(ScoreVerdict.Continue, Decide(m, MissionRank.Bronze, visited: 7));
        // Only land gatherers count nodes.
        Assert.Equal(ScoreVerdict.Continue, Decide(Mission(2, [18], traits: MissionTraits.LimitedNodes), MissionRank.Bronze, visited: 8));
    }

    [Theory]
    [InlineData(TurnInGoal.Gold, MissionRank.Gold, ScoreVerdict.TurnIn)]
    [InlineData(TurnInGoal.Gold, MissionRank.Silver, ScoreVerdict.Continue)]
    [InlineData(TurnInGoal.Silver, MissionRank.Silver, ScoreVerdict.TurnIn)]
    [InlineData(TurnInGoal.Silver, MissionRank.Gold, ScoreVerdict.TurnIn)]
    [InlineData(TurnInGoal.Silver, MissionRank.Bronze, ScoreVerdict.Continue)]
    [InlineData(TurnInGoal.Bronze, MissionRank.Bronze, ScoreVerdict.TurnIn)]
    public void Decide_Goals(TurnInGoal goal, MissionRank rank, ScoreVerdict expected)
        => Assert.Equal(expected, Decide(Mission(1, [Crp]), rank, goal: goal));

    [Fact]
    public void Decide_MasterGoals()
    {
        var product = Recipe(1, 900, 1);
        var m = Mission(1, [Crp], rank: 6, traits: MissionTraits.Master, products: [product]);

        Assert.Equal(ScoreVerdict.Continue, Decide(m, MissionRank.Silver, goal: TurnInGoal.MasterGold));
        Assert.Equal(ScoreVerdict.TurnIn, Decide(m, MissionRank.Gold, goal: TurnInGoal.MasterGold));

        Assert.Equal(ScoreVerdict.Continue, Decide(m, MissionRank.Gold, score: 999, goal: TurnInGoal.MasterScore));
        Assert.Equal(ScoreVerdict.TurnIn, Decide(m, MissionRank.Gold, score: 1000, goal: TurnInGoal.MasterScore));
        Assert.Equal(ScoreVerdict.TurnIn, Decide(m, MissionRank.Gold, score: 200, goal: TurnInGoal.MasterScore, edit: s => s.MasterScoreTarget = 200));
        Assert.Equal(ScoreVerdict.Continue, Decide(m, MissionRank.Silver, score: 5000, goal: TurnInGoal.MasterScore));

        Assert.Equal(ScoreVerdict.Continue, Decide(m, MissionRank.Gold, goal: TurnInGoal.MasterTimer));
        Assert.Equal(ScoreVerdict.TurnIn, Decide(m, MissionRank.Gold, timedOut: true, goal: TurnInGoal.MasterTimer));

        Assert.Equal(ScoreVerdict.Continue, Decide(m, MissionRank.Gold, goal: TurnInGoal.MasterCraftCount, held: Held((900, 5))));
        Assert.Equal(ScoreVerdict.TurnIn, Decide(m, MissionRank.Gold, goal: TurnInGoal.MasterCraftCount, held: Held((900, 6))));
    }

    [Fact]
    public void Decide_DualClassTimeoutAbandonsThenGoals()
    {
        var m = Mission(1, [16, Crp], traits: MissionTraits.DualClass | MissionTraits.TimeScored);
        Assert.Equal(ScoreVerdict.Abandon, Decide(m, MissionRank.Gold, timedOut: true));
        Assert.Equal(ScoreVerdict.TurnIn, Decide(m, MissionRank.Gold));
        Assert.Equal(ScoreVerdict.Continue, Decide(m, MissionRank.Silver));
        Assert.Equal(ScoreVerdict.TurnIn, Decide(m, MissionRank.Silver, goal: TurnInGoal.Silver));
        Assert.Equal(ScoreVerdict.Continue, Decide(m, MissionRank.None, executing: true));
    }

    [Fact]
    public void Decide_FishingDecidedByMissionJobs()
    {
        // Fisher job + time scored: turn in as soon as there is a rank.
        Assert.Equal(ScoreVerdict.TurnIn, Decide(Mission(1, [18], traits: MissionTraits.Fish | MissionTraits.TimeScored), MissionRank.Bronze));
        // A land-gather mission waits while a gathering action is executing; a fisher mission does not.
        Assert.Equal(ScoreVerdict.Wait, Decide(Mission(2, [16], traits: MissionTraits.Fish), MissionRank.Gold, executing: true));
        Assert.Equal(ScoreVerdict.TurnIn, Decide(Mission(3, [18], traits: MissionTraits.Gather), MissionRank.Gold, executing: true));
        Assert.Equal(ScoreVerdict.TurnIn, Decide(Mission(4, [Crp]), MissionRank.Gold, executing: true));
    }

    [Fact]
    public void TierFor_MapsRankAndKind()
    {
        Assert.Equal(TurnInTier.Gold, TurnInRules.TierFor(Mission(1, [Crp]), MissionRank.Gold));
        Assert.Equal(TurnInTier.Silver, TurnInRules.TierFor(Mission(1, [Crp]), MissionRank.Silver));
        Assert.Equal(TurnInTier.None, TurnInRules.TierFor(Mission(1, [Crp]), MissionRank.None));
        Assert.Equal(TurnInTier.Critical, TurnInRules.TierFor(Mission(1, [Crp], traits: MissionTraits.Critical), MissionRank.Gold));
        Assert.Equal(TurnInTier.Master, TurnInRules.TierFor(Mission(1, [Crp], rank: 6, traits: MissionTraits.Master), MissionRank.Bronze));
        Assert.False(TurnInRules.AtLeast(MissionRank.Failed, MissionRank.Bronze));
        Assert.False(TurnInRules.AtLeast(MissionRank.None, MissionRank.None));
    }

    [Fact]
    public void AfterGold_DisablesWholeGoldChain()
    {
        var a = Mission(1, [Crp], traits: MissionTraits.Sequential);
        var b = Mission(2, [Crp], traits: MissionTraits.Sequential, previous: 1);
        var c = Mission(3, [Crp], traits: MissionTraits.Sequential, previous: 2);
        var solo = Mission(4, [Crp], rank: 4);
        MissionInfo[] ms = [a, b, c, solo];
        MissionCatalogBuilder.ExpandChains(ms);
        var catalog = new MissionCatalog(ms);
        var gold = new HashSet<ushort> { 1, 2, 3, 4 };
        CompletionState Completion(ushort id) => gold.Contains(id) ? CompletionState.Gold : CompletionState.Completed;

        var (disable, enable) = TurnInRules.AfterGold(b, catalog, Completion, keepRankAAndBelow: false);
        Assert.Equal([(ushort)1, 2, 3], disable);
        Assert.Empty(enable);

        // "Keep rank A and below" only removes special (critical / provisional) missions.
        Assert.Equal([(ushort)1, 2, 3], TurnInRules.AfterGold(b, catalog, Completion, keepRankAAndBelow: true).Disable);
        Assert.Empty(TurnInRules.AfterGold(solo, catalog, Completion, keepRankAAndBelow: true).Disable);
        Assert.Equal([(ushort)4], TurnInRules.AfterGold(solo, catalog, Completion, keepRankAAndBelow: false).Disable);

        gold.Remove(3);
        Assert.Empty(TurnInRules.AfterGold(b, catalog, Completion, false).Disable);

        gold.Remove(2);
        (disable, enable) = TurnInRules.AfterGold(b, catalog, Completion, false);
        Assert.Empty(disable);
        Assert.Equal([(ushort)1], enable);
    }

    // ------------------------------------------------------------ mission toggles

    private static (CosmicConfiguration Cfg, MissionCatalog Catalog) ToggleSetup()
    {
        var a = Mission(1, [Crp]);
        var b = Mission(2, [Crp], previous: 1);
        var c = Mission(3, [Crp], previous: 2);
        var d = Mission(4, [Crp]);
        MissionInfo[] ms = [a, b, c, d];
        MissionCatalogBuilder.ExpandChains(ms);
        return (ConfigWith(ms), new MissionCatalog(ms));
    }

    [Fact]
    public void Toggles_EnablingEnablesPredecessorsOnly()
    {
        var (cfg, catalog) = ToggleSetup();
        MissionToggles.SetEnabled(cfg, catalog, 3, true);
        Assert.True(cfg.IsEnabled(1) && cfg.IsEnabled(2) && cfg.IsEnabled(3));
        MissionToggles.SetEnabled(cfg, catalog, 3, false);
        Assert.False(cfg.IsEnabled(3));
        Assert.True(cfg.IsEnabled(2));
        MissionToggles.Toggle(cfg, catalog, 4);
        Assert.True(cfg.IsEnabled(4));
        MissionToggles.Toggle(cfg, catalog, 4);
        Assert.False(cfg.IsEnabled(4));
    }

    [Fact]
    public void Toggles_ParseIdsToleratesJunk()
    {
        var (_, catalog) = ToggleSetup();
        Assert.Equal([(ushort)3, 1, 4], MissionToggles.ParseIds("#3, 1；abc 1,,  #4;99999 70000\t", catalog));
        Assert.Equal([(ushort)2, 1], MissionToggles.ParseIds("2，1", catalog));
        Assert.Empty(MissionToggles.ParseIds("", catalog));
    }

    [Fact]
    public void Toggles_OnlyAndPresets()
    {
        var (cfg, catalog) = ToggleSetup();
        MissionToggles.SetEnabled(cfg, catalog, 4, true);
        MissionToggles.Only(cfg, catalog, [2]);
        Assert.Equal(new ushort[] { 1, 2 }, cfg.Missions.Where(kv => kv.Value.Enabled).Select(kv => kv.Key).OrderBy(x => x));

        MissionToggles.SavePreset(cfg, "  chain  ");
        Assert.Equal([(ushort)1, 2], cfg.EnablePresets["chain"]);
        MissionToggles.SavePreset(cfg, " ");
        Assert.Single(cfg.EnablePresets);

        MissionToggles.Only(cfg, catalog, [4]);
        MissionToggles.LoadPreset(cfg, catalog, "chain");
        Assert.True(cfg.IsEnabled(1) && cfg.IsEnabled(2));
        Assert.False(cfg.IsEnabled(4));
        MissionToggles.LoadPreset(cfg, catalog, "missing");
        Assert.True(cfg.IsEnabled(2));
        MissionToggles.ClearAll(cfg);
        Assert.DoesNotContain(cfg.Missions.Values, s => s.Enabled);
    }

    // ------------------------------------------------------------ stop conditions

    private static PlayerFacts Facts(
        int level = 50, int? classScore = 100, int? mastery = 100, ResearchInfo? research = null,
        int? cosmo = 100, int? planet = 100, int? drone = 100, Func<ushort, CompletionState>? completion = null)
        => new()
        {
            TerritoryId = Sinus,
            JobLevel = _ => level,
            ClassScore = _ => classScore,
            Mastery = _ => mastery,
            Research = job => research ?? new ResearchInfo(job, 3, 4, [new(1, 10, 100, 200)]),
            Cosmocredits = cosmo,
            PlanetCredits = planet,
            Dronebits = drone,
            Completion = completion ?? (_ => CompletionState.None),
        };

    [Fact]
    public void StopCheck_NothingEnabledPasses()
        => Assert.Equal(StopCheck.Pass, StopConditions.Check(new CosmicConfiguration(), Crp, Facts(level: 100, classScore: null, cosmo: null), MissionCatalog.Empty).Check);

    [Fact]
    public void StopCheck_Level()
    {
        var cfg = new CosmicConfiguration();
        cfg.Stop.Level = true;
        cfg.Stop.LevelTarget = 90;
        Assert.Equal(StopCheck.Stop, StopConditions.Check(cfg, Crp, Facts(level: 90), MissionCatalog.Empty).Check);
        Assert.Equal(StopCheck.Pass, StopConditions.Check(cfg, Crp, Facts(level: 89), MissionCatalog.Empty).Check);
    }

    [Fact]
    public void StopCheck_ClassScoreRetryAndStop()
    {
        var cfg = new CosmicConfiguration();
        cfg.Stop.ClassScore = true;
        cfg.Stop.ClassScoreCap = 500;
        Assert.Equal(StopCheck.Retry, StopConditions.Check(cfg, Crp, Facts(classScore: null), MissionCatalog.Empty).Check);
        Assert.Equal(StopCheck.Stop, StopConditions.Check(cfg, Crp, Facts(classScore: 500), MissionCatalog.Empty).Check);
        Assert.Equal(StopCheck.Pass, StopConditions.Check(cfg, Crp, Facts(classScore: 499), MissionCatalog.Empty).Check);
    }

    [Fact]
    public void StopCheck_PlanetCredits()
    {
        var cfg = new CosmicConfiguration();
        cfg.Stop.PlanetCredits = true;
        Assert.Equal(StopCheck.Retry, StopConditions.Check(cfg, Crp, Facts(planet: null), MissionCatalog.Empty).Check);
        Assert.Equal(StopCheck.Stop, StopConditions.Check(cfg, Crp, Facts(planet: 10000), MissionCatalog.Empty).Check);
        Assert.Equal(StopCheck.Pass, StopConditions.Check(cfg, Crp, Facts(planet: 9999), MissionCatalog.Empty).Check);
    }

    [Fact]
    public void StopCheck_CosmocreditsIgnoredWhenShopBuysItems()
    {
        var cfg = new CosmicConfiguration();
        cfg.Stop.Cosmocredits = true;
        Assert.Equal(StopCheck.Retry, StopConditions.Check(cfg, Crp, Facts(cosmo: null), MissionCatalog.Empty).Check);
        Assert.Equal(StopCheck.Stop, StopConditions.Check(cfg, Crp, Facts(cosmo: 30000), MissionCatalog.Empty).Check);
        cfg.Shop.BuyItems = true;
        Assert.Equal(StopCheck.Pass, StopConditions.Check(cfg, Crp, Facts(cosmo: 30000), MissionCatalog.Empty).Check);
        Assert.Equal(StopCheck.Pass, StopConditions.Check(cfg, Crp, Facts(cosmo: null), MissionCatalog.Empty).Check);
    }

    [Fact]
    public void StopCheck_ResearchComplete()
    {
        var cfg = new CosmicConfiguration();
        cfg.Stop.ResearchComplete = true;
        Assert.Equal(StopCheck.Retry, StopConditions.Check(cfg, Crp, Facts(research: ResearchInfo.Empty(Crp)), MissionCatalog.Empty).Check);

        var ready = new ResearchInfo(Crp, 3, 4, [new(1, 100, 100, 200)]);
        Assert.Equal(StopCheck.Stop, StopConditions.Check(cfg, Crp, Facts(research: ready), MissionCatalog.Empty).Check);
        cfg.AutoResearchTurnIn = true;
        Assert.Equal(StopCheck.Pass, StopConditions.Check(cfg, Crp, Facts(research: ready), MissionCatalog.Empty).Check);

        var maxed = new ResearchInfo(Crp, 9, 9, [new(1, 200, 100, 200)]);
        Assert.Equal(StopCheck.Stop, StopConditions.Check(cfg, Crp, Facts(research: maxed), MissionCatalog.Empty).Check);
    }

    [Fact]
    public void StopCheck_ResearchStageAndMastery()
    {
        var cfg = new CosmicConfiguration();
        cfg.Stop.ResearchStage = true;
        cfg.Stop.ResearchStageTarget = 3;
        Assert.Equal(StopCheck.Stop, StopConditions.Check(cfg, Crp, Facts(), MissionCatalog.Empty).Check);
        Assert.Equal(StopCheck.Pass, StopConditions.Check(cfg, Crp, Facts(research: ResearchInfo.Empty(Crp)), MissionCatalog.Empty).Check);

        cfg.Stop.ResearchStage = false;
        cfg.Stop.Mastery = true;
        cfg.Stop.MasteryCap = 100;
        Assert.Equal(StopCheck.Retry, StopConditions.Check(cfg, Crp, Facts(mastery: null), MissionCatalog.Empty).Check);
        Assert.Equal(StopCheck.Stop, StopConditions.Check(cfg, Crp, Facts(mastery: 100), MissionCatalog.Empty).Check);
        Assert.Equal(StopCheck.Pass, StopConditions.Check(cfg, Crp, Facts(mastery: 99), MissionCatalog.Empty).Check);
    }

    [Fact]
    public void StopCheck_AllStandardGoldIgnoresSpecialMissions()
    {
        var catalog = new MissionCatalog(
        [
            Mission(1, [Crp], rank: 2),
            Mission(2, [Crp], rank: 3),
            Mission(3, [Crp], traits: MissionTraits.Critical),
            Mission(4, [Crp], traits: MissionTraits.WeatherBound),
            Mission(5, [9], rank: 2),
        ]);
        var cfg = new CosmicConfiguration();
        cfg.Stop.AllStandardGold = true;
        var gold = new HashSet<ushort> { 1, 2 };
        var facts = Facts(completion: id => gold.Contains(id) ? CompletionState.Gold : CompletionState.Completed);
        Assert.Equal(StopCheck.Stop, StopConditions.Check(cfg, Crp, facts, catalog).Check);
        gold.Remove(2);
        Assert.Equal(StopCheck.Pass, StopConditions.Check(cfg, Crp, facts, catalog).Check);
        Assert.False(StopConditions.AllStandardGold(catalog, Sinus, 10, _ => CompletionState.Gold)); // no missions
    }

    [Fact]
    public void StopCheckAgenda_OnlyCreditsAndGold()
    {
        var cfg = new CosmicConfiguration();
        cfg.Stop.PlanetCredits = true;
        cfg.Stop.Cosmocredits = true;
        cfg.Stop.ClassScore = true;
        Assert.Equal(StopCheck.Retry, StopConditions.CheckAgenda(cfg, Crp, Facts(planet: null), MissionCatalog.Empty).Check);
        Assert.Equal(StopCheck.Pass, StopConditions.CheckAgenda(cfg, Crp, Facts(cosmo: null, classScore: null), MissionCatalog.Empty).Check);
        Assert.Equal(StopCheck.Stop, StopConditions.CheckAgenda(cfg, Crp, Facts(cosmo: 30000), MissionCatalog.Empty).Check);
    }

    // ------------------------------------------------------------ agenda

    [Fact]
    public void Agenda_UnknownWhenDataMissing()
    {
        var unknown = Facts(cosmo: null, planet: null, drone: null, classScore: null, mastery: null, research: ResearchInfo.Empty(Crp));
        foreach (var goal in new[] { AgendaGoal.Cosmocredits, AgendaGoal.PlanetCredits, AgendaGoal.Dronebits, AgendaGoal.ClassScore,
                     AgendaGoal.Mastery, AgendaGoal.ToolXpFull, AgendaGoal.ResearchStage, AgendaGoal.SinusToolMax, AgendaGoal.AllGold })
            Assert.Equal(AgendaState.Unknown, AgendaRules.Evaluate(new AgendaEntry { Goal = goal }, unknown, MissionCatalog.Empty));
        Assert.Equal(AgendaState.Reached, AgendaRules.Evaluate(new AgendaEntry { Goal = AgendaGoal.None }, unknown, MissionCatalog.Empty));
    }

    [Fact]
    public void Agenda_ResearchStageGoals()
    {
        var f = Facts(research: new ResearchInfo(Crp, 9, 10, [new(1, 0, 100, 200)]));
        Assert.Equal(AgendaState.Reached, AgendaRules.Evaluate(new AgendaEntry { Goal = AgendaGoal.SinusToolMax }, f, MissionCatalog.Empty));
        Assert.Equal(AgendaState.NotReached, AgendaRules.Evaluate(new AgendaEntry { Goal = AgendaGoal.PhaennaToolMax }, f, MissionCatalog.Empty));
        Assert.Equal(AgendaState.Reached, AgendaRules.Evaluate(new AgendaEntry { Goal = AgendaGoal.ResearchStage, ResearchStage = 9 }, f, MissionCatalog.Empty));
        Assert.Equal(AgendaState.NotReached, AgendaRules.Evaluate(new AgendaEntry { Goal = AgendaGoal.ResearchStage, ResearchStage = 99 }, f, MissionCatalog.Empty));
    }

    [Fact]
    public void Agenda_AllGoldUsesGoldNotCompleted()
    {
        var catalog = new MissionCatalog([Mission(1, [Crp]), Mission(2, [Crp], traits: MissionTraits.Critical)]);
        var entry = new AgendaEntry { Goal = AgendaGoal.AllGold, Job = Crp };
        Assert.Equal(AgendaState.NotReached, AgendaRules.Evaluate(entry, Facts(completion: _ => CompletionState.Completed), catalog));
        Assert.Equal(AgendaState.Reached, AgendaRules.Evaluate(entry, Facts(completion: _ => CompletionState.Gold), catalog));
        Assert.Equal(AgendaState.Unknown, AgendaRules.Evaluate(new AgendaEntry { Goal = AgendaGoal.AllGold, Job = 9 }, Facts(), catalog));
    }

    [Fact]
    public void Agenda_MasteryUsesItsOwnField()
    {
        var entry = new AgendaEntry { Goal = AgendaGoal.Mastery, Mastery = 100, ClassScore = 1_000_000 };
        Assert.Equal(AgendaState.Reached, AgendaRules.Evaluate(entry, Facts(mastery: 200, classScore: 0), MissionCatalog.Empty));
        entry.Mastery = 300;
        Assert.Equal(AgendaState.NotReached, AgendaRules.Evaluate(entry, Facts(mastery: 200, classScore: 5_000_000), MissionCatalog.Empty));
        Assert.Equal(AgendaState.Reached, AgendaRules.Evaluate(new AgendaEntry { Goal = AgendaGoal.ClassScore, ClassScore = 100 }, Facts(classScore: 100, mastery: 0), MissionCatalog.Empty));
    }

    [Fact]
    public void Agenda_FirstOpenTreatsUnknownAsOpen()
    {
        var f = Facts(level: 100, cosmo: null);
        AgendaEntry[] entries =
        [
            new() { Goal = AgendaGoal.ClassLevel, ClassLevel = 100 },
            new() { Goal = AgendaGoal.Cosmocredits },
            new() { Goal = AgendaGoal.ClassLevel, ClassLevel = 101 },
        ];
        Assert.Equal(1, AgendaRules.FirstOpen(entries, f, MissionCatalog.Empty));
        Assert.Null(AgendaRules.FirstOpen([entries[0]], f, MissionCatalog.Empty));
        Assert.Equal(RunMode.Research, AgendaRules.DefaultModeFor(AgendaGoal.OizysToolMax));
        Assert.Equal(RunMode.Leveling, AgendaRules.DefaultModeFor(AgendaGoal.ClassLevel));
        Assert.Equal(RunMode.AllGold, AgendaRules.DefaultModeFor(AgendaGoal.AllGold));
        Assert.Equal(RunMode.Standard, AgendaRules.DefaultModeFor(AgendaGoal.Dronebits));
        Assert.Equal(0.5, AgendaRules.Progress(new AgendaEntry { Goal = AgendaGoal.ClassLevel, ClassLevel = 100 }, Facts(level: 50)), 6);
    }

    // ------------------------------------------------------------ crafting

    [Fact]
    public void CraftNext_FillsGapWithinCraftableCount()
    {
        var p = Recipe(1, 900, 3, new ItemAmount(1, 2), new ItemAmount(2, 1));
        var m = Mission(1, [Crp], products: [p]);
        Assert.Equal(CraftDecision.Make(p, 3), CraftPlanner.Next(m, Held((1, 10), (2, 10))));
        Assert.Equal(CraftDecision.Make(p, 2), CraftPlanner.Next(m, Held((1, 10), (2, 10), (900, 1))));
        Assert.Equal(CraftDecision.Make(p, 1), CraftPlanner.Next(m, Held((1, 3), (2, 10))));
    }

    [Fact]
    public void CraftNext_OutOfMaterialsUsesRealPerCraftAmounts()
    {
        var p = Recipe(1, 900, 3, new ItemAmount(1, 2), new ItemAmount(2, 1));
        var m = Mission(1, [Crp], products: [p]);
        Assert.Equal(CraftDecision.OutOfMaterials, CraftPlanner.Next(m, Held((1, 1), (2, 10))));
    }

    [Fact]
    public void CraftNext_OneMoreWhenAllMinimumsMet()
    {
        var p = Recipe(1, 900, 3, new ItemAmount(1, 2));
        var m = Mission(1, [Crp], products: [p]);
        Assert.Equal(CraftDecision.Make(p, 1), CraftPlanner.Next(m, Held((900, 3), (1, 2))));
        Assert.Equal(CraftDecision.OutOfMaterials, CraftPlanner.Next(m, Held((900, 3), (1, 1))));
        Assert.Equal(CraftDecision.Nothing, CraftPlanner.Next(Mission(2, [Crp]), _ => 0));
    }

    [Fact]
    public void CraftNext_SkipsMetProductsInOrder()
    {
        var p1 = Recipe(1, 901, 1, new ItemAmount(1, 1));
        var p2 = Recipe(2, 902, 2, new ItemAmount(1, 1));
        var m = Mission(1, [Crp], products: [p1, p2]);
        Assert.Equal(CraftDecision.Make(p2, 2), CraftPlanner.Next(m, Held((901, 1), (1, 9))));
        Assert.Equal(CraftDecision.OutOfMaterials, CraftPlanner.Next(m, Held((901, 1))));
    }

    [Fact]
    public void CraftNext_PreCraftPath()
    {
        var main = Recipe(2, 900, 2, new ItemAmount(800, 3), new ItemAmount(5, 1));
        var pre = Recipe(1, 800, 3, new ItemAmount(700, 2));
        var m = Mission(1, [Crp], products: [main], preCrafts: [pre]);

        // No intermediate: craft enough intermediates for every main craft (3 x 2), capped by materials.
        Assert.Equal(CraftDecision.Make(pre, 6), CraftPlanner.Next(m, Held((5, 10), (700, 20))));
        Assert.Equal(CraftDecision.Make(pre, 4), CraftPlanner.Next(m, Held((5, 10), (700, 8))));
        // Intermediates on hand: craft the main product for the gap.
        Assert.Equal(CraftDecision.Make(main, 2), CraftPlanner.Next(m, Held((800, 6), (5, 10))));
        Assert.Equal(CraftDecision.Make(main, 1), CraftPlanner.Next(m, Held((800, 3), (5, 10), (900, 2))));
        Assert.Equal(CraftDecision.OutOfMaterials, CraftPlanner.Next(m, Held((5, 10), (700, 1))));
    }

    [Fact]
    public void CraftResolve_GlobalOverrideAndLeveling()
    {
        var cfg = new CosmicConfiguration();
        cfg.StandardCraft.Strategy = CraftStrategy.Standard;
        cfg.StandardCraft.FoodId = 44091;
        var eff = cfg.Effective(0);
        var normal = Recipe(10, 900, 1);
        var expert = normal with { RecipeId = 11, IsExpert = true };
        var settings = new MissionSettings();

        var p = CraftPlanner.Resolve(normal, settings, eff, RunMode.Standard);
        Assert.Equal(CraftStrategy.Standard, p.Strategy);
        Assert.Equal(44091u, p.FoodId);
        Assert.NotSame(cfg.StandardCraft, p);
        Assert.Equal(CraftStrategy.Expert, CraftPlanner.Resolve(expert, settings, eff, RunMode.Standard).Strategy);

        settings.Recipes[10] = new RecipeSettings { UseGlobal = false, Profile = new CraftProfile { Strategy = CraftStrategy.MaximizeQuality } };
        Assert.Equal(CraftStrategy.MaximizeQuality, CraftPlanner.Resolve(normal, settings, eff, RunMode.Standard).Strategy);
        Assert.Equal(CraftStrategy.MaximizeQuality, CraftPlanner.Resolve(normal, settings, eff, RunMode.Leveling).Strategy);
        settings.Recipes[10].UseGlobal = true;
        Assert.Equal(CraftStrategy.Standard, CraftPlanner.Resolve(normal, settings, eff, RunMode.Standard).Strategy);

        var lev = CraftPlanner.Resolve(normal, settings, eff, RunMode.Leveling);
        Assert.Equal(CraftStrategy.ProgressOnly, lev.Strategy);
        Assert.Equal(CraftStrategy.Standard, cfg.StandardCraft.Strategy);
    }

    [Fact]
    public void CraftResolve_CharacterOverride()
    {
        var cfg = new CosmicConfiguration();
        cfg.Characters[42] = new CharacterOverrides { StandardCraft = new CraftProfile { Strategy = CraftStrategy.MaximizeQuality } };
        Assert.Equal(CraftStrategy.MaximizeQuality, CraftPlanner.Resolve(Recipe(1, 2, 1), new MissionSettings(), cfg.Effective(42), RunMode.Standard).Strategy);
        Assert.Equal(CraftStrategy.Default, CraftPlanner.Resolve(Recipe(1, 2, 1), new MissionSettings(), cfg.Effective(7), RunMode.Standard).Strategy);
    }

    [Fact]
    public void DualPlanner_PiecesAndMaterials()
    {
        Assert.Equal(3, DualClassPlanner.PiecesFor(TurnInGoal.Gold));
        Assert.Equal(2, DualClassPlanner.PiecesFor(TurnInGoal.Silver));
        Assert.Equal(1, DualClassPlanner.PiecesFor(TurnInGoal.Bronze));

        var product = Recipe(1, 950, 1, new ItemAmount(MoonRegistry.CosmicCrateItemId, 1), new ItemAmount(600, 2));
        var m = Mission(1, [16, Crp], products: [product]);

        Assert.Equal(DualAction.Abandon, DualClassPlanner.Next(m, TurnInGoal.Gold, Held((600, 99)), false).Action);
        var gather = DualClassPlanner.Next(m, TurnInGoal.Gold, Held((48233, 1), (600, 1)), false);
        Assert.Equal(DualAction.Gather, gather.Action);
        Assert.Equal(3, gather.Pieces);
        Assert.Equal([new ItemAmount(600, 5)], gather.Missing);

        var craft = DualClassPlanner.Next(m, TurnInGoal.Silver, Held((48233, 1), (600, 4)), false);
        Assert.Equal(DualAction.Craft, craft.Action);
        Assert.Equal(2, craft.Pieces);

        var oneMore = DualClassPlanner.Next(m, TurnInGoal.Gold, Held((48233, 1), (600, 2), (950, 3)), false);
        Assert.Equal(DualAction.Craft, oneMore.Action);
        Assert.Equal(1, oneMore.Pieces);

        Assert.Equal(DualAction.Wait, DualClassPlanner.Next(m, TurnInGoal.Gold, _ => 0, true).Action);
        Assert.Equal(DualAction.Abandon, DualClassPlanner.Next(Mission(2, [16, Crp]), TurnInGoal.Gold, _ => 0, false).Action);
    }

    [Fact]
    public void DualPlanner_FishingDoneIgnoresCrate()
    {
        var product = Recipe(1, 950, 1, new ItemAmount(48233, 1), new ItemAmount(600, 2), new ItemAmount(601, 1));
        var m = Mission(1, [18, Crp], products: [product]);
        Assert.False(DualClassPlanner.FishingDone(m, TurnInGoal.Gold, Held((600, 6), (601, 2))));
        Assert.True(DualClassPlanner.FishingDone(m, TurnInGoal.Gold, Held((600, 6), (601, 3))));
        Assert.True(DualClassPlanner.FishingDone(m, TurnInGoal.Bronze, Held((600, 2), (601, 1))));
        Assert.True(DualClassPlanner.FishingDone(Mission(2, [18, Crp]), TurnInGoal.Gold, _ => 0));
    }
}
