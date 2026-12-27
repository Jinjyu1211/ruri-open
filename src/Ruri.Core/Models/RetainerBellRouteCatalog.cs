using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Ruri.Core.Models;

/// <summary>A main-city summoning-bell route usable by Lifestream and vnavmesh.</summary>
public readonly record struct RetainerBellRoute(
    uint TerritoryId,
    string Name,
    string LifestreamCommand,
    Vector3 Position,
    uint BellDataId);

/// <summary>
/// Known public summoning-bell locations. Territory IDs, data IDs and coordinates are
/// cross-checked against the locally installed AutoDuty 0.0.0.315 SummoningBellHelper.
/// </summary>
public static class RetainerBellRouteCatalog
{
    private static readonly RetainerBellRoute[] AllRoutes =
    [
        new(129, "利姆萨·罗敏萨下层甲板", "Limsa Lominsa Lower Decks", new(-123.88806f, 17.990356f, 21.469421f), 2000401),
        new(133, "格里达尼亚旧街", "Old Gridania", new(171.00781f, 15.487854f, -101.487854f), 2000401),
        new(131, "乌尔达哈来生回廊", "Ul'dah - Steps of Thal", new(148.91272f, 3.982544f, -44.205383f), 2000401),
        new(419, "伊修加德砥柱层", "The Pillars", new(-151.1712f, -12.64978f, -11.7647705f), 2000401),
        new(635, "神拳痕", "Rhalgr's Reach", new(-57.63336f, -0.015319824f, 49.30188f), 2000441),
        new(628, "黄金港", "Kugane", new(19.394226f, 4.043579f, 53.025024f), 2000441),
        new(759, "多玛飞地", "The Doman Enclave", new(60.56299f, -0.015319824f, -3.982666f), 2006565),
        new(819, "水晶都", "The Crystarium", new(-69.840576f, -7.7058716f, 123.49121f), 2010284),
        new(820, "游末邦", "Eulmore", new(7.1869507f, 83.17688f, 31.448853f), 2010284),
        new(962, "旧萨雷安", "Old Sharlayan", new(42.09961f, 2.517002f, -39.414062f), 2000441),
        new(963, "拉札罕", "Radz-at-Han", new(26.749023f, -0.015319824f, -53.696533f), 2000441),
        new(1185, "图莱尤拉", "Tuliyollal", new(18.57019f, -14.023071f, 120.408936f), 2000441),
        new(1186, "九号解决方案", "Nexus Arcade", new(-151.59845f, 0.59503174f, -15.304871f), 2000441),
    ];

    public static IReadOnlyList<RetainerBellRoute> Routes { get; } = AllRoutes;
    public static RetainerBellRoute Fallback => AllRoutes[0];

    public static RetainerBellRoute? FindForTerritory(uint territoryId)
        => AllRoutes.Cast<RetainerBellRoute?>()
            .FirstOrDefault(route => route!.Value.TerritoryId == territoryId);

    public static bool IsKnownBellDataId(uint dataId)
        => dataId != 0 && AllRoutes.Any(route => route.BellDataId == dataId);
}
