using System;
using System.Collections.Generic;
using System.Linq;
using Ruri.Core.Crafting;

namespace Ruri.Core.Models;

/// <summary>Which failure family a recorded craft belongs to, for the diagnostics page.</summary>
public enum CraftFailureCategory
{
    None,
    Stats,
    Quality,
    Materials,
    Session,
    Stopped,
    Other,
}

/// <summary>Full observable state snapshot around one crafting action, enough to replay it.</summary>
public sealed record CraftOutcomeStepState
{
    public int Index { get; init; }
    public CraftCondition Condition { get; init; } = CraftCondition.Normal;
    public int Progress { get; init; }
    public int Quality { get; init; }
    public int Durability { get; init; }
    public int RemainingCP { get; init; }
    public int InnerQuietStacks { get; init; }
    public int WasteNotSteps { get; init; }
    public int ManipulationSteps { get; init; }
    public int VenerationSteps { get; init; }
    public int InnovationSteps { get; init; }
    public int GreatStridesSteps { get; init; }
    public int FinalAppraisalSteps { get; init; }
    public int MuscleMemorySteps { get; init; }
    public int SteadyHandSteps { get; init; }
    public int SteadyHandLeft { get; init; }
    public int MaterialMiracleLeft { get; init; }
    public int MaterialMiracleMs { get; init; }
    public int ExpedienceSteps { get; init; }
    public int CarefulObservationLeft { get; init; }
    public bool HasHeartAndSoul { get; init; }
    public bool HeartAndSoulAvailable { get; init; }
    public bool HasTrainedPerfection { get; init; }
    public bool TrainedPerfectionAvailable { get; init; }
    public bool QuickInnovationAvailable { get; init; }
    public CraftAction PreviousAction { get; init; }

    /// <summary>Compact buff summary for table display (e.g. "内静5 innovation2").</summary>
    public string BuffSummary
    {
        get
        {
            var parts = new List<string>(8);
            if (InnerQuietStacks > 0) parts.Add($"内静{InnerQuietStacks}");
            if (InnovationSteps > 0) parts.Add($"创新{InnovationSteps}");
            if (VenerationSteps > 0) parts.Add($"稳营{VenerationSteps}");
            if (GreatStridesSteps > 0) parts.Add($"阔步{GreatStridesSteps}");
            if (WasteNotSteps > 0) parts.Add($"节省{WasteNotSteps}");
            if (ManipulationSteps > 0) parts.Add($"精修{ManipulationSteps}");
            if (SteadyHandLeft > 0) parts.Add($"稳手{SteadyHandLeft}");
            if (MaterialMiracleLeft > 0) parts.Add($"奇迹{MaterialMiracleLeft}");
            if (MuscleMemorySteps > 0) parts.Add($"{MuscleMemorySteps}倍记忆");
            if (FinalAppraisalSteps > 0) parts.Add($"{FinalAppraisalSteps}步终评");
            if (ExpedienceSteps > 0) parts.Add($"疾速{ExpedienceSteps}");
            return parts.Count == 0 ? "—" : string.Join(" ", parts);
        }
    }
}

/// <summary>
/// One confirmed skill execution with the observed state before and after it, plus the
/// decision text that produced it. Paired with <see cref="CraftOutcomeSetup"/> this lets the
/// exact synthesis be reproduced in the simulator or as an in-game macro.
/// </summary>
public sealed record CraftOutcomeStep
{
    public int Index { get; init; }
    public int StepNumber { get; init; }
    public CraftAction Action { get; init; }
    /// <summary>Chinese client skill name, resolved at capture time when available.</summary>
    public string ActionName { get; init; } = string.Empty;
    /// <summary>Solver algorithm + reason for picking this action.</summary>
    public string Decision { get; init; } = string.Empty;
    /// <summary>Seconds since the synthesis started when this action was sent.</summary>
    public double ElapsedSeconds { get; init; }
    /// <summary>In-game macro wait (<c>&lt;wait.2&gt;</c> / <c>&lt;wait.3&gt;</c>).</summary>
    public int MacroWait { get; init; }
    public CraftOutcomeStepState Before { get; init; } = new();
    public CraftOutcomeStepState? After { get; init; }
}

/// <summary>Crafter stats, recipe parameters and initial observed state for a replay.</summary>
public sealed record CraftOutcomeSetup
{
    public string Kernel { get; init; } = string.Empty;
    public string Ruleset { get; init; } = string.Empty;
    public int CrafterLevel { get; init; }
    public int Craftsmanship { get; init; }
    public int Control { get; init; }
    public int CP { get; init; }
    public bool Specialist { get; init; }
    public bool ManipulationUnlocked { get; init; }
    public bool EnhancedGood { get; init; }
    public int CraftLevel { get; init; }
    public int CraftDurability { get; init; }
    public int CraftProgress { get; init; }
    public int CraftQualityMax { get; init; }
    public int CraftProgressDivider { get; init; }
    public int CraftProgressModifier { get; init; }
    public int CraftQualityDivider { get; init; }
    public int CraftQualityModifier { get; init; }
    public bool CanHq { get; init; }
    public bool IsExpert { get; init; }
    public bool IsCollectable { get; init; }
    public ushort ConditionFlags { get; init; }
    public int RequiredQuality { get; init; }
    public int InitialQuality { get; init; }
    public int LiveQualityTarget { get; init; }
    public CraftOutcomeStepState InitialState { get; init; } = new();
}

