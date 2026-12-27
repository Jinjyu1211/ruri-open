using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Ruri.Fishing;

/// <summary>How a throw ended, as far as the game said.</summary>
public enum SpearThrowResult
{
    /// <summary>No message arrived.</summary>
    Unknown,
    Hit,
    Miss,
}

/// <summary>A throw about to be sent, with what it is based on.</summary>
/// <param name="Lane">Lane index 0–2.</param>
/// <param name="ToCentre">Pixels the fish's head still has to swim to the spear's line; negative when past it.</param>
/// <param name="Velocity">Measured speed in pixels per second (absolute); 0 when not measured yet.</param>
/// <param name="Aim">Distance before the line at which this throw was planned.</param>
/// <param name="OthersAtLine">Other fish inside the hit zone at the same moment.</param>
public readonly record struct SpearThrow(int Lane, byte Size, ushort Speed, float ToCentre, float Velocity, float Aim, int OthersAtLine)
{
    /// <summary>Milliseconds until the head reaches the line; null when the speed is unknown.</summary>
    public float? MillisToCentre => Velocity > 1 ? ToCentre / Velocity * 1000f : null;
}

/// <summary>
/// Learns, per fish size and speed, how long before the spear's line to throw. It starts with
/// AutoHook's rule (as soon as the head is inside the hit zone) and only moves on when the game
/// reports mostly misses.
/// </summary>
public sealed class SpearAimBook
{
    /// <summary>Throw distances to try, as a share of the hit zone's half width.</summary>
    internal static readonly float[] Shares = [1f, 0.3f, 1.8f];

    /// <summary>Resolved throws before a share is judged.</summary>
    internal const int JudgeAfter = 3;

    /// <summary>A share hitting at least this often stays.</summary>
    internal const float GoodRate = 0.5f;

    private sealed class Entry
    {
        public int Current;
        public readonly int[] Throws = new int[Shares.Length];
        public readonly int[] Hits = new int[Shares.Length];
    }

    private readonly Dictionary<(byte, ushort), Entry> _entries = [];

    public float Distance(byte size, ushort speed, float hitbox)
        => hitbox * Shares[_entries.TryGetValue((size, speed), out var entry) ? entry.Current : 0];

    public void Record(byte size, ushort speed, bool hit)
    {
        if (!_entries.TryGetValue((size, speed), out var entry))
            _entries[(size, speed)] = entry = new Entry();
        entry.Throws[entry.Current]++;
        if (hit)
            entry.Hits[entry.Current]++;
        if (entry.Throws[entry.Current] < JudgeAfter || Rate(entry, entry.Current) >= GoodRate)
            return;

        var untried = Array.FindIndex(entry.Throws, t => t < JudgeAfter);
        entry.Current = untried >= 0
            ? untried
            : Enumerable.Range(0, Shares.Length).MaxBy(i => Rate(entry, i));
    }

    private static float Rate(Entry entry, int index)
        => entry.Throws[index] == 0 ? 0 : (float)entry.Hits[index] / entry.Throws[index];
}

/// <summary>What one open spearfishing window needs to choose a skill.</summary>
public readonly record struct SpearSkillState(
    int Gp,
    int MaxGp,
    int AnglersArt,
    bool HasVitalSight,
    bool HasNaturesBounty,
    int Wariness,
    int WarinessMax,
    bool TargetVisible,
    bool TargetNearLine,
    bool UseThaliaksFavor,
    bool UseNaturesBounty);

/// <summary>Skill choice inside the window. Costs and conditions are the client's action sheet's (2026.11.03).</summary>
public static class SpearSkills
{
    public const int BaitedBreathGp = 300;
    public const int NaturesBountyGp = 100;
    public const int VitalSightArt = 2;
    public const int ThaliaksFavorArt = 3;
    public const int ThaliaksFavorGp = 150;

    /// <summary>Baited Breath lowers wariness; used once the gauge is this full (it is refused when the gauge flashes).</summary>
    public const int BaitedBreathFromPercent = 40;

