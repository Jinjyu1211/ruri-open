using System;
using System.Collections.Generic;

namespace Ruri.Gathering.Runtime;

/// <summary>
/// Timed nodes already gathered in their current window, remembered between runs: an order that
/// leaves a spent node to gather something else must not be told the node is still open.
/// Entries end with the window. Framework thread only.
/// </summary>
public sealed class TimedNodeMemory
{
    /// <summary>Marks a node that is empty for every item.</summary>
    private const uint AnyItem = 0;

    private readonly Dictionary<(uint ItemId, uint BaseId), DateTimeOffset> _until = [];
    private readonly Dictionary<uint, (DateTimeOffset Until, string Reason)> _unavailable = [];
    private ulong _character;

    /// <summary>Nodes belong to a character; another one starts with a clean slate.</summary>
    public void SetCharacter(ulong contentId)
    {
        if (contentId == 0 || contentId == _character)
            return;
        _character = contentId;
        _until.Clear();
        _unavailable.Clear();
    }

    /// <summary>The node never showed up (or could not be used) in its current window: nothing for any item until it ends.</summary>
    /// <param name="baseId">The node's gathering point base.</param>
    /// <param name="windowEnd">When its current window ends.</param>
    /// <param name="reason">Why, in plain Chinese for the player.</param>
    public void RecordUnavailable(uint baseId, DateTimeOffset windowEnd, string reason)
    {
        _until[(AnyItem, baseId)] = windowEnd;
        _unavailable[baseId] = (windowEnd, reason);
    }

    /// <summary>Why the node is skipped in its current window; null when it was not given up.</summary>
    public string? UnavailableReason(uint baseId, DateTimeOffset now)
        => _unavailable.TryGetValue(baseId, out var entry) && entry.Until > now ? entry.Reason : null;

    /// <param name="itemId">The item the run was for.</param>
    /// <param name="baseId">The node's gathering point base.</param>
    /// <param name="windowEnd">When its current window ends.</param>
    /// <param name="closedByEngine">The engine left the node, so it may still hold items.</param>
    /// <param name="itemMissing">The run still needed more of the item when it left.</param>
    public void Record(uint itemId, uint baseId, DateTimeOffset windowEnd, bool closedByEngine, bool itemMissing)
    {
        if (!closedByEngine)
            _until[(AnyItem, baseId)] = windowEnd;
        else if (itemMissing)
            _until[(itemId, baseId)] = windowEnd;
    }

    /// <summary>Base ids with nothing more for the item in their current window.</summary>
    public IReadOnlySet<uint> ExhaustedFor(uint itemId, DateTimeOffset now)
    {
        var result = new HashSet<uint>();
        foreach (var (key, until) in _until)
        {
            if (until > now && (key.ItemId == AnyItem || key.ItemId == itemId))
                result.Add(key.BaseId);
        }

        return result;
    }
}
