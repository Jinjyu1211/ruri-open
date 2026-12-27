using System;
using System.Collections.Generic;

namespace Ruri.Core.Market;

/// <summary>
/// Authoritative China-region logical data-center membership used to keep market travel
/// inside the character's current data center when external data is inconsistent.
/// </summary>
public static class ChinaDataCenterCatalog
{
    private static readonly IReadOnlyDictionary<string, string> WorldToDataCenter
        = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["拉诺西亚"] = "陆行鸟",
            ["幻影群岛"] = "陆行鸟",
            ["神意之地"] = "陆行鸟",
            ["萌芽池"] = "陆行鸟",
            ["红玉海"] = "陆行鸟",
            ["宇宙和音"] = "陆行鸟",
            ["沃仙曦染"] = "陆行鸟",
            ["晨曦王座"] = "陆行鸟",

            ["潮风亭"] = "莫古力",
            ["神拳痕"] = "莫古力",
            ["白银乡"] = "莫古力",
            ["白金幻象"] = "莫古力",
            ["旅人栈桥"] = "莫古力",
            ["拂晓之间"] = "莫古力",
            ["龙巢神殿"] = "莫古力",
            ["梦羽宝境"] = "莫古力",

            ["紫水栈桥"] = "猫小胖",
            ["延夏"] = "猫小胖",
            ["静语庄园"] = "猫小胖",
            ["摩杜纳"] = "猫小胖",
            ["海猫茶屋"] = "猫小胖",
            ["柔风海湾"] = "猫小胖",
            ["琥珀原"] = "猫小胖",

            ["水晶塔"] = "豆豆柴",
            ["银泪湖"] = "豆豆柴",
            ["太阳海岸"] = "豆豆柴",
            ["伊修加德"] = "豆豆柴",
            ["红茶川"] = "豆豆柴",
        };

    private static readonly HashSet<string> DataCenters =
    [
        "陆行鸟",
        "莫古力",
        "猫小胖",
        "豆豆柴",
    ];

    public static bool TryGetDataCenter(string? worldName, out string dataCenter)
    {
        if (!string.IsNullOrWhiteSpace(worldName)
            && WorldToDataCenter.TryGetValue(worldName.Trim(), out var resolved))
        {
            dataCenter = resolved;
            return true;
        }

        dataCenter = string.Empty;
        return false;
    }

    public static bool IsKnownDataCenter(string? dataCenter)
        => !string.IsNullOrWhiteSpace(dataCenter) && DataCenters.Contains(dataCenter.Trim());

    public static bool IsWorldInDataCenter(string? worldName, string? dataCenter)
        => TryGetDataCenter(worldName, out var resolved)
           && !string.IsNullOrWhiteSpace(dataCenter)
           && string.Equals(resolved, dataCenter.Trim(), StringComparison.Ordinal);
}
