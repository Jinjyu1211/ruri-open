using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace Ruri.Quests.Combat;

/// <summary>How much of a duty MasterPlayer can play.</summary>
public enum MasterPlayerLevel
{
    /// <summary>No module for it.</summary>
    None,

    /// <summary>Only its bosses; walking and interacting is left to the caller.</summary>
    Boss,

    /// <summary>No module, but it walks to the map's markers, interacts and fights on its own.</summary>
    Generic,

    /// <summary>All of it.</summary>
    Full,
}

/// <summary>
/// What MasterPlayer can do in a duty (its PromeRadarIPC.md, Duty v1). Reading is tolerant: field names in any case,
/// unknown fields left out, unusable values as if they were missing.
/// </summary>
public sealed record MasterPlayerSupport(uint Duty, uint Quest, MasterPlayerLevel Level, string ZoneModule)
{
    /// <summary>It finds its way itself, without ruri's script.</summary>
    public bool Guided { get; init; }


    /// <summary>Null when the text is no support object.</summary>
    public static MasterPlayerSupport? Parse(string? json) => MasterPlayerJson.Read(json, static root => new MasterPlayerSupport(
        MasterPlayerJson.Id(root, "CfcId"),
        MasterPlayerJson.Id(root, "QuestId"),
        // A level of a later version is none that ruri can judge.
        MasterPlayerJson.Named(root, "Level", MasterPlayerLevel.None),
        MasterPlayerJson.Text(root, "ZoneModule"))
    {
        Guided = root.TryGetProperty("Guided", out var guided) && guided.ValueKind is JsonValueKind.True,
    });
}

public enum MasterPlayerPhase
{
    /// <summary>A state ruri does not know.</summary>
    Unknown,
    Idle,
    Waiting,
    Running,
    Paused,
    Finished,
    Failed,
}

/// <summary>What MasterPlayer is doing.</summary>
public sealed record MasterPlayerState
{
    public MasterPlayerPhase Phase { get; init; }

    public string Reason { get; init; } = string.Empty;

    public string Rotation { get; init; } = string.Empty;

    public uint Duty { get; init; }

    public string ZoneModule { get; init; } = string.Empty;

    public string BossModule { get; init; } = string.Empty;

    public int ObjectiveIndex { get; init; } = -1;

    public int ObjectiveCount { get; init; }

    public string Objective { get; init; } = string.Empty;

    public string PathfindError { get; init; } = string.Empty;

    public string MovementError { get; init; } = string.Empty;

    public double IdleSeconds { get; init; }

    public string LastRefusal { get; init; } = string.Empty;

    public string LastError { get; init; } = string.Empty;

    /// <summary>What its own guidance goes by, as it tells it (for the log).</summary>
    public string Guide { get; init; } = string.Empty;

    private bool IsIdle => Phase is MasterPlayerPhase.Running && IdleSeconds >= MasterPlayerWatch.NoticedIdleSeconds;

    /// <summary>Null when the text is no state object.</summary>
    public static MasterPlayerState? Parse(string? json) => MasterPlayerJson.Read(json, static root => new MasterPlayerState
    {
        Phase = MasterPlayerJson.Named(root, "State", MasterPlayerPhase.Unknown),
        Reason = MasterPlayerJson.Text(root, "Reason"),
        Rotation = MasterPlayerJson.Text(root, "Rotation"),
        Duty = MasterPlayerJson.Id(root, "CfcId"),
        ZoneModule = MasterPlayerJson.Text(root, "ZoneModule"),
        BossModule = MasterPlayerJson.Text(root, "BossModule"),
        ObjectiveIndex = (int)MasterPlayerJson.Number(root, "ObjectiveIndex", -1),
        ObjectiveCount = (int)MasterPlayerJson.Number(root, "ObjectiveCount", 0),
        Objective = MasterPlayerJson.Text(root, "Objective"),
        PathfindError = MasterPlayerJson.Text(root, "PathfindError"),
        MovementError = MasterPlayerJson.Text(root, "MovementError"),
        IdleSeconds = MasterPlayerJson.Number(root, "IdleSeconds", 0),
        LastRefusal = MasterPlayerJson.Text(root, "LastRefusal"),
        LastError = MasterPlayerJson.Text(root, "LastError"),
        Guide = string.Join(' ', new[] { "Guide", "Objectives" }.Select(name => root.TryGetProperty(name, out var value) ? value.GetRawText() : string.Empty)),
    });

