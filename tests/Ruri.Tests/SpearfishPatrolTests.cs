using System.Numerics;
using Ruri.Fishing;
using Xunit;

namespace Ruri.Tests;

/// <summary>Search order, point selection and depth rules of spearfishing (2026-11-23 梭鲈 at 特利湖北侧).</summary>
public sealed class SpearfishPatrolTests
{
    private static readonly Vector3 A1 = new(560.6f, -76f, -599.3f);
    private static readonly Vector3 A2 = new(546.9f, -76.3f, -594.2f);
    private static readonly Vector3 B = new(577.5f, -74.4f, -434.2f);

    [Fact]
    public void Patrol_NoneFoundCoversTheWholeCluster_NotOpenedOnlyThePosition()
    {
        var empty = new SpearfishPatrol([A1, A2, B]);
        empty.Record(A1, SpearStopOutcome.NoneFound);
        Assert.True(empty.TryNext(A1, out var next));
        Assert.Equal(B, next);

        var blocked = new SpearfishPatrol([A1, A2, B]);
        blocked.Record(A1, SpearStopOutcome.NotOpened, "原因");
        Assert.True(blocked.TryNext(A1, out next));
        Assert.Equal(A2, next);
        Assert.Contains("看到鱼影但没能打开，原因", blocked.Describe());
    }

    [Fact]
    public void Patrol_StopsAfterItsLaps_AndASpentPointStartsOver()
    {
        var patrol = new SpearfishPatrol([A1, B]);
        for (var lap = 0; lap < SpearfishPatrol.MaxLaps; lap++)
        {
            Assert.True(patrol.TryNext(A1, out var first));
            patrol.Record(first, SpearStopOutcome.NoneFound);
            Assert.True(patrol.TryNext(A1, out var second));
            patrol.Record(second, SpearStopOutcome.NoneFound);
        }

        Assert.False(patrol.TryNext(A1, out _));

        patrol.Record(B, SpearStopOutcome.Spent);
        Assert.True(patrol.TryNext(B, out var other));
        Assert.Equal(A1, other);
    }

    [Fact]
    public void Patrol_RotationIsKeptForTheNextOrder()
    {
        var c = new Vector3(433.6f, -77.1f, -493.7f);
        var patrol = new SpearfishPatrol([A1, A2, B, c]);
        patrol.Record(A2, SpearStopOutcome.Spent); // a sister position counts for the whole point
        Assert.True(patrol.TryNext(A1, out var next));
        Assert.True(next == B || next == c);
        patrol.Record(B, SpearStopOutcome.Spent);
        Assert.True(patrol.TryNext(B, out next));
        Assert.Equal(c, next);
        patrol.Record(c, SpearStopOutcome.Spent);
        Assert.True(patrol.TryNext(c, out next));
        Assert.True(next == A1 || next == A2); // used longest ago

        patrol.Restart();
        Assert.True(patrol.TryNext(c, out next));
        Assert.True(next == A1 || next == A2);
        Assert.Contains("都没试", patrol.Describe());
    }

    [Fact]
    public void Patrol_CatchesKeepItGoing()
    {
        var patrol = new SpearfishPatrol([A1, B]);
        for (var i = 0; i < 2 * SpearfishPatrol.MaxStops; i++)
        {
            Assert.True(patrol.TryNext(A1, out var next));
            patrol.Record(next, SpearStopOutcome.Spent);
            patrol.NoteCatch();
        }
    }

    [Fact]
    public void Patrol_NothingReachable_IsNotRepeated()
    {
        var patrol = new SpearfishPatrol([A1, B]);
        patrol.Record(A1, SpearStopOutcome.Unreachable, "没路");
        patrol.Record(B, SpearStopOutcome.Unreachable, "没路");

        Assert.False(patrol.TryNext(A1, out _));
    }

    [Fact]
    public void Patrol_AlwaysEnds()
    {
        var patrol = new SpearfishPatrol([A1, B]);
        var stops = 0;
        while (patrol.TryNext(A1, out var next))
        {
            patrol.Record(next, SpearStopOutcome.Spent);
            stops++;
        }

        Assert.Equal(SpearfishPatrol.MaxStops, stops);
    }

    [Fact]
    public void Report_IsReadBackAsWritten()
    {
        Assert.Equal(SpearStopOutcome.NoneFound, SpearfishReport.Classify(SpearfishReport.NoneFound(80, 0)));
        Assert.Equal(SpearStopOutcome.Spent, SpearfishReport.Classify(SpearfishReport.NoneFound(80, 12)));
        Assert.Equal(SpearStopOutcome.NotOpened, SpearfishReport.Classify(SpearfishReport.NotOpened("高度差 58 米", 0)));
        Assert.Equal(SpearStopOutcome.Spent, SpearfishReport.Classify(SpearfishReport.NotOpened("高度差 58 米", 2)));
        Assert.Null(SpearfishReport.Classify("钓鱼停止：长时间无法抛竿。"));
        Assert.Null(SpearfishReport.Classify(null));
    }