    /// <summary>Action id to use now, 0 for none. Nothing is used while a wanted fish is about to cross the line.</summary>
    public static uint Choose(in SpearSkillState s, Func<uint, bool> ready)
    {
        if (s.TargetNearLine)
            return 0;
        if (s.TargetVisible && ready(FishingActions.ElectricCurrent))
            return FishingActions.ElectricCurrent;
        if (s.WarinessMax > 0 && s.Wariness * 100 >= s.WarinessMax * BaitedBreathFromPercent
            && s.Gp >= BaitedBreathGp && ready(FishingActions.BaitedBreath))
            return FishingActions.BaitedBreath;
        if (s.AnglersArt >= VitalSightArt && !s.HasVitalSight && ready(FishingActions.VitalSight))
            return FishingActions.VitalSight;
        if (s.UseThaliaksFavor && s.AnglersArt >= ThaliaksFavorArt && s.Gp + ThaliaksFavorGp <= s.MaxGp && ready(FishingActions.ThaliaksFavor))
            return FishingActions.ThaliaksFavor;
        if (s.UseNaturesBounty && !s.HasNaturesBounty && s.Gp >= NaturesBountyGp && ready(FishingActions.NaturesBounty))
            return FishingActions.NaturesBounty;
        return 0;
    }
}

/// <summary>
/// One open spearfishing window: follows the fish in the three lanes, plans throws and collects
/// what happened. Pure; the engine feeds it frames and game messages.
/// </summary>
public sealed class SpearSession
{
    private const int Lanes = 3;

    /// <summary>A jump of more pixels than this between frames is another fish in the same lane.</summary>
    private const float JumpPixels = 120f;
    private const long ResultTimeoutMs = 3000;

    /// <summary>"Near the line": no skill is used when a wanted fish crosses within this time.</summary>
    private const float NearLineMs = 900f;

    private struct Track
    {
        public bool Active;
        public byte Size;
        public ushort Speed;
        public bool Inverse;
        public float X;
        public long At;

        /// <summary>Signed pixels per second, 0 until measured.</summary>
        public float Velocity;
    }

    private readonly SpearfishTarget _target;
    private readonly float _hitbox;
    private readonly SpearAimBook _aims;
    private readonly Action<string>? _debug;
    private readonly Track[] _tracks = new Track[Lanes];
    private readonly Dictionary<(byte, ushort), int> _seen = [];
    private readonly SortedDictionary<uint, int> _messages = [];
    private readonly Dictionary<uint, int> _skills = [];
    private readonly long _startedAt;
    private (SpearThrow Throw, long At, int Wariness)? _pending;
    private int _wariness;
    private int _warinessMax;
    private int? _firstWariness;

    public SpearSession(SpearfishTarget target, float hitbox, SpearAimBook aims, long now, Action<string>? debug = null)
    {
        _target = target;
        _hitbox = Math.Max(1f, hitbox);
        _aims = aims ?? throw new ArgumentNullException(nameof(aims));
        _debug = debug;
        _startedAt = now;
    }

    public int Throws { get; private set; }
    public int Hits { get; private set; }
    public int Misses { get; private set; }

    /// <summary>Wanted fish that appeared.</summary>
    public int TargetsSeen { get; private set; }

    /// <summary>A wanted fish is on screen.</summary>
    public bool TargetVisible { get; private set; }

    /// <summary>A wanted fish crosses the line very soon.</summary>
    public bool TargetNearLine { get; private set; }

    /// <summary>A throw waits for its result.</summary>
    public bool AwaitingResult => _pending is not null;

