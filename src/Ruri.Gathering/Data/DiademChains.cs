using System.Collections.Generic;

namespace Ruri.Gathering.Data;

/// <summary>
/// The Diadem's regular nodes come in chains. Facts (CN client GatheringPoint sheet, 2026.11;
/// structure as described in GatherBuddyReborn's Diadem notes, Apache-2.0, rewritten): points
/// 33644–33835 are 4 routes × 6 chains × 8 points, numbered route-major then chain-major (routes
/// 0–1 mining, 2–3 botany). On a route every chain shows the point with the same index at a time;
/// gathering one moves the whole route to the next index. So after gathering index i of a route,
/// only index (i + 1) % 8 of that route is worth flying to.
/// </summary>
public static class DiademChains
{
    public const uint FirstPoint = 33644;
    public const int Routes = 4;
    public const int ChainsPerRoute = 6;
    public const int PointsPerChain = 8;
    public const uint LastPoint = FirstPoint + Routes * ChainsPerRoute * PointsPerChain - 1;

    /// <summary>Route, chain and index of a chained point; false for any other point.</summary>
    public static bool TryDecode(uint pointId, out int route, out int chain, out int index)
    {
        route = chain = index = -1;
        if (pointId is < FirstPoint or > LastPoint)
            return false;
        var offset = (int)(pointId - FirstPoint);
        route = offset / (ChainsPerRoute * PointsPerChain);
        chain = offset / PointsPerChain % ChainsPerRoute;
        index = offset % PointsPerChain;
        return true;
    }

    /// <summary>Remembers that <paramref name="pointId"/> was gathered: its route moves to the next index.</summary>
    public static void Record(IDictionary<int, int> expectedIndex, uint pointId)
    {
        if (TryDecode(pointId, out var route, out _, out var index))
            expectedIndex[route] = (index + 1) % PointsPerChain;
    }

    /// <summary>
    /// True when the point may be visible now: not a chained point, a route with no known index yet,
    /// or the route's expected index.
    /// </summary>
    public static bool MayBeVisible(IReadOnlyDictionary<int, int> expectedIndex, uint pointId)
        => !TryDecode(pointId, out var route, out _, out var index)
           || !expectedIndex.TryGetValue(route, out var expected)
           || expected == index;

    /// <summary>A point seen up (targetable) fixes its route's index.</summary>
    public static void Observe(IDictionary<int, int> expectedIndex, uint pointId)
    {
        if (TryDecode(pointId, out var route, out _, out var index))
            expectedIndex[route] = index;
    }
}
