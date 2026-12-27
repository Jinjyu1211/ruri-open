using System;
using System.Collections.Generic;
using Ruri.Core.Models;
using Ruri.Gathering.Data;
using Ruri.Gathering.Runtime;
using Xunit;

namespace Ruri.Tests;

public sealed class GatheringEngineLogicTests
{
    // An Eorzean day starts at a multiple of 4200 real seconds.
    private static readonly DateTimeOffset DayStart = DateTimeOffset.FromUnixTimeSeconds(4200L * 500_000);

    private static DateTimeOffset At(int eorzeaHour, int minute = 0)
        => DayStart.AddMilliseconds(eorzeaHour * EorzeaTime.RealMillisecondsPerEorzeaHour + minute * EorzeaTime.RealMillisecondsPerEorzeaHour / 60);

    [Fact]
    public void EorzeaClock_ReadsHourAndMinute()
    {
        Assert.Equal(0, EorzeaTime.HourOfDay(DayStart));
        Assert.Equal(7, EorzeaTime.HourOfDay(At(7, 30)));
        Assert.Equal(7 * 60 + 30, EorzeaTime.MinuteOfDay(At(7, 30)));
    }

    [Fact]
    public void HourMask_ParsesClockTimesAndWrapsMidnight()
    {
        var day = HourMask.FromHhmm(400, 600);
        Assert.True(day.IsUp(4));
        Assert.True(day.IsUp(5));
        Assert.False(day.IsUp(6));

        var night = HourMask.FromHhmm(2200, 200);
        Assert.True(night.IsUp(23));
        Assert.True(night.IsUp(1));
        Assert.False(night.IsUp(2));
        Assert.False(night.IsUp(12));

        Assert.True(HourMask.FromHhmm(0, 0).IsAlwaysUp);
        // Regular nodes carry 65535/65535 in GatheringPointTransient.
        Assert.True(HourMask.FromHhmm(65535, 65535).IsAlwaysUp);
    }

    [Fact]
    public void HourMask_NextWindow_CurrentOrUpcoming()
    {
        var mask = HourMask.FromHhmm(400, 600);

        var current = mask.NextWindow(At(5));
        Assert.Equal(At(4), current.Start);
        Assert.Equal(At(6), current.End);

        var upcoming = mask.NextWindow(At(10));
        Assert.Equal(At(4).AddMilliseconds(EorzeaTime.RealMillisecondsPerEorzeaDay), upcoming.Start);
        Assert.False(upcoming.Contains(At(10)));
    }

    [Fact]
    public void HourMask_NextWindow_MergesAcrossMidnight()
    {
        var window = HourMask.FromHhmm(2200, 200).NextWindow(At(23));
        Assert.Equal(At(22), window.Start);
        Assert.Equal(At(2).AddMilliseconds(EorzeaTime.RealMillisecondsPerEorzeaDay), window.End);
    }

    [Fact]
    public void Planner_PrefersUpNodeThenCurrentZoneThenJob()
    {
        var item = Item(
            Node(1, territory: 100, job: GatherJob.Miner),
            Node(2, territory: 200, job: GatherJob.Miner),
            Node(3, territory: 200, job: GatherJob.Botanist));

        var plan = Choose(item, territory: 200, job: (uint)GatherJob.Botanist);
        Assert.Equal(3u, plan!.Node.BaseId);

        plan = Choose(item, territory: 300, job: 0);
        Assert.NotNull(plan);
    }

    [Fact]
    public void Planner_OpenNodesCompeteByZoneAndClosedOnesLose()
    {
        var timed = Node(1, territory: 100, kind: NodeKind.Unspoiled, uptime: HourMask.FromHhmm(400, 600));
        var regular = Node(2, territory: 200);
        var item = Item(timed, regular);

        Assert.Equal(2u, Choose(item, territory: 200, now: At(5))!.Node.BaseId);
        Assert.Equal(1u, Choose(item, territory: 100, now: At(5))!.Node.BaseId);
        Assert.Equal(2u, Choose(item, territory: 100, now: At(10))!.Node.BaseId);
    }

    [Fact]
    public void Planner_OnlyClosedTimedNodes_ReturnsEarliestWindow()
    {
        var item = Item(
            Node(1, territory: 100, kind: NodeKind.Unspoiled, uptime: HourMask.FromHhmm(1600, 1800)),
            Node(2, territory: 100, kind: NodeKind.Unspoiled, uptime: HourMask.FromHhmm(1200, 1400)));

        var plan = Choose(item, territory: 100, now: At(5));
        Assert.Equal(2u, plan!.Node.BaseId);
        Assert.False(plan.IsUp(At(5)));
    }

