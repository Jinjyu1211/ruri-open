using System.Numerics;

namespace Ruri.Cosmic.Data;

public enum HubNpcKind : byte
{
    Repair,
    CreditExchange,
    Research,
    Lottery,
    Drone,
    RedAlert,
}

public sealed record HubNpc(HubNpcKind Kind, uint DataId, Vector3 Position, Vector3 StandPoint);

/// <summary>A planet aethernet shard. Index is the destination slot in TelepotTown.</summary>
public sealed record Aethernet(int Index, uint WksAetheryteRow, uint BaseId, Vector3 Position, Vector3 StandPoint);

/// <summary>Static facts about one cosmic exploration planet (CN Lumina checked where noted).</summary>
public sealed record MoonInfo(
    string Key,
    string ChineseName,
    ushort TerritoryId,
    uint PlanetCreditItemId,
    uint TokenItemId,
    uint BookletItemId,
    uint MountItemId,
    Vector3 HubCenter,
    bool HasCosmodrome,
    uint DronebitItemId,
    uint DroneBoxItemId,
    byte MaxResearchStage,
    ushort FirstMissionRow,
    ushort LastMissionRowExclusive,
    int ExplorationLogPage,
    IReadOnlyList<HubNpc> Npcs,
    IReadOnlyList<Aethernet> Aethernets)
{
    public HubNpc? Npc(HubNpcKind kind) => Npcs.FirstOrDefault(n => n.Kind == kind);
}

/// <summary>
/// Planet registry. Territory ids and planet-credit items are confirmed against the CN client's
/// WKSTerritoryInfo sheet; token/booklet/mount/dronebit/box names and ENpc/EObj ids were looked up
/// in the CN sheets as well. World coordinates (hub centres, NPC and shard positions) come from the
/// spec and are Pending Manual Validation.
/// </summary>
public static class MoonRegistry
{
    public const uint CosmocreditItemId = 45690;
    public const uint DarkMatterItemId = 33916;
    public const uint CosmicCrateItemId = 48233;
    public const int MaxResearchTypes = 7;
    public const byte GlobalMaxResearchStage = 20;
    public const uint CriticalMarkerIcon = 63886;
    public const uint DroneMarkerIcon = 63989;
    public const uint DroneObjectBaseId = 2015138;
    public static readonly uint[] CollectionPointBaseIds = [2014616, 2014618];

    public static readonly MoonInfo Sinus = new(
        "sinus", "憧憬湾", 1237, 45691, 0, 0, 0,
        new Vector3(2.84f, 1.55f, -0.06f), false, 0, 0, 9, 1, 545, 0,
        [
            new(HubNpcKind.Repair, 1052610, new(19.46f, 1.69f, 18.11f), new(16.97f, 1.69f, 15.16f)),
            new(HubNpcKind.CreditExchange, 1052608, new(18.23f, 1.69f, 19.42f), new(15.08f, 1.69f, 16.89f)),
            new(HubNpcKind.Research, 1052605, new(-18.91f, 2.15f, 18.84f), new(-16.03f, 1.69f, 16.10f)),
            new(HubNpcKind.Lottery, 1052612, new(18.84f, 2.24f, -18.91f), new(15.92f, 1.69f, -16.16f)),
            new(HubNpcKind.RedAlert, 1052663, new(16.74f, 1.71f, -3.86f), new(15.28f, 1.64f, -3.83f)),
        ],
        [
            new(0, 1, 2015100, new(-3.80f, 1.64f, -32.15f), new(-2.66f, 1.64f, -29.62f)),
            new(1, 2, 2015053, new(-540.00f, 59.55f, -526.75f), new(-540.94f, 59.55f, -529.95f)),
            new(2, 3, 2015054, new(427.23f, 45.55f, 497.46f), new(429.26f, 45.55f, 499.95f)),
            new(3, 4, 2015055, new(-619.56f, 50.55f, 399.77f), new(-621.24f, 50.55f, 396.78f)),
            new(4, 5, 2015056, new(629.80f, -73.95f, -572.78f), new(631.38f, -73.95f, -572.59f)),
        ]);

    public static readonly MoonInfo Phaenna = new(
        "phaenna", "法恩娜行星", 1291, 48146, 47594, 47343, 47336,
        new Vector3(339.90f, 52.60f, -412.10f), false, 0, 0, 14, 545, 1040, 1,
        [
            new(HubNpcKind.Repair, 1052641, new(359.52f, 52.75f, -401.72f), new(357.25f, 52.69f, -405.16f)),
            new(HubNpcKind.CreditExchange, 1052640, new(358.33f, 52.75f, -400.44f), new(354.94f, 52.69f, -402.99f)),
            new(HubNpcKind.Research, 1052629, new(321.22f, 53.19f, -401.24f), new(323.92f, 52.69f, -404.05f)),
            new(HubNpcKind.Lottery, 1052642, new(358.82f, 53.19f, -438.86f), new(355.97f, 52.69f, -436.08f)),
            new(HubNpcKind.RedAlert, 1052626, new(343.89f, 52.64f, -443.47f), new(343.46f, 52.64f, -441.80f)),
        ],
        [
            new(0, 6, 2015057, new(336.26f, 52.64f, -381.73f), new(337.50f, 52.64f, -383.00f)),
            new(1, 7, 2015058, new(-150.82f, 29.05f, 314.44f), new(-151.47f, 29.05f, 313.33f)),
            new(2, 8, 2015059, new(-640.11f, -1.45f, -627.05f), new(-640.05f, -1.45f, -628.36f)),
            new(3, 9, 2015060, new(672.88f, -241.50f, 422.65f), new(673.69f, -241.86f, 424.29f)),
            new(4, 10, 2015061, new(-590.90f, 28.50f, 722.25f), new(-591.95f, 28.50f, 722.10f)),
        ]);

