using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Modes;

namespace Ruri.Ui.Policy;

/// <summary>Something a feature cannot work without.</summary>
internal enum FeatureNeed
{
    /// <summary>The progression services (练级 / 票据 / 整理 …).</summary>
    Hub,
    GameData,
    Gathering,
    Fishing,
    Vnavmesh,
    OmniToolbox,
    PromeRotation,
    QuestLeveling,
    Quests,
    Island,
    Cosmic,
}

internal enum FeatureGroup
{
    Production,
    Gathering,
    LevelingAndQuests,
    Dailies,
    Exchange,
    Firmament,
    CosmicAndRelic,
    Items,
    System,
}

/// <summary>Where a tile leads: a page, its sub page, and the card to scroll to.</summary>
internal readonly record struct FeatureTarget(NavPage Page, int Tab = 0, SettingsSection? Section = null, string? Card = null);

/// <summary>One ruri feature on the 总汇 page.</summary>
/// <param name="Keywords">Extra search words, separated by spaces.</param>
/// <param name="Operations">Operation names that mean this feature is running.</param>
/// <param name="Quest">Quest sheet row the game wants done first; 0 = none.</param>
/// <param name="Testing">Not (or only in part) seen working in game yet.</param>
internal sealed record Feature(
    string Id,
    string Name,
    FeatureGroup Group,
    FeatureTarget Target,
    string Keywords = "",
    string[]? Operations = null,
    FeatureNeed[]? Needs = null,
    uint Quest = 0,
    bool Testing = false)
{
    public IReadOnlyList<string> OperationNames => Operations ?? [];

    public IReadOnlyList<FeatureNeed> NeedList => Needs ?? [];
}

/// <summary>Every ruri feature, in display order.</summary>
internal static class FeatureCatalog
{
    public const uint CollectablesQuest = 67631;
    public const uint FirmamentQuest = 69208;
    public const uint IslandQuest = 70179;
    public const uint ReductionQuest = 67633;

    private const FeatureNeed Hub = FeatureNeed.Hub;
    private const FeatureNeed Vnav = FeatureNeed.Vnavmesh;

