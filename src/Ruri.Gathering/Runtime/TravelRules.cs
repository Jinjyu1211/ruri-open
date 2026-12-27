using System;
using Ruri.Gathering.Data;

namespace Ruri.Gathering.Runtime;

/// <summary>What the choice between flying and a ground path depends on.</summary>
/// <param name="FinalApproach">Heading for a node that is loaded, not for a recorded position to look at.</param>
/// <param name="Flat">Horizontal distance to the destination.</param>
/// <param name="Distance">Straight-line distance, the shortest a path can be.</param>
/// <param name="FlightFailedHere">A flight path to this destination already ended short.</param>
public readonly record struct TravelSituation(
    bool UseFlight,
    bool ZoneAllowsFlight,
    bool Mounted,
    bool InFlight,
    bool FinalApproach,
    float Flat,
    float Distance,
    float MountDistance,
    bool FlightFailedHere);

public readonly record struct TravelChoice(bool Fly, string Why);

/// <summary>Flying or walking for one path of the gathering engine. Pure.</summary>
public static class TravelRules
{
    /// <summary>The last stretch to a loaded node: the stand point is often under cover, where flight search fails.</summary>
    public const float ApproachYalms = 20f;

    /// <summary>A mounted ground path no longer than this is quicker than taking off.</summary>
    public const float RideYalms = 25f;

    public static TravelChoice Choose(in TravelSituation s)
    {
        if (!s.Mounted)
            return new(false, "on foot");
        if (!s.UseFlight)
            return new(false, "flight is off in the settings");
        if (!s.ZoneAllowsFlight)
            return new(false, "no flying in this zone");
        if (s.FlightFailedHere)
            return new(false, "flight path to here failed before");
        // Judged on the horizontal distance: hovering high above a close node is not "far" (2026-11-22).
        if (s.FinalApproach && s.Flat < ApproachYalms)
            return new(false, "final approach");
        // Between recorded positions the character stays in the air (2026-11-23).
        if (s.InFlight)
            return new(true, "already flying");
        if (s.Flat > Math.Min(s.MountDistance, RideYalms) || s.Distance >= RideYalms)
            return new(true, "long hop");
        return new(false, "short ride");
    }
}

/// <summary>When a timed node that does not show up is given up for its current window. Pure.</summary>
public static class TimedNodeWatch
{
    /// <summary>The node may appear a little after the window opens by the local clock.</summary>
    public static readonly TimeSpan SpawnGrace = TimeSpan.FromSeconds(20);

    /// <summary>One full lap is enough after looking this long in a window open this long.</summary>
    public static readonly TimeSpan CertainlyOpen = TimeSpan.FromSeconds(40);

    /// <summary>Two laps must not be over in a moment when the node has a single recorded position.</summary>
    public static readonly TimeSpan MinimumLook = TimeSpan.FromSeconds(10);

    /// <param name="laps">Full rounds of the recorded positions made during the window.</param>
    /// <param name="openFor">How long the window has been open.</param>
    /// <param name="lookedFor">How long the positions have been checked during the window.</param>
    public static bool ShouldGiveUp(int laps, TimeSpan openFor, TimeSpan lookedFor)
        => (laps >= 2 && openFor >= SpawnGrace && lookedFor >= MinimumLook)
         || (laps >= 1 && openFor >= CertainlyOpen && lookedFor >= CertainlyOpen);

    /// <summary>
    /// Unspoiled, legendary and ephemeral nodes are only shown under 山岳之相 / 丛林之相 (its action text:
    /// 发现未知的、传说的、梦幻的…), so the buff has to be up before looking for them.
    /// </summary>
    public static bool NeedsReveal(NodeKind kind)
        => kind is NodeKind.Ephemeral or NodeKind.Unspoiled or NodeKind.Legendary;

    /// <summary>The player-facing reason a node is skipped for its window.</summary>
    public static string Reason(string placeName, int positions, bool seen, bool revealed, string revealName)
        => seen
            ? $"{placeName} 的限时采集点看到了，但一直没法开始采集，这一轮先不去了"
            : $"{placeName} 的限时采集点没有出现（{positions} 个已知位置都看过了），"
              + (revealed ? "可能这一轮已经采过，或者还没解锁" : $"{revealName}没能开启，看不到限时采集点")
              + "，这一轮先不去了";
}