    /// <summary>Feeds one frame.</summary>
    public void Observe(ReadOnlySpan<SpearfishLane> lanes, float laneWidth, int wariness, int warinessMax, long now)
    {
        _wariness = wariness;
        _warinessMax = warinessMax;
        _firstWariness ??= wariness;
        if (_pending is { } p && now - p.At > ResultTimeoutMs)
            Resolve(SpearThrowResult.Unknown, 0, now);

        TargetVisible = false;
        TargetNearLine = false;
        for (var i = 0; i < Lanes && i < lanes.Length; i++)
        {
            ref var track = ref _tracks[i];
            ref readonly var lane = ref lanes[i];
            if (!lane.Available || lane.Width <= 0)
            {
                if (track.Active)
                    _debug?.Invoke($"lane {i}: gone at x={track.X:0} v={track.Velocity:0}");
                track = default;
                continue;
            }

            var isNew = !track.Active || track.Size != lane.Size || track.Speed != lane.Speed || track.Inverse != lane.InverseDirection
                || MathF.Abs(lane.X - track.X) > JumpPixels;
            if (isNew)
            {
                track = new Track { Active = true, Size = lane.Size, Speed = lane.Speed, Inverse = lane.InverseDirection, X = lane.X, At = now };
                var key = (lane.Size, lane.Speed);
                _seen[key] = _seen.GetValueOrDefault(key) + 1;
                var wanted = _target.Matches(lane.Size, lane.Speed);
                if (wanted)
                    TargetsSeen++;
                _debug?.Invoke($"lane {i}: {(wanted ? "wanted" : "other")} fish size={lane.Size} speed={lane.Speed} "
                    + $"{(lane.InverseDirection ? "inverse" : "normal")} x={lane.X:0} width={lane.Width:0} laneWidth={laneWidth:0}");
            }
            else if (now > track.At && MathF.Abs(lane.X - track.X) > 0.01f)
            {
                var velocity = (lane.X - track.X) / (now - track.At) * 1000f;
                track.Velocity = track.Velocity == 0 ? velocity : track.Velocity * 0.7f + velocity * 0.3f;
                track.X = lane.X;
                track.At = now;
            }

            if (!_target.Matches(lane.Size, lane.Speed))
                continue;
            TargetVisible = true;
            var toCentre = ToCentre(lane, track.Velocity, laneWidth);
            if (track.Velocity != 0 && toCentre > -_hitbox && toCentre / MathF.Abs(track.Velocity) * 1000f < NearLineMs)
                TargetNearLine = true;
        }
    }

    /// <summary>Distance the head still has to swim to the line (positive before it), in pixels.</summary>
    private static float ToCentre(in SpearfishLane lane, float velocity, float laneWidth)
    {
        var offset = SpearfishDecider.HeadOffset(lane, laneWidth);
        return velocity == 0 ? MathF.Abs(offset) : -offset * MathF.Sign(velocity);
    }

    /// <summary>
    /// The throw to make this frame. A fish is thrown at from its learned distance before the line
    /// up to one hit zone behind it; without a measured speed AutoHook's symmetric rule applies.
    /// </summary>
    public bool TryPlan(ReadOnlySpan<SpearfishLane> lanes, float laneWidth, out SpearThrow plan)
    {
        plan = default;
        if (laneWidth <= 0 || AwaitingResult)
            return false;
        for (var i = 0; i < Lanes && i < lanes.Length; i++)
        {
            ref readonly var lane = ref lanes[i];
            if (!lane.Available || lane.Width <= 0 || !_target.Matches(lane.Size, lane.Speed))
                continue;
            var velocity = _tracks[i].Velocity;
            var aim = _aims.Distance(lane.Size, lane.Speed, _hitbox);
            var toCentre = ToCentre(lane, velocity, laneWidth);
            if (toCentre > aim || toCentre < -_hitbox)
                continue;

            var others = 0;
            for (var j = 0; j < Lanes && j < lanes.Length; j++)
            {
                if (j != i && lanes[j].Available && lanes[j].Width > 0 && MathF.Abs(SpearfishDecider.HeadOffset(lanes[j], laneWidth)) <= _hitbox)
                    others++;
            }

            plan = new SpearThrow(i, lane.Size, lane.Speed, toCentre, MathF.Abs(velocity), aim, others);
            return true;
        }

        return false;
    }