    public static readonly IReadOnlyList<Feature> All =
    [
        // ---- 生产制作 ----
        new("orders", "批量订单", FeatureGroup.Production, new(NavPage.Workspace, 0),
            "制作 生产 下单 搜索物品 采购 单物品 购买 快速 收藏品 HQ",
            ["order execution", "direct production", "direct market purchase"], [FeatureNeed.GameData]),
        new("plan", "计划检查", FeatureGroup.Production, new(NavPage.Workspace, 1), "材料 策略 成本 步骤 来源", ["计划检查"], [FeatureNeed.GameData]),
        new("monitor", "运行状态", FeatureGroup.Production, new(NavPage.Workspace, 2), "进度 当前制作 监控"),
        new("craft-log", "制作笔记", FeatureGroup.Production, new(NavPage.Leveling, Card: "lv-clog"), "补全 配方 秘籍",
            ["制作笔记补全", "制作笔记检查", "清理补笔记残留"], [Hub, FeatureNeed.GameData]),
        new("books", "传承录与秘籍", FeatureGroup.Production, new(NavPage.Leveling, Card: "lv-books"), "传承录 秘籍 换书 读书 工票 解锁",
            ["传承录与秘籍"], [Hub], Testing: true),
        new("profit", "收益计算", FeatureGroup.Production, new(NavPage.Profit), "利润 成本 材料树 自给 行情"),
        new("presets", "方案", FeatureGroup.Production, new(NavPage.Presets), "预设 清单"),
        new("history", "生产记录", FeatureGroup.Production, new(NavPage.History), "历史 上架记录"),
        new("craft-settings", "制作设置", FeatureGroup.Production, new(NavPage.Settings, Section: SettingsSection.Crafting, Card: "settings-craft"),
            "食物 药酒 药水 制作地点 住宅 收藏品档位"),
        new("solver", "求解器", FeatureGroup.Production, new(NavPage.Diagnostics, 2),
            "模拟 手法 宏 导出 导入 缓存 搜索物品 SirenCraft 内核 技能 食物 药酒 料理 属性加成"),

        // ---- 采集与钓鱼 ----
        new("gather", "自动采集", FeatureGroup.Gathering, new(NavPage.Settings, Section: SettingsSection.Gathering),
            "采矿 园艺 限时 传说 收藏品 采集引擎 GBR 采集设置", ["采集收藏品"], [FeatureNeed.Gathering, Vnav]),
        new("gather-log", "采集笔记", FeatureGroup.Gathering, new(NavPage.Leveling, Card: "lv-log"), "补全 传承录 收录",
            ["采集笔记补全", "采集笔记检查"], [Hub, FeatureNeed.Gathering, Vnav]),
        new("fishing", "钓鱼 / 刺鱼", FeatureGroup.Gathering, new(NavPage.Settings, Section: SettingsSection.Fishing, Card: "settings-fishing"),
            "捕鱼 钓场 鱼饵 预设 鱼叉 钓鱼设置", ["原地钓鱼"], [FeatureNeed.Fishing, Vnav]),

        // ---- 练级与任务 ----
        new("dohdol", "生产 / 采集练级", FeatureGroup.LevelingAndQuests, new(NavPage.Leveling, Card: "lv-dohdol"), "升级 经验 职业任务 装备",
            ["生产/采集练级"], [Hub], Testing: true),
        new("trade-quests", "交易职业任务", FeatureGroup.LevelingAndQuests, new(NavPage.Leveling, Card: "lv-dohdol"),
            "水晶都 中庸工艺馆 萨雷安 魔法大学 图莱尤拉 交纳 工匠", ["交易职业任务", "中庸工艺馆"], [Hub, Vnav]),
        new("combat-leveling", "战斗任务练级", FeatureGroup.LevelingAndQuests, new(NavPage.Settings, Section: SettingsSection.Leveling, Card: "settings-leveling"),
            "主线 支线 战斗职业 PromeRotation 循环",
            ["PromeRotation combat", "Questionable quest", "Questionable quest priority", "AutoDuty expedition"],
            [FeatureNeed.QuestLeveling, FeatureNeed.PromeRotation]),
        new("quests", "自动任务", FeatureGroup.LevelingAndQuests, new(NavPage.Quests, Card: "quest-list"), "任务列表 主线 支线 前置",
            ["任务", "任务引擎", "任务步骤", "任务移动", "前置任务链"], [FeatureNeed.Quests, Vnav]),
        new("quest-search", "找任务", FeatureGroup.LevelingAndQuests, new(NavPage.Quests, Card: "quest-search"), "搜索 任务编号", ["找任务"], [FeatureNeed.Quests]),
        new("quest-journal", "日志里的任务", FeatureGroup.LevelingAndQuests, new(NavPage.Quests, Card: "quest-journal"), "已接 当前任务", null, [FeatureNeed.Quests]),
        new("quest-settings", "任务设置", FeatureGroup.LevelingAndQuests, new(NavPage.Quests, Card: "quest-settings"),
            "单人副本 MasterPlayer BossMod 跳过剧情 大国防联军", null, [FeatureNeed.Quests]),

        // ---- 部族与日常 ----
        new("allied", "友好部族", FeatureGroup.Dailies, new(NavPage.Relic, Card: "allied-societies"), "蛮族 日常 好感 解锁",
            ["友好部族日常", "友好部族日常预览"], [Hub, Vnav]),
        new("gc-supply", "军队筹备", FeatureGroup.Dailies, new(NavPage.Scrips, Card: "gc-supply"), "军票 筹集 专家筹备 大国防联军",
            ["军队筹备", "读取军队筹备"], [Hub, Vnav]),
        new("leves", "理符", FeatureGroup.Dailies, new(NavPage.Scrips, Card: "leves"), "制作理符 捕鱼理符 采矿 园艺 限额",
            ["理符", "理符计划", "读取理符列表", "理符开始", "理符采集", "理符报酬", "放弃理符"], [Hub, Vnav]),
        new("custom-delivery", "老主顾", FeatureGroup.Dailies, new(NavPage.Scrips, Card: "custom-delivery"), "每周 收藏品 交纳 工票",
            ["老主顾", "读取老主顾", "老主顾窗口"], [Hub, Vnav], CollectablesQuest),

        // ---- 兑换与收藏品 ----
        new("collectables", "收藏品路线", FeatureGroup.Exchange, new(NavPage.Scrips, Card: "scrip-route"), "工票 橙票 紫票 上交 收藏鱼 交易员",
            ["收藏品路线", "上交收藏品"], [Hub, Vnav], CollectablesQuest),
        new("exchange", "点数兑换", FeatureGroup.Exchange, new(NavPage.Scrips, Card: "scrip-exchange"), "工票 神典石 商店 换东西",
            ["点数兑换", "exchange"], [Hub]),
        new("balances", "点数", FeatureGroup.Exchange, new(NavPage.Scrips, Card: "scrip-balance"), "工票 神典石 余额", ["读取点数"], [Hub]),

        // ---- 天穹街与云冠 ----
        new("firmament", "天穹街重建", FeatureGroup.Firmament, new(NavPage.Relic, Card: "firmament"), "振兴票 交纳 特供 兑换 伊修加德",
            ["天穹街", "天穹街预览", "天穹街交纳", "振兴票兑换"], [Hub, Vnav], FirmamentQuest),
        new("diadem", "云冠群岛", FeatureGroup.Firmament, new(NavPage.Relic, Card: "firmament"), "空岛 采集 资源检验",
            ["资源检验"], [Hub, FeatureNeed.Gathering, Vnav], FirmamentQuest),
        new("lottery", "库啵抽奖", FeatureGroup.Firmament, new(NavPage.Relic, Card: "firmament"), "库啵券", ["库啵抽奖"], [Hub, Vnav], FirmamentQuest),
        new("fete", "天穹同庆", FeatureGroup.Firmament, new(NavPage.Scrips, Card: "fete"), "庆典 玩偶 牦牛 礼物",
            ["天穹同庆", "庆典记录"], [Hub, Vnav], FirmamentQuest, Testing: true),

        // ---- 宇宙 · 古武 · 无人岛 ----
        new("cosmic", "宇宙探索", FeatureGroup.CosmicAndRelic, new(NavPage.Cosmic), "星球 月面 任务 研究 议程",
            ["进入宇宙探索", "宇宙探索检查"], [FeatureNeed.Cosmic, Vnav]),
        new("cosmic-relic", "宇宙工具", FeatureGroup.CosmicAndRelic, new(NavPage.Relic, Card: "relic-run"), "肝武 研究 阶段",
            ["肝武", "研究模式"], [Hub, FeatureNeed.Cosmic, Vnav]),
        new("relic-tools", "古武工具", FeatureGroup.CosmicAndRelic, new(NavPage.Relic, Card: "relic-tools"), "莫雯 卓越 天钢 辉煌",
            ["莫雯卓越工具", "天钢工具", "辉煌工具"], [Hub, Vnav], Testing: true),
        new("island", "无人岛", FeatureGroup.CosmicAndRelic, new(NavPage.Island, Card: "island-state"), "开拓 工房 仓库 耕地 牧场 出货 青船币",
            ["无人岛", "无人岛预览", "无人岛读取", "去无人岛", "离开无人岛"], [FeatureNeed.Island, Vnav], IslandQuest, Testing: true),

        // ---- 物品 ----
        new("delivery", "玩家发货", FeatureGroup.Items, new(NavPage.Delivery, 0), "交易 给人", ["player delivery"]),
        new("listing", "雇员上架", FeatureGroup.Items, new(NavPage.Delivery, 1), "市场板 出售 传唤铃", ["retainer listing", "上架"], Testing: true),
        new("retainer", "雇员整理", FeatureGroup.Items, new(NavPage.Inventory, Card: "inv-retainer"), "合并 存入 补足 排序 取材料",
            ["雇员整理", "雇员整理预览", "从雇员取材料", "存入一组", "查看雇员窗口"], [Hub, Vnav]),
        new("reprice", "雇员改价", FeatureGroup.Items, new(NavPage.Inventory, Card: "inv-reprice"), "市场板 降价", ["改价", "改价预览"], [Hub, Vnav], Testing: true),
        new("reduction", "精选", FeatureGroup.Items, new(NavPage.Inventory, Card: "inv-reduce"), "精选收藏品 晶砂", ["精选", "精选预览"], [Hub], ReductionQuest),
        new("desynth", "分解", FeatureGroup.Items, new(NavPage.Inventory, Card: "inv-desynth"), "装备分解 拆解", ["分解", "分解预览", "desynthesis"], [Hub]),
        new("clean-gains", "清理新物品", FeatureGroup.Items, new(NavPage.Inventory, Card: "inv-gains"), "背包 丢弃 任务得到", ["清理新物品", "清理新物品预览"], [Hub], Testing: true),

        // ---- 设置与诊断 ----
        new("mode", "运行模式", FeatureGroup.System, new(NavPage.Settings, Section: SettingsSection.General, Card: "settings-mode"), "永续订单 制作辅助 任务练级 开发诊断"),
        new("maintenance", "修理与魔晶石", FeatureGroup.System, new(NavPage.Settings, Section: SettingsSection.General, Card: "settings-prepare"),
            "自动修理 精制 最优装备 暗物质", ["auto repair", "extract materia", "equip optimal gear"]),
        new("purchase", "市场购买", FeatureGroup.System, new(NavPage.Settings, Section: SettingsSection.General, Card: "settings-acquire"),
            "购买范围 Omni 交易板 大区", null, [FeatureNeed.OmniToolbox]),
        new("world-travel", "跨服", FeatureGroup.System, new(NavPage.Settings, Section: SettingsSection.General, Card: "settings-travel"), "换服务器 Omni", Testing: true),
        new("interface", "主题与悬浮窗", FeatureGroup.System, new(NavPage.Settings, Section: SettingsSection.Interface, Card: "settings-theme"), "夜间 日间 界面 任务悬浮窗"),
        new("plugins", "插件状态", FeatureGroup.System, new(NavPage.Diagnostics, 0), "诊断 依赖 安全 观察器", ["integration probe"]),
        new("json", "JSON 导入导出", FeatureGroup.System, new(NavPage.Diagnostics, 1), "订单 批量"),
        new("craft-outcomes", "制作记录", FeatureGroup.System, new(NavPage.Diagnostics, 3),
            "已制作 制作失败 失败原因 属性不足 步骤数 制作时长 诊断 收录", ["craft outcome", "制作记录"]),
        new("changelog", "更新内容", FeatureGroup.System, new(NavPage.Overview, 1), "版本 日志"),
    ];