    [Fact]
    public void Planner_SkipsExhaustedTimedNodeUntilNextWindow()
    {
        var item = Item(Node(1, territory: 100, kind: NodeKind.Ephemeral, uptime: HourMask.FromHhmm(400, 800)));

        var plan = Choose(item, territory: 100, now: At(5), exhausted: [1]);
        Assert.False(plan!.IsUp(At(5)));
    }

    [Fact]
    public void Planner_RejectsLevelAndDiadem()
    {
        var item = Item(Node(1, territory: 939), Node(2, territory: 100, level: 90));

        var plan = NodePlanner.Choose(item, At(5), 100, 16, _ => 50, new HashSet<uint>(), allowDiadem: false, out var detail);

        Assert.Null(plan);
        Assert.Contains("云冠群岛", detail);
        Assert.Contains("等级不足", detail);
    }

    [Fact]
    public void Rotation_SpendsNoYieldGpOnCollectables()
    {
        var collectable = Slot() with { Collectable = true };
        var window = new GatheringSnapshot([collectable], IntegrityRemaining: 4, IntegrityMax: 4);

        Assert.Equal(GatherSkill.None, GatherRotation.BeforeGather(window, collectable, 10, false, Skills(gp: 700), new RotationSettings(), false));
    }

    [Fact]
    public void Rotation_UsesYieldOnlyWhenMoreThanOneHitIsNeeded()
    {
        var window = new GatheringSnapshot([Slot()], IntegrityRemaining: 4, IntegrityMax: 4);
        var skills = Skills(gp: 700);

        Assert.Equal(GatherSkill.KingsYield2, GatherRotation.BeforeGather(window, Slot(), 10, false, skills, new RotationSettings(), false));
        Assert.Equal(GatherSkill.None, GatherRotation.BeforeGather(window, Slot(), 1, false, skills, new RotationSettings(), false));
    }

    [Fact]
    public void Rotation_RespectsGpReserve()
    {
        var window = new GatheringSnapshot([Slot()], 4, 4);
        var skill = GatherRotation.BeforeGather(window, Slot(), 10, false, Skills(gp: 520), new RotationSettings { GpReserve = 400 }, false);
        Assert.Equal(GatherSkill.BountifulYield2, skill);
    }

    [Fact]
    public void Collectable_ScoresUseTiersAndFloor()
    {
        var state = Collectable(collectability: 0, low: 400, mid: 600, high: 800);
        Assert.Equal((800, 400), GatherRotation.CollectableScores(state, floor: 0));
        Assert.Equal((800, 700), GatherRotation.CollectableScores(state, floor: 700));
        Assert.Equal((1000, 1000), GatherRotation.CollectableScores(state with { HighThreshold = 0, MidThreshold = 0, LowThreshold = 0 }, floor: 1200));
    }

    [Fact]
    public void Collectable_CollectsAtTargetAndOnLastIntegrityAboveMinimum()
    {
        var skills = Skills(gp: 600);
        Assert.Equal(GatherSkill.Collect, GatherRotation.Collectable(Collectable(800, 400, 600, 800), skills, new RotationSettings(), 0));
        Assert.Equal(GatherSkill.Collect, GatherRotation.Collectable(Collectable(500, 400, 600, 800) with { Integrity = 1 }, skills, new RotationSettings(), 0));
        Assert.NotEqual(GatherSkill.Collect,
            GatherRotation.Collectable(Collectable(500, 400, 600, 800) with { Integrity = 1 }, skills, new RotationSettings(), 700));
    }

    [Fact]
    public void Collectable_PicksMeticulousWhenItReachesTarget()
    {
        var state = Collectable(700, 400, 600, 800) with { MeticulousGain = 150 };
        Assert.Equal(GatherSkill.Meticulous, GatherRotation.Collectable(state, Skills(gp: 0), new RotationSettings(), 0));
    }

    [Fact]
    public void Windmire_TakenOnlyWhenItHalvesTheTrip()
    {
        var windmires = new[] { new Windmire(new(10, 0, 0), new(990, 0, 0)) };
        var player = new System.Numerics.Vector3(0, 0, 0);

        Assert.NotNull(DiademWindmires.Shortcut(player, new(1000, 0, 0), windmires));
        Assert.Null(DiademWindmires.Shortcut(player, new(100, 0, 0), windmires));
        Assert.Null(DiademWindmires.Shortcut(player, new(1000, 0, 0), []));
    }

    // ---------------------------------------------------------------- builders

    private static NodePlan? Choose(GatherItemInfo item, uint territory, uint job = 16, DateTimeOffset? now = null, uint[]? exhausted = null)
        => NodePlanner.Choose(item, now ?? At(5), territory, job, _ => 100, new HashSet<uint>(exhausted ?? []), false, out _);

