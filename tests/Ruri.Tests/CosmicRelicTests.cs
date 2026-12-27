using System.Collections.Generic;
using System.Linq;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;
using Xunit;

namespace Ruri.Tests;

public sealed class CosmicRelicTests
{
    private static RelicJob Job(byte job, byte stage, int level = 100, bool selected = true, int current = 0, int needed = 100)
        => new(job, level, new ResearchInfo(job, stage, ResearchInfo.CapNextStage(stage, 9),
            [new ResearchXp(1, current, needed, needed * 2)]), selected);

    [Fact]
    public void Decide_WorksTheFirstTickedJobStillBelowThePlanetCap()
    {
        var jobs = new[] { Job(16, 9), Job(17, 5), Job(18, 2) };
        var decision = RelicPlanner.Decide(jobs, MoonRegistry.Sinus.TerritoryId);
        Assert.Equal(RelicDecisionKind.Work, decision.Kind);
        Assert.Equal(17, decision.Job);
    }

    [Fact]
    public void Decide_SkipsUntickedJobs_AndAsksForLevelBelowTheToolGate()
    {
        var jobs = new[] { Job(16, 3, selected: false), Job(17, 3, level: 55) };
        var decision = RelicPlanner.Decide(jobs, MoonRegistry.Sinus.TerritoryId);
        Assert.Equal(RelicDecisionKind.Level, decision.Kind);
        Assert.Equal(17, decision.Job);
        Assert.Equal(60, RelicPlanner.LevelForStage(4));
    }

    [Fact]
    public void Decide_GoesToTheNextPlanetWhenEveryoneIsCapped_AndStopsAtTwenty()
    {
        var capped = new[] { Job(16, 9), Job(17, 9) };
        var next = RelicPlanner.Decide(capped, MoonRegistry.Sinus.TerritoryId);
        Assert.Equal(RelicDecisionKind.NextPlanet, next.Kind);
        Assert.Equal(MoonRegistry.Phaenna, next.Planet);

        var done = new[] { Job(16, 20), Job(17, 20) };
        Assert.Equal(RelicDecisionKind.AllDone, RelicPlanner.Decide(done, MoonRegistry.Auxesia.TerritoryId).Kind);
        Assert.Equal(RelicDecisionKind.Unknown, RelicPlanner.Decide(capped, 132).Kind);
    }

    private static string PlanetDump(string mask = "15u", string selected = "3", string fourth = "奥克塞西亚")
    {
        var values = Enumerable.Range(0, 30).Select(static i => i.ToString()).ToArray();
        values[4] = "'目的地 21:3 it's far'";
        values[16] = "'憧憬湾'";
        values[17] = "'法恩娜'";
        values[18] = "'俄匊斯'";
        values[19] = $"'{fourth}'";
        values[21] = mask;
        values[23] = selected;
        return string.Join(" ", values.Select(static (value, i) => $"{i}:{value}"));
    }

    [Fact]
    public void PlanetSelect_ReadsNamesUnlockedBitsAndSelection()
    {
        var state = RelicPlanner.ParsePlanetSelect(PlanetDump());
        Assert.NotNull(state);
        Assert.Equal(new[] { "憧憬湾", "法恩娜", "俄匊斯", "奥克塞西亚" }, state!.Names.ToArray());
        Assert.Equal(15, state.UnlockedMask);
        Assert.Equal(3, state.SelectedIndex);
        for (var i = 0; i < MoonRegistry.All.Count; i++)
        {
            Assert.Null(RelicPlanner.RefusePlanet(state, MoonRegistry.All[i], out var index));
            Assert.Equal(i, index);
        }
    }

    [Fact]
    public void PlanetSelect_RefusesLockedAndMissingPlanets()
    {
        var locked = RelicPlanner.ParsePlanetSelect(PlanetDump(mask: "3u", selected: "0"));
        Assert.Null(RelicPlanner.RefusePlanet(locked, MoonRegistry.Phaenna, out _));
        Assert.Contains("还没解锁", RelicPlanner.RefusePlanet(locked, MoonRegistry.Oizys, out _));

        var hidden = RelicPlanner.ParsePlanetSelect(PlanetDump(mask: "7u", selected: "0", fourth: "？？？"));
        Assert.Contains("没有找到", RelicPlanner.RefusePlanet(hidden, MoonRegistry.Auxesia, out var missing));
        Assert.Equal(-1, missing);

        var twice = RelicPlanner.ParsePlanetSelect(PlanetDump(fourth: "法恩娜"));
        Assert.Equal(-1, RelicPlanner.PlanetIndex(twice!, MoonRegistry.Phaenna));
        Assert.NotNull(RelicPlanner.RefusePlanet(null, MoonRegistry.Sinus, out _));
    }

    [Theory]
    [InlineData("not open")]
    [InlineData("")]
    [InlineData("0:1 1:2u 2:'x'")]
    public void PlanetSelect_ForeignDumpsAreUnreadable(string dump)
        => Assert.Null(RelicPlanner.ParsePlanetSelect(dump));

    [Theory]
    [InlineData("30u", "1")]
    [InlineData("15u", "4")]
    [InlineData("15u", "-1")]
    [InlineData("T", "1")]
    [InlineData("'15'", "1")]
    public void PlanetSelect_ValuesOutOfRangeAreUnreadable(string mask, string selected)
        => Assert.Null(RelicPlanner.ParsePlanetSelect(PlanetDump(mask, selected)));

    [Fact]
    public void TravelGuard_AllowsEachForwardHopOnce()
    {
        var guard = new RelicTravelGuard();
        Assert.Null(guard.TryBegin(MoonRegistry.Sinus.TerritoryId, MoonRegistry.Phaenna));
        Assert.NotNull(guard.TryBegin(MoonRegistry.Sinus.TerritoryId, MoonRegistry.Phaenna));
        Assert.NotNull(guard.TryBegin(MoonRegistry.Phaenna.TerritoryId, MoonRegistry.Sinus));
        Assert.NotNull(guard.TryBegin(MoonRegistry.Phaenna.TerritoryId, MoonRegistry.Phaenna));
        Assert.Null(guard.TryBegin(MoonRegistry.Phaenna.TerritoryId, MoonRegistry.Oizys));
        Assert.NotNull(guard.TryBegin(132, MoonRegistry.Oizys));
        Assert.NotNull(guard.TryBegin(MoonRegistry.Oizys.TerritoryId, null));
    }

    [Fact]
    public void Missing_ListsWhatTheNextStageStillNeeds()
    {
        var research = new ResearchInfo(16, 4, 5, [new ResearchXp(1, 880, 1000, 2000), new ResearchXp(2, 800, 800, 1600), new ResearchXp(3, 0, 40, 80)]);
        Assert.Equal("I 120 / III 40", RelicPlanner.Missing(research));
        Assert.Equal(new byte[] { 16, 17, 18 }, RelicPlanner.DefaultOrder.Take(3).ToArray());
    }
}