    private static readonly Dictionary<string, Feature> ByOperation = BuildOperations();

    private static Dictionary<string, Feature> BuildOperations()
    {
        var map = new Dictionary<string, Feature>(StringComparer.Ordinal);
        foreach (var feature in All)
        {
            foreach (var operation in feature.OperationNames)
                map.Add(operation, feature);
        }

        return map;
    }

    /// <summary>The feature an operation name belongs to; null for one-off and debug operations.</summary>
    public static Feature? ForOperation(string? operation)
        => operation is not null && ByOperation.TryGetValue(operation, out var feature) ? feature : null;

    /// <summary>Same, with the run mode the header's execute button was started in.</summary>
    public static Feature? ForOperation(string? operation, OperationMode mode)
    {
        var feature = ForOperation(operation);
        return feature?.Id == "orders" && mode == OperationMode.Leveling ? Find("combat-leveling") : feature;
    }

    public static Feature? Find(string id) => All.FirstOrDefault(feature => feature.Id == id);

    /// <summary>Quests the tiles ask about.</summary>
    public static readonly IReadOnlyList<uint> Quests = All.Select(static feature => feature.Quest).Where(static quest => quest != 0).Distinct().ToArray();

    public static string QuestName(uint quest) => quest switch
    {
        CollectablesQuest => "一流工匠的新工作",
        FirmamentQuest => "仰望天穹之街",
        IslandQuest => "出发！前往无人岛！",
        ReductionQuest => "生命、精选，另一个答案",
        _ => quest.ToString(),
    };

