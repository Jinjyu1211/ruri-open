using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Core.Dailies;

/// <summary>How far a leve of the journal is.</summary>
public enum LeveProgress
{
    /// <summary>Not in the journal (never accepted, given up, or its reward was taken).</summary>
    Gone,

    /// <summary>Accepted or under way.</summary>
    Open,

    /// <summary>A field leve that ran out of time or was broken off: trying again costs allowances.</summary>
    Failed,

    /// <summary>A field leve whose objective is met: the issuer pays out (领取报酬).</summary>
    Completed,

    /// <summary>A sequence nobody has seen: nothing is done with it.</summary>
    Unknown,
}

/// <summary>One slot of the gathering window (chance in percent, -1 = not readable).</summary>
public readonly record struct LeveGatherSlot(uint ItemId, int Chance);

/// <summary>Rules of mining / botany leves in the field. Facts: sheets LeveSystemDefine, leve/GuildleveAssignment, LeveString.</summary>
public static class FieldLeves
{
    /// <summary>LeveSystemDefine GL_SEQ_ACCEPTED / GL_SEQ_RETRY / GL_SEQ_FINISH.</summary>
    public const int SequenceAccepted = 1;

    public const int SequenceRetry = 3;
    public const int SequenceFinished = 255;

    /// <summary>Closer than this, a place counts as looked at.</summary>
    public const float SearchReach = 25f;

    public static LeveProgress ProgressOf(IEnumerable<(uint LeveId, int Sequence)> journal, uint leveId)
    {
        ArgumentNullException.ThrowIfNull(journal);
        foreach (var (id, sequence) in journal)
        {
            if (id == leveId)
                return sequence switch
                {
                    SequenceAccepted => LeveProgress.Open,
                    SequenceRetry => LeveProgress.Failed,
                    SequenceFinished => LeveProgress.Completed,
                    _ => LeveProgress.Unknown,
                };
        }

        return LeveProgress.Gone;
    }

    /// <summary>
    /// The next node: the nearest one in sight that is not being left alone for now. Nodes of a
    /// procurance leve (four nodes, 45 items) come back, so a node gathered once is not done for good.
    /// </summary>
    public static (uint NodeId, Vector3 Position)? NextNode(
        IEnumerable<(uint NodeId, Vector3 Position)> visible, IEnumerable<(Vector3 Position, DateTime Until)> leaveAlone, Vector3 player, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(visible);
        ArgumentNullException.ThrowIfNull(leaveAlone);
        var skipped = leaveAlone.Where(l => l.Until > now).Select(static l => l.Position).ToList();
        return visible.Where(v => !skipped.Any(p => Vector3.Distance(p, v.Position) < 2f))
            .OrderBy(v => Vector3.Distance(v.Position, player))
            .Cast<(uint, Vector3)?>()
            .FirstOrDefault();
    }

    /// <summary>
    /// Where to look for nodes when none is in sight: the places the map marks for the leve first
    /// (nearest first), then two rings around the start. Null when all were looked at.
    /// </summary>
    public static Vector3? NextSearchPoint(
        IReadOnlyCollection<Vector3> markers, Vector3 start, IReadOnlyCollection<Vector3> lookedAt, Vector3 player)
    {
        ArgumentNullException.ThrowIfNull(markers);
        ArgumentNullException.ThrowIfNull(lookedAt);
        bool Seen(Vector3 point) => lookedAt.Any(l => Flat(l, point) < SearchReach);
        var marked = markers.Where(m => !Seen(m)).OrderBy(m => Flat(m, player)).Cast<Vector3?>().FirstOrDefault();
        return marked ?? LevePlanner.ExplorePoints(start).Where(p => !Seen(p)).Cast<Vector3?>().FirstOrDefault();
    }

    /// <summary>
    /// Places to look for ground around a mark of the sheet or the map: the mark itself, then rings
    /// around it. A leve start is marked high in the air (2026-11-24: 94 y above the ground), so only its
    /// x and z mean anything.
    /// </summary>
    public static IReadOnlyList<Vector3> Probes(Vector3 mark)
    {
        var points = new List<Vector3> { mark };
        foreach (var radius in new[] { 15f, 35f })
        {
            for (var i = 0; i < 8; i++)
            {
                var angle = i * MathF.PI / 4f;
                points.Add(mark with { X = mark.X + radius * MathF.Cos(angle), Z = mark.Z + radius * MathF.Sin(angle) });
            }
        }

        return points;
    }

    /// <summary>How far apart two places are on the map.</summary>
    public static float MapDistance(Vector3 a, Vector3 b) => Flat(a, b);

    /// <summary>
    /// The slot to gather: the leve's own item, else (leves that only count the points visited) the
    /// surest one. -1 when the window holds nothing.
    /// </summary>
    public static int PickSlot(IReadOnlyList<LeveGatherSlot> slots, uint eventItemId)
    {
        ArgumentNullException.ThrowIfNull(slots);
        for (var i = 0; i < slots.Count && eventItemId != 0; i++)
        {
            if (slots[i].ItemId == eventItemId)
                return i;
        }

        var best = -1;
        for (var i = 0; i < slots.Count; i++)
        {
            if (slots[i].ItemId != 0 && (best < 0 || slots[i].Chance > slots[best].Chance))
                best = i;
        }

        return best;
    }

    private static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Z), new Vector2(b.X, b.Z));
}

/// <summary>The aetheryte to teleport to: the nearest of a zone's.</summary>
public static class AetheryteChoice
{
    /// <summary>World coordinate of a map marker (map sheet: size factor 100 = 1.0).</summary>
    public static float MarkerToWorld(int marker, int sizeFactor, int offset) => (marker - 1024f) / (Math.Max(1, sizeFactor) / 100f) - offset;

    /// <summary>Nearest by the map; one without a known place comes last, in the order given. 0 = none.</summary>
    public static uint Nearest(IReadOnlyList<(uint Id, Vector2? Place)> aetherytes, Vector3 position)
    {
        ArgumentNullException.ThrowIfNull(aetherytes);
        return aetherytes
            .OrderBy(a => a.Place is { } place ? Vector2.Distance(place, new Vector2(position.X, position.Z)) : float.MaxValue)
            .Select(static a => a.Id)
            .FirstOrDefault();
    }
}
