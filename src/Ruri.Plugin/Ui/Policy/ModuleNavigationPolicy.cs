using System;
using System.Collections.Generic;
using Ruri.Core.Integrations;
using Ruri.Core.Modes;
using Ruri.Ui.Lumin;

namespace Ruri.Ui.Policy;

/// <summary>Settings page sections, one per module (order = display order).</summary>
public enum SettingsSection
{
    General,
    Crafting,
    Gathering,
    Fishing,
    Leveling,
    Cosmic,
    Interface,
}

/// <summary>Labels and routing for the per-module settings sections.</summary>
internal static class SettingsSections
{
    public static readonly SettingsSection[] All = Enum.GetValues<SettingsSection>();

    public static string Label(SettingsSection section) => section switch
    {
        SettingsSection.General => "通用",
        SettingsSection.Crafting => "制作",
        SettingsSection.Gathering => "采集",
        SettingsSection.Fishing => "钓鱼",
        SettingsSection.Leveling => "练级",
        SettingsSection.Cosmic => "宇宙探索",
        SettingsSection.Interface => "界面",
        _ => section.ToString(),
    };

    public static string Description(SettingsSection section) => section switch
    {
        SettingsSection.General => "运行模式、订单前准备与市场购买",
        SettingsSection.Crafting => "本地制作、制作地点与收藏品档位",
        SettingsSection.Gathering => "采集引擎、采集技能、消耗品与返回地点",
        SettingsSection.Fishing => "钓鱼和刺鱼使用的技能",
        SettingsSection.Leveling => "任务练级与 PromeRotation 战斗循环",
        SettingsSection.Cosmic => "宇宙探索窗口与 Live 开关",
        SettingsSection.Interface => "夜间 / 日间主题与悬浮窗口",
        _ => string.Empty,
    };

    /// <summary>The section that holds the options a run mode needs.</summary>
    public static SettingsSection ForMode(OperationMode mode) => mode switch
    {
        OperationMode.Leveling => SettingsSection.Leveling,
        OperationMode.Assist => SettingsSection.Crafting,
        _ => SettingsSection.General,
    };

    /// <summary>Clamps a persisted / previewed index to a valid section.</summary>
    public static SettingsSection FromIndex(int index)
        => All[Math.Clamp(index, 0, All.Length - 1)];
}

/// <summary>What the workspace tells the user about the configured run mode.</summary>
internal readonly record struct ModeNotice(string Text, LuminTone Tone, SettingsSection Section);

internal static class ModeNoticePolicy
{
    /// <summary>
    /// Banner shown above the workspace for every mode except plain orders, so it is always clear
    /// what the execute button will start. Null for <see cref="OperationMode.Orders"/>.
    /// </summary>
    public static ModeNotice? Describe(OperationMode mode, bool levelingAvailable, int levelingTargetLevel, string? levelingJobName)
    {
        switch (mode)
        {
            case OperationMode.PerpetualOrders:
                return new ModeNotice("永续订单模式：执行后按当前订单循环生产，每轮重新读取库存，直到手动停止。", LuminTone.Info, SettingsSection.General);
            case OperationMode.Assist:
                return new ModeNotice("制作辅助模式：执行会附着到你手动开始的制作，订单列表不会被执行。", LuminTone.Info, SettingsSection.Crafting);
            case OperationMode.Developer:
                return new ModeNotice("开发诊断模式：执行只运行观察器与集成诊断，不会制作或购买。", LuminTone.Warn, SettingsSection.General);
            case OperationMode.Leveling:
                if (!levelingAvailable)
                    return new ModeNotice("任务练级模式现在用不了：任务引擎没有加载，Questionable 也没有启用。可以切回订单模式。", LuminTone.Warn, SettingsSection.Leveling);
                var job = string.IsNullOrWhiteSpace(levelingJobName) ? "当前职业" : levelingJobName;
                var target = levelingTargetLevel > 0 ? $"练到 {levelingTargetLevel} 级" : "不限等级";
                return new ModeNotice($"任务练级模式：执行会用{job}做任务（{target}），订单列表不会被执行。", LuminTone.Info, SettingsSection.Leveling);
            default:
                return null;
        }
    }
}

/// <summary>One external plugin row: its live status, what uses it, and whether that use needs it.</summary>
internal readonly record struct IntegrationEntry(IntegrationStatus Status, string UsedBy, bool Required);

internal static class IntegrationOverviewPolicy
{
    public static string StateLabel(IntegrationStatus status)
        => !status.IsAvailable ? "不可用" : status.IsBusy ? "忙碌" : "可用";