/// <summary>
/// One finished or abandoned craft attempt. Recorded by the live executor and by the
/// pre-execution checks, so the diagnostics page can explain failures (e.g. missing stats)
/// and report step counts / elapsed time for successful crafts.
/// </summary>
public sealed record CraftOutcomeRecord
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset OccurredUtc { get; init; } = DateTimeOffset.UtcNow;
    public bool Success { get; init; }
    /// <summary>"制作笔记接管" or "订单自动制作".</summary>
    public string Source { get; init; } = string.Empty;
    public uint RecipeId { get; init; }
    public uint ItemId { get; init; }
    public string ItemName { get; init; } = string.Empty;
    /// <summary>Number of actions actually sent for this craft (0 for pre-execution failures).</summary>
    public int Steps { get; init; }
    /// <summary>Wall time of the synthesis; 0 for pre-execution failures.</summary>
    public double DurationSeconds { get; init; }
    public int Progress { get; init; }
    public int MaxProgress { get; init; }
    public int Quality { get; init; }
    public int MaxQuality { get; init; }
    public string? FailureReason { get; init; }
    /// <summary>Stats and recipe parameters needed to replay the recorded steps.</summary>
    public CraftOutcomeSetup? Setup { get; init; }
    /// <summary>Confirmed actions in send order with before/after state snapshots.</summary>
    public List<CraftOutcomeStep> StepLog { get; init; } = [];

    public string DisplayName => string.IsNullOrWhiteSpace(ItemName)
        ? (ItemId != 0 ? $"物品 #{ItemId}" : $"配方 #{RecipeId}")
        : ItemName;

    public string DurationText => DurationSeconds <= 0
        ? "—"
        : DurationSeconds < 60
            ? $"{DurationSeconds:0.0} 秒"
            : $"{Math.Floor(DurationSeconds / 60):0} 分 {DurationSeconds % 60:0} 秒";
}

public static class CraftOutcomeDiagnostics
{
    /// <summary>Classifies a raw failure message so the UI can group "缺少属性" and friends.</summary>
    public static CraftFailureCategory Classify(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return CraftFailureCategory.Other;
        if (Contains(reason, "属性", "作业精度", "加工精度", "CP", "制作职业", "装备"))
            return CraftFailureCategory.Stats;
        if (Contains(reason, "品质", "预检", "达不到", "HQ 目标", "收藏价值"))
            return CraftFailureCategory.Quality;
        if (Contains(reason, "材料", "背包", "素材", "水晶", "物品不足"))
            return CraftFailureCategory.Materials;
        if (Contains(reason, "停止", "取消", "紧急", "超时", "中止"))
            return CraftFailureCategory.Stopped;
        if (Contains(reason, "会话", "制作界面", "配方", "打开", "读不到"))
            return CraftFailureCategory.Session;
        return CraftFailureCategory.Other;
    }

    public static string Describe(CraftFailureCategory category) => category switch
    {
        CraftFailureCategory.None => "制作成功",
        CraftFailureCategory.Stats => "属性不足 / 属性未就绪",
        CraftFailureCategory.Quality => "品质目标达不到",
        CraftFailureCategory.Materials => "材料或背包问题",
        CraftFailureCategory.Session => "制作会话 / 界面问题",
        CraftFailureCategory.Stopped => "停止、取消或超时",
        _ => "其他原因",
    };

    private static bool Contains(string text, params string[] needles)
        => needles.Any(needle => text.Contains(needle, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Diagnostic counters derived from the record list; pure so it can be unit tested.</summary>
public sealed record CraftOutcomeSummary(
    int Total,
    int Succeeded,
    int Failed,
    double AverageSteps,
    double AverageSeconds,
    int StatsFailures)
{
    public static CraftOutcomeSummary From(IEnumerable<CraftOutcomeRecord> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var all = entries.ToArray();
        var ok = all.Where(static entry => entry.Success).ToArray();
        var failed = all.Where(static entry => !entry.Success).ToArray();
        return new(
            all.Length,
            ok.Length,
            failed.Length,
            ok.Length == 0 ? 0 : ok.Average(static entry => entry.Steps),
            ok.Length == 0 ? 0 : ok.Average(static entry => entry.DurationSeconds),
            failed.Count(static entry => CraftOutcomeDiagnostics.Classify(entry.FailureReason) == CraftFailureCategory.Stats));
    }
}
