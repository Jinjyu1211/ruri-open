using System.Collections.Generic;
using System.Linq;

namespace Ruri.Quests.Dialogue;

/// <summary>What to send to a help or tutorial window; no callbacks = close it.</summary>
/// <param name="Addon">Window name.</param>
/// <param name="Callbacks">Single values, sent one after the other.</param>
/// <param name="Quests">Short ids of the quests it belongs to; empty = any.</param>
public sealed record QuestHelpWindow(string Addon, IReadOnlyList<int> Callbacks, IReadOnlyList<ushort> Quests)
{
    public bool Applies(ushort? quest) => Quests.Count == 0 || (quest is { } id && Quests.Contains(id));
}

/// <summary>
/// Windows that stand in the way of a quest and windows ruri cannot deal with.
/// Pending Manual Validation on the CN client.
/// </summary>
public static class QuestHelpWindows
{
    public static readonly IReadOnlyList<QuestHelpWindow> Closable =
    [
        new("AkatsukiNote", [-2], [4526]),
        new("ContentsTutorial", [13], []),
        new("MultipleHelpWindow", [-2, -1], [245]),
        new("JobHudNotice", [0], []),
        new("Guide", [-1], []),
        new("EventTutorial", [-1], []),
        new("CreditScroll", [-2], []),
        new("Credit", [-2], []),
        new("CreditPlayer", [], []),
        new("RhythmAction", [], []),
        // Opened by 3230 after it is done: the delivery window of the Crystarium with its help on top.
        new("HelpWindow", [], []),
        new("HugeCraftworksSupply", [-1], []),
    ];

    /// <summary>Window name and why the player has to do it.</summary>
    public static readonly IReadOnlyList<(string Addon, string Why)> Unsupported =
    [
        ("QTE", "需要连按按键，请自己完成"),
    ];
}
