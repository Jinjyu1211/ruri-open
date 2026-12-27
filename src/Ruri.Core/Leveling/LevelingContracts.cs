using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ruri.Core.Automation;

namespace Ruri.Core.Leveling;

/// <summary>
/// What the leveling supervisor needs to see of the player each poll. Busy covers states in
/// which standing still is expected (combat, cutscene, zoning, talking to an NPC).
/// </summary>
public sealed record LevelingPlayerSnapshot(
    bool Available,
    uint JobId,
    int Level,
    bool IsDead,
    bool IsBusy,
    float X,
    float Y,
    float Z,
    string? Detail = null)
{
    public static LevelingPlayerSnapshot Unavailable(string detail)
        => new(false, 0, 0, false, false, 0, 0, 0, detail);
}

/// <summary>Game-side reads and actions the leveling supervisor drives itself.</summary>
public interface ILevelingGameService
{
    Task<LevelingPlayerSnapshot> ReadAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether the quest named by a Questionable QuestId is complete in the game's own quest
    /// log, or null when the id is not a plain quest id or the log cannot be read.
    /// </summary>
    Task<bool?> IsQuestCompleteAsync(string questId, CancellationToken cancellationToken = default);

    /// <summary>Equips the most complete saved gearset of <paramref name="jobId"/>.</summary>
    Task<AutomationResult> SwitchJobAsync(uint jobId, CancellationToken cancellationToken = default);

    /// <summary>Accepts a raise or returns to the home point, then waits until alive and loaded.</summary>
    Task<AutomationResult> ReviveAsync(CancellationToken cancellationToken = default);
}

/// <summary>Leveling options read once at the start of a run.</summary>
public sealed record LevelingSettings
{
    /// <summary>Stop once the leveling job reaches this level; 0 = no target.</summary>
    public int TargetLevel { get; init; }

    /// <summary>ClassJob row of the job to level; 0 = whatever job is current.</summary>
    public uint JobId { get; init; }

    /// <summary>PromeRotation ACR name per ClassJob row; a missing job keeps PR's current ACR.</summary>
    public IReadOnlyDictionary<uint, string> AcrByJob { get; init; } = new Dictionary<uint, string>();

    /// <summary>No quest change and no movement for this long counts as stuck; zero disables it.</summary>
    public TimeSpan StuckTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Restarts allowed after deaths, stalls or unexpected stops before the run fails.</summary>
    public int MaxRecoveries { get; init; } = 3;

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Movement smaller than this (yalms) does not count as progress.</summary>
    public float StuckDistance { get; init; } = 2f;
}

/// <summary>Combat jobs offered for leveling, with their CN names.</summary>
public static class LevelingJobs
{
    public static readonly IReadOnlyList<(uint Id, string Name)> All =
    [
        (19, "骑士"), (21, "战士"), (32, "暗黑骑士"), (37, "绝枪战士"),
        (24, "白魔法师"), (28, "学者"), (33, "占星术士"), (40, "贤者"),
        (20, "武僧"), (22, "龙骑士"), (30, "忍者"), (34, "武士"), (39, "钐镰客"), (41, "蝰蛇剑士"),
        (23, "吟游诗人"), (31, "机工士"), (38, "舞者"),
        (25, "黑魔法师"), (27, "召唤师"), (35, "赤魔法师"), (42, "绘灵法师"),
    ];

    public static string Name(uint jobId)
    {
        foreach (var (id, name) in All)
            if (id == jobId)
                return name;
        return jobId == 0 ? "当前职业" : $"职业 {jobId}";
    }
}