    public static string GroupLabel(FeatureGroup group) => group switch
    {
        FeatureGroup.Production => "生产制作",
        FeatureGroup.Gathering => "采集与钓鱼",
        FeatureGroup.LevelingAndQuests => "练级与任务",
        FeatureGroup.Dailies => "部族与日常",
        FeatureGroup.Exchange => "收藏品与兑换",
        FeatureGroup.Firmament => "天穹街与云冠",
        FeatureGroup.CosmicAndRelic => "宇宙 · 古武 · 无人岛",
        FeatureGroup.Items => "雇员与背包",
        FeatureGroup.System => "设置与诊断",
        _ => group.ToString(),
    };

    /// <summary>Features whose name, group, page or keywords contain every word of the query.</summary>
    public static IReadOnlyList<Feature> Search(string? query)
    {
        var words = (query ?? string.Empty).Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return words.Length == 0
            ? All
            : All.Where(feature => words.All(word => Matches(feature, word))).ToArray();
    }

    private static bool Matches(Feature feature, string word)
        => feature.Name.Contains(word, StringComparison.OrdinalIgnoreCase)
           || feature.Keywords.Contains(word, StringComparison.OrdinalIgnoreCase)
           || GroupLabel(feature.Group).Contains(word, StringComparison.OrdinalIgnoreCase)
           || NavCatalog.Label(feature.Target.Page).Contains(word, StringComparison.OrdinalIgnoreCase);
}
