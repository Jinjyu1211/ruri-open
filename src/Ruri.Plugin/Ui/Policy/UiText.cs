using System;
using Ruri.Core.Crafting;
using Ruri.Core.Integrations;
using Ruri.Core.Market;
using Ruri.Core.Models;
using Ruri.Core.Modes;
using Ruri.Crafting.Solvers;

namespace Ruri.Ui.Policy;

/// <summary>
/// Simplified-Chinese display labels for every enum the UI shows. Kept in one pure class
/// so the vocabulary stays consistent across screens and every value is unit-tested to
/// have a real label (no raw enum names leaking into the UI).
/// </summary>
internal static class UiText
{
    public static string OperationMode(OperationMode mode) => mode switch
    {
        Core.Modes.OperationMode.Orders => "订单",
        Core.Modes.OperationMode.PerpetualOrders => "永续订单",
        Core.Modes.OperationMode.Assist => "制作辅助",
        Core.Modes.OperationMode.Developer => "开发诊断",
        Core.Modes.OperationMode.Leveling => "任务练级",
        _ => mode.ToString(),
    };

    /// <summary>Label of the primary execute button for the configured mode.</summary>
    public static string OperationModeAction(OperationMode mode) => mode switch
    {
        Core.Modes.OperationMode.Assist => "附着当前制作",
        Core.Modes.OperationMode.Developer => "运行诊断",
        Core.Modes.OperationMode.Leveling => "启动任务练级",
        Core.Modes.OperationMode.PerpetualOrders => "启动永续订单",
        _ => "执行批量订单",
    };

    public static string OperationModeDescription(OperationMode mode) => mode switch
    {
        Core.Modes.OperationMode.Orders => "执行一次当前批量订单。",
        Core.Modes.OperationMode.PerpetualOrders => "重复执行同一批订单，每轮重新读取库存并规划，失败时有界退避。",
        Core.Modes.OperationMode.Assist => "附着到你已经手动开始的制作，不会打开新配方。",
        Core.Modes.OperationMode.Developer => "运行观察器、动作目录和外部集成诊断。",
        Core.Modes.OperationMode.Leveling => "自动做任务练级，PromeRotation 负责战斗；目标等级、职业与战斗循环在 设置 → 练级。",
        _ => string.Empty,
    };

    /// <summary>Chinese name of a running plugin operation (operation names are internal English ids).</summary>
    public static string OperationName(string? name) => name switch
    {
        null or "" => "正在执行任务",
        "order execution" => "订单执行",
        "direct production" => "单物品执行",
        "direct market purchase" => "单物品购买",
        "integration probe" => "集成状态刷新",
        "game data initialization" => "读取游戏数据",
        "player delivery" => "玩家发货",
        "retainer listing" => "雇员上架",
        "auto repair" => "自动修理",
        "extract materia" => "魔晶石提取",
        "equip optimal gear" => "最优装备",
        "exchange" => "兑换",
        "desynthesis" => "分解",
        "AutoDuty expedition" => "AutoDuty 循环",
        "PromeRotation combat" => "PromeRotation 战斗",
        "Questionable quest" => "Questionable 任务",
        "Questionable quest priority" => "Questionable 任务链",
        _ when name.StartsWith("stop ", StringComparison.Ordinal) => "停止外部插件",
        _ => name,
    };

    /// <summary>Chinese label of an orchestration timeline phase (phases are internal English ids).</summary>
    public static string TimelinePhase(string? phase) => phase switch
    {
        null or "" => string.Empty,
        "Import" => "导入订单",
        "Inventory" => "读取背包",
        "Expand" => "展开材料",
        "Plan" => "生成计划",
        "Profile" => "制作属性",
        "Execute" => "执行",
        "Finalize" => "汇总",
        "PreFlight" => "安全检查",
        "PurchaseBatch" => "批量购买",
        "GatherOrder" => "采集顺序",
        "VerifyInventory" => "核对背包",
        _ when Enum.TryParse<StepType>(phase, out var step) => PlanStep(step),
        _ => phase,
    };

    public static string SourceIntent(OrderSourceIntent source) => source switch
    {
        OrderSourceIntent.Craft => "制作（本地求解器）",
        OrderSourceIntent.Gather => "采集",
        OrderSourceIntent.Fisher => "钓鱼 / 刺鱼",
        OrderSourceIntent.Purchase => "购买（Omni Toolbox）",
        _ => "自动选择",
    };