    /// <summary>The planned throw was accepted by the client.</summary>
    public void Thrown(SpearThrow plan, long now)
    {
        Throws++;
        _pending = (plan, now, _wariness);
        _debug?.Invoke($"throw {Throws}: lane {plan.Lane} size={plan.Size} speed={plan.Speed} toCentre={plan.ToCentre:0.0}px v={plan.Velocity:0}px/s "
            + $"predicted {(plan.MillisToCentre is { } ms ? $"{ms:0}ms" : "?")} before the line, aim={plan.Aim:0.0}px, "
            + $"others at line={plan.OthersAtLine}, wariness={_wariness}/{_warinessMax}");
    }

    public void SkillUsed(uint actionId)
    {
        _skills[actionId] = _skills.GetValueOrDefault(actionId) + 1;
        _debug?.Invoke($"skill {actionId}, wariness={_wariness}/{_warinessMax}");
    }

    /// <summary>A game log message while the window is open.</summary>
    public void Message(uint id, string text, long now)
    {
        _messages[id] = _messages.GetValueOrDefault(id) + 1;
        _debug?.Invoke($"message {id}: {text}");
        var result = ResultOf(id);
        if (result != SpearThrowResult.Unknown)
            Resolve(result, id, now);
    }

    private void Resolve(SpearThrowResult result, uint messageId, long now)
    {
        if (_pending is not { } pending)
            return;
        _pending = null;
        switch (result)
        {
            case SpearThrowResult.Hit:
                Hits++;
                _aims.Record(pending.Throw.Size, pending.Throw.Speed, true);
                break;
            case SpearThrowResult.Miss:
                Misses++;
                // Other reasons for an empty throw (gathering rating) say nothing about the aim.
                if (messageId is 3581 or 3580)
                    _aims.Record(pending.Throw.Size, pending.Throw.Speed, false);
                break;
        }

        _debug?.Invoke($"throw {Throws} result: {result} (message {messageId}) after {now - pending.At}ms, "
            + $"toCentre was {pending.Throw.ToCentre:0.0}px, wariness {pending.Wariness} -> {_wariness}/{_warinessMax}");
    }

    /// <summary>LogMessage rows of the CN client 2026.11.03 that report a spear throw.</summary>
    public static SpearThrowResult ResultOf(uint messageId)
        => messageId switch
        {
            3576 or 3577 => SpearThrowResult.Hit,                          // 获得了（星寸）
            3580 or 3581 or 3582 or 3586 or 3591 or 3592 => SpearThrowResult.Miss, // 没有捕到任何东西 / 鱼逃走了
            _ => SpearThrowResult.Unknown,
        };

    /// <summary>One line about the window for the log.</summary>
    public string Summary(long now)
    {
        if (_pending is not null)
            Resolve(SpearThrowResult.Unknown, 0, now);
        var seen = _seen.Count == 0
            ? "none"
            : string.Join(" ", _seen.OrderBy(s => s.Key).Select(s => $"{s.Key.Item1}/{s.Key.Item2}x{s.Value}{(_target.Matches(s.Key.Item1, s.Key.Item2) ? "*" : string.Empty)}"));
        return $"{(now - _startedAt) / 1000.0:0.0}s, wanted fish {TargetsSeen}, throws {Throws} (hit {Hits}, miss {Misses}, no message {Throws - Hits - Misses}), "
            + $"fish size/speed seen: {seen}, wariness {_firstWariness?.ToString(CultureInfo.InvariantCulture) ?? "?"} -> {_wariness}/{_warinessMax}, "
            + $"skills [{string.Join(" ", _skills.Select(s => $"{s.Key}x{s.Value}"))}], "
            + $"messages [{string.Join(" ", _messages.Select(m => $"{m.Key}x{m.Value}"))}]";
    }
}
