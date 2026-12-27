using System;
using System.Collections.Generic;

namespace Ruri.Core.Fete;

/// <summary>
/// Keeps the fête loop from pressing the same object forever: after a few tries with no change in the
/// score or the carried items the object is left alone for a while.
/// </summary>
public sealed class FeteAttempts
{
    public const int MaxTries = 4;
    public static readonly TimeSpan Rest = TimeSpan.FromSeconds(15);

    private readonly Dictionary<ulong, (int Tries, string State, DateTime RestUntil)> _tries = [];

    public bool MayTry(ulong objectId, DateTime now)
        => !_tries.TryGetValue(objectId, out var entry) || now >= entry.RestUntil;

    /// <param name="state">What a successful interaction would change (score, progress, items).</param>
    public void Note(ulong objectId, string state, DateTime now)
    {
        var tries = _tries.TryGetValue(objectId, out var entry) && entry.State == state ? entry.Tries + 1 : 1;
        _tries[objectId] = tries >= MaxTries ? (0, state, now + Rest) : (tries, state, DateTime.MinValue);
    }
}