    /// <summary>For the player; changes only when there is something new to tell.</summary>
    public string Describe()
    {
        var text = Phase switch
        {
            MasterPlayerPhase.Idle => "没有在打",
            MasterPlayerPhase.Waiting => "等进副本",
            MasterPlayerPhase.Running => Doing(),
            MasterPlayerPhase.Paused => "暂停",
            MasterPlayerPhase.Finished => "打完了",
            MasterPlayerPhase.Failed => "失败",
            _ => "状态不明",
        };
        return (Reason.Length != 0 ? $"{text}（{Reason}）" : text) + Trouble();
    }

    /// <summary>One line with everything, for the log.</summary>
    public string DescribeForLog() => string.Create(CultureInfo.InvariantCulture,
        $"{Phase} cfc={Duty} rotation={Rotation} zone={ZoneModule} boss={BossModule} objective={ObjectiveIndex}/{ObjectiveCount} \"{Objective}\" reason=\"{Reason}\" path=\"{PathfindError}\" move=\"{MovementError}\" refused=\"{LastRefusal}\" error=\"{LastError}\"{(Guide.Trim().Length != 0 ? $" guide={Guide}" : string.Empty)}");

    /// <summary>What may keep it from going on; empty when nothing is known.</summary>
    public string Trouble()
    {
        var text = string.Empty;
        if (PathfindError.Length != 0)
            text += $"，寻路失败：{PathfindError}";
        if (MovementError.Length != 0)
            text += $"，走不了：{MovementError}";
        // In a fight refusals come and go all the time.
        if (IsIdle && LastRefusal.Length != 0)
            text += $"，技能被拒绝：{LastRefusal}";
        return text;
    }

    private string Doing()
    {
        var text = "正在打";
        if (ObjectiveCount > 0 && ObjectiveIndex >= 0)
            text += $"，目标 {Math.Min(ObjectiveIndex + 1, ObjectiveCount)}/{ObjectiveCount}{(Objective.Length != 0 ? $" {Objective}" : string.Empty)}";
        return IsIdle ? text + "，有一会儿没有进展" : text;
    }
}

/// <summary>What to do after a look at MasterPlayer.</summary>
public enum MasterPlayerStep
{
    GoOn,

    /// <summary>Stop it and start it again.</summary>
    Restart,

    /// <summary>It will not play the duty to its end.</summary>
    GiveUp,
}

/// <summary>Judges whether MasterPlayer still plays, about once a second while the player is in the duty.</summary>
public sealed class MasterPlayerWatch
{
    /// <summary>Waiting for a moment is part of many duties.</summary>
    public const int NoticedIdleSeconds = 20;

    public const int MaxRestarts = 2;

    public static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(120);

    /// <summary>The state it gives is up to a second old, and entering takes it a moment.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(10);

    /// <summary>Not playing although inside; leaving the duty looks like this for a moment.</summary>
    public static readonly TimeSpan OffLimit = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan WaitingLimit = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan PauseLimit = TimeSpan.FromMinutes(3);

    private static readonly (MasterPlayerStep, string) GoOn = (MasterPlayerStep.GoOn, string.Empty);

    private DateTimeOffset _startedAt;
    private (string What, DateTimeOffset Since)? _bad;
    private int _restarts;

    /// <summary>A new duty.</summary>
    public void Begin(DateTimeOffset now)
    {
        _restarts = 0;
        Started(now);
    }

