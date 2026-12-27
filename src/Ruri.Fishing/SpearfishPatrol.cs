using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Ruri.Fishing;

/// <summary>One gathering point of the object table while spearfishing.</summary>
public readonly record struct SpearNode(ulong Id, uint BaseId, Vector3 Position, bool Targetable);

/// <summary>How one stop of a spearfishing search ended.</summary>
public enum SpearStopOutcome
{
    /// <summary>No selectable shadow point was seen around the stop.</summary>
    NoneFound,

    /// <summary>Shadow points were seen but could not be reached or opened from there.</summary>
    NotOpened,

    /// <summary>The player stood at a point and no way of interacting opened it.</summary>
    Refused,

    /// <summary>Shadow points were speared there; the points have rotated to other positions.</summary>
    Spent,

    /// <summary>The player could not get to the stop (no path, or stayed above the water).</summary>
    Unreachable,
}

/// <summary>
/// The spearfishing loop's end messages. The provider only returns text, so writer and reader
/// share this class.
/// </summary>
public static partial class SpearfishReport
{
    private const string NoneFoundMark = "没有可刺的鱼影";
    private const string NotOpenedMark = "鱼影点但无法到达或打开";
    private const string RefusedMark = "鱼影点但点了没反应";

    public static string NoneFound(float radius, int sessions)
        => $"刺鱼停止：附近 {radius:0} 米内{NoneFoundMark}（已刺 {sessions} 个鱼影点）。";

    public static string NotOpened(string reason, int sessions)
        => $"刺鱼停止：看到{NotOpenedMark}（{reason}；已刺 {sessions} 个鱼影点）。";

    public static string Refused(string reason, int sessions)
        => $"刺鱼停止：看到{RefusedMark}（{reason}；已刺 {sessions} 个鱼影点）。";

    /// <summary>What an end message says about the stop; null when it is about something else.</summary>
    public static SpearStopOutcome? Classify(string? detail)
    {
        if (string.IsNullOrEmpty(detail))
            return null;
        var notOpened = detail.Contains(NotOpenedMark, StringComparison.Ordinal);
        var refused = detail.Contains(RefusedMark, StringComparison.Ordinal);
        if (!notOpened && !refused && !detail.Contains(NoneFoundMark, StringComparison.Ordinal))
            return null;
        var match = SessionsPattern().Match(detail);
        if (match.Success && int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) > 0)
            return SpearStopOutcome.Spent;
        if (refused)
            return SpearStopOutcome.Refused;
        return notOpened ? SpearStopOutcome.NotOpened : SpearStopOutcome.NoneFound;
    }

    [GeneratedRegex(@"已刺 (\d{1,6}) 个")]
    private static partial Regex SessionsPattern();
}

/// <summary>
/// Order in which the recorded positions of a spearfishing spot are searched. A spot has a few
/// gathering points with several possible positions each, and only some are up at a time, often
/// further apart than one search reaches (特利湖北侧: three clusters about 150 yalms apart).
/// </summary>
public sealed class SpearfishPatrol
{
    /// <summary>Everything this close to a stop was seen from it.</summary>
    public const float CoverRadius = 50f;

    /// <summary>Full rounds without a speared point before giving up.</summary>
    public const int MaxLaps = 2;

    /// <summary>Upper bound on stops without a catch, however often points were speared.</summary>
    public const int MaxStops = 40;

    /// <summary>Stops whose points all refused every way of interacting; a further point would too.</summary>
    public const int MaxRefusedStops = 2;

    private readonly Vector3[] _positions;
    private readonly HashSet<int> _done = [];
    private readonly List<(Vector3 Position, SpearStopOutcome Outcome, string? Reason)> _history = [];
    private int _lap = 1;
    private bool _reachedThisLap;
    private int _refused;
    private int _stopsSinceCatch;