    public static readonly MoonInfo Oizys = new(
        "oizys", "俄匊斯行星", 1310, 48147, 49802, 50829, 50442,
        new Vector3(-180.02f, 0.50f, 129.25f), true, 49170, 50414, 17, 1040, 1370, 2,
        [
            new(HubNpcKind.Repair, 1052651, new(-202.44f, 0.65f, 154.31f), new(-198.98f, 0.50f, 153.69f)),
            new(HubNpcKind.CreditExchange, 1052650, new(-202.20f, 0.65f, 152.54f), new(-198.98f, 0.50f, 153.69f)),
            new(HubNpcKind.Research, 1052647, new(-202.26f, 1.19f, 122.00f), new(-199.07f, 0.50f, 121.97f)),
            new(HubNpcKind.Lottery, 1052652, new(-157.73f, 1.19f, 153.98f), new(-161.04f, 0.50f, 153.84f)),
            new(HubNpcKind.Drone, 1052654, new(-206.38f, 0.50f, 131.09f), new(-205.85f, 0.65f, 134.19f)),
            new(HubNpcKind.RedAlert, 1052645, new(-155.02f, 0.50f, 144.58f), new(-156.91f, 0.50f, 143.07f)),
        ],
        [
            new(0, 11, 2015062, new(-164.10f, 0.50f, 83.50f), new(-165.44f, 0.38f, 84.41f)),
            new(1, 12, 2015063, new(-141.20f, -74.95f, -591.17f), new(-140.56f, -74.95f, -589.59f)),
            new(2, 13, 2015064, new(-454.18f, 102.05f, 760.83f), new(-453.34f, 102.05f, 761.97f)),
            new(3, 14, 2015065, new(733.85f, 218.80f, -100.98f), new(732.61f, 218.80f, -101.53f)),
            new(4, 15, 2015066, new(-124.60f, -193.70f, -801.46f), new(-123.94f, -193.70f, -802.01f)),
        ]);

    public static readonly MoonInfo Auxesia = new(
        "auxesia", "奥克塞西亚行星", 1319, 48148, 52092, 52091, 52268,
        new Vector3(291.00f, 205.78f, 376.02f), true, 49171, 50415, 20, 1370, 1704, 3,
        [
            new(HubNpcKind.Repair, 1056825, new(317.60f, 205.75f, 374.77f), new(315.01f, 205.64f, 375.59f)),
            new(HubNpcKind.CreditExchange, 1056824, new(317.73f, 205.75f, 376.69f), new(315.01f, 205.64f, 375.59f)),
            new(HubNpcKind.Research, 1056821, new(291.00f, 206.21f, 402.57f), new(291.08f, 205.64f, 399.60f)),
            new(HubNpcKind.Lottery, 1056826, new(290.94f, 206.21f, 349.35f), new(290.90f, 205.64f, 352.39f)),
            new(HubNpcKind.Drone, 1056828, new(302.20f, 205.64f, 398.50f), new(301.25f, 205.64f, 396.50f)),
            new(HubNpcKind.RedAlert, 1056819, new(280.41f, 205.64f, 352.49f), new(280.47f, 205.64f, 354.54f)),
        ],
        [
            new(0, 16, 2015422, new(259.80f, 205.64f, 356.30f), new(260.90f, 205.60f, 355.60f)),
            new(1, 17, 2015423, new(-226.37f, 145.01f, -560.40f), new(-226.00f, 145.00f, -559.30f)),
            new(2, 18, 2015424, new(-242.73f, 168.05f, 321.17f), new(-243.10f, 168.00f, 320.60f)),
            new(3, 19, 2015425, new(-599.94f, 206.55f, -375.08f), new(-599.77f, 206.55f, -373.25f)),
            new(4, 20, 2015426, new(-676.35f, 115.00f, 626.07f), new(-674.68f, 115.50f, 621.65f)),
        ]);

    public static readonly IReadOnlyList<MoonInfo> All = [Sinus, Phaenna, Oizys, Auxesia];

    public static MoonInfo? ByTerritory(uint territoryId)
    {
        foreach (var moon in All)
            if (moon.TerritoryId == territoryId)
                return moon;
        return null;
    }

    public static bool IsCosmicTerritory(uint territoryId) => ByTerritory(territoryId) != null;

    /// <summary>Fallback planet by mission row range when the sheet's place name does not resolve.</summary>
    public static MoonInfo? ByMissionRow(uint row)
    {
        foreach (var moon in All)
            if (row >= moon.FirstMissionRow && row < moon.LastMissionRowExclusive)
                return moon;
        return null;
    }

    /// <summary>Highest stage for "next stage": capped by the planet, unknown planet uses the global max.</summary>
    public static byte StageCap(uint territoryId) => ByTerritory(territoryId)?.MaxResearchStage ?? GlobalMaxResearchStage;

    /// <summary>Combat jobs offered for research hand-in (tools must be unequipped).</summary>
    public static readonly byte[] CombatJobs = [19, 21, 32, 37, 24, 28, 33, 40, 20, 22, 30, 34, 39, 41, 23, 31, 38, 25, 27, 35, 42];

    /// <summary>Weather special-condition rows (the condition sheet carries the weather id itself; this set is only a cross-check).</summary>
    public static readonly uint[] WeatherConditionRows = [13, 14, 15, 16, 23, 24];
}