    /// <summary>It was started (again).</summary>
    public void Started(DateTimeOffset now)
    {
        _startedAt = now;
        _bad = null;
    }

    /// <param name="state">Null when it does not answer.</param>
    /// <param name="busy">Loading, cutscene or lying on the ground: nothing is expected of it.</param>
    public (MasterPlayerStep Step, string Why) Look(MasterPlayerState? state, bool busy, DateTimeOffset now)
    {
        if (now - _startedAt < Grace)
            return GoOn;
        switch (state?.Phase)
        {
            case null:
                return Lasts("silent", now, SilenceLimit) ? (MasterPlayerStep.GiveUp, "没有响应") : GoOn;
            case MasterPlayerPhase.Failed:
                return (MasterPlayerStep.GiveUp, state.Reason.Length != 0 ? state.Reason : "没有说明原因");
            case MasterPlayerPhase.Idle or MasterPlayerPhase.Finished when !busy:
                return Lasts("off", now, OffLimit) ? Again($"停下了{(state.Reason.Length != 0 ? $"（{state.Reason}）" : string.Empty)}") : GoOn;
            case MasterPlayerPhase.Waiting or MasterPlayerPhase.Unknown when !busy:
                return Lasts("waiting", now, WaitingLimit) ? (MasterPlayerStep.GiveUp, "没有认出这个副本") : GoOn;
            case MasterPlayerPhase.Paused when !busy:
                return Lasts("paused", now, PauseLimit)
                    ? (MasterPlayerStep.GiveUp, $"暂停了 {PauseLimit.TotalMinutes:0} 分钟（{state.Reason}）")
                    : GoOn;
            case MasterPlayerPhase.Running when state.IdleSeconds >= IdleLimit.TotalSeconds:
                return Again($"{IdleLimit.TotalSeconds:0} 秒没有进展{state.Trouble()}");
            default:
                _bad = null;
                return GoOn;
        }
    }

    private (MasterPlayerStep, string) Again(string why) =>
        (_restarts++ < MaxRestarts ? MasterPlayerStep.Restart : MasterPlayerStep.GiveUp, why);

    private bool Lasts(string what, DateTimeOffset now, TimeSpan limit)
    {
        if (_bad is not { } bad || bad.What != what)
        {
            _bad = (what, now);
            return false;
        }

        return now - bad.Since >= limit;
    }
}

/// <summary>Reads and writes the JSON of MasterPlayer's interface.</summary>
public static class MasterPlayerJson
{
    private static readonly JsonDocumentOptions Tolerant = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>Arguments of a start that plays in this duty only, with whatever rotation there is for the job.</summary>
    public static string Start(string mode, uint duty) => JsonSerializer.Serialize(new { Mode = mode, Rotation = "auto", CfcId = duty });

    internal static T? Read<T>(string? json, Func<JsonElement, T> read)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var document = JsonDocument.Parse(json, Tolerant);
            return document.RootElement.ValueKind is JsonValueKind.Object ? read(document.RootElement) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string Text(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                continue;
            return property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString()?.Trim() ?? string.Empty,
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => property.Value.GetRawText(),
                _ => string.Empty,
            };
        }

        return string.Empty;
    }

    internal static double Number(JsonElement root, string name, double otherwise) =>
        double.TryParse(Text(root, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? Math.Clamp(value, -int.MaxValue, int.MaxValue)
            : otherwise;

    internal static uint Id(JsonElement root, string name) => (uint)Math.Max(0, Number(root, name, 0));

    internal static T Named<T>(JsonElement root, string name, T otherwise)
        where T : struct, Enum
    {
        var text = Text(root, name);
        foreach (var value in Enum.GetValues<T>())
        {
            if (string.Equals(value.ToString(), text, StringComparison.OrdinalIgnoreCase))
                return value;
        }

        return otherwise;
    }
}