    // Positions within CoverRadius of each other belong to one gathering point: only one of them
    // is up at a time, and none until the other points were used.
    private readonly int[] _cluster;
    private readonly Dictionary<int, int> _spentOrder = [];
    private int _spentCount;

    public SpearfishPatrol(IEnumerable<Vector3> positions)
    {
        ArgumentNullException.ThrowIfNull(positions);
        _positions = positions.Distinct().ToArray();
        _cluster = new int[_positions.Length];
        Array.Fill(_cluster, -1);
        for (var i = 0; i < _positions.Length; i++)
        {
            if (_cluster[i] >= 0)
                continue;
            _cluster[i] = i;
            for (var changed = true; changed;)
            {
                changed = false;
                for (var a = 0; a < _positions.Length; a++)
                {
                    for (var b = 0; b < _positions.Length; b++)
                    {
                        if (_cluster[a] != i || _cluster[b] >= 0 || Vector3.Distance(_positions[a], _positions[b]) > CoverRadius)
                            continue;
                        _cluster[b] = i;
                        changed = true;
                    }
                }
            }
        }
    }

    /// <summary>Starts a new order. The order in which the points were used stays known, so the one used last comes last.</summary>
    public void Restart()
    {
        _done.Clear();
        _history.Clear();
        _lap = 1;
        _reachedThisLap = false;
        _refused = 0;
        _stopsSinceCatch = 0;
    }

    /// <summary>The wanted fish was caught since the last call.</summary>
    public void NoteCatch() => _stopsSinceCatch = 0;

    private int SpentRank(int index) => _spentOrder.GetValueOrDefault(_cluster[index]);

    public int Count => _positions.Length;

    /// <summary>
    /// Next position to search: of the points not searched in this lap, those never used or used
    /// longest ago first (a used point only comes back after the others), the nearest of them.
    /// False when every lap is used up.
    /// </summary>
    public bool TryNext(Vector3? from, out Vector3 position)
    {
        position = default;
        if (_positions.Length == 0 || _stopsSinceCatch >= MaxStops || _refused >= MaxRefusedStops)
            return false;
        if (_done.Count >= _positions.Length)
        {
            // Nowhere could be reached: another round would only repeat the same trips.
            if (_lap >= MaxLaps || !_reachedThisLap)
                return false;
            _lap++;
            _done.Clear();
            _reachedThisLap = false;
        }

        var best = -1;
        var bestKey = (Rank: int.MaxValue, Distance: float.MaxValue);
        for (var i = 0; i < _positions.Length; i++)
        {
            if (_done.Contains(i))
                continue;
            var distance = from is { } f ? Vector3.DistanceSquared(f, _positions[i]) : i;
            var key = (SpentRank(i), distance);
            if (key.CompareTo(bestKey) >= 0)
                continue;
            best = i;
            bestKey = key;
        }

        if (best < 0)
            return false;
        position = _positions[best];
        return true;
    }

    /// <summary>Records how the stop at <paramref name="position"/> ended.</summary>
    public void Record(Vector3 position, SpearStopOutcome outcome, string? reason = null)
    {
        _history.Add((position, outcome, reason));
        _stopsSinceCatch++;
        _reachedThisLap |= outcome != SpearStopOutcome.Unreachable;
        if (outcome == SpearStopOutcome.Spent)
        {
            // Other positions come up once a point is spent, so all of them count again.
            _lap = 1;
            _done.Clear();
            _refused = 0;
            MarkSpent(position);
            return;
        }

        if (outcome == SpearStopOutcome.Refused)
            _refused++;

        for (var i = 0; i < _positions.Length; i++)
        {
            var distance = Vector3.Distance(_positions[i], position);
            if (distance < 1f || outcome is SpearStopOutcome.NoneFound or SpearStopOutcome.Refused && distance <= CoverRadius)
                _done.Add(i);
        }
    }

