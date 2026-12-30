using System.Numerics;
using Ruri.Cosmic.Data;
using Ruri.Cosmic.Logic;
using Xunit;

namespace Ruri.Tests;

public sealed class CosmicGapFillTests
{
    private static readonly DateTime T0 = new(2026, 10, 20, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void TempActions_OrdinaryMissionsAlsoOfferChargesToAdvisor()
    {
        Assert.Equal(new TempActionPlan(CraftTempActionPolicy.CosmicSteadyHand, -1, 1),
            CraftTempActionPolicy.PlanFor(CraftTempActionPolicy.CosmicSteadyHand, -1, -1, expert: false));
        Assert.Null(CraftTempActionPolicy.PlanFor(0, 3, -1, expert: true));
        Assert.Equal(new TempActionPlan(CraftTempActionPolicy.MaterialMiracle, -1, 1),
            CraftTempActionPolicy.PlanFor(CraftTempActionPolicy.MaterialMiracle, -1, -1, expert: true));
        Assert.Equal(new TempActionPlan(CraftTempActionPolicy.MaterialMiracle, 1, 4),
            CraftTempActionPolicy.PlanFor(CraftTempActionPolicy.MaterialMiracle, 1, 4, expert: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissionSkills_RespectObservedChargesAndOrderLimits(bool expert)
    {
        var policy = new CraftTempActionPolicy();
        foreach (var id in new uint[] { 0, 41269, 46843, 12345 })
        foreach (var count in Enumerable.Range(0, 5))
        {
            var observed = new Ruri.Core.Crafting.StepState
            {
                Index = 1, SteadyHandLeft = count, MaterialMiracleLeft = count,
            };
            policy.Begin(CraftTempActionPolicy.PlanFor(id, -1, -1, expert));
            var live = policy.LimitMissionActions(observed);
            Assert.Equal(id == 46843 ? count : 0, live.SteadyHandLeft);
            Assert.Equal(id == 41269 ? count : 0, live.MaterialMiracleLeft);
            policy.Begin(CraftTempActionPolicy.PlanFor(id, 1, 2, expert));
            int Available(int index)
            {
                var limited = policy.LimitMissionActions(observed with { Index = index });
                return limited.SteadyHandLeft + limited.MaterialMiracleLeft;
            }
            Assert.Equal(0, Available(1));
            Assert.Equal(id is 46843 or 41269 ? Math.Min(count, 1) : 0, Available(2));
            policy.Used(2, T0);
            Assert.Equal(0, Available(6));
            policy.Begin(CraftTempActionPolicy.PlanFor(id, 0, 1, expert));
            Assert.Equal(0, Available(1));
        }
    }

    [Fact]
    public void TempActions_IgnoreUnknownActions()
    {
        var p = new CraftTempActionPolicy();
        p.Begin(new TempActionPlan(12345, -1, -1));
        Assert.Null(p.Plan);
        Assert.False(p.ShouldUse(5, 3, T0));
    }

    [Fact]
    public void MaterialMiracle_RespectsMinStepChargesMaxUsesAndDuration()
    {
        var p = new CraftTempActionPolicy();
        p.Begin(new TempActionPlan(CraftTempActionPolicy.MaterialMiracle, 2, 3));
        Assert.False(p.ShouldUse(2, 3, T0));
        Assert.False(p.ShouldUse(3, 0, T0));
        Assert.True(p.ShouldUse(3, 3, T0));
        p.Used(3, T0);
        Assert.False(p.ShouldUse(4, 2, T0.AddSeconds(10)));
        Assert.True(p.ShouldUse(9, 2, T0.AddSeconds(46)));
        p.Used(9, T0.AddSeconds(46));
        Assert.False(p.ShouldUse(20, 1, T0.AddSeconds(200)));
        Assert.Equal(2, p.Uses);
    }

    [Fact]
    public void SteadyHand_WaitsThreeStepsBetweenUses_AndDefaultsToFirstStep()
    {
        var p = new CraftTempActionPolicy();
        p.Begin(new TempActionPlan(CraftTempActionPolicy.CosmicSteadyHand, -1, -1));
        Assert.True(p.ShouldUse(1, 2, T0));
        p.Used(1, T0);
        Assert.False(p.ShouldUse(3, 1, T0));
        Assert.True(p.ShouldUse(4, 1, T0));
    }

    [Fact]
    public void IceRoutes_ParseNodesSectorsAndStubRoutes()
    {
        const string json = """
            [
              {"route_id": 7, "territory_id": 1237, "gathering_job_id": 17,
               "nodes": [{"node_base_id": 35040, "position": {"x": 1, "y": 2, "z": 3}, "land_zone": null,
                          "radius_start": 273, "radius_end": 41, "min_distance": 1, "max_distance": 2, "fan_height": 0}]},
              {"route_id": 8, "territory_id": 1237, "gathering_job_id": 16, "nodes": null}
            ]
            """;
        var routes = IceData.ParseRoutes(json);
        Assert.Equal(2, routes.Count);
        var r = routes[0];
        Assert.Equal(7u, r.Id);
        Assert.Equal((byte)17, r.Job);
        var n = Assert.Single(r.Nodes!);
        Assert.Equal(35040u, n.BaseId);
        Assert.Null(n.Stand);
        Assert.True(n.SectorRecorded);
        Assert.Equal(128f, SectorGeometry.Span(n.SectorStart, n.SectorEnd), 3);
        Assert.False(routes[1].HasNodes);
    }

    [Fact]
    public void IceCriticalSpots_KeyByMarker()
    {
        var spots = IceData.ParseCriticalSpots("""[{"map_marker_row_id": 38, "position": {"x": -72.76, "y": 51.0, "z": 768.64}, "npc_option_index": 1}]""");
        var s = spots[38];
        Assert.Equal(1, s.NpcOptionIndex);
        Assert.Equal(new Vector3(-72.76f, 51f, 768.64f), s.Position);
    }

    [Fact]
    public void IceScores_ToleratesCommasAndQuotesInNames()
    {
        var table = IceData.ParseScoresCsv("mission_id,class,mission_name_en,bronze_base_score\n1,CRP,Plain,2\n5,MIN;CRP,\"Name, with comma\",37\r\nbad,line\n");
        Assert.Equal(2, table.ClassScore(1, new Dictionary<ushort, int>()));
        Assert.Equal(37, table.ClassScore(5, new Dictionary<ushort, int>()));
        Assert.Equal(2, table.Count);
    }

    private static string IceFile(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Ruri.sln")))
            dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "src", "Ruri.Cosmic", "Data", "ice", name));
    }

    [Fact]
    public void PackagedIceData_ParsesWithExpectedCounts()
    {
        var routes = IceData.ParseRoutes(IceFile("gather-routes.json"));
        Assert.Equal(116, routes.Count);
        Assert.Equal(750, routes.Sum(r => r.Nodes?.Count ?? 0));
        Assert.All(routes.SelectMany(r => r.Nodes ?? []), n => Assert.InRange(n.MaxDistance, n.MinDistance, 10));
        Assert.Equal(36, IceData.ParseFishing(IceFile("fishing-spots.json")).Count);
        Assert.Equal(283, IceData.ParseFishing(IceFile("fishing-spots.json")).Sum(a => a.Spots.Count));
        var spots = IceData.ParseCriticalSpots(IceFile("red-alert-spots.json"));
        Assert.Equal(40, spots.Count);
        Assert.All(spots.Values, s => Assert.InRange(s.NpcOptionIndex, 0, 1));
        Assert.Equal(1369, IceData.ParseScoresCsv(IceFile("mission-base-scores.csv")).Count);
    }

    [Fact]
    public void FishingSpots_MergeLearnedBeforeBuiltIn_AndHeadingPointsAtFace()
    {
        var store = new FishingSpotStore(null);
        store.LoadBuiltIn([new FishingArea
        {
            MarkerId = 9,
            Spots = [new FishingSpot { Stand = Vec3Dto.From(new Vector3(0, 0, 0)), Face = Vec3Dto.From(new Vector3(1, 0, 0)) }],
        }]);
        var area = store.Get(9)!;
        Assert.Single(area.Spots);
        Assert.Equal(MathF.PI / 2, area.Spots[0].Heading, 3);
        Assert.Equal(1, store.BuiltInCount);
    }
}
