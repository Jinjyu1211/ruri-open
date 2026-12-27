using System.Collections.Generic;
using Ruri.Quests.Model;

namespace Ruri.Quests.Allied;

/// <summary>A mount that quests of an allied society lend.</summary>
/// <param name="Issuers">Data ids of the npcs that hand it out.</param>
/// <param name="Aetheryte">Aetheryte name near the society, see <see cref="IQuestNameResolver"/>.</param>
public sealed record AlliedMount(IReadOnlyList<uint> Issuers, string Aetheryte);

/// <summary>
/// Facts about the dailies of the allied societies. Tribe ids are
/// BeastTribe rows, read from the CN client 2026-11-24.
/// </summary>
public static class AlliedSocieties
{
    /// <summary>A side quest that lends a moogle mount; its steps are done on it.</summary>
    public const ushort MoogleMountQuest = 4349;

    /// <summary>Enemy fought from a society's mount.</summary>
    public const uint MountedEnemy = 8593;

    /// <summary>By mount row.</summary>
    public static readonly IReadOnlyDictionary<uint, AlliedMount> Mounts = new Dictionary<uint, AlliedMount>
    {
        [23] = new([1008327, 1005848, 1005860, 1005581], "Southern Thanalan - Little Ala Mhigo"),
        // 1052562 also stands in for the npc of quest 4279, which lends the same mount (seen 2026-11-24).
        [24] = new([1008332, 1052562], "East Shroud - Hawthorne Hut"),
        [66] = new([1016093, 1016087], "The Sea of Clouds - Ok' Zundu"),
        [79] = new([1017031, 1016837, 1016838], "The Dravanian Forelands - Anyx Trine"),
        [88] = new([1017470, 1017432], "The Churning Mists - Zenith"),
        [89] = new([1017322], "The Churning Mists - Zenith"),
        [137] = new([1024218], "Ruby Sea - Tamamizu"),
        [147] = new([1024777, 1024912], "Fringes - Peering Stones"),
        [165] = new([1025610], "Azim Steppe - Dhoro Iloh"),
        [210] = new([1031811], "Il Mheg - Lydha Lran"),
        [221] = new([1032663], "Rak'tika - Fanow"),
        [227] = new([1033715], "Lakeland - Ostall Imperative"),
        [296] = new([1042302], "Thavnair - Yedlihmad"),
        [307] = new([1044060, 1044072, 1044066], "Ultima Thule - Base Omicron"),
        [309] = new([1044408, 1044403], "Mare Lamentorum - Bestways Burrow"),
        [369] = new([1051798], "Kozama'uka - Dock Poga"),
        [391] = new([1052562], "Yak T'el - Mamook"),
    };

    // First and last short quest id of the dailies whose hand-ins are done together.
    private static readonly (ushort First, ushort Last, uint Tribe)[] Batches =
    [
        (1222, 1251, 1), (1258, 1286, 2), (1325, 1344, 3), (1364, 1373, 3), (2171, 2200, 6), (2261, 2280, 7), (2290, 2319, 8),
        (2979, 3002, 9), (3042, 3069, 10), (3103, 3130, 11), (3689, 3716, 12), (3806, 3833, 13), (3902, 3929, 14), (4551, 4578, 15),
        (4607, 4634, 16), (4687, 4714, 17), (5199, 5226, 18), (5261, 5288, 19), (5336, 5363, 20),
    ];

    /// <summary>Society whose dailies are handed in together, or null (Ixal and Sahagin dailies are done one by one).</summary>
    public static uint? BatchOf(QuestElementId quest)
    {
        if (quest.Kind != QuestElementKind.Quest)
            return null;
        foreach (var (first, last, tribe) in Batches)
        {
            if (quest.Value >= first && quest.Value <= last)
                return tribe;
        }

        return null;
    }
}