    /// <summary>All positions of the point used at <paramref name="position"/> go to the end of the rotation.</summary>
    private void MarkSpent(Vector3 position)
    {
        var nearest = -1;
        for (var i = 0; i < _positions.Length; i++)
        {
            if (nearest < 0 || Vector3.DistanceSquared(_positions[i], position) < Vector3.DistanceSquared(_positions[nearest], position))
                nearest = i;
        }

        if (nearest < 0)
            return;
        _spentOrder[_cluster[nearest]] = ++_spentCount;
        for (var i = 0; i < _positions.Length; i++)
        {
            if (_cluster[i] == _cluster[nearest])
                _done.Add(i);
        }
    }

    /// <summary>What was tried, in Chinese, for the order result.</summary>
    public string Describe()
    {
        if (_history.Count == 0)
            return $"记录的 {_positions.Length} 个鱼影位置都没试";
        var tried = _history
            .GroupBy(h => h.Position)
            .Select(g =>
            {
                var last = g.Last();
                var what = last.Outcome switch
                {
                    SpearStopOutcome.NoneFound => "没看到鱼影",
                    SpearStopOutcome.NotOpened => "看到鱼影但没能打开",
                    SpearStopOutcome.Refused => "鱼影点没反应",
                    SpearStopOutcome.Spent => "刺过",
                    _ => "没到",
                };
                var reason = string.IsNullOrEmpty(last.Reason) ? string.Empty : $"，{last.Reason}";
                return $"({g.Key.X:0},{g.Key.Y:0},{g.Key.Z:0}) {what}{reason}";
            });
        return $"记录了 {_positions.Length} 个鱼影位置，共停 {_history.Count} 次：{string.Join("；", tried)}";
    }
}

/// <summary>Where the player is relative to a shadow point (points sit on the lake or sea bed).</summary>
public static class SpearApproach
{
    /// <summary>Within this (3D) no trip is needed before interacting.</summary>
    public const float InReach = 3f;

    public const float HorizontalTolerance = 8f;

    /// <summary>More height difference than this means the player is still above the water.</summary>
    public const float VerticalTolerance = 5f;

    public static float Horizontal(Vector3 player, Vector3 point)
        => Vector2.Distance(new Vector2(player.X, player.Z), new Vector2(point.X, point.Z));

    public static float HeightGap(Vector3 player, Vector3 point) => MathF.Abs(player.Y - point.Y);

    /// <summary>A path that has to change depth, or that starts under water, must be three-dimensional.</summary>
    public static bool Needs3DPath(Vector3 player, Vector3 point, bool diving)
        => diving || HeightGap(player, point) > VerticalTolerance;

    /// <summary>Why the player is not at the point, in Chinese; null when they are.</summary>
    public static string? Problem(Vector3? player, Vector3 point)
    {
        if (player is not { } at)
            return "读不到角色位置";
        var horizontal = Horizontal(at, point);
        var gap = HeightGap(at, point);
        if (horizontal > HorizontalTolerance)
            return $"水平还差 {horizontal:0} 米、高度差 {gap:0} 米";
        if (gap <= VerticalTolerance)
            return null;
        return at.Y > point.Y ? $"到了上方但没潜下去（高度差 {gap:0} 米）" : $"高度差 {gap:0} 米";
    }
}

/// <summary>
/// Which loaded points belong to the spot being fished: those with a recorded position (and every
/// point with the same id), as far as the object table reaches (about 150 yalms). Without recorded
/// positions: whatever is near.
/// </summary>
public sealed class SpearSpotFilter
{
    private const float KnownPositionTolerance = 3f;
    private readonly IReadOnlyList<Vector3> _positions;
    private readonly HashSet<uint> _points = [];

    public SpearSpotFilter(IReadOnlyList<Vector3>? positions) => _positions = positions ?? [];

    public void Opened(uint baseId) => _points.Add(baseId);