    [Fact]
    public void Patrol_RefusedPointsStopTheSearch()
    {
        var patrol = new SpearfishPatrol([A1, A2, B]);
        patrol.Record(A1, SpearStopOutcome.Refused, "没反应");
        Assert.True(patrol.TryNext(A1, out var next));
        Assert.Equal(B, next); // the whole cluster is covered
        patrol.Record(B, SpearStopOutcome.Refused, "没反应");
        Assert.False(patrol.TryNext(B, out _));
        Assert.Equal(SpearStopOutcome.Refused, SpearfishReport.Classify(SpearfishReport.Refused("没反应", 0)));
        Assert.Equal(SpearStopOutcome.Spent, SpearfishReport.Classify(SpearfishReport.Refused("没反应", 3)));
    }

    [Fact]
    public void Opening_StandPointAndFacing()
    {
        // From 10 y east: 2 y east of the point, at its depth, looking west.
        var stand = SpearOpening.StandPoint(A1 + new Vector3(10, 5, 0), 0, A1, 2);
        Assert.Equal(A1.X + 2, stand.X, 2);
        Assert.Equal(A1.Y, stand.Y, 2);
        Assert.Equal(-System.MathF.PI / 2, SpearOpening.Facing(stand, A1)!.Value, 2);

        // On top of it: steps back from the facing (0 looks to +Z), and no facing is computed.
        var back = SpearOpening.StandPoint(A1, 0, A1, 2);
        Assert.Equal(A1.Z - 2, back.Z, 2);
        Assert.Null(SpearOpening.Facing(A1, A1));
        Assert.Equal(A1, SpearOpening.StandPoint(A1 + new Vector3(10, 0, 0), 0, A1, 0));
    }

    [Fact]
    public void Opening_MessagesAndAddons()
    {
        Assert.NotNull(SpearOpening.FatalReason(new SpearMessage(0, "没有捕鱼用副工具，无法捕鱼。")));
        Assert.NotNull(SpearOpening.FatalReason(new SpearMessage(3589, string.Empty)));
        Assert.Null(SpearOpening.FatalReason(new SpearMessage(3571, "在特利湖北侧开始捕鱼。")));
        Assert.Equal(["SpearFishing"], SpearOpening.NewAddons(["_ActionBar"], ["SpearFishing", "_ActionBar"]));

        var node = new SpearNode(7, 34955, A1, true);
        var text = SpearOpening.Describe(new SpearState { Position = A1, TargetId = 7, OffHandItemId = 0 }, node);
        Assert.Contains("target = point", text);
        Assert.Contains("off-hand 0", text);
    }

    [Fact]
    public void Approach_HeightCounts()
    {
        Assert.Null(SpearApproach.Problem(A1, A1));
        Assert.Contains("没潜下去（高度差 58 米）", SpearApproach.Problem(A1 with { Y = -18 }, A1));
        Assert.Contains("水平还差", SpearApproach.Problem(A2, A1));
        Assert.NotNull(SpearApproach.Problem(null, A1));

        Assert.True(SpearApproach.Needs3DPath(A1 with { Y = -18 }, A1, diving: false));
        Assert.True(SpearApproach.Needs3DPath(A2, A1, diving: true));
        Assert.False(SpearApproach.Needs3DPath(A2, A1, diving: false));
    }

    [Fact]
    public void Book_FailedPointIsRetriedThenReportedExhausted()
    {
        var book = new SpearNodeBook();
        SpearNode[] nodes = [new(1, 34953, A2, true)];
        long now = 0;
        for (var i = 0; i < SpearNodeBook.MaxTries; i++)
        {
            Assert.True(book.TryPick(nodes, A1, 80, now, out var picked, out _));
            Assert.Equal(1ul, picked.Id);
            book.Failed(1, now, "打不开");
            Assert.False(book.TryPick(nodes, A1, 80, now + 1, out _, out var exhausted));
            Assert.Equal(i == SpearNodeBook.MaxTries - 1, exhausted);
            now += SpearNodeBook.RetryDelayMs;
        }

        Assert.Equal("打不开", book.LastFailure);
    }

    [Fact]
    public void Book_SpentPointComesBackOnlyAfterGoingDark()
    {
        var book = new SpearNodeBook();
        SpearNode up = new(1, 34953, A2, true);
        book.Spent(1);

        Assert.False(book.TryPick([up], A1, 80, 0, out _, out var exhausted));
        Assert.False(exhausted);
        Assert.False(book.TryPick([up with { Targetable = false }], A1, 80, 0, out _, out _));
        Assert.True(book.TryPick([up], A1, 80, 0, out _, out _));
    }

    [Fact]
    public void Book_PicksTheNearestSelectablePointInRange_AndDescribesAll()
    {
        var book = new SpearNodeBook();
        SpearNode[] nodes = [new(1, 34953, A1, false), new(2, 34953, A2, true), new(3, 34954, B, true)];

        Assert.True(book.TryPick(nodes, A1, 80, 0, out var picked, out _));
        Assert.Equal(2ul, picked.Id);

        var text = book.Describe(nodes, A1);
        Assert.StartsWith("3 gathering points loaded: 34953@", text);
        Assert.Contains("not targetable", text);
        Assert.Contains("34954@", text);
        Assert.Equal("0 gathering points loaded", book.Describe([], A1));
    }
}