    /// <summary>Missing required plugins are bad; missing optional ones only neutral.</summary>
    public static LuminTone Tone(in IntegrationEntry entry)
        => !entry.Status.IsAvailable
            ? entry.Required ? LuminTone.Bad : LuminTone.Neutral
            : entry.Status.IsBusy ? LuminTone.Warn : LuminTone.Good;

    public static (int Available, int Total) Count(IReadOnlyList<IntegrationEntry> entries)
    {
        var available = 0;
        foreach (var entry in entries)
        {
            if (entry.Status.IsAvailable)
                available++;
        }

        return (available, entries.Count);
    }

    /// <summary>Required entries that are not available (in list order).</summary>
    public static List<string> MissingRequired(IReadOnlyList<IntegrationEntry> entries)
    {
        var missing = new List<string>();
        foreach (var entry in entries)
        {
            if (entry.Required && !entry.Status.IsAvailable)
                missing.Add(entry.Status.IntegrationName);
        }

        return missing;
    }

    /// <summary>Tooltip text for a dependency chip.</summary>
    public static string Tooltip(in IntegrationEntry entry)
    {
        var state = StateLabel(entry.Status);
        var need = entry.Required ? "必需" : "可选";
        var version = string.IsNullOrWhiteSpace(entry.Status.Version) ? string.Empty : $" · {entry.Status.Version}";
        var detail = string.IsNullOrWhiteSpace(entry.Status.Detail) ? string.Empty : $"\n{entry.Status.Detail}";
        return $"{entry.Status.IntegrationName}（{need}）：{state}{version}\n用于：{entry.UsedBy}{detail}";
    }

    /// <summary>Questionable reports through its own record; the overview shows it like every other plugin.</summary>
    public static IntegrationStatus FromQuest(Ruri.Core.Models.QuestAutomationStatus status)
        => status.Available
            ? IntegrationStatus.Available(
                "Questionable",
                status.IsRunning,
                detail: status.IsRunning
                    ? string.IsNullOrWhiteSpace(status.CurrentQuestId) ? "正在运行" : $"正在运行任务 {status.CurrentQuestId}"
                    : "已连接，空闲")
            : IntegrationStatus.Unavailable("Questionable", status.Detail ?? "未安装或未启用");

    public static IntegrationStatus FromCombat(Ruri.Core.Models.CombatAutomationStatus status)
        => status.Available
            ? IntegrationStatus.Available(
                "PromeRotation",
                status.IsRunning,
                detail: string.IsNullOrWhiteSpace(status.CurrentRotation)
                    ? status.IsRunning ? "正在运行" : "已连接，空闲"
                    : $"{(status.IsRunning ? "正在运行" : "已连接")} · 当前循环 {status.CurrentRotation}")
            : IntegrationStatus.Unavailable("PromeRotation", status.Detail ?? "未安装或未启用");
}

/// <summary>Plugin-independent snapshot of the cosmic exploration module for the main window.</summary>
internal sealed record CosmicUiStatus(
    bool Running,
    bool LiveEnabled,
    string StatusText,
    string? LastStopReason,
    IReadOnlyList<CosmicDependency> Dependencies);

internal readonly record struct CosmicDependency(string Name, string Purpose, bool Required, bool Available, string? Status = null);

internal readonly record struct CosmicSummary(string Chip, LuminTone Tone, string Headline, string? Warning);

internal static class CosmicPagePolicy
{
    public static CosmicSummary Describe(CosmicUiStatus? status)
    {
        if (status is null)
            return new CosmicSummary("未加载", LuminTone.Bad, "宇宙探索模块没有加载，请查看 dalamud.log。", null);

        string? warning = null;
        foreach (var dependency in status.Dependencies)
        {
            if (dependency.Required && !dependency.Available)
            {
                warning = $"缺少必需插件 {dependency.Name}（{dependency.Purpose}）。";
                break;
            }
        }

        if (warning is null && !status.LiveEnabled)
            warning = "Live 未开启，不会在游戏内操作。在宇宙探索窗口 → 杂项设置 → 安全 开启。";

        if (status.Running)
            return new CosmicSummary(status.LiveEnabled ? "运行中" : "演示中", status.LiveEnabled ? LuminTone.Info : LuminTone.Warn, status.StatusText, warning);

        var headline = string.IsNullOrWhiteSpace(status.LastStopReason)
            ? "打开宇宙探索窗口选择任务和职业后开始。"
            : $"上次停止：{status.LastStopReason}";
        return new CosmicSummary("空闲", LuminTone.Neutral, headline, warning);
    }
}