    public IReadOnlyList<SpearNode> Apply(IReadOnlyList<SpearNode> nodes, Vector3 player, float nearRadius)
    {
        foreach (var node in nodes)
        {
            if (_positions.Any(p => Vector3.Distance(p, node.Position) <= KnownPositionTolerance))
                _points.Add(node.BaseId);
        }

        // With recorded positions only the spot's own points are touched, near or far; without
        // them whatever is near, plus points that were opened before.
        var known = _positions.Count > 0 && _points.Count > 0;
        return nodes
            .Where(n => _points.Contains(n.BaseId) || !known && Vector3.Distance(player, n.Position) <= nearRadius)
            .ToArray();
    }
}

/// <summary>
/// Picks shadow points for one spearfishing run. A point that could not be opened is offered
/// again after a pause (a few times); a spent one only after it went dark and came up again.
/// </summary>
public sealed class SpearNodeBook
{
    public const long RetryDelayMs = 5000;
    public const int MaxTries = 3;

    private readonly Dictionary<ulong, (int Failures, long RetryAt)> _failed = [];
    private readonly HashSet<ulong> _spent = [];

    /// <summary>Why the last point failed, in Chinese; null when none did.</summary>
    public string? LastFailure { get; private set; }

    public void Spent(ulong id)
    {
        _failed.Remove(id);
        _spent.Add(id);
    }

    public void Failed(ulong id, long now, string reason)
    {
        _failed.TryGetValue(id, out var entry);
        _failed[id] = (entry.Failures + 1, now + RetryDelayMs);
        LastFailure = reason;
        LastRefused = false;
    }

    /// <summary>No more tries for this point (every way of opening it was used).</summary>
    public void GiveUp(ulong id, string reason)
    {
        _failed[id] = (MaxTries, 0);
        LastFailure = reason;
        LastRefused = true;
    }

    /// <summary>The last failure was a point that refused to open, not one that was not reached.</summary>
    public bool LastRefused { get; private set; }

    /// <summary>
    /// Nearest selectable point within <paramref name="radius"/>. <paramref name="exhausted"/> is
    /// true when selectable points are there but every one has used up its tries.
    /// </summary>
    public bool TryPick(IReadOnlyList<SpearNode> nodes, Vector3 player, float radius, long now, out SpearNode picked, out bool exhausted)
    {
        picked = default;
        exhausted = false;
        var found = false;
        var waiting = false;
        var used = false;
        var best = radius * radius;
        foreach (var node in nodes)
        {
            if (!node.Targetable)
            {
                // Dark: when it comes up again it is a fresh point.
                _spent.Remove(node.Id);
                _failed.Remove(node.Id);
                continue;
            }

            var distance = Vector3.DistanceSquared(player, node.Position);
            if (distance > radius * radius || _spent.Contains(node.Id))
                continue;
            if (_failed.TryGetValue(node.Id, out var entry))
            {
                if (entry.Failures >= MaxTries)
                {
                    used = true;
                    continue;
                }

                if (now < entry.RetryAt)
                {
                    waiting = true;
                    continue;
                }
            }

            if (distance > best)
                continue;
            best = distance;
            picked = node;
            found = true;
        }

        exhausted = !found && !waiting && used;
        return found;
    }

    /// <summary>Every loaded gathering point, nearest first, for the log.</summary>
    public string Describe(IReadOnlyList<SpearNode> nodes, Vector3 player)
    {
        if (nodes.Count == 0)
            return "0 gathering points loaded";
        var shown = nodes
            .OrderBy(n => Vector3.DistanceSquared(player, n.Position))
            .Take(12)
            .Select(n =>
                $"{n.BaseId}@{n.Position:0.0} {Vector3.Distance(player, n.Position):0}y (dy {n.Position.Y - player.Y:0}) "
                + (n.Targetable ? "targetable" : "not targetable")
                + (_spent.Contains(n.Id) ? " spent" : string.Empty)
                + (_failed.TryGetValue(n.Id, out var f) ? $" failed x{f.Failures}" : string.Empty));
        return $"{nodes.Count} gathering points loaded: {string.Join("; ", shown)}";
    }
}
