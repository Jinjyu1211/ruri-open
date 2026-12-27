using System;
using System.Numerics;

namespace Ruri.Core.Progression;

/// <summary>
/// Notices a quest helper that says it is running while the player stands still and free without the
/// quest moving on (2026-11-23: Questionable threw on every frame in mid-air and stayed there).
/// </summary>
public sealed class QuestStallWatch(TimeSpan limit)
{
    private const float MoveDistance = 1.5f;
    private Vector3? _position;
    private int _sequence = -1;
    private DateTimeOffset _since;

    public void Reset() => _position = null;

    /// <summary>True when nothing moved for the limit. A busy player (casting, gathering, talking, loading) is progress.</summary>
    public bool IsStalled(Vector3? position, int sequence, bool busy, DateTimeOffset now)
    {
        if (busy || position is not { } here || _position is not { } last || sequence != _sequence
            || Vector3.Distance(here, last) > MoveDistance)
        {
            _position = position;
            _sequence = sequence;
            _since = now;
            return false;
        }

        return now - _since >= limit;
    }
}
