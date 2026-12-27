namespace Ruri.Cosmic.Data;

/// <summary>Ruri's own per-mission fishing strategy (no upstream preset strings are used).</summary>
public sealed record FishingStrategy(ushort MissionId, uint[] Baits)
{
    /// <summary>Bait to equip: first listed bait the player holds.</summary>
    public uint PreferredBait(Func<uint, int> held)
    {
        foreach (var b in Baits)
            if (held(b) > 0)
                return b;
        return 0;
    }
}

/// <summary>
/// Mission → bait table, written from game facts (bait items a mission is known to need). Baits are
/// Pending Manual Validation; missions without an entry fall back to the first moon bait in the bag.
/// </summary>
public static class FishingStrategies
{
    private static readonly Dictionary<ushort, FishingStrategy> Table = Build();

    public static FishingStrategy? For(ushort missionId) => Table.TryGetValue(missionId, out var s) ? s : null;

    public static bool Has(ushort missionId) => Table.ContainsKey(missionId);

    public static int Count => Table.Count;

    private static Dictionary<ushort, FishingStrategy> Build()
    {
        var map = new Dictionary<ushort, List<uint>>();
        void Bait(uint bait, params ushort[] missions)
        {
            foreach (var m in missions)
            {
                if (!map.TryGetValue(m, out var l))
                    map[m] = l = [];
                if (!l.Contains(bait))
                    l.Add(bait);
            }
        }

        // Sinus Ardorum
        Bait(45947, 451, 452, 453, 454);
        Bait(45948, 451, 455, 456);
        Bait(45949, 457, 458, 459, 460, 462, 463);
        Bait(45950, 461, 463);
        Bait(45952, 464, 465, 469);
        Bait(45953, 467, 469);
        Bait(45955, 470);
        Bait(45956, 471);
        Bait(45958, 482);
        Bait(45959, 484, 486, 511);
        Bait(45960, 486, 488);
        Bait(45961, 487);
        Bait(45962, 483, 495);
        Bait(45963, 489, 491, 493);
        Bait(45964, 479, 481, 483, 490, 492, 494);
        Bait(45965, 491, 510);
        Bait(45873, 482, 511);
        Bait(45844, 484);
        Bait(45845, 484);
        Bait(47703, 542, 543, 544);
        // Phaenna
        Bait(47681, 965, 966, 967);
        Bait(47682, 968, 969, 970);
        Bait(47683, 971, 972, 976);
        Bait(47684, 973, 974, 977);
        Bait(47685, 975, 977);
        Bait(47686, 978, 983);
        Bait(47687, 979, 981);
        Bait(47688, 984);
        Bait(47689, 980, 983);
        Bait(47690, 985);
        Bait(47691, 982);
        Bait(47692, 987, 988, 995, 997, 1000, 1001);
        Bait(47693, 986, 991, 998);
        Bait(47694, 996, 999, 1002);
        Bait(47695, 990, 992, 993, 1005);
        Bait(47697, 989, 994);
        Bait(47698, 1004);
        Bait(47699, 1003, 1006);
        Bait(47665, 1006);
        Bait(45955, 983, 992);
        Bait(47703, 1037, 1038, 1039);
        // Oizys
        Bait(50230, 1320, 1321);
        Bait(50231, 1322, 1323);
        Bait(50232, 1324);
        Bait(50233, 1325, 1326);
        Bait(50234, 1331);
        Bait(50235, 1329);
        Bait(50236, 1328);
        Bait(50237, 1332);
        Bait(50238, 1330);
        Bait(50239, 1334, 1347);
        Bait(50240, 1333);
        Bait(50241, 1339, 1341);
        Bait(50242, 1338);
        Bait(50243, 1335, 1345);
        Bait(50244, 1342, 1344);
        Bait(50245, 1337);
        Bait(50246, 1336);
        Bait(50247, 1346);
        Bait(50248, 1340);
        Bait(50249, 1343);
        Bait(50250, 1369);
        Bait(50150, 1334);
        Bait(50181, 1340);
        // Auxesia (only the master missions name a bait)
        Bait(52250, 1675);
        Bait(52251, 1676);
        Bait(52221, 1676);
        Bait(52249, 1677);

        return map.ToDictionary(kv => kv.Key, kv => new FishingStrategy(kv.Key, kv.Value.ToArray()));
    }
}
