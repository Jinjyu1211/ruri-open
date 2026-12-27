using System.Collections.Generic;
using System.Linq;

namespace Ruri.Quests.Logic;

/// <summary>
/// Side quests that give an aether current, by territory. The client's AetherCurrent sheet
/// also names the main quests and the last quest of a chain, so it does not tell which quests may be left out.
/// </summary>
public static class AetherCurrentQuests
{
    /// <summary>Short quest ids.</summary>
    public static readonly IReadOnlyDictionary<uint, IReadOnlyList<uint>> ByTerritory = new Dictionary<uint, IReadOnlyList<uint>>
    {
        [397] = [1744, 1759, 1760, 2111],
        [398] = [1771, 1790, 1797, 1802],
        [399] = [1936, 1945, 1963, 1966],
        [400] = [1819, 1823, 1828, 1835],
        [401] = [1748, 1874, 1909, 1910],
        [612] = [2639, 2661, 2816, 2821],
        [613] = [2632, 2673, 2687, 2693],
        [614] = [2724, 2728, 2730, 2733],
        [620] = [2655, 2842, 2851, 2860],
        [621] = [2877, 2880, 2881, 2883],
        [622] = [2760, 2771, 2782, 2791],
        [813] = [3380, 3384, 3385, 3386],
        [814] = [3360, 3371, 3537, 3556],
        [815] = [3375, 3503, 3511, 3525],
        [816] = [3395, 3398, 3404, 3427],
        [817] = [3444, 3467, 3478, 3656],
        [818] = [3588, 3592, 3593, 3594],
        [956] = [4320, 4329, 4480, 4484],
        [957] = [4203, 4257, 4259, 4489],
        [958] = [4216, 4232, 4498, 4502],
        [959] = [4240, 4241, 4253, 4516],
        [960] = [4342, 4346, 4354, 4355],
        [961] = [4288, 4313, 4507, 4511],
        [1187] = [5039, 5047, 5051, 5055],
        [1188] = [5064, 5074, 5081, 5085],
        [1189] = [5094, 5103, 5110, 5114],
        [1190] = [5130, 5138, 5140, 5144],
        [1191] = [5153, 5156, 5159, 5160],
        [1192] = [5174, 5176, 5178, 5179],
    };

    private static readonly HashSet<uint> All = ByTerritory.Values.SelectMany(static quests => quests).ToHashSet();

    /// <param name="quest">Short quest id.</param>
    public static bool Contains(uint quest) => All.Contains(quest);
}