    /// <summary>Short source label for chips and narrow tables.</summary>
    public static string SourceIntentShort(OrderSourceIntent source) => source switch
    {
        OrderSourceIntent.Craft => "制作",
        OrderSourceIntent.Gather => "采集",
        OrderSourceIntent.Fisher => "钓鱼",
        OrderSourceIntent.Purchase => "购买",
        _ => "自动",
    };

    public static string MaterialSource(MaterialSourceType source) => source switch
    {
        MaterialSourceType.Craft => "制作",
        MaterialSourceType.Gather => "采集",
        MaterialSourceType.Vendor => "NPC 商店 / 工票兑换",
        MaterialSourceType.MarketBoard => "交易板",
        MaterialSourceType.Inventory => "库存",
        MaterialSourceType.Retainer => "雇员",
        MaterialSourceType.Unsupported => "暂不支持",
        MaterialSourceType.NeedsAuthorizedService => "需授权服务",
        MaterialSourceType.GatherThenCraft => "采集后制作",
        _ => "自动",
    };

    public static string PlanStep(StepType type) => type switch
    {
        StepType.Craft => "制作",
        StepType.Gather => "采集",
        StepType.Fisher => "钓鱼",
        StepType.Purchase => "购买",
        StepType.TravelToCraftArea => "前往制作地点",
        StepType.SwitchJob => "切换职业",
        StepType.Repair => "修理",
        StepType.EquipGear => "穿戴装备",
        StepType.Desynth => "分解",
        StepType.QuickSynth => "简易制作",
        StepType.Retainer => "雇员",
        _ => type.ToString(),
    };

    public static string PlanStepStatus(StepStatus status) => status switch
    {
        StepStatus.Pending => "待执行",
        StepStatus.InProgress => "进行中",
        StepStatus.Completed => "完成",
        StepStatus.Failed => "失败",
        StepStatus.Skipped => "已跳过",
        StepStatus.Deferred => "待处理",
        StepStatus.Unsupported => "暂不支持",
        _ => status.ToString(),
    };

    public static string CraftingLocation(CraftingLocation location) => location switch
    {
        Core.Models.CraftingLocation.PrivateEstate => "私人住宅（home）",
        _ => "当前位置",
    };

    public static string MarketPurchaseScope(MarketPurchaseScope scope) => scope switch
    {
        Core.Market.MarketPurchaseScope.CurrentWorld => "当前服务器",
        _ => "同大区最低价",
    };

    public static string GatherCompletionDestination(GatherCompletionDestination destination) => destination switch
    {
        Core.Models.GatherCompletionDestination.Auto => "自动住宅（Lifestream 优先级）",
        Core.Models.GatherCompletionDestination.PrivateEstate => "私人住宅",
        Core.Models.GatherCompletionDestination.FreeCompanyEstate => "部队房",
        Core.Models.GatherCompletionDestination.Apartment => "公寓",
        Core.Models.GatherCompletionDestination.Inn => "旅馆",
        _ => "不返回",
    };

    public static string AcquisitionStrategy(AcquisitionStrategy strategy) => strategy switch
    {
        Core.Market.AcquisitionStrategy.SelfSufficient => "自给自足",
        Core.Market.AcquisitionStrategy.ValueFirst => "性价比优先",
        Core.Market.AcquisitionStrategy.SpeedFirst => "速度优先",
        _ => strategy.ToString(),
    };

    public static string AcquisitionStrategyDescription(AcquisitionStrategy strategy) => strategy switch
    {
        Core.Market.AcquisitionStrategy.SelfSufficient => "不使用交易板，优先使用库存、制作与采集。",
        Core.Market.AcquisitionStrategy.ValueFirst => "综合比较金币与预计耗时。",
        Core.Market.AcquisitionStrategy.SpeedFirst => "优先选择预计完成时间最短的路线。",
        _ => string.Empty,
    };

    public static string SolverGoalKind(SolverGoalKind kind) => kind switch
    {
        Crafting.Solvers.SolverGoalKind.CompleteOnly => "仅完成进度",
        Crafting.Solvers.SolverGoalKind.MeetCollectableThreshold => "达成收藏品最低品质",
        Crafting.Solvers.SolverGoalKind.MaximizeHqQuality => "优先满品质（不足时保完工）",
        _ => "最大化期望品质",
    };

