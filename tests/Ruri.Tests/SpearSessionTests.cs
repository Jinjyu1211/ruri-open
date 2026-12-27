using System.Collections.Generic;
using System.Numerics;
using Ruri.Fishing;
using Xunit;

namespace Ruri.Tests;

/// <summary>Throw prediction, results and skill choice inside the spearfishing window.</summary>
public sealed class SpearSessionTests
{
    private const float LaneWidth = 600; // line at 300
    private static readonly SpearfishTarget Target = new(2, 250);

    /// <summary>A fish of width 100 whose head is at <paramref name="head"/>; normal fish swim right, inverse ones left.</summary>
    private static SpearfishLane Fish(float head, bool inverse = false, byte size = 2, ushort speed = 250)
        => new()
        {
            Available = true,
            InverseDirection = inverse,
            Size = size,
            Speed = speed,
            Width = 100,
            X = head - 100 * (inverse ? 0.5f : 0.4f),
        };

    private static SpearSession Session(out SpearAimBook aims, List<string>? log = null)
    {
        aims = new SpearAimBook();
        return new SpearSession(Target, 25, aims, 0, log == null ? null : log.Add);
    }

    private static void Frame(SpearSession session, long now, params SpearfishLane[] lanes)
        => session.Observe(lanes, LaneWidth, 0, 1000, now);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Throw_IsPlannedWhenTheHeadEntersTheHitZone_InBothDirections(bool inverse)
    {
        var session = Session(out _);
        var sign = inverse ? -1 : 1;
        long now = 0;
        SpearThrow plan = default;
        var planned = false;
        // 4 px per 16 ms frame = 250 px/s, from 200 px before the line.
        for (float to = 200; to > -60 && !planned; to -= 4, now += 16)
        {
            SpearfishLane[] lanes = [Fish(300 - sign * to, inverse)];
            Frame(session, now, lanes);
            planned = session.TryPlan(lanes, LaneWidth, out plan);
            Assert.True(planned == to <= 25, $"to={to}");
        }

        Assert.InRange(plan.ToCentre, 20, 25);
        Assert.Equal(250, plan.Velocity, 0);
        Assert.InRange(plan.MillisToCentre!.Value, 80, 100);
    }

    [Fact]
    public void Throw_OtherFishIsIgnored_ButCountedAtTheLine()
    {
        var session = Session(out _);
        SpearfishLane[] other = [Fish(300, size: 1, speed: 150)];
        Frame(session, 0, other);
        Assert.False(session.TryPlan(other, LaneWidth, out _));
        Assert.False(session.TargetVisible);

        SpearfishLane[] both = [Fish(300, size: 1, speed: 150), Fish(295)];
        Frame(session, 16, both);
        Assert.True(session.TryPlan(both, LaneWidth, out var plan));
        Assert.Equal(1, plan.Lane);
        Assert.Equal(1, plan.OthersAtLine);
    }

    [Fact]
    public void Throw_PastTheHitZone_IsNotPlanned()
    {
        var session = Session(out _);
        SpearfishLane[] first = [Fish(330)];
        Frame(session, 0, first);
        SpearfishLane[] second = [Fish(334)];
        Frame(session, 16, second);

        Assert.False(session.TryPlan(second, LaneWidth, out _));
    }

    [Fact]
    public void Throw_WaitsForTheResultThenCountsIt()
    {
        var log = new List<string>();
        var session = Session(out _, log);
        SpearfishLane[] lanes = [Fish(290)];
        Frame(session, 0, lanes);
        Assert.True(session.TryPlan(lanes, LaneWidth, out var plan));
        session.Thrown(plan, 0);
        Assert.False(session.TryPlan(lanes, LaneWidth, out _));

        session.Message(3577, "获得了", 500);
        Assert.Equal((1, 1, 0), (session.Throws, session.Hits, session.Misses));
        Assert.True(session.TryPlan(lanes, LaneWidth, out plan));
        session.Thrown(plan, 1000);
        session.Message(3581, "时机没有掌握好", 1500);
        Assert.Equal((2, 1, 1), (session.Throws, session.Hits, session.Misses));

        Assert.True(session.TryPlan(lanes, LaneWidth, out plan));
        session.Thrown(plan, 2000);
        Frame(session, 6000, lanes); // no message: given up after a while
        Assert.False(session.AwaitingResult);

        var summary = session.Summary(47_000);
        Assert.Contains("47.0s", summary);
        Assert.Contains("throws 3 (hit 1, miss 1, no message 1)", summary);
        Assert.Contains("2/250x1*", summary);
        Assert.Contains("3577x1", summary);
        Assert.Contains(log, l => l.StartsWith("lane 0: wanted fish size=2 speed=250"));
        Assert.Contains(log, l => l.Contains("result: Hit"));
    }