    private static GatherItemInfo Item(params NodeInfo[] nodes)
    {
        var item = new GatherItemInfo
        {
            ItemId = 5111, GatheringItemId = 1, Name = "测试矿石", Level = 1,
            Hidden = false, Collectable = false, Crystal = false, TreasureMap = false,
        };
        item.Nodes.AddRange(nodes);
        return item;
    }

    private static NodeInfo Node(uint id, uint territory, GatherJob job = GatherJob.Miner, NodeKind kind = NodeKind.Regular,
        HourMask? uptime = null, int level = 1)
    {
        var info = new TerritoryInfo
        {
            Id = territory, Name = $"区域{territory}", MapId = 1, SizeFactor = 1, MapOffsetX = 0, MapOffsetY = 0,
            AetherCurrentSet = 0, WeatherRateId = 0,
        };
        info.Aetherytes.Add(new AetheryteInfo { Id = territory, Name = "以太之光", TerritoryId = territory, MapPosition = default });
        return new NodeInfo
        {
            BaseId = id, Job = job, Level = level, Kind = kind, Uptime = uptime ?? HourMask.AllDay, Territory = info,
            PlaceName = $"点{id}", PointIds = [id * 10], Center = null, Radius = 10,
            ClosestAetheryte = info.Aetherytes[0],
        };
    }

    [Fact]
    public void FirstTimeOverlap_MatchesMinuteByMinuteReference()
    {
        var random = new Random(20261020);
        var period = 8 * EorzeaTime.RealMillisecondsPerEorzeaHour;
        for (var i = 0; i < 20_000; i++)
        {
            var from = DayStart.AddMilliseconds(random.NextInt64(0, 30 * EorzeaTime.RealMillisecondsPerEorzeaDay));
            if (i % 2 == 0)
                from = DateTimeOffset.FromUnixTimeMilliseconds(from.ToUnixTimeMilliseconds() / period * period);
            var to = from.AddMilliseconds(i % 3 == 0 ? period : random.NextInt64(0, 3 * EorzeaTime.RealMillisecondsPerEorzeaDay));
            int start, end;
            switch (i % 5)
            {
                case 0: start = random.Next(0, 24) * 60; end = random.Next(0, 24) * 60; break;
                case 1: start = random.Next(0, 1441); end = start; break;
                case 2: start = random.Next(-60, 1500); end = random.Next(-60, 1500); break;
                default: start = random.Next(0, 1440); end = random.Next(0, 1441); break;
            }

            var now = from.AddMilliseconds(random.NextInt64(-period, 2 * period));
            Assert.Equal(ReferenceOverlap(from, to, start, end, now), EorzeaTime.FirstTimeOverlap(from, to, start, end, now));
        }
    }

    // The original one-minute-step implementation, kept as the reference for FirstTimeOverlap.
    private static UptimeWindow ReferenceOverlap(DateTimeOffset from, DateTimeOffset to, int start, int end, DateTimeOffset now)
    {
        var minute = EorzeaTime.TotalMinutes(from);
        var last   = EorzeaTime.TotalMinutes(to);
        long? openedAt = null;
        for (; minute < last; minute++)
        {
            var ofDay = (int)(minute % 1440);
            var inside = start <= end ? ofDay >= start && ofDay < end : ofDay >= start || ofDay < end;
            if (inside && openedAt == null)
            {
                openedAt = minute;
            }
            else if (!inside && openedAt != null)
            {
                var window = new UptimeWindow(EorzeaTime.StartOfMinute(openedAt.Value), EorzeaTime.StartOfMinute(minute));
                if (window.End > now)
                    return window;
                openedAt = null;
            }
        }

        return openedAt != null
            ? new UptimeWindow(EorzeaTime.StartOfMinute(openedAt.Value), EorzeaTime.StartOfMinute(last))
            : UptimeWindow.Never;
    }

    private static GatheringSlot Slot()
        => new(0, 5111, 100, 0, 0, false, false, false, false);

    private static SkillState Skills(int gp)
        => new(gp, 100, _ => true, skill => skill switch
            {
                GatherSkill.KingsYield2 => 500,
                GatherSkill.KingsYield1 => 400,
                GatherSkill.BountifulYield2 => 100,
                GatherSkill.SolidReason => 300,
                GatherSkill.Scrutiny => 200,
                GatherSkill.Scour or GatherSkill.Brazen or GatherSkill.Meticulous => 0,
                _ => 0,
            }, _ => 1, false, false, false, false, false);

    private static CollectableSnapshot Collectable(int collectability, int low, int mid, int high)
        => new(5111, collectability, 1000, 4, 4, 100, 50, 150, 100, low, mid, high);
}
