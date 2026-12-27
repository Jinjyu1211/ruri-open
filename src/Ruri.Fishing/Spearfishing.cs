using System;

namespace Ruri.Fishing;

/// <summary>Shadow to spear: size 1–3 and speed 100–600 as the client reports them; 0 matches any.</summary>
public readonly record struct SpearfishTarget(byte Size, ushort Speed)
{
    public bool Matches(byte size, ushort speed)
        => (Size == 0 || Size == size) && (Speed == 0 || Speed == speed);
}

/// <summary>One swimming shadow in the spearfishing window, in window pixels.</summary>
public struct SpearfishLane
{
    public bool Available;
    public bool InverseDirection;
    public byte Size;
    public ushort Speed;

    /// <summary>Left edge (inside the fish lanes' container) and drawn width of the shadow node, already scaled.</summary>
    public float X;
    public float Width;
}

public static class SpearfishDecider
{
    /// <summary>
    /// True when <paramref name="lane"/> is the wanted shadow and its head is inside the spear's
    /// zone around the window centre. The head sits a little past the node's middle in the
    /// direction of travel (the same point AutoHook's AutoGig aims at).
    /// </summary>
    public static bool ShouldGig(in SpearfishLane lane, SpearfishTarget target, float windowWidth, float hitbox)
    {
        if (!lane.Available || lane.Width <= 0 || windowWidth <= 0)
            return false;
        if (!target.Matches(lane.Size, lane.Speed))
            return false;

        return Math.Abs(HeadOffset(lane, windowWidth)) <= Math.Max(0f, hitbox);
    }

    /// <summary>Signed distance of the head from the spear's line in the middle of the lanes.</summary>
    public static float HeadOffset(in SpearfishLane lane, float laneWidth)
        => lane.X + lane.Width * (lane.InverseDirection ? 0.5f : 0.4f) - laneWidth / 2f;
}