    [Fact]
    public void Session_CountsEachFishOnce_AndSeesANewOneInTheSameLane()
    {
        var session = Session(out _);
        Frame(session, 0, Fish(0));
        Frame(session, 16, Fish(4));
        Frame(session, 32, Fish(8));
        Assert.Equal(1, session.TargetsSeen);
        Frame(session, 48, Fish(500)); // jumped: another fish
        Assert.Equal(2, session.TargetsSeen);
        Frame(session, 64, new SpearfishLane());
        Frame(session, 80, Fish(0));
        Assert.Equal(3, session.TargetsSeen);
    }

    [Fact]
    public void Aim_StartsLikeAutoHook_ChangesOnlyAfterMisses_AndEndsAtTheBest()
    {
        var aims = new SpearAimBook();
        Assert.Equal(25, aims.Distance(2, 250, 25));
        aims.Record(2, 250, true);
        aims.Record(2, 250, true);
        aims.Record(2, 250, false);
        Assert.Equal(25, aims.Distance(2, 250, 25)); // 2 of 3 is good

        var missing = new SpearAimBook();
        for (var i = 0; i < SpearAimBook.JudgeAfter; i++)
            missing.Record(2, 250, false);
        var second = missing.Distance(2, 250, 25);
        Assert.True(second < 25);
        Assert.Equal(25, missing.Distance(1, 150, 25)); // other fish keep their own
        for (var i = 0; i < SpearAimBook.JudgeAfter; i++)
            missing.Record(2, 250, i == 0);
        Assert.True(missing.Distance(2, 250, 25) > 25);
        for (var i = 0; i < SpearAimBook.JudgeAfter; i++)
            missing.Record(2, 250, false);
        Assert.Equal(second, missing.Distance(2, 250, 25)); // 1 of 3 was the best
    }

    [Fact]
    public void Skills_FollowCostAndCondition()
    {
        var state = new SpearSkillState(900, 1000, 0, false, false, 0, 1000, false, false, true, false);
        Assert.Equal(0u, SpearSkills.Choose(state, _ => true));
        Assert.Equal(FishingActions.BaitedBreath, SpearSkills.Choose(state with { Wariness = 400 }, _ => true));
        Assert.Equal(0u, SpearSkills.Choose(state with { Wariness = 400, Gp = 299 }, _ => true));
        Assert.Equal(0u, SpearSkills.Choose(state with { Wariness = 400 }, _ => false));
        Assert.Equal(FishingActions.VitalSight, SpearSkills.Choose(state with { AnglersArt = 2 }, _ => true));
        Assert.Equal(FishingActions.ThaliaksFavor, SpearSkills.Choose(state with { AnglersArt = 3, HasVitalSight = true, Gp = 800 }, _ => true));
        Assert.Equal(0u, SpearSkills.Choose(state with { AnglersArt = 3, HasVitalSight = true, Gp = 900 }, _ => true));
        Assert.Equal(FishingActions.ElectricCurrent, SpearSkills.Choose(state with { TargetVisible = true }, _ => true));
        Assert.Equal(FishingActions.NaturesBounty, SpearSkills.Choose(state with { UseNaturesBounty = true }, _ => true));
        // Never in front of a throw.
        Assert.Equal(0u, SpearSkills.Choose(state with { Wariness = 900, TargetVisible = true, TargetNearLine = true }, _ => true));
    }

    [Fact]
    public void Session_KnowsWhenAWantedFishIsAboutToCross()
    {
        var session = Session(out _);
        Frame(session, 0, Fish(0));
        Frame(session, 100, Fish(25));
        Assert.True(session.TargetVisible);
        Assert.False(session.TargetNearLine); // 275 px at 250 px/s
        Frame(session, 500, Fish(125));
        Assert.True(session.TargetNearLine); // 175 px
        Frame(session, 1400, Fish(350, size: 1));
        Assert.False(session.TargetNearLine);
    }

    [Fact]
    public void SpotFilter_KeepsTheSpotsPointsNearAndFar()
    {
        var a = new Vector3(449.3f, -81.5f, -501.3f);
        var b = new Vector3(546.9f, -76.3f, -594.2f);
        SpearNode[] nodes = [new(1, 34955, a, true), new(2, 34953, b, true), new(3, 99999, a + new Vector3(20, 0, 0), true)];

        Assert.Equal([1ul, 2ul], System.Linq.Enumerable.Select(new SpearSpotFilter([a, b]).Apply(nodes, a, 80), n => n.Id));
        // Nothing known about the spot: what is near, and opened points wherever they are.
        var learning = new SpearSpotFilter(null);
        Assert.Equal([1ul, 3ul], System.Linq.Enumerable.Select(learning.Apply(nodes, a, 80), n => n.Id));
        learning.Opened(34953);
        Assert.Equal([1ul, 2ul, 3ul], System.Linq.Enumerable.Select(learning.Apply(nodes, a, 80), n => n.Id));
    }
}