    public static string RiskProfile(RiskProfile risk) => risk switch
    {
        Crafting.Solvers.RiskProfile.Conservative => "保守（保证最坏情况可完成）",
        Crafting.Solvers.RiskProfile.Balanced => "平衡（最大化达标概率）",
        _ => "激进（在完成率下限内最大化品质）",
    };

    public static string SolverStatus(SolverStatus status) => status switch
    {
        Crafting.Solvers.SolverStatus.Solved => "已求解",
        Crafting.Solvers.SolverStatus.Partial => "部分路线",
        Crafting.Solvers.SolverStatus.Unsupported => "不支持",
        Crafting.Solvers.SolverStatus.Infeasible => "不可完成",
        Crafting.Solvers.SolverStatus.TimedOut => "超时",
        Crafting.Solvers.SolverStatus.Cancelled => "已取消",
        _ => status.ToString(),
    };

    public static string CraftJob(uint classJobId) => classJobId switch
    {
        8 => "刻木匠",
        9 => "锻铁匠",
        10 => "铸甲匠",
        11 => "雕金匠",
        12 => "制革匠",
        13 => "裁衣匠",
        14 => "炼金术士",
        15 => "烹调师",
        _ => $"职业 {classJobId}",
    };

    /// <summary>
    /// Official CN client names of the crafting conditions (current client Addon sheet
    /// rows 226-229, 239-241, 13454-13455, 14214 and 14218).
    /// </summary>
    public static string CraftCondition(CraftCondition condition) => condition switch
    {
        Core.Crafting.CraftCondition.Normal => "通常",
        Core.Crafting.CraftCondition.Good => "高品质",
        Core.Crafting.CraftCondition.Excellent => "最高品质",
        Core.Crafting.CraftCondition.Poor => "低品质",
        Core.Crafting.CraftCondition.Centered => "安定",
        Core.Crafting.CraftCondition.Sturdy => "结实",
        Core.Crafting.CraftCondition.Pliant => "高效",
        Core.Crafting.CraftCondition.Malleable => "大进展",
        Core.Crafting.CraftCondition.Primed => "长持续",
        Core.Crafting.CraftCondition.GoodOmen => "好兆头",
        Core.Crafting.CraftCondition.Robust => "强韧",
        _ => condition.ToString(),
    };

    public static string HistoryEvent(ProductionHistoryEventType type) => type switch
    {
        ProductionHistoryEventType.Purchase => "购买",
        ProductionHistoryEventType.Craft => "生产",
        ProductionHistoryEventType.Sale => "上架",
        ProductionHistoryEventType.Trade => "交易",
        ProductionHistoryEventType.Gather => "采集",
        _ => type.ToString(),
    };

    public static string HistoryQuality(ProductionHistoryQuality quality) => quality switch
    {
        ProductionHistoryQuality.Hq => "HQ",
        ProductionHistoryQuality.Collectable => "收藏品",
        _ => "NQ",
    };

    public static string Quality(bool hq, bool collectable) => hq ? "HQ" : collectable ? "收藏品" : "NQ";

    public static string DeliveryState(DeliveryState state) => state switch
    {
        Core.Models.DeliveryState.Idle => "空闲",
        Core.Models.DeliveryState.Preparing => "准备中",
        Core.Models.DeliveryState.OpeningTrade => "发起交易",
        Core.Models.DeliveryState.AddingItems => "放入物品",
        Core.Models.DeliveryState.WaitingForPartner => "等待对方",
        Core.Models.DeliveryState.Confirming => "确认交易",
        Core.Models.DeliveryState.Completed => "已完成",
        Core.Models.DeliveryState.Failed => "失败",
        Core.Models.DeliveryState.Cancelled => "已取消",
        _ => state.ToString(),
    };

    public static string RetainerListingState(RetainerListingState state) => state switch
    {
        Core.Models.RetainerListingState.Idle => "空闲",
        Core.Models.RetainerListingState.Preparing => "准备中",
        Core.Models.RetainerListingState.ReturningHome => "返回所属服务器",
        Core.Models.RetainerListingState.Navigating => "前往传唤铃",
        Core.Models.RetainerListingState.OpeningBell => "打开传唤铃",
        Core.Models.RetainerListingState.SelectingRetainer => "选择雇员",
        Core.Models.RetainerListingState.Listing => "上架中",
        Core.Models.RetainerListingState.Completed => "已完成",
        Core.Models.RetainerListingState.Failed => "失败",
        Core.Models.RetainerListingState.Cancelled => "已取消",
        _ => state.ToString(),
    };
}
